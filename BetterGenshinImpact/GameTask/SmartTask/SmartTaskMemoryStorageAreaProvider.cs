using System.Collections.Generic;
using BetterGenshinImpact.Infrastructure.Storage;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 将智能任务本地经验记忆库目录登记到统一存储空间管理（用户数据，需确认后清除，不参与一键清理）。
/// </summary>
public sealed class SmartTaskMemoryStorageAreaProvider : IStorageAreaProvider
{
    /// <inheritdoc />
    public IEnumerable<StorageArea> GetAreas()
    {
        yield return new StorageArea("user:smart-task-memory", "智能任务经验记忆库", StorageGroup.UserData, [SmartAgentMemoryStore.DefaultDirectory])
        {
            Description = "智能每日委托在本地沉淀的成功经验、有效路径、避坑路径与通用常识（memory.json）",
            CleanupEffect = "清除后 Agent 将忘记此前积累的委托经验与避坑记录",
            RequiresConfirmation = true,
            IncludedInQuickCleanup = false
        };
    }
}
