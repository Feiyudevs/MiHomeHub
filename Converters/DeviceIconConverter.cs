// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using MiHomeHub.Models;

namespace MiHomeHub.Converters;

/// <summary>
/// 设备图标：24 网格、圆头描边的单线路径，按 MijiaDevice.IconKey 取几何。
/// 颜色不在此处决定：由样式类 Path.DevIcon(.on) + DynamicResource 驱动，主题切换自动跟随。
/// </summary>
public sealed class DeviceIconConverter : IValueConverter
{
    // 整圆用两段半圆弧拼：起止点重合的单段弧会被几何解析器当成空操作丢掉。
    private const string Light = "M7.8,9.6 A4.2,4.2 0 0 1 16.2,9.6 A4.2,4.2 0 0 1 7.8,9.6 Z M9.9,15.2 H14.1 M10.8,17.6 H13.2";
    private const string Switch = "M4.5,6.5 H19.5 V17.5 H4.5 Z M12,6.5 V17.5";
    private const string Socket = "M6.5,12 A5.5,5.5 0 0 1 17.5,12 A5.5,5.5 0 0 1 6.5,12 Z M10,9.6 V14.4 M14,9.6 V14.4";
    private const string Curtain = "M3.5,6 H20.5 M7,6 V17.5 M17,6 V17.5 M3.5,20 H20.5";
    // 开窗器：四格窗扇，跟窗帘那副「上轨 + 两片垂帘」分得开
    private const string Window = "M4.5,4.5 H19.5 V19.5 H4.5 Z M12,4.5 V19.5 M4.5,12 H19.5";
    private const string AirCon = "M4,5 H20 V11.5 H4 Z M7.5,15.5 H13.5 M10.5,19 H16.5";
    // 风扇：中心轮毂 + 三片桨叶 + 立柱底座，缩到 15px 也能看出是风扇
    private const string Fan = "M9.6,12 A2.4,2.4 0 0 1 14.4,12 A2.4,2.4 0 0 1 9.6,12 M12,9.6 V5.4 M14.2,13.3 L17.9,15.4 M9.8,13.3 L6.1,15.4 M12,16.4 V19.4 M8.4,19.4 H15.6";
    // 摄像头：机身 + 镜头圆 + 顶部支架，一眼能和音箱/插座区分
    private const string Camera = "M5,9 H19 A1.5,1.5 0 0 1 20.5,10.5 V15 A1.5,1.5 0 0 1 19,16.5 H5 A1.5,1.5 0 0 1 3.5,15 V10.5 A1.5,1.5 0 0 1 5,9 Z M9.5,12.8 A2.8,2.8 0 0 1 15.1,12.8 A2.8,2.8 0 0 1 9.5,12.8 Z M8,9 V7.5 A1.5,1.5 0 0 1 9.5,6 H15";
    private const string Device = "M6,5.5 H18 V18.5 H6 Z M10.5,12 H13.5";
    // 洗衣机：沿用房间图标里的那副（机身 + 滚筒 + 控制区），全应用同一个设备同一副画
    private const string Washer = "M5.5,3.2 H18.5 A1.6,1.6 0 0 1 20.1,4.8 V19.2 A1.6,1.6 0 0 1 18.5,20.8 H5.5 A1.6,1.6 0 0 1 3.9,19.2 V4.8 A1.6,1.6 0 0 1 5.5,3.2 Z M3.9,7.2 H20.1 M8.4,14.2 A3.6,3.6 0 1 0 15.6,14.2 A3.6,3.6 0 1 0 8.4,14.2 Z M7,5.2 H10.4 M17.2,5.2 V5.21";
    // 干衣机：机身 + 滚筒 + 顶部一条门把手，和洗衣机靠控制区小圆点区分
    private const string Dryer = "M5.5,3.5 H18.5 A1.5,1.5 0 0 1 20,5 V19 A1.5,1.5 0 0 1 18.5,20.5 H5.5 A1.5,1.5 0 0 1 4,19 V5 A1.5,1.5 0 0 1 5.5,3.5 Z M4,7.5 H20 M8.6,14 A3.4,3.4 0 1 0 15.4,14 A3.4,3.4 0 1 0 8.6,14 Z M7.4,5.4 H10.6";
    // 蒸烤箱：面板 + 两颗旋钮 + 玻璃门
    private const string Oven = "M4.5,4.5 H19.5 V19.5 H4.5 Z M4.5,8.3 H19.5 M7.1,6.3 H7.11 M10.3,6.3 H10.31 M7.6,11 H16.4 V16.8 H7.6 Z";

