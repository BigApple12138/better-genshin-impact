namespace BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;

public class AutoPickExternalConfig
{

    // 需要F的文本（对话、拾取）
    public string[] TextList { get; set; } = [];

    // 无视文本和图标遇到F就点击
    public bool ForceInteraction { get; set; } = false;

    /// <summary>
    /// 排除聊天气泡与设置齿轮图标后跳过 OCR 直接按下拾取键（适合采晶蝶等毫秒级窗口场景，仅在任务租约期间生效）。
    /// </summary>
    public bool FastPickNonExcluded { get; set; } = false;

    /// <summary>
    /// 保留向后兼容字段：当前拾取文字识别已改为可插拔能力，由插件配置决定具体识别器。
    /// </summary>
    public bool PreferYapOcr { get; set; } = false;

    /// <summary>
    /// 极速拾取时写入日志的物品名占位（兼容 LogParse 的 `交互或拾取："(.+?)"` 统计约定）。
    /// </summary>
    public string FastPickLogName { get; set; } = "极速拾取";

    /// <summary>
    /// 当前行不该拾取时，用滚轮选中列表里的白名单物品再拾取。只在白名单模式下生效，
    /// 不传或为 false 时由用户在实时触发页的“滚轮拾取”开关决定
    /// </summary>
    public bool ScrollPick { get; set; } = false;
}
