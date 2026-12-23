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
    /// <returns>安全门裁决。</returns>
    public static Verdict Decide(
        bool inFocus,
        MotionStatus motion,
        bool waterAhead,
        bool voidAhead,
        bool stalled,
        double? distance,
        bool highPlace,
        int hazardCount)
    {
        if (!inFocus)
        {
            return Verdict.Pause;
        }

        if (motion == MotionStatus.Fly)
        {
            return Verdict.Plunge;
        }

        if (motion == MotionStatus.Climb)
        {
            return Verdict.ExitClimb;
        }

        if (waterAhead || voidAhead || stalled || hazardCount >= MaxHazardReorient)
        {
            return Verdict.StopReorient;
        }

        if (highPlace)
        {
            return Verdict.Walk;
        }

        return distance is > 35 ? Verdict.Sprint : Verdict.Walk;
    }

    /// <summary>
    /// 判断采样颜色是否为水面（蓝通道显著主导且有一定亮度）。
    /// </summary>
    /// <param name="bgr">采样平均 BGR 颜色。</param>
    /// <returns>水面为 true。</returns>
    public static bool IsWaterColor(Vec3b bgr)
    {
        double b = bgr.Item0, g = bgr.Item1, r = bgr.Item2;
        return b > 90 && b > r * 1.25 && b > g * 1.05;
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
    /// 从整帧画面底部中央条带采样平均颜色，探测前方地面是否为水/深渊。
    /// 条带取画面下方 12% 高、中央 40% 宽，近似角色正前方地面。
    /// </summary>
    /// <param name="frame">整帧 BGR 图像。</param>
    /// <returns>（水面, 深渊）探测结果。</returns>
    public static (bool Water, bool Void) ProbeForward(Mat frame)
    {
        if (frame == null || frame.Empty())
        {
            return (false, false);
        }

        int h = frame.Height, w = frame.Width;
        int y0 = (int)(h * 0.86);
        int y1 = (int)(h * 0.98);
        int x0 = (int)(w * 0.30);
        int x1 = (int)(w * 0.70);
        if (y1 <= y0 || x1 <= x0)
        {
            return (false, false);
        }

        using var roi = new Mat(frame, new Rect(x0, y0, x1 - x0, y1 - y0));
        var mean = Cv2.Mean(roi);
        var bgr = new Vec3b((byte)mean.Val0, (byte)mean.Val1, (byte)mean.Val2);
        return (IsWaterColor(bgr), IsVoidColor(bgr));
    }
}