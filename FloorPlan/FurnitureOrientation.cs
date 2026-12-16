namespace MiHomeHub.FloorPlan;

/// <summary>家具在平面上的本地方向：Width 沿本体正面宽度，Depth 从背面指向正面。</summary>
public readonly record struct FurnitureOrientationInfo(double Width, double Depth, int Angle, bool WidthAlongX);

/// <summary>
/// 家具朝向只分「正面 / 反面」：不交换 W / D，也不改变占地，只决定门、靠背、屏幕落在哪一侧。
/// 柜子、沙发、电视这类家具的正面在长边上；床、马桶、蹲便器、洗烘套装、扫地机基站的正面在短边上
/// （床尾 / 马桶前沿 / 蹲坑前端 / 舱门面 / 基站正面）。
/// </summary>
public static class FurnitureOrientation
{
    public static bool FrontOnShortSide(FurnitureKind kind) =>
        kind is FurnitureKind.Bed or FurnitureKind.Toilet or FurnitureKind.SquatToilet
            or FurnitureKind.WasherDryerStack or FurnitureKind.RobotVacuum;

    public static bool FrontOnShortSide(string kind) =>
        string.Equals(kind, nameof(FurnitureKind.Bed), StringComparison.Ordinal)
        || string.Equals(kind, nameof(FurnitureKind.Toilet), StringComparison.Ordinal)
        || string.Equals(kind, nameof(FurnitureKind.SquatToilet), StringComparison.Ordinal)
        || string.Equals(kind, nameof(FurnitureKind.WasherDryerStack), StringComparison.Ordinal)
        || string.Equals(kind, nameof(FurnitureKind.RobotVacuum), StringComparison.Ordinal);

    public static FurnitureOrientationInfo Of(FurnitureKind kind, double w, double d, bool flipped) =>
        Of(FrontOnShortSide(kind), w, d, flipped);

    public static FurnitureOrientationInfo Of(string kind, double w, double d, bool flipped) =>
        Of(FrontOnShortSide(kind), w, d, flipped);

    private static FurnitureOrientationInfo Of(bool frontOnShortSide, double w, double d, bool flipped)
    {
        var longAxisIsX = w >= d;
        // 正面朝长边时，本体的宽沿长轴；床 / 马桶反过来，宽沿短轴。
        var widthAxisIsX = frontOnShortSide ? !longAxisIsX : longAxisIsX;
        var width = widthAxisIsX ? w : d;
        var depth = widthAxisIsX ? d : w;

        // 基准正面：宽沿 X 时朝下（+Y），宽沿 Y 时朝右（+X）。
        var baseAngle = widthAxisIsX ? 0 : 270;
        var angle = flipped ? (baseAngle + 180) % 360 : baseAngle;
        return new FurnitureOrientationInfo(width, depth, angle, widthAxisIsX);
    }

    /// <summary>朝向角对应的世界正面法线：0 下 / 90 左 / 180 上 / 270 右。</summary>
    public static (double X, double Y) FrontOfAngle(int angle) => angle switch
    {
        90 => (-1d, 0d),
        180 => (0d, -1d),
        270 => (1d, 0d),
        _ => (0d, 1d)
    };
}