    // 图标形状固定，所有卡片只读共享，避免滚动重新绑定时重复解析和分配原生路径。
    private static readonly Geometry LightGeometry = Geometry.Parse(Light);
    private static readonly Geometry SwitchGeometry = Geometry.Parse(Switch);
    private static readonly Geometry SocketGeometry = Geometry.Parse(Socket);
    private static readonly Geometry CurtainGeometry = Geometry.Parse(Curtain);
    private static readonly Geometry WindowGeometry = Geometry.Parse(Window);
    private static readonly Geometry AirConGeometry = Geometry.Parse(AirCon);
    private static readonly Geometry FanGeometry = Geometry.Parse(Fan);
    private static readonly Geometry CameraGeometry = Geometry.Parse(Camera);
    private static readonly Geometry WasherGeometry = Geometry.Parse(Washer);
    private static readonly Geometry DryerGeometry = Geometry.Parse(Dryer);
    private static readonly Geometry OvenGeometry = Geometry.Parse(Oven);
    private static readonly Geometry DeviceGeometry = Geometry.Parse(Device);

    public static readonly DeviceIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (!typeof(Geometry).IsAssignableFrom(targetType)) return null;
        return value switch
        {
            MijiaDevice d => ForDevice(d),
            string s => For(s),
            _ => For(null)
        };
    }

    /// <summary>
    /// 设备整体取图：拆出来的按键卡跟父设备同款矢量图（没有真机图时用），
    /// 不再改画灯泡，免得独立卡看着和父设备不是同一类设备。
    /// </summary>
    public static Geometry ForDevice(MijiaDevice device) =>
        For(device.IsChannelCard && device.ChannelCardParent is { } parent ? parent.IconKey : device.IconKey);

    /// <summary>按图标 key 取共享几何；场景/自动化卡片的行首图标也走这里，保证同一个设备同一副画。</summary>
    public static Geometry For(string? key) => key switch
    {
        "light" => LightGeometry,
        "switch" => SwitchGeometry,
        "socket" => SocketGeometry,
        "curtain" => CurtainGeometry,
        "window" => WindowGeometry,
        "ac" => AirConGeometry,
        "fan" => FanGeometry,
        "camera" => CameraGeometry,
        "washer" => WasherGeometry,
        "dryer" => DryerGeometry,
        "oven" => OvenGeometry,
        _ => DeviceGeometry
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 场景编辑面板里每一张执行顺序卡的行首图标：
/// 设备动作复用设备卡同款图标（按 IconKey），其余动作按类型给语义图标
/// （延时=时钟、执行/开关场景=场景/电源、通知=铃铛、播报=喇叭、设备组=宫格）。
/// 真机图由卡片上的 Image 直接绑定 Device.Icon 覆盖，这里只负责「没有真机图」时的矢量回退。
/// </summary>
public sealed class SceneRowIconConverter : IValueConverter
{
    private static readonly Geometry SceneGeometry = Geometry.Parse(
        "M9,5.5 L10.8,11.2 L16.5,13 L10.8,14.8 L9,20.5 L7.2,14.8 L1.5,13 L7.2,11.2 Z M18,2.3 L18.9,4.6 L21.2,5.5 L18.9,6.4 L18,8.7 L17.1,6.4 L14.8,5.5 L17.1,4.6 Z");
    private static readonly Geometry ClockGeometry = Geometry.Parse(
        "M12,12 m-9,0 a9,9 0 1 0 18,0 a9,9 0 1 0 -18,0 M12,7 L12,12 L15,14");
    private static readonly Geometry PowerGeometry = Geometry.Parse(
        "M12,3 L12,11 M6.7,6.7 A7.5,7.5 0 1 0 17.3,6.7");
    private static readonly Geometry BellGeometry = Geometry.Parse(
        "M12,3 A5.5,5.5 0 0 0 6.5,8.5 V14 L4.5,17 H19.5 L17.5,14 V8.5 A5.5,5.5 0 0 0 12,3 Z M10,19.5 A2,2 0 0 0 14,19.5");
    private static readonly Geometry SpeakerGeometry = Geometry.Parse(
        "M4,9.5 V14.5 H7.5 L12,18 V6 L7.5,9.5 Z M15.2,9.2 A4,4 0 0 1 15.2,14.8");
    private static readonly Geometry GroupGeometry = Geometry.Parse(
        "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z");

    public static readonly SceneRowIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SceneEditActionRow row) return DeviceIconConverter.For(null);
        if (row.IsDelay) return ClockGeometry;
        return row.Kind switch
        {
            SceneEditRowKind.DeviceProp or SceneEditRowKind.DeviceAction
                => row.Device is { } device ? DeviceIconConverter.ForDevice(device) : DeviceIconConverter.For(null),
            SceneEditRowKind.Tts => SpeakerGeometry,
            SceneEditRowKind.SceneRun => SceneGeometry,
            SceneEditRowKind.SceneToggle => PowerGeometry,
            SceneEditRowKind.Notify => BellGeometry,
            SceneEditRowKind.DeviceGroup => GroupGeometry,
            _ => DeviceIconConverter.For(null)
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
