using System;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 移动安全门（移植自 Freefall/Skydive 的 safety-gate + 离线快决策架构）：
/// 每个感知 tick 用最新画面/运动状态做保守的本地裁决，决定"冲刺/步行/停步改向/下落攻击/退出攀爬/暂停"，
/// 不依赖 LLM，保证眼睛看到的危险能立刻作用于手，避免开环冲刺摔死/淹死。
/// </summary>
public static class LocomotionSafetyGate
{
    /// <summary>
    /// 安全门裁决结果。
    /// </summary>
    public enum Verdict
    {
        /// <summary>允许冲刺（长距离且无危险）。</summary>
        Sprint,

        /// <summary>允许步行（不冲刺）。</summary>
        Walk,

        /// <summary>前方有水/悬崖/停滞：停步并改向绕行。</summary>
        StopReorient,

        /// <summary>已在空中：下落攻击安全落地。</summary>
        Plunge,

        /// <summary>误入攀爬：退出并改向。</summary>
        ExitClimb,

        /// <summary>失焦等：暂停输入。</summary>
        Pause
    }

    /// <summary>
    /// 连续危险（水/悬崖/停滞）改向次数上限，超过则判定地形不可直走。
    /// </summary>
    public const int MaxHazardReorient = 3;

    /// <summary>
    /// 保守本地裁决：硬危险优先（失焦&gt;空中&gt;攀爬&gt;水/悬崖&gt;停滞），其余按距离/高度决定冲刺或步行。
    /// </summary>
    /// <param name="inFocus">游戏窗口是否在前台可操作。</param>
    /// <param name="motion">当前运动状态（正常/飞行/攀爬）。</param>
    /// <param name="waterAhead">前方画面是否检测到水面。</param>
    /// <param name="voidAhead">前方画面是否检测到悬崖/深渊暗区。</param>
    /// <param name="stalled">是否持续停滞无推进。</param>
    /// <param name="distance">最近追踪距离（米）。</param>
    /// <param name="highPlace">目标是否标注"高处"。</param>
    /// <param name="hazardCount">本次行走已发生的危险改向次数。</param>
    /// <param name="currentlySprinting">当前是否处于冲刺状态（用于滞回）。</param>
    /// <param name="nearTarget">是否已贴近目标（≤8m）。</param>
    /// <param name="allowWater">是否允许入水/水中游动（水域任务或起始已在水中）；放行时禁止冲刺。</param>
    /// <returns>安全门裁决。</returns>
    public static Verdict Decide(
        bool inFocus,
        MotionStatus motion,
        bool waterAhead,
        bool voidAhead,
        bool stalled,
        double? distance,
        bool highPlace,
        int hazardCount,
        bool currentlySprinting = false,
        bool nearTarget = false,
        bool allowWater = false)
    {
        if (!inFocus)
        {
            return Verdict.Pause;
        }

        // 空中且下方不是水：下落攻击防摔死；若下方是水（游泳/落水）则交给水面分支脱困，避免反复普攻
        if (motion == MotionStatus.Fly && !waterAhead)
        {
            return Verdict.Plunge;
        }

        if (motion == MotionStatus.Climb)
        {
            // 目标在"高处"（城墙/平台 NPC）时攀爬是登顶手段，允许继续爬；否则视为误入攀爬退出
            return highPlace ? Verdict.Walk : Verdict.ExitClimb;
        }

        // 近目标（≤8m，如教堂门口/台阶/护栏）时深色地面/栏杆常被误判深渊，豁免深渊与停滞；
        // 水面由独立的 allowWater 通道控制，不再被 nearTarget 误豁免
        var voidHazard = voidAhead && !(highPlace && motion == MotionStatus.Climb) && !nearTarget;
        var waterHazard = waterAhead && !allowWater;
        if (waterHazard || voidHazard || (stalled && !nearTarget) || hazardCount >= MaxHazardReorient)
        {
            return Verdict.StopReorient;
        }

        // 允许涉水且前方有水时匀速游动，禁止冲刺以免误耗体力淹死
        if (allowWater && waterAhead)
        {
            return Verdict.Walk;
        }

        if (highPlace)
        {
            return Verdict.Walk;
        }

        // 冲刺滞回：>40m 才起冲，已在冲则 >30m 维持，避免 35m 附近抖动
        var sprint = distance is > 40 || (currentlySprinting && distance is > 30);
        return sprint ? Verdict.Sprint : Verdict.Walk;
    }

