// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Media;

namespace MiHomeHub.FloorPlan;

/// <summary>
/// 户型总览与编辑器共用的整套线稿图标：24×24 网格、2px 单色描边、圆头圆角，
/// 初始化时统一走 <see cref="Center"/> 按实际线条外接框平移到 (12,12)。
/// 顶栏动作、返回胶囊与设备点位都从这里取几何，
/// 一处改形状，全页同步，不再各自的 Path 字符串各画一套。
/// </summary>
public static class PreviewIcons
{
    // ===================== 顶栏动作 =====================

    // 设备控制：一枚芯片（圆角方 + 四向引脚），表示平面上的设备点位
    private const string PanelDevices =
        "M8,8 H16 A2,2 0 0 1 18,10 V14 A2,2 0 0 1 16,16 H8 A2,2 0 0 1 6,14 V10 A2,2 0 0 1 8,8 Z " +
        "M12,8 V5 M12,16 V19 M6,12 H3 M18,12 H21";

    // 房间标识：一枚标签（斜置圆角方形，左上收平）
    private const string PanelLabels =
        "M6,4.5 H10.5 A1.5,1.5 0 0 1 11.6,4.9 L19.1,12.4 A1.5,1.5 0 0 1 19.1,14.5 L14.5,19.1 " +
        "A1.5,1.5 0 0 1 12.4,19.1 L4.9,11.6 A1.5,1.5 0 0 1 4.5,10.5 V6 A1.5,1.5 0 0 1 6,4.5 Z";

    // 门：门扇 + 地面线 + 一枚把手短横
    private const string PanelDoors =
        "M7,20 V6.5 A2.5,2.5 0 0 1 9.5,4 H14.5 A2.5,2.5 0 0 1 17,6.5 V20 " +
        "M4,20 H20 M14.2,13 H15.8";

    // 墙体模糊：一块玻璃面 + 两道斜向反光
    private const string PanelBlur =
        "M5,5 H19 A2,2 0 0 1 21,7 V17 A2,2 0 0 1 19,19 H5 A2,2 0 0 1 3,17 V7 A2,2 0 0 1 5,5 Z " +
        "M8,15.5 L15.5,8 M12,16 L16.5,11.5";

    // 换个角度：等距立方体，三个可见面读成「3D 视角」
    private const string PanelOrient =
        "M12,3 L20,7.5 V16.5 L12,21 L4,16.5 V7.5 Z M12,3 V12 L4,7.5 M12,12 L20,7.5 M12,12 V21";

    // 拉近 / 拉远：放大镜 + 加 / 减
    private const string PanelZoomIn =
        "M10.5,4 A6.5,6.5 0 0 1 10.5,17 A6.5,6.5 0 0 1 10.5,4 Z " +
        "M15.2,15.2 L20,20 M7.5,10.5 H13.5 M10.5,7.5 V13.5";

    private const string PanelZoomOut =
        "M10.5,4 A6.5,6.5 0 0 1 10.5,17 A6.5,6.5 0 0 1 10.5,4 Z " +
        "M15.2,15.2 L20,20 M7.5,10.5 H13.5";

    // 白天 / 夜晚：圆 + 八条短线
    private const string PanelSun =
        "M12,7.5 A4.5,4.5 0 0 1 12,16.5 A4.5,4.5 0 0 1 12,7.5 Z " +
        "M12,5 V3 M12,19 V21 M5,12 H3 M19,12 H21 " +
        "M16.95,7.05 L18.36,5.64 M17.05,16.95 L18.36,18.36 " +
        "M7.05,16.95 L5.64,18.36 M7.05,7.05 L5.64,5.64";

    // 夜晚：一弯月牙
    private const string PanelMoon =
        "M20,14.6 A8,8 0 1 1 9.4,4 A6.6,6.6 0 0 0 20,14.6 Z";

    // 天气 · 雨：云朵 + 三滴雨点
    private const string PanelRain =
        "M7.2,15 H16.8 A3.2,3.2 0 0 0 17.4,8.7 A4.6,4.6 0 0 0 8.4,7.5 A3.8,3.8 0 0 0 7.2,15 Z " +
        "M8.6,17.6 L7.9,20.2 M12,17.6 L11.3,20.2 M15.4,17.6 L14.7,20.2";

