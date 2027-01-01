using System.Numerics;

namespace WalkParade;

internal static class CircleMath
{
    public const float TwoPi = MathF.PI * 2f;

    /// <summary>将角度归一化到 (-π, π]。</summary>
    public static float NormalizeAngle(float angle)
    {
        while (angle > MathF.PI)
            angle -= TwoPi;
        while (angle <= -MathF.PI)
            angle += TwoPi;
        return angle;
    }

    /// <summary>
    /// 计算相对圆心的极角（FF14 世界 XZ 平面：+X 为东，+Z 为南）。
    /// 极角增大时沿 东→南→西→北 运动，在俯视地图上为顺时针。
    /// </summary>
    public static float PolarAngle(Vector3 position, Vector3 center)
    {
        var dx = position.X - center.X;
        var dz = position.Z - center.Z;
        if (dx * dx + dz * dz < 0.0001f)
            return 0f;
        return MathF.Atan2(dz, dx);
    }

    /// <summary>计算 XZ 平面水平距离。</summary>
    public static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>
    /// 使用平滑前视点计算圆周上的下一目标点：
    /// 玩家在圆周上时沿切线前方跟踪；偏离圆周时平滑收敛回目标半径，避免急转或抖动。
    /// </summary>
    public static Vector3 ComputeLookaheadPoint(
        Vector3 playerPos,
        Vector3 center,
        float radius,
        WalkDirection direction,
        float fallbackYaw)
    {
        radius = MathF.Max(radius, Configuration.MinRadius);
        var dirSign = direction == WalkDirection.Clockwise ? 1f : -1f;

        var dx = playerPos.X - center.X;
        var dz = playerPos.Z - center.Z;
        var currentDist = MathF.Sqrt(dx * dx + dz * dz);
        var theta = currentDist >= 0.01f ? MathF.Atan2(dz, dx) : fallbackYaw;

        var arcLookahead = Math.Clamp(radius * 0.25f, 0.8f, 2.5f);
        var baseStep = arcLookahead / radius;

        // 偏离目标半径超过 1m 时逐步缩小切向提前量，使角色自然汇入圆周
        var radialError = MathF.Abs(currentDist - radius);
        var mergeFactor = radialError <= 1.0f
            ? 1.0f
            : Math.Clamp(1.0f - (radialError - 1.0f) / 6.0f, 0.15f, 1.0f);

        var step = Math.Clamp(baseStep * mergeFactor, 0.05f, 0.80f);
        var targetAngle = theta + dirSign * step;

        return new Vector3(
            center.X + MathF.Cos(targetAngle) * radius,
            playerPos.Y,
            center.Z + MathF.Sin(targetAngle) * radius);
    }

    /// <summary>
    /// 计算沿指定行进方向的有符号角位移，用于累计圈数。
    /// 忽略单帧超过 90° 的异常跳变（如传送）。
    /// </summary>
    public static float ComputeSignedDelta(float previousAngle, float currentAngle, WalkDirection direction)
    {
        var delta = NormalizeAngle(currentAngle - previousAngle);
        if (MathF.Abs(delta) > MathF.PI * 0.5f)
            return 0f;

        var dirSign = direction == WalkDirection.Clockwise ? 1f : -1f;
        return delta * dirSign;
    }

    /// <summary>计算从起点指向终点的 FF14 朝向角（0=+Z 南，π/2=+X 东，π=-Z 北）。</summary>
    public static float DirectionToYaw(Vector3 from, Vector3 to)
        => MathF.Atan2(to.X - from.X, to.Z - from.Z);

    /// <summary>按最大角速度将当前朝向平滑插值到目标朝向。</summary>
    public static float MoveAngleTowards(float current, float target, float maxDelta)
    {
        var diff = NormalizeAngle(target - current);
        if (MathF.Abs(diff) <= maxDelta)
            return target;
        return NormalizeAngle(current + MathF.Sign(diff) * maxDelta);
    }
}
