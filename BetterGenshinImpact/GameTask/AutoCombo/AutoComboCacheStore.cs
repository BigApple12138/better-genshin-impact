using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.ViewModel.Windows;
using CsTrees.Blackboard;
using CsTrees.Composites;
using CsTrees.Display;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.AutoCombo;

/// <summary>
/// 自动连招行为树的本地持久化缓存：按队伍成员组合将建树期的工具调用序列保存至 User\AutoComboCache\，
/// 重启或切换配队时通过本地重放工具调用秒级还原 <see cref="ComboTreeSession"/>，避免重复消耗 LLM 额度。
/// </summary>
public static class AutoComboCacheStore
{
    /// <summary>
    /// 默认本地缓存根目录（位于 BetterGI 程序目录下的 User\AutoComboCache）。
    /// 每个队伍固定只保存一份文件，更新时直接覆盖，不区分版本号。
    /// </summary>
    public static string DefaultCacheDirectory => Global.Absolute(@"User\AutoComboCache");

    /// <summary>
    /// 缓存文件数据模型：保存队伍信息、可读 ASCII 行为树预览及可重放的工具调用序列。
    /// </summary>
    public sealed class AutoComboCacheDocument
    {
        public string TeamKey { get; set; } = string.Empty;
        public List<string> Avatars { get; set; } = [];
        public string ModelName { get; set; } = string.Empty;
        public DateTimeOffset BuiltAt { get; set; } = DateTimeOffset.Now;
        public string MainTreeAscii { get; set; } = string.Empty;
        public string FallbackTreeAscii { get; set; } = string.Empty;
        public List<RecordedToolCall> MainCalls { get; set; } = [];
        public List<RecordedToolCall> FallbackCalls { get; set; } = [];
    }

    /// <summary>
    /// 单次建树工具调用记录。
    /// </summary>
    public sealed class RecordedToolCall
    {
        public string Name { get; set; } = string.Empty;
        public JObject Arguments { get; set; } = new();
    }