    // 天气 · 雪：六向雪花
    private const string PanelSnow =
        "M12,3 V21 M4.2,7.5 L19.8,16.5 M19.8,7.5 L4.2,16.5 " +
        "M9.4,4.8 L12,7 L14.6,4.8 M9.4,19.2 L12,17 L14.6,19.2";

    // 重置视角：一段环形箭头，箭头落在右上
    private const string PanelReset =
        "M19.4,12 A7.4,7.4 0 1 1 16.9,6.6 M16.9,6.6 L20.6,5.2 M16.9,6.6 L18.2,2.9";

    // 全屋灯光：灯罩圆弧 + 两条灯座线（与浴霸「照明」同一枚，设备点位也复用它）
    private const string Bulb =
        "M15,14 C15.2,13 15.7,12.3 16.5,11.5 C17.5,10.6 18,9.3 18,8 A6,6 0 0 0 6,8 " +
        "C6,9 6.2,10.2 7.5,11.5 C8.2,12.2 8.8,13 9,14 M9,18 H15 M10,22 H14";

    // 方案切换：三层叠板
    private const string PanelLayers =
        "M12,3.5 L20,7.5 L12,11.5 L4,7.5 Z M4.5,12.2 L12,16.1 L19.5,12.2 M4.5,16.8 L12,20.7 L19.5,16.8";

    // 编辑户型：一支斜置铅笔，笔头与笔身之间一道分界
    private const string PanelEdit =
        "M4,20 L4.8,15.6 L15.6,4.8 A2.2,2.2 0 0 1 18.7,4.8 L19.2,5.3 A2.2,2.2 0 0 1 19.2,8.4 " +
        "L8.4,19.2 Z M14.6,5.8 L18.2,9.4";

    // 返回：一个左向折角（坐标已经居中在 24 网格，Center 不会再挂 Transform）
    private const string Back = "M15.25,5.5 L8.75,12 L15.25,18.5";

    // 3D 视图：一枚等轴测立方体
    private const string PanelCube =
        "M12,3.2 L20,7.6 V16.4 L12,20.8 L4,16.4 V7.6 Z M4.4,7.8 L12,12 L19.6,7.8 M12,12 V20.4";

    // 层高：上下两条地面线 + 中间一支双向箭头
    private const string PanelHeight =
        "M5,4 H19 M5,20 H19 M12,6.5 V17.5 M9,9 L12,6.5 L15,9 M9,15 L12,17.5 L15,15";

    // 2.5D 锁定：一把闭合的挂锁
    private const string PanelLock25D =
        "M7.5,10.5 H16.5 A2,2 0 0 1 18.5,12.5 V18.5 A2,2 0 0 1 16.5,20.5 H7.5 " +
        "A2,2 0 0 1 5.5,18.5 V12.5 A2,2 0 0 1 7.5,10.5 Z " +
        "M8.5,10.5 V7.5 A3.5,3.5 0 0 1 15.5,7.5 V10.5 M12,14.2 V16.8";

    // 家具体验馆：一座陈列架，两根立杆 + 三层横板，上面摆着两件展品
    private const string PanelGallery =
        "M5,3.5 V20.5 M19,3.5 V20.5 M5,9 H19 M5,15 H19 " +
        "M9,9 V6.5 M14.5,9 V5.5 M11.5,15 V12.5";

    // ===================== 设备点位 =====================

    // 空调：壁挂机机身 + 出风口 + 两道风
    private const string DeviceAc =
        "M5,5 H19 A2.5,2.5 0 0 1 21.5,7.5 V10.5 A2.5,2.5 0 0 1 19,13 H5 A2.5,2.5 0 0 1 2.5,10.5 " +
        "V7.5 A2.5,2.5 0 0 1 5,5 Z M6,9 H18 M7,16.5 Q9,18.5 11,16.5 M13,16.5 Q15,18.5 17,16.5";

    // 窗帘：帘杆 + 两片弧形布面 + 地面线
    private const string DeviceCurtain =
        "M3.5,5.5 H20.5 M7,5.5 C6.2,9.5 6.2,14 7,18 M17,5.5 C17.8,9.5 17.8,14 17,18 " +
        "M3.5,20.5 H20.5";