    /// <summary>
    /// 判断采样颜色是否为水面（收紧蓝通道优势与色差，降低冷灰草丛/岩石阴影误报）。
    /// </summary>
    /// <param name="bgr">采样平均 BGR 颜色。</param>
    /// <returns>水面为 true。</returns>
    public static bool IsWaterColor(Vec3b bgr)
    {
        double b = bgr.Item0, g = bgr.Item1, r = bgr.Item2;
        return b > 110 && b > r * 1.4 && (b - r) >= 35 && b > g * 1.1;
    }

    /// <summary>
    /// 判断采样颜色是否为高置信度深水（如 022.jpg 果酒湖实测 BGR≈(169,139,21)），
    /// 严格排除蒙德夜晚冷光青石板桥面（009.jpg 右侧 BGR≈(168,119,58)）。
    /// </summary>
    /// <param name="bgr">采样平均 BGR 颜色。</param>
    /// <returns>高置信度深水返回 true。</returns>
    public static bool IsDeepWaterColor(Vec3b bgr)
    {
        double b = bgr.Item0, g = bgr.Item1, r = bgr.Item2;
        return b > 140 && g < 175 && r < 35 && b > r * 3.5 && (b - r) >= 90 && b > g * 1.1;
    }

    /// <summary>
    /// 判断采样颜色是否为悬崖/深渊暗区（整体极暗）。
    /// </summary>
    /// <param name="bgr">采样平均 BGR 颜色。</param>
    /// <returns>暗区为 true。</returns>
    public static bool IsVoidColor(Vec3b bgr)
    {
        double b = bgr.Item0, g = bgr.Item1, r = bgr.Item2;
        return b < 40 && g < 40 && r < 40;
    }

    /// <summary>
    /// 采样画面底部左右两条条带的平均 BGR 颜色（避开中央 30%~70% 角色模型区域）。
    /// </summary>
    /// <param name="frame">整帧 BGR 图像。</param>
    /// <param name="leftBgr">左侧条带平均颜色。</param>
    /// <param name="rightBgr">右侧条带平均颜色。</param>
    /// <returns>成功采样返回 true。</returns>
    private static bool TrySampleSideBands(Mat frame, out Vec3b leftBgr, out Vec3b rightBgr)
    {
        leftBgr = default;
        rightBgr = default;
        if (frame == null || frame.Empty())
        {
            return false;
        }

        int h = frame.Height, w = frame.Width;
        int y0 = (int)(h * 0.86);
        int y1 = (int)(h * 0.98);
        if (y1 <= y0)
        {
            return false;
        }

        var left = new Rect((int)(w * 0.08), y0, (int)(w * 0.22), y1 - y0);
        var right = new Rect((int)(w * 0.70), y0, (int)(w * 0.22), y1 - y0);
        using var roiL = new Mat(frame, left);
        using var roiR = new Mat(frame, right);
        var mL = Cv2.Mean(roiL);
        var mR = Cv2.Mean(roiR);
        leftBgr = new Vec3b((byte)mL.Val0, (byte)mL.Val1, (byte)mL.Val2);
        rightBgr = new Vec3b((byte)mR.Val0, (byte)mR.Val1, (byte)mR.Val2);
        return true;
    }

    /// <summary>
    /// 从画面底部左右两条条带采样平均颜色，探测前方地面是否为水/深渊。
    /// 避开中央 30%~70%（第三人称角色模型占据处），减少深色衣装/夜景误报深渊。
    /// </summary>
    /// <param name="frame">整帧 BGR 图像。</param>
    /// <returns>（水面, 深渊）探测结果。</returns>
    public static (bool Water, bool Void) ProbeForward(Mat frame)
    {
        if (!TrySampleSideBands(frame, out var bgrL, out var bgrR))
        {
            return (false, false);
        }

        // 双侧均为水面，或任一侧为高置信度深水才报水；消除单侧夜晚青石板反光把均值拉偏导致的误杀
        var water = (IsWaterColor(bgrL) && IsWaterColor(bgrR))
                    || IsDeepWaterColor(bgrL)
                    || IsDeepWaterColor(bgrR);
        var bgr = new Vec3b(
            (byte)((bgrL.Item0 + bgrR.Item0) / 2),
            (byte)((bgrL.Item1 + bgrR.Item1) / 2),
            (byte)((bgrL.Item2 + bgrR.Item2) / 2));
        return (water, IsVoidColor(bgr));
    }

    /// <summary>
    /// 判断画面底部左右两条采样带是否各自都满足水面颜色（用于确认角色真被水包围，而非站在岸边单侧见水）。
    /// </summary>
    /// <param name="frame">整帧 BGR 图像。</param>
    /// <returns>左右两侧均为水面时返回 true。</returns>
    public static bool IsSurroundedByWater(Mat frame)
    {
        return TrySampleSideBands(frame, out var bgrL, out var bgrR)
               && IsWaterColor(bgrL)
               && IsWaterColor(bgrR);
    }
}