    /// <summary>
    /// 根据队伍角色名生成稳定的文件安全 Key（按名称排序，与角色在 1~4 号位的站位顺序无关）。
    /// </summary>
    public static string BuildTeamKey(IEnumerable<string> avatarNames)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var normalized = avatarNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => new string(name.Trim().Where(c => !invalidChars.Contains(c)).ToArray()))
            .Where(name => name.Length > 0)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        return normalized.Length == 0 ? "unknown_team" : string.Join("_", normalized);
    }

    /// <summary>
    /// 获取指定队伍对应的缓存文件绝对路径。
    /// </summary>
    public static string GetCacheFilePath(IEnumerable<string> avatarNames, string? cacheDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(cacheDirectory) ? DefaultCacheDirectory : cacheDirectory;
        var key = BuildTeamKey(avatarNames);
        return Path.Combine(dir, $"{key}.json");
    }

    /// <summary>
    /// 判断两个队伍的角色集合是否一致（忽略站位顺序）。
    /// </summary>
    public static bool IsSameTeam(IEnumerable<string> a, IEnumerable<string> b)
    {
        return string.Equals(BuildTeamKey(a), BuildTeamKey(b), StringComparison.Ordinal);
    }

    /// <summary>
    /// UI 缓存列表快照（按目录和指纹短时复用，避免在属性 getter 中反复同步反序列化全部 JSON）。
    /// </summary>
    private static readonly object ListCacheLock = new();
    private static string _cachedSnapshotDir = string.Empty;
    private static string _cachedSnapshotFingerprint = string.Empty;
    private static IReadOnlyList<string> _cachedTeamDisplayNames = [];

    /// <summary>
    /// 从 MEAI 响应消息中提取已执行的工具调用序列。
    /// 若建树过程中出现 <c>ResetTree</c>，仅保留重置之前的 <c>SetManualSkillCd</c> 设置调用，
    /// 剔除被丢弃的旧草稿调用，使落盘文件与质检输入保持简洁干净。
    /// </summary>
    public static List<RecordedToolCall> ExtractExecutedCalls(ChatResponse response)
    {
        var executedCallIds = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>()
            .Where(r => !string.IsNullOrEmpty(r.CallId))
            .Select(r => r.CallId)
            .ToHashSet(StringComparer.Ordinal);

        if (executedCallIds.Count == 0)
        {
            return [];
        }

        var result = new List<RecordedToolCall>();
        foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
        {
            if (string.IsNullOrWhiteSpace(call.Name)
                || string.IsNullOrEmpty(call.CallId)
                || !executedCallIds.Contains(call.CallId))
            {
                continue;
            }

            result.Add(new RecordedToolCall
            {
                Name = call.Name,
                Arguments = ConvertArgumentsToJObject(call.Arguments)
            });
        }

        // 若途中调用过 ResetTree，剔除被重置丢弃的旧节点草稿（但保留非树结构的 SetManualSkillCd 配置）；
        // 若 ResetTree 后没有任何树调用，返回空列表避免落盘无树空壳缓存
        var lastResetIndex = result.FindLastIndex(c => string.Equals(c.Name, "ResetTree", StringComparison.OrdinalIgnoreCase));
        if (lastResetIndex >= 0)
        {
            var afterReset = result.Skip(lastResetIndex + 1).ToList();
            if (afterReset.Count == 0)
            {
                return [];
            }

            var preservedSettings = result
                .Take(lastResetIndex)
                .Where(c => string.Equals(c.Name, nameof(AutoComboBuildTools.SetManualSkillCd), StringComparison.OrdinalIgnoreCase));
            result = [.. preservedSettings, .. afterReset];
        }

        return result;
    }

    /// <summary>
    /// 轻量检查本地缓存目录中是否存在至少一份可用的队伍连招文件（带文件指纹内存快照，不检查版本号）。
    /// </summary>
    /// <param name="cacheDirectory">可选缓存目录；为空时使用 <see cref="DefaultCacheDirectory"/>。</param>
    /// <returns>存在至少一份有效缓存文件时返回 true。</returns>
    public static bool HasAnyValidCache(string? cacheDirectory = null)
    {
        return ListCachedTeamDisplayNames(cacheDirectory).Count > 0;
    }

    /// <summary>
    /// 列出本地缓存目录中所有有效队伍的展示名称（按目录文件指纹缓存快照，不检查版本号，损坏或空文件自动忽略）。
    /// </summary>
    /// <param name="cacheDirectory">可选缓存目录；为空时使用 <see cref="DefaultCacheDirectory"/>。</param>
    /// <returns>队伍展示名列表（如「白术·夜兰·纳西妲·八重神子」）。</returns>
    public static IReadOnlyList<string> ListCachedTeamDisplayNames(string? cacheDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(cacheDirectory) ? DefaultCacheDirectory : cacheDirectory;
        if (!Directory.Exists(dir))
        {
            return [];
        }

        List<string> files;
        string fingerprint;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0)
            {
                return [];
            }

            var parts = new List<string>(files.Count);
            foreach (var f in files)
            {
                var info = new FileInfo(f);
                parts.Add($"{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks}");
            }

            fingerprint = string.Join("|", parts);
        }
        catch
        {
            return [];
        }

        lock (ListCacheLock)
        {
            if (string.Equals(_cachedSnapshotDir, dir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_cachedSnapshotFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return _cachedTeamDisplayNames;
            }
        }

        var names = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var json = File.ReadAllText(file);
                var doc = JsonConvert.DeserializeObject<AutoComboCacheDocument>(json);
                if (doc == null || doc.MainCalls is not { Count: > 0 })
                {
                    continue;
                }

                var avatars = doc.Avatars ?? [];
                var display = avatars.Count > 0
                    ? string.Join("·", avatars)
                    : (string.IsNullOrWhiteSpace(doc.TeamKey) ? Path.GetFileNameWithoutExtension(file) : doc.TeamKey);
                names.Add(display);
            }
            catch
            {
                // 单个损坏或被占用的缓存文件不影响其他队伍识别
            }
        }

        IReadOnlyList<string> snapshot = names.ToArray();
        lock (ListCacheLock)
        {
            _cachedSnapshotDir = dir;
            _cachedSnapshotFingerprint = fingerprint;
            _cachedTeamDisplayNames = snapshot;
        }

        return snapshot;
    }

    /// <summary>
    /// 将本次建树结果写入本地缓存文件（同名队伍自动覆盖更新）。
    /// </summary>
    public static string Save(
        IEnumerable<string> avatarNames,
        string modelName,
        string mainTreeAscii,
        string fallbackTreeAscii,
        List<RecordedToolCall> mainCalls,
        List<RecordedToolCall> fallbackCalls,
        DateTimeOffset builtAt,
        ILogger? logger = null,
        string? cacheDirectory = null)
    {
        var names = avatarNames.ToList();
        var filePath = GetCacheFilePath(names, cacheDirectory);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var doc = new AutoComboCacheDocument
        {
            TeamKey = BuildTeamKey(names),
            Avatars = names,
            ModelName = modelName ?? string.Empty,
            BuiltAt = builtAt,
            MainTreeAscii = mainTreeAscii ?? string.Empty,
            FallbackTreeAscii = fallbackTreeAscii ?? string.Empty,
            MainCalls = mainCalls ?? [],
            FallbackCalls = fallbackCalls ?? []
        };

        var json = JsonConvert.SerializeObject(doc, Formatting.Indented);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        lock (ListCacheLock)
        {
            _cachedSnapshotFingerprint = string.Empty;
        }

        logger?.LogInformation("自动连招：已将队伍 [{Team}] 的连招行为树缓存至本地：{Path}", string.Join("、", names), filePath);
        return filePath;
    }

    /// <summary>
    /// 尝试从本地缓存加载并重放还原指定队伍的 <see cref="ComboTreeSession"/>；
    /// 缓存不存在、格式损坏或重放校验失败时返回 null（调用方将自动回退到 LLM 建树）。
    /// </summary>
    public static async Task<ComboTreeSession?> TryLoadAsync(
        Avatar[] avatars,
        ILogger? logger = null,
        CancellationToken ct = default,
        string? cacheDirectory = null)
    {
        if (avatars == null || avatars.Length == 0)
        {
            return null;
        }

        var avatarNames = avatars.Select(a => a.Name).ToArray();
        var filePath = GetCacheFilePath(avatarNames, cacheDirectory);
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            var doc = JsonConvert.DeserializeObject<AutoComboCacheDocument>(json);
            if (doc == null || doc.MainCalls is not { Count: > 0 })
            {
                logger?.LogWarning("自动连招：本地缓存为空或格式无效，将重新建树并覆盖更新：{Path}", filePath);
                return null;
            }

            var blackboard = new Blackboard();
            var builder = new AutoComboBuildBuilder(avatars).WithBlackboard(blackboard);
            var mainTools = new AutoComboBuildTools(builder, avatars);

            await ReplayCallsAsync(mainTools.Tools, doc.MainCalls, logger, ct).ConfigureAwait(false);

            // 校验主树能够完整 Build
            var mainRoot = builder.Build();
            var mainAscii = Display.AsciiTree(mainRoot);

            // 重放保真校验：工具被改名/删除时 ReplayCallsAsync 会静默跳过对应调用，Build 仍能成功但树已残缺。
            // 与落盘时的 ASCII 比对，不一致说明缓存与当前工具集不兼容，返回 null 触发 LLM 重建，绝不静默用残树
            if (!string.IsNullOrWhiteSpace(doc.MainTreeAscii) && !AsciiEquivalent(mainAscii, doc.MainTreeAscii))
            {
                logger?.LogWarning("自动连招：本地缓存重放结果与落盘行为树不一致（工具集可能已变更），将重新建树：{Path}", filePath);
                return null;
            }

            // 重放兜底树；失败或为空时降级为队伍首角色普攻叶子
            AutoComboBuildFallbackBuilder fallbackBuilder;
            var fallbackAscii = string.Empty;
            var fallbackCalls = doc.FallbackCalls ?? [];
            if (fallbackCalls.Count > 0)
            {
                try
                {
                    fallbackBuilder = new AutoComboBuildFallbackBuilder(avatars)
                        .WithBlackboard(blackboard)
                        .PushComposite(children => new Sequence("兜底攻击序列", true, children));
                    var fallbackTools = new AutoComboBuildFallbackTools(fallbackBuilder);
                    await ReplayCallsAsync(fallbackTools.Tools, fallbackCalls, logger, ct).ConfigureAwait(false);
                    var fallbackRoot = fallbackBuilder.Build();
                    fallbackAscii = Display.AsciiTree(fallbackRoot);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "自动连招：本地兜底树缓存重放失败，降级为单普攻叶子");
                    fallbackBuilder = BuildDefaultFallback(avatars, blackboard);
                }
            }
            else
            {
                fallbackBuilder = BuildDefaultFallback(avatars, blackboard);
            }

            try
            {
                UIDispatcherHelper.BeginInvoke(() =>
                {
                    AutoComboTreeViewModel.Instance.LatestTreeAscii = mainAscii;
                    if (!string.IsNullOrEmpty(fallbackAscii))
                    {
                        AutoComboTreeViewModel.Instance.LatestFallbackTreeAscii = fallbackAscii;
                    }
                });
            }
            catch (Exception uiEx)
            {
                // 无 UI 上下文（如单元测试）时安全跳过浮窗更新
                logger?.LogDebug(uiEx, "自动连招：更新行为树浮窗预览跳过");
            }

            logger?.LogInformation("自动连招：命中本地队伍缓存（{Path}，建树时间 {BuiltAt:yyyy-MM-dd HH:mm}），已跳过 LLM 建树",
                filePath, doc.BuiltAt);

            return new ComboTreeSession
            {
                Builder = builder,
                Blackboard = blackboard,
                FallbackBuilder = fallbackBuilder,
                Avatars = avatars,
                BuiltAt = doc.BuiltAt
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger?.LogWarning(e, "自动连招：读取或重放本地缓存失败（{Path}），将自动重新建树", filePath);
            return null;
        }
    }

    private static AutoComboBuildFallbackBuilder BuildDefaultFallback(Avatar[] avatars, Blackboard blackboard)
    {
        return new AutoComboBuildFallbackBuilder(avatars)
            .WithBlackboard(blackboard)
                .PushComposite(children => new Sequence("兜底攻击序列", true, children))
                    .Attack("降级普攻", avatars[0].Name)
                .End()
            .End();
    }

    /// <summary>
    /// 比较两棵行为树 ASCII 是否等价：逐行去除首尾空白并忽略空行后按序比对，
    /// 容忍缩进/换行差异，但结构或节点名变化（如工具改名导致重放残缺）会判为不等价
    /// </summary>
    private static bool AsciiEquivalent(string a, string b)
    {
        static IEnumerable<string> Lines(string s) =>
            s.Replace("\r\n", "\n").Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0);

        return Lines(a).SequenceEqual(Lines(b), StringComparer.Ordinal);
    }

    private static async Task ReplayCallsAsync(
        Delegate[] toolDelegates,
        IReadOnlyList<RecordedToolCall> calls,
        ILogger? logger,
        CancellationToken ct)
    {
        var functionMap = toolDelegates
            .Where(d => !new[] { nameof(AutoComboBuildTools.RunTree), nameof(AutoComboBuildTools.ShowTreeStatus) }.Contains(d.Method.Name))
            .Select(d => AIFunctionFactory.Create(d))
            .ToDictionary(fn => fn.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var call in calls)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(call.Name) || !functionMap.TryGetValue(call.Name, out var fn))
            {
                continue;
            }

            var aiArgs = ConvertJObjectToAiArguments(call.Arguments);
            try
            {
                await fn.InvokeAsync(aiArgs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 历史建树过程中偶尔出现单步非法调用被 LLM 自行修正；单步异常不中断重放，最终以 builder.Build() 校验为准
                logger?.LogDebug(ex, "自动连招：重放历史工具调用 {Name} 时出现单步异常（已忽略）", call.Name);
            }
        }
    }

    private static JObject ConvertArgumentsToJObject(IDictionary<string, object?>? arguments)
    {
        var obj = new JObject();
        if (arguments == null)
        {
            return obj;
        }

        foreach (var (key, value) in arguments)
        {
            if (value == null)
            {
                obj[key] = JValue.CreateNull();
            }
            else if (value is JsonElement jsonElement)
            {
                obj[key] = JToken.Parse(jsonElement.GetRawText());
            }
            else if (value is JToken token)
            {
                obj[key] = token.DeepClone();
            }
            else
            {
                obj[key] = JToken.FromObject(value);
            }
        }

        return obj;
    }

    private static AIFunctionArguments ConvertJObjectToAiArguments(JObject? obj)
    {
        var args = new AIFunctionArguments();
        if (obj == null)
        {
            return args;
        }

        foreach (var prop in obj.Properties())
        {
            var rawJson = prop.Value.ToString(Formatting.None);
            using var doc = JsonDocument.Parse(rawJson);
            args[prop.Name] = doc.RootElement.Clone();
        }

        return args;
    }
}