    // 摄像头：机身 + 镜头 + 顶部支架
    private const string DeviceCamera =
        "M4,7.5 H8.2 L10,5.5 H14 L15.8,7.5 H20 A1.5,1.5 0 0 1 21.5,9 V16 A1.5,1.5 0 0 1 20,17.5 " +
        "H4 A1.5,1.5 0 0 1 2.5,16 V9 A1.5,1.5 0 0 1 4,7.5 Z " +
        "M12,9.7 A2.8,2.8 0 0 1 12,15.3 A2.8,2.8 0 0 1 12,9.7 Z";

    // 浴霸：方形面板 + 三道暖风
    private const string DeviceBathHeater =
        "M5,4 H19 A2,2 0 0 1 21,6 V11 A2,2 0 0 1 19,13 H5 A2,2 0 0 1 3,11 V6 A2,2 0 0 1 5,4 Z " +
        "M7.5,16.5 V19.5 M12,16.5 V21 M16.5,16.5 V19.5";

    // 风扇：扇罩 + 轴心 + 立杆 + 底座
    private const string DeviceFan =
        "M12,3 A7,7 0 0 1 12,17 A7,7 0 0 1 12,3 Z " +
        "M12,8.2 A1.8,1.8 0 0 1 12,11.8 A1.8,1.8 0 0 1 12,8.2 Z " +
        "M12,17 V20 M8.5,20 H15.5";

    // 开关：双联面板 + 中缝 + 两枚按键
    private const string DeviceSwitch =
        "M6,4.5 H18 A2.5,2.5 0 0 1 20.5,7 V17 A2.5,2.5 0 0 1 18,19.5 H6 A2.5,2.5 0 0 1 3.5,17 " +
        "V7 A2.5,2.5 0 0 1 6,4.5 Z M12,4.5 V19.5 M6.8,9 H9.2 M6.8,15 H9.2";

    // 音箱：立式箱体 + 低音盆 + 高音头
    private const string DeviceSpeaker =
        "M7,4 H17 A2,2 0 0 1 19,6 V18 A2,2 0 0 1 17,20 H7 A2,2 0 0 1 5,18 V6 A2,2 0 0 1 7,4 Z " +
        "M12,11.3 A3.2,3.2 0 0 1 12,17.7 A3.2,3.2 0 0 1 12,11.3 Z " +
        "M12,6.4 A1.4,1.4 0 0 1 12,9.2 A1.4,1.4 0 0 1 12,6.4 Z";

    // 传感器：三圈向外扩散的感应波，底部一枚发射点（不是提包提手）
    private const string DeviceSensor =
        "M12,16.5 A1.5,1.5 0 0 1 12,19.5 A1.5,1.5 0 0 1 12,16.5 Z " +
        "M7.3,16.29 A5,5 0 0 1 16.7,16.29 M4.48,15.26 A8,8 0 0 1 19.52,15.26";

    // 扫地机：圆形机身 + 前缘保险杠 + 顶部激光塔
    private const string DeviceVacuum =
        "M12,3.5 A8.5,8.5 0 0 1 12,20.5 A8.5,8.5 0 0 1 12,3.5 Z " +
        "M6.2,8.3 H17.8 M12,11.2 A1.8,1.8 0 0 1 12,14.8 A1.8,1.8 0 0 1 12,11.2 Z";

    // 家电：箱体 + 操作面板 + 旋钮
    private const string DeviceAppliance =
        "M5,4.5 H19 A2,2 0 0 1 21,6.5 V17.5 A2,2 0 0 1 19,19.5 H5 A2,2 0 0 1 3,17.5 V6.5 " +
        "A2,2 0 0 1 5,4.5 Z M3,9.5 H21 M7,12.5 V16";

    // 未知设备：方框 + 中间横线，只做兜底
    private const string DeviceOther =
        "M6,6 H18 A1.5,1.5 0 0 1 19.5,7.5 V16.5 A1.5,1.5 0 0 1 18,18 H6 A1.5,1.5 0 0 1 4.5,16.5 " +
        "V7.5 A1.5,1.5 0 0 1 6,6 Z M9.5,12 H14.5";

    // ---- 顶栏 ----
    private static readonly Geometry PanelDevicesGeometry = Center(Geometry.Parse(PanelDevices), 3, 5, 21, 19);
    private static readonly Geometry PanelLabelsGeometry = Center(Geometry.Parse(PanelLabels), 4.5, 4.5, 19.53, 19.53);
    private static readonly Geometry PanelDoorsGeometry = Center(Geometry.Parse(PanelDoors), 4, 4, 20, 20);
    private static readonly Geometry PanelBlurGeometry = Center(Geometry.Parse(PanelBlur), 3, 5, 21, 19);
    private static readonly Geometry PanelOrientGeometry = Center(Geometry.Parse(PanelOrient), 4, 3, 20, 21);
    private static readonly Geometry PanelZoomInGeometry = Center(Geometry.Parse(PanelZoomIn), 4, 4, 20, 20);
    private static readonly Geometry PanelZoomOutGeometry = Center(Geometry.Parse(PanelZoomOut), 4, 4, 20, 20);
    private static readonly Geometry PanelSunGeometry = Center(Geometry.Parse(PanelSun), 3, 3, 21, 21);
    private static readonly Geometry PanelMoonGeometry = Center(Geometry.Parse(PanelMoon), 3.6, 4, 20, 20.6);
    private static readonly Geometry PanelRainGeometry = Center(Geometry.Parse(PanelRain), 4.2, 3.4, 19.8, 20.2);
    private static readonly Geometry PanelSnowGeometry = Center(Geometry.Parse(PanelSnow), 3, 3, 21, 21);
    private static readonly Geometry PanelResetGeometry = Center(Geometry.Parse(PanelReset), 4.8, 2.9, 20.6, 19.4);
    private static readonly Geometry BulbGeometry = Center(Geometry.Parse(Bulb), 6, 2, 18, 22);
    private static readonly Geometry PanelLayersGeometry = Center(Geometry.Parse(PanelLayers), 4, 3.5, 20, 20.7);
    private static readonly Geometry PanelEditGeometry = Center(Geometry.Parse(PanelEdit), 4, 4.16, 19.84, 20);
    private static readonly Geometry PanelCubeGeometry = Center(Geometry.Parse(PanelCube), 4, 3.2, 20, 20.8);
    private static readonly Geometry PanelHeightGeometry = Center(Geometry.Parse(PanelHeight), 5, 4, 19, 20);
    private static readonly Geometry PanelLock25DGeometry = Center(Geometry.Parse(PanelLock25D), 5.5, 7, 18.5, 20.5);
    private static readonly Geometry PanelGalleryGeometry = Center(Geometry.Parse(PanelGallery), 5, 3.5, 19, 20.5);
    private static readonly Geometry BackGeometry = Center(Geometry.Parse(Back), 8.75, 5.5, 15.25, 18.5);

    // ---- 设备点位 ----
    private static readonly Geometry DeviceAcGeometry = Center(Geometry.Parse(DeviceAc), 2.5, 5, 21.5, 17.5);
    private static readonly Geometry DeviceCurtainGeometry = Center(Geometry.Parse(DeviceCurtain), 3.5, 5.5, 20.5, 20.5);
    private static readonly Geometry DeviceCameraGeometry = Center(Geometry.Parse(DeviceCamera), 2.5, 5.5, 21.5, 17.5);
    private static readonly Geometry DeviceBathHeaterGeometry = Center(Geometry.Parse(DeviceBathHeater), 3, 4, 21, 21);
    private static readonly Geometry DeviceFanGeometry = Center(Geometry.Parse(DeviceFan), 5, 3, 19, 20);
    private static readonly Geometry DeviceSwitchGeometry = Center(Geometry.Parse(DeviceSwitch), 3.5, 4.5, 20.5, 19.5);
    private static readonly Geometry DeviceSpeakerGeometry = Center(Geometry.Parse(DeviceSpeaker), 5, 4, 19, 20);
    private static readonly Geometry DeviceSensorGeometry = Center(Geometry.Parse(DeviceSensor), 4.48, 10, 19.52, 19.5);
    private static readonly Geometry DeviceVacuumGeometry = Center(Geometry.Parse(DeviceVacuum), 3.5, 3.5, 20.5, 20.5);
    private static readonly Geometry DeviceApplianceGeometry = Center(Geometry.Parse(DeviceAppliance), 3, 4.5, 21, 19.5);
    private static readonly Geometry DeviceOtherGeometry = Center(Geometry.Parse(DeviceOther), 4.5, 6, 19.5, 18);

    public static Geometry PanelDevicesIcon => PanelDevicesGeometry;
    public static Geometry PanelLabelsIcon => PanelLabelsGeometry;
    public static Geometry PanelDoorsIcon => PanelDoorsGeometry;
    public static Geometry PanelBlurIcon => PanelBlurGeometry;
    public static Geometry PanelOrientIcon => PanelOrientGeometry;
    public static Geometry PanelZoomInIcon => PanelZoomInGeometry;
    public static Geometry PanelZoomOutIcon => PanelZoomOutGeometry;
    public static Geometry PanelSunIcon => PanelSunGeometry;
    public static Geometry PanelMoonIcon => PanelMoonGeometry;
    public static Geometry PanelRainIcon => PanelRainGeometry;
    public static Geometry PanelSnowIcon => PanelSnowGeometry;
    public static Geometry PanelResetIcon => PanelResetGeometry;
    public static Geometry PanelLightsIcon => BulbGeometry;
    public static Geometry PanelLayersIcon => PanelLayersGeometry;
    public static Geometry PanelEditIcon => PanelEditGeometry;
    public static Geometry PanelCubeIcon => PanelCubeGeometry;
    public static Geometry PanelHeightIcon => PanelHeightGeometry;
    public static Geometry PanelLock25DIcon => PanelLock25DGeometry;
    public static Geometry PanelGalleryIcon => PanelGalleryGeometry;
    public static Geometry BackIcon => BackGeometry;

    /// <summary>平面上的设备点位图标；未知类型落到方框减号，不硬编一个不存在的形状。</summary>
    public static Geometry ForDevice(DeviceIconKind kind) => kind switch
    {
        DeviceIconKind.Light => BulbGeometry,
        DeviceIconKind.Ac => DeviceAcGeometry,
        DeviceIconKind.Curtain => DeviceCurtainGeometry,
        DeviceIconKind.Camera => DeviceCameraGeometry,
        DeviceIconKind.BathHeater => DeviceBathHeaterGeometry,
        DeviceIconKind.Fan => DeviceFanGeometry,
        DeviceIconKind.Switch => DeviceSwitchGeometry,
        DeviceIconKind.Speaker => DeviceSpeakerGeometry,
        DeviceIconKind.Sensor => DeviceSensorGeometry,
        DeviceIconKind.Vacuum => DeviceVacuumGeometry,
        DeviceIconKind.Appliance => DeviceApplianceGeometry,
        _ => DeviceOtherGeometry
    };

    /// <summary>
    /// 把每个图标的实际外接框平移到 24×24 网格的正中心。
    /// 这里不用 <c>Geometry.Bounds</c>：Avalonia 11 对由多段子路径拼成的线稿，
    /// 会漏掉收尾横线那一笔的端点（门的地面线、窗帘的帘杆都中招），
    /// 算出来的中心会偏 1–2px。外接框随路径一起写死在定义里，改动线条时同步改这四个数；
    /// 按包围盒中心平移后，底托里才是真正的视觉居中。
    /// </summary>
    // 注意：这里给 Geometry 挂了 Transform。带 Transform 的 StreamGeometry 只能配 Stretch=None 用；
    // Stretch=Uniform 会走 Shape.RenderedGeometry 的 Clone 分支，Avalonia 强转失败抛 InvalidCastException。
    private static Geometry Center(Geometry geometry, double x0, double y0, double x1, double y1)
    {
        var dx = 12 - (x0 + x1) / 2;
        var dy = 12 - (y0 + y1) / 2;
        if (Math.Abs(dx) > 0.001 || Math.Abs(dy) > 0.001)
            geometry.Transform = new TranslateTransform(dx, dy);
        return geometry;
    }
}
