// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MiHomeHub.Models;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.Services;

/// <summary>窗口行为偏好持久化在 %APPDATA%\Feiyu\MiHomeHub\config\app.json，与 theme.json 同目录。</summary>
public static class AppSettingsStore
{
    private static readonly string Dir = AppPaths.ConfigDir;
    private static readonly string FilePath = Path.Combine(Dir, "app.json");

    public static bool AutoStart { get; private set; } = true;

    /// <summary>true = 关闭后收进托盘继续运行；false = 直接退出。</summary>
    public static bool CloseToTray { get; private set; } = true;

    /// <summary>
    /// true = 右键托盘图标时菜单左边一起弹出「托盘组件中心」（常用设备卡）；false = 只弹菜单。
    /// 默认显示：这是一块新加的常用设备快捷区，不主动藏起来。
    /// </summary>
    public static bool ShowTrayQuick { get; private set; } = true;

    /// <summary>
    /// 托盘组件中心的排法：false = 单列大卡（与主界面同一张卡），true = 双列小卡。
    /// 默认单列：先给最完整的那张卡，双列是「一屏塞更多」的可选档。
    /// </summary>
    public static bool TrayQuickTwoColumn { get; private set; }

    /// <summary>托盘图标左键单击的行为（默认打开主界面）。</summary>
    public static string TrayLeftClickActionKey { get; private set; } = TrayClickActions.MainKey;

    /// <summary>托盘图标左键双击的行为（Windows 专属，默认弹出托盘组件）。</summary>
    public static string TrayLeftDoubleClickActionKey { get; private set; } = TrayClickActions.QuickKey;

    /// <summary>托盘图标右键单击的行为（Windows 专属，默认弹托盘菜单）。</summary>
    public static string TrayRightClickActionKey { get; private set; } = TrayClickActions.MenuKey;

    /// <summary>
    /// true = 开机自启拉起的实例也把主界面显示出来；false = 只在托盘里后台跑（默认）。
    /// 手动打开（双击图标、Dock 或开始菜单）永远显示主界面。
    /// </summary>
    public static bool ShowOnAutostart { get; private set; }

    /// <summary>小爱语音指令默认下发的音箱 did；空串表示还没选过。</summary>
    public static string DefaultSpeakerDid { get; private set; } = "";

    /// <summary>
    /// 小爱下发文本的回话方式：<c>auto</c> = 控制类静默、问答类出声（默认）；
    /// <c>silent</c> = 一律静默；<c>speak</c> = 一律出声。
    /// </summary>
    public static string VoiceReplyModeKey { get; private set; } = "auto";

    /// <summary>回话方式的枚举形态，调用方直接用这个判断。</summary>
    public static VoiceReplyMode VoiceReplyMode => VoiceReplyPolicy.Parse(VoiceReplyModeKey);

    /// <summary>桌面空调组件绑定的空调 did；空串表示自动取第一台在线空调。</summary>
    public static string DesktopAcDid { get; private set; } = "";

    /// <summary>桌面监控分区绑定的摄像头 did；空串表示自动取第一台摄像头。</summary>
    public static string CameraDid { get; private set; } = "";

    /// <summary>水电网当前选中的户号 id（含南方电网 / 国家电网 / 贵州燃气）；空串表示还没选过，启动时取第一个。</summary>
    public static string UtilitySelectedAccountId { get; private set; } = "";

    /// <summary>true = 卡片带投影；false = 扁平无投影。</summary>
    public static bool CardShadow { get; private set; } = true;

    /// <summary>
    /// 硬件加速渲染：true = 走 AngleEgl + DirectComposition，false = 软件渲染。
    /// 默认打开：没有可用显卡的机器由 Avalonia 的渲染回退自动降到软件渲染，不会起不来；
    /// 需要省内存的用户可在设置里关掉（或命令行 --lowmem）。
    /// 只在启动构建 AppBuilder 时生效，改完必须重启应用。
    /// </summary>
    public static bool UseGpu { get; private set; } = true;

    /// <summary>
    /// 双击桌面空白处：显示 / 隐藏所有桌面分区卡片（运行期状态，不写回分区总开关）。
    /// 默认只在 Windows 打开：macOS 没有「双击桌面」这套手势（CGEventTap 要辅助功能授权，
    /// 自签分发每次重编译都会被系统重置授权），那一版改用全局快捷键，这里默认关掉。
    /// </summary>
    public static bool DoubleClickDesktopToggles { get; private set; } = !OperatingSystem.IsMacOS();

    /// <summary>
    /// 桌面分区卡片「显示 / 隐藏」的全局快捷键组合（macOS 用 Carbon 注册，免辅助功能权限）。
    /// 空串 = 不注册。默认 <c>Alt+Cmd+D</c>。
    /// </summary>
    public static string DesktopToggleHotkey { get; private set; } = DefaultDesktopToggleHotkey;

    /// <summary>
    /// 桌面卡片显隐快捷键的默认组合。
    /// 之前这里被下拉框写回的空串覆盖过一次，导致快捷键悄悄失效——
    /// 现在读盘时空串一律回落成默认值，下拉框那边也不再接受空值。
    /// </summary>
    public const string DefaultDesktopToggleHotkey = "Alt+Cmd+D";

    /// <summary>鼠标移入折叠的桌面分区时自动展开；移出后自动收起。</summary>
    public static bool HoverExpandEnabled { get; private set; } = true;

    /// <summary>桌面数据卡的详细信息（时间 / 来源下拉、右侧详细读数）是否一直显示；false = 鼠标移入才显示。</summary>
    public static bool DesktopCardDetailsAlways { get; private set; }

    /// <summary>
    /// 开发模式：关于页版本号连点 5 次开启 / 关闭，开启时显示第三方、3D Home 等开发入口。
    /// 默认开启（默认显示所有开发功能），只记在本机。
    /// </summary>
    public static bool DeveloperMode { get; private set; } = true;

    /// <summary>
    /// 开发模式入口总开关：false = 完全不展示第三方、3D Home 与 AI 小爱管家等开发模式入口
    /// （关于页版本号连点 5 次也不生效）；
    /// true = 按开发模式显隐：默认开启，关于页版本号连点 5 次可随时开启 / 关闭。
    /// </summary>
    public const bool DeveloperModeEntryEnabled = true;

    /// <summary>
    /// 「一键智能排序」优先排在哪块屏：存那块屏的签名（设备名 + 边界）。
    /// 空 = 自动，仍按「当前操作的那块屏」起排。
    /// </summary>
    public static string ArrangeScreenSig { get; private set; } = "";

    /// <summary>「一键智能排序」的排列方向：false = 从右到左（默认，和原来一致），true = 从左到右。</summary>
    public static bool ArrangeLeftToRight { get; private set; }

    /// <summary>上次选中的家庭 id；空 = 用米家返回的第一个家庭。</summary>
    public static string HomeId { get; private set; } = "";

    /// <summary>侧栏房间的自定义顺序（不含「全部」）；空表示仍按设备数量自动排。</summary>
    public static string[] RoomOrder { get; private set; } = Array.Empty<string>();

    /// <summary>智能页自动化分段按房间分类（默认按触发方式）。</summary>
    public static bool AutomationGroupByRoom { get; private set; }

    /// <summary>
    /// 当前选中的户型方案名（空 = 内置「默认户型」）。
    /// 3D 总览与户型编辑器共用这一份：预览看的是哪套，下次启动、点「编辑户型」进去也都还是那套。
    /// </summary>
    public static string FloorPlanPlan { get; private set; } = "";

    /// <summary>3D 总览顶栏的显示开关，下次打开保持上次的样子。</summary>
    public static bool FloorPlanShowDevices { get; private set; } = true;
    public static bool FloorPlanShowLabels { get; private set; } = true;
    /// <summary>3D 户型总览是否显示门扇和门套，默认显示，下次打开保持上次的样子。</summary>
    public static bool FloorPlanShowDoors { get; private set; } = true;

    /// <summary>3D 总览是否锁定在 2.5D 俯视（只能平移 / 缩放，不能旋转）。</summary>
    public static bool FloorPlanLock25D { get; private set; }

    /// <summary>3D 总览是否按当地日出日落自动切换白天 / 夜晚。</summary>
    public static bool FloorPlanAutoTheme { get; private set; } = true;

    /// <summary>3D 视图的层高（米）：墙体、家具、设备按它归一化。</summary>
    public static double FloorPlanCeiling { get; private set; } = 2.7;

    /// <summary>户型编辑器画布的显示开关：这一层画不画只看本机，和户型文件无关。</summary>
    public static bool FloorPlanEditorShowGrid { get; private set; } = true;
    public static bool FloorPlanEditorShowFurniture { get; private set; } = true;
    public static bool FloorPlanEditorShowDevices { get; private set; } = true;
    public static bool FloorPlanEditorShowLabels { get; private set; } = true;

    /// <summary>户型编辑器里「还没有自己的户型方案」的弱提醒被点掉了：之后不再提示。</summary>
    public static bool FloorPlanPlanHintDismissed { get; private set; }

    /// <summary>
    /// 房间内设备卡的手动顺序：key = 房间名，value = 卡片的 CardKey（普通设备 did、按键卡 did#siid）。
    /// 缺这个房间 = 仍按名称自动排；列表里没出现的新设备接在末尾按名称排。
    /// </summary>
    private static Dictionary<string, string[]> _roomDeviceOrder = new(StringComparer.Ordinal);

    /// <summary>这个房间记下的手动卡片顺序；没拖过返回空数组。</summary>
    public static IReadOnlyList<string> GetRoomDeviceOrder(string room) =>
        !string.IsNullOrEmpty(room) && _roomDeviceOrder.TryGetValue(room, out var keys)
            ? keys
            : Array.Empty<string>();

    /// <summary>记住这个房间的卡片顺序；传空 = 回到按名称自动排。</summary>
    public static void SetRoomDeviceOrder(string room, IEnumerable<string> keys)
    {
        if (string.IsNullOrWhiteSpace(room)) return;
        var next = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToArray();
        if (next.Length == 0)
        {
            if (_roomDeviceOrder.Remove(room)) Save();
            return;
        }
        if (_roomDeviceOrder.TryGetValue(room, out var old) && old.SequenceEqual(next)) return;
        _roomDeviceOrder[room] = next;
        Save();
    }

    /// <summary>true = 设备列表不显示墙壁开关 / 场景按键（多键并入所属开关）；false = 全部显示。</summary>
    public static bool HideSwitches { get; private set; }

    /// <summary>
    /// 是否扫描并接入第三方品牌设备（目前是格力，纯局域网、无账号）。
    /// 默认开：这是应用的核心卖点之一；关掉后不再发广播、列表里也不再出现第三方设备。
    /// </summary>
    public static bool ThirdPartyEnabled { get; private set; } = true;

    /// <summary>
    /// true = 多键开关在设备列表里按「一个键一张卡」铺开，直接在卡片上开关；
    /// false = 仍是一台设备一张卡，逐路操作进详情抽屉。
    /// </summary>
    public static bool SplitSwitchKeys { get; private set; }

    /// <summary>
    /// 单台多键开关的「按键独立」选择：key = 设备 did，true = 拆开、false = 合并。
    /// 缺键 = 这台没单独选过，跟设置页的全局开关走；设置页切一次会把逐台选择清空，
    /// 详情里的那颗按钮只写这里，所以点它只影响当前这一台。
    /// </summary>
    private static Dictionary<string, bool> _switchSplit = new(StringComparer.Ordinal);

    /// <summary>
    /// 每键的本机命名：key = 父设备 did，内层 key = 通道 siid，value = 用户起的名字。
    /// 命名只影响本机显示，父设备的灯具胶囊和拆出去的按键卡共用同一份。
    /// </summary>
    private static Dictionary<string, Dictionary<string, string>> _channelNames = new(StringComparer.Ordinal);

    /// <summary>
    /// 每键的本机房间：key = 父设备 did，内层 key = 通道 siid，value = 房间名。
    /// 只影响拆出去的按键卡和首页分组，父设备仍按自己的房间显示；没设过的键跟父设备走。
    /// </summary>
    private static Dictionary<string, Dictionary<string, string>> _channelRooms = new(StringComparer.Ordinal);

    /// <summary>
    /// 每键绑定的真实设备：key = 父设备 did，内层 key = 通道 siid，value = 被绑定设备 did。
    /// 无线 / 凌动按键自己没有持久通断态，绑一台能报状态的灯或插座后，卡片和灯光统计都跟那台设备走。
    /// </summary>
    private static Dictionary<string, Dictionary<string, string>> _channelBinds = new(StringComparer.Ordinal);

    /// <summary>用户单独隐藏的设备 did：主列表里折到末尾的「已隐藏」区，控制与场景不受影响。</summary>
    public static string[] HiddenDids { get; private set; } = Array.Empty<string>();

    /// <summary>用户移除的设备 did：整台从设备列表、房间与统计里拿掉，可在设置「已移除设备」里恢复。</summary>
    public static string[] DeletedDids { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// 本机关闭了顶部场景区显示的房间：key = 家庭 id + 换行 + 房间名（「全部」也按同一套记）。
    /// 场景本身仍按米家「显示在房间页」同步，这里只是每个房间自己的收起选择。
    /// </summary>
    private static HashSet<string> _hiddenRoomScenes = new(StringComparer.Ordinal);

    private static string RoomSceneKey(string homeId, string room) => $"{homeId}\n{room}";

    public static bool IsRoomScenesHidden(string homeId, string room) =>
        _hiddenRoomScenes.Contains(RoomSceneKey(homeId ?? "", room));

    public static void SetRoomScenesHidden(string homeId, string room, bool hidden)
    {
        if (string.IsNullOrEmpty(room)) return;
        var key = RoomSceneKey(homeId ?? "", room);
        var changed = hidden ? _hiddenRoomScenes.Add(key) : _hiddenRoomScenes.Remove(key);
        if (changed) Save();
    }

    /// <summary>直播和 SD 卡回看只允许局域网直连。默认关闭，按当前网络自动连接。</summary>
    public static bool CameraLanOnly { get; private set; }

    /// <summary>用户已关掉路由器安全防护并选择信任：之后局域网直连失败不再反复提示检查路由器安全。</summary>
    public static bool CameraRouterTrusted { get; private set; }

    /// <summary>「定时任务只在本软件运行时执行」提醒被用户点掉：之后智能页和定时编辑器都不再出现。</summary>
    public static bool TimerRuntimeHintDismissed { get; private set; }

    // 沿用 app.json 和备份包的旧数字字段。保留「仅局域网」，「仅云端」与「局域网 + 云端」合并为自动。
    internal static class CameraPrivacy
    {
        private const int LanOnly = 0;
        private const int Automatic = 2;

        internal static bool ReadLanOnly(JsonElement settings) =>
            settings.TryGetProperty("cameraViewScope", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var scope) && scope == LanOnly;

        internal static int ToStoredValue(bool lanOnly) => lanOnly ? LanOnly : Automatic;
    }

    /// <summary>打开摄像头实时画面时默认静音；关掉则接上就出声。</summary>
    public static bool CameraMuteOnOpen { get; private set; } = true;
    /// <summary>摄像头云端告警事件来了弹提示；默认开，用户可自己关。</summary>
    public static bool CameraEventAlerts { get; private set; } = true;
    /// <summary>摄像头云端告警来了播一声提示音；默认开，用户可自己关。</summary>
    public static bool CameraAlertSound { get; private set; } = true;
    /// <summary>水浸 / 烟雾 / 燃气传感器报警时弹提示；默认开，用户可自己关。</summary>
    public static bool SensorAlerts { get; private set; } = true;
    /// <summary>传感器报警时播一声提示音；默认开，用户可自己关。</summary>
    public static bool SensorAlertSound { get; private set; } = true;
    /// <summary>
    /// 右下角提示几秒后自动消失：0 = 常驻到手动点 × 关闭，&gt;0 = 秒数，
    /// <see cref="DismissCustom"/> = 用 <see cref="ToastDismissCustomSeconds"/>；默认 5 秒。
    /// </summary>
    public static int ToastDismissSeconds { get; private set; } = 5;

    /// <summary>消失方式里的「自定义」档：秒数存在 <see cref="ToastDismissCustomSeconds"/>。</summary>
    public const int DismissCustom = -1;

    /// <summary>「自定义」档的秒数，1～3600，默认 15 秒。</summary>
    public static int ToastDismissCustomSeconds { get; private set; } = 15;

    /// <summary>当前真正生效的自动消失秒数：0 = 不自动消失。</summary>
    public static int EffectiveToastDismissSeconds =>
        ToastDismissSeconds == DismissCustom ? ToastDismissCustomSeconds : Math.Max(0, ToastDismissSeconds);
    /// <summary>右下角提示最多同时叠几张，默认 5；超过上限先挤掉最上面那张。</summary>
    public static int ToastStackLimit { get; private set; } = 5;
    /// <summary>前台有别的程序全屏（游戏、全屏视频）时不弹普通消息提示；默认开，回来再提醒。</summary>
    public static bool ToastPauseFullscreen { get; private set; } = true;
    /// <summary>启动加载完设备后，有掉线设备就弹一条提示；默认开，点提示直接看离线清单。</summary>
    public static bool OfflineReminderOnStart { get; private set; } = true;
    /// <summary>
    /// 已经在启动提示里报过的离线设备 did：同一台一直离线，下次启动不再重复弹；
    /// 重新连上后从这里摘掉，之后再掉线还算新掉线。
    /// </summary>
    public static string[] OfflineNotifiedDids { get; private set; } = Array.Empty<string>();
    /// <summary>
    /// 摄像头告警提示的消失方式独立设置：<see cref="CameraAlertDismissFollow"/> 跟随通用 /
    /// <see cref="DismissCustom"/> 自定义秒数 / 0 常驻 / &gt;0 秒数；默认常驻不自动关闭。
    /// </summary>
    public static int CameraAlertDismiss { get; private set; } = 0;

    /// <summary>告警消失方式里「跟随通用设置」的那一档。</summary>
    public const int CameraAlertDismissFollow = -2;

    /// <summary>告警「自定义」档的秒数，1～3600，默认 15 秒。</summary>
    public static int CameraAlertDismissCustomSeconds { get; private set; } = 15;

    /// <summary>
    /// 告警提示真正生效的消失秒数：消息卡与视频小窗共用这一个口径，
    /// 0 表示常驻到用户自己关掉。
    /// </summary>
    public static int EffectiveCameraAlertDismissSeconds => CameraAlertDismiss switch
    {
        CameraAlertDismissFollow => EffectiveToastDismissSeconds,
        DismissCustom => CameraAlertDismissCustomSeconds,
        _ => Math.Max(0, CameraAlertDismiss)
    };

    /// <summary>
    /// 电池摄像头的告警兜底秒数：上面选了常驻（手动关闭）也不让它一直开着取流耗电。
    /// 选了几秒就按那档走，只有 0 才换成这一档。
    /// </summary>
    public const int BatteryCameraAlertFallbackSeconds = 15;

    /// <summary>
    /// 某台摄像头告警真正生效的消失秒数：电池摄像头在 0（常驻）时走
    /// <see cref="BatteryCameraAlertFallbackSeconds"/> 兜底，有线摄像头原样不变。
    /// </summary>
    public static int EffectiveCameraAlertDismissSecondsFor(bool batteryCamera) =>
        ResolveCameraAlertDismissSeconds(EffectiveCameraAlertDismissSeconds, batteryCamera);

    /// <summary>按摄像头类型收口告警消失秒数：只把电池机的「常驻」改成兜底秒数，其余原样。</summary>
    public static int ResolveCameraAlertDismissSeconds(int configuredSeconds, bool batteryCamera) =>
        batteryCamera && configuredSeconds <= 0 ? BatteryCameraAlertFallbackSeconds : configuredSeconds;
    /// <summary>哪些摄像头弹告警提示：逗号分隔的 did；空串 = 全部摄像头，「none」= 一台都不弹。</summary>
    public static string CameraAlertDids { get; private set; } = "";
    /// <summary>
    /// 哪些事件类型弹告警提示：逗号分隔的中文类型标签（如「有人,门铃」）；
    /// 空串 = 全部已知类型，「none」= 一类都不弹。
    /// </summary>
    public static string CameraAlertEventTypes { get; private set; } = "";
    /// <summary>
    /// 摄像头告警多久查一次云端事件（秒），默认 5 秒，与设备状态轮询互不影响。
    /// 只收 1 / 5 / 10 / 15 / 30 / 60 这几档：再快云端压力大，再慢弹提示就跟不上事发现场了。
    /// </summary>
    public static int CameraAlertPollSeconds { get; private set; } = 5;
    /// <summary>前台有别的程序全屏（游戏、全屏视频）时不弹摄像头告警；默认开，回来再提醒。</summary>
    public static bool CameraAlertPauseFullscreen { get; private set; } = true;
    /// <summary>
    /// 摄像头告警来了弹什么：0 = 右下角一张带截图的消息卡 / 1 = 直接弹这一台的实时画面迷你窗（默认）。
    /// </summary>
    public static int CameraAlertView { get; private set; } = CameraAlertViewWindow;
    public const int CameraAlertViewToast = 0;
    public const int CameraAlertViewWindow = 1;
    /// <summary>
    /// 告警小窗弹在哪块屏：-1 = 主屏（默认），n = <c>Screens.All[n]</c>。
    /// 显示器重新排过之后索引可能变，选不中时落回主屏。
    /// </summary>
    public static int CameraAlertScreen { get; private set; } = -1;

    /// <summary>告警小窗贴哪个角：0 左上 / 1 右上 / 2 左下 / 3 右下（默认）。</summary>
    public static int CameraAlertCorner { get; private set; } = 3;

    /// <summary>告警小窗距所选角的内缩距离（DIP），水平 / 垂直分开调，默认 18。</summary>
    public static int CameraAlertOffsetX { get; private set; } = 18;
    public static int CameraAlertOffsetY { get; private set; } = 18;

    /// <summary>
    /// 告警小窗被用户拖到的自定义落点（物理像素）；-1 = 没拖过，按设置的屏 / 角 / 边距摆。
    /// 改了屏 / 角 / 边距设置后这份落点作废。
    /// </summary>
    public static int CameraAlertPosX { get; private set; } = -1;
    public static int CameraAlertPosY { get; private set; } = -1;

    /// <summary>告警迷你窗卡片宽度（DIP，高按 16:9 同比算），默认 380；拖动边框改过就记住。</summary>
    public static double CameraAlertCardWidth { get; private set; } = CameraAlertCardDefaultWidth;
    public const double CameraAlertCardDefaultWidth = 380d;
    public const double CameraAlertCardMinWidth = 320d;
    public const double CameraAlertCardMaxWidth = 640d;
    /// <summary>迷你窗卡片宽高比：画面本身是 16:9，缩放时同比跟着变。</summary>
    public const double CameraAlertCardAspect = 16d / 9d;

    /// <summary>把任意宽度夹到迷你窗允许的范围里；非法值回默认宽度。</summary>
    public static double ResolveCameraAlertCardWidth(double widthDip) =>
        double.IsFinite(widthDip)
            ? Math.Clamp(widthDip, CameraAlertCardMinWidth, CameraAlertCardMaxWidth)
            : CameraAlertCardDefaultWidth;
    /// <summary>摄像头画面用的本地 go2rtc 地址（空 = 默认 http://127.0.0.1:1984）。</summary>
    public static string Go2rtcBase { get; private set; } = "";

    /// <summary>
    /// 摄像头截图 / 录像的自定义保存目录；空 = 默认的「图片\MiHomeHub」与「视频\MiHomeHub」。
    /// 设置后两类文件都写进这一个目录。
    /// </summary>
    public static string CameraCaptureDir { get; private set; } = "";

    /// <summary>中枢网关「自动化极客版」的地址缓存：key = 设备 did，value = 局域网地址（路由器带 8086 端口）。
    /// 云端设备列表带 localip 时优先用云端的；没带或换了网段时用这里记下的手动值。</summary>
    public static IReadOnlyDictionary<string, string> HubIps => _hubIps;

    private static Dictionary<string, string> _hubIps = new(StringComparer.Ordinal);

    /// <summary>
    /// 云台方向的用户选择：key = 摄像头 did，value = 用户明确开关过。
    /// 缺键表示没选过，按型号默认（已知云台型号打开、其余关闭）；云端规格里没有转向项，
    /// 型号认不全，所以最终以这里为准——不认识的型号用户自己打开就行。
    /// </summary>
    private static Dictionary<string, bool> _cameraPtz = new(StringComparer.Ordinal);

    /// <summary>这台摄像头的云台选择；null = 用户没选过，调用方按型号默认。</summary>
    public static bool? GetCameraPtzChoice(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraPtz.TryGetValue(did, out var v) ? v : null);

    /// <summary>
    /// 用户保存的云台视角：key = 摄像头 did，value = 按保存顺序排的角度（angle / elevation，原始云台坐标）。
    /// 独立播放窗里点「四角」把这一排在底部弹出来，点一个就转回去。
    /// </summary>
    private static Dictionary<string, List<CameraViewpoint>> _cameraViewpoints = new(StringComparer.Ordinal);

    /// <summary>这台摄像头保存过的视角（拷贝一份，调用方改了不影响存盘）。</summary>
    public static IReadOnlyList<CameraViewpoint> GetCameraViewpoints(string did)
    {
        if (string.IsNullOrEmpty(did) || !_cameraViewpoints.TryGetValue(did, out var list)) return Array.Empty<CameraViewpoint>();
        return list.Select(v => new CameraViewpoint { Angle = v.Angle, Elevation = v.Elevation, Thumb = v.Thumb }).ToList();
    }

    /// <summary>整体覆盖这台摄像头保存的视角；最多留 6 个。</summary>
    public static void SetCameraViewpoints(string did, IEnumerable<CameraViewpoint> items)
    {
        if (string.IsNullOrEmpty(did)) return;
        var list = items
            .Where(v => double.IsFinite(v.Angle) && double.IsFinite(v.Elevation))
            .Take(6)
            .Select(v => new CameraViewpoint
            {
                Angle = Math.Round(v.Angle, 2),
                Elevation = Math.Round(v.Elevation, 2),
                Thumb = Path.GetFileName(v.Thumb ?? ""),
            })
            .ToList();
        if (list.Count == 0)
        {
            if (!_cameraViewpoints.Remove(did)) return;
        }
        else
        {
            _cameraViewpoints[did] = list;
        }
        Save();
    }

    /// <summary>
    /// 监控大屏每一路留下的状态：key = 摄像头 did。
    /// 静音与停止分开记，下次打开大屏按上次的样子还原——不会一开窗又自己出声、自己取流。
    /// 缺键 = 还没在这块大屏上动过，按全局「打开时静音」与自动播放兜底。
    /// </summary>
    private static Dictionary<string, bool> _cameraWallMuted = new(StringComparer.Ordinal);
    private static Dictionary<string, bool> _cameraWallStopped = new(StringComparer.Ordinal);

    /// <summary>
    /// 桌面监控卡每台留下的声音偏好：key = 摄像头 did，值 = 上次是不是出声。
    /// 缺键 = 还在桌面卡上点过声音键，按全局「打开时静音」兜底。
    /// </summary>
    private static Dictionary<string, bool> _desktopCameraSoundOn = new(StringComparer.Ordinal);

    /// <summary>桌面这台上次是不是出声；null = 没在桌面卡上动过声音键。</summary>
    public static bool? GetDesktopCameraSoundOn(string did)
        => string.IsNullOrEmpty(did) ? null : (_desktopCameraSoundOn.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下桌面这台的声音开关状态。</summary>
    public static void SetDesktopCameraSoundOn(string did, bool soundOn)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (_desktopCameraSoundOn.TryGetValue(did, out var old) && old == soundOn) return;
        _desktopCameraSoundOn[did] = soundOn;
        Save();
    }

    /// <summary>大屏这一路上次是不是静音；null = 没在大屏里动过。</summary>
    public static bool? GetCameraWallMuted(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraWallMuted.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下大屏这一路的静音状态。</summary>
    public static void SetCameraWallMuted(string did, bool muted)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (_cameraWallMuted.TryGetValue(did, out var old) && old == muted) return;
        _cameraWallMuted[did] = muted;
        Save();
    }

    /// <summary>大屏这一路上次是不是被用户停了；null = 没在大屏里动过。</summary>
    public static bool? GetCameraWallStopped(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraWallStopped.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下大屏这一路的停止状态（用户手动停止才算，断流、让位给独立窗不算）。</summary>
    public static void SetCameraWallStopped(string did, bool stopped)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (_cameraWallStopped.TryGetValue(did, out var old) && old == stopped) return;
        _cameraWallStopped[did] = stopped;
        Save();
    }

    /// <summary>
    /// 监控大屏的排法与显隐：key = 这一路的流名（双摄两路各一条）。
    /// 排法记用户拖出来的先后，显隐记哪几路被收起；两个都按流名走，换镜头、换设备名都不受影响。
    /// </summary>
    private static List<string> _cameraWallOrder = new();
    private static Dictionary<string, bool> _cameraWallHidden = new(StringComparer.Ordinal);

    /// <summary>大屏格子当前的排法；空表示还没排过，按在线优先、名称排。</summary>
    public static IReadOnlyList<string> GetCameraWallOrder() => _cameraWallOrder;

    /// <summary>记住大屏拖出来的格子顺序；顺序没变就不重复写盘。</summary>
    public static void SetCameraWallOrder(IEnumerable<string> keys)
    {
        var next = keys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (next.Count == 0 || _cameraWallOrder.SequenceEqual(next)) return;

        _cameraWallOrder.Clear();
        _cameraWallOrder.AddRange(next);
        Save();
    }

    /// <summary>大屏这一路被收起了没有：收起 = 不铺在屏上、也不取流。</summary>
    public static bool IsCameraWallHidden(string key)
        => !string.IsNullOrEmpty(key) && _cameraWallHidden.TryGetValue(key, out var hidden) && hidden;

    /// <summary>记下大屏这一路收起 / 放回。</summary>
    public static void SetCameraWallHidden(string key, bool hidden)
    {
        if (string.IsNullOrEmpty(key)) return;
        if (hidden)
        {
            if (_cameraWallHidden.TryGetValue(key, out var old) && old) return;
            _cameraWallHidden[key] = true;
        }
        else if (!_cameraWallHidden.Remove(key))
        {
            return;
        }
        Save();
    }

    /// <summary>「恢复默认」：清掉拖出来的顺序、收起记录与手动拆两格的选择，一次写盘。</summary>
    public static void ClearCameraWallLayout()
    {
        if (_cameraWallOrder.Count == 0 && _cameraWallHidden.Count == 0 && _cameraWallSplit.Count == 0) return;
        _cameraWallOrder.Clear();
        _cameraWallHidden.Clear();
        _cameraWallSplit.Clear();
        Save();
    }

    /// <summary>记下用户的选择；传 null = 忘掉这个选择，回到型号默认。</summary>
    public static void SetCameraPtzChoice(string did, bool? enabled)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (enabled == null)
        {
            if (!_cameraPtz.Remove(did)) return;
        }
        else
        {
            if (_cameraPtz.TryGetValue(did, out var old) && old == enabled.Value) return;
            _cameraPtz[did] = enabled.Value;
        }
        Save();
    }

    /// <summary>
    /// 物理变焦键的用户选择：key = 摄像头 did。缺键 = 没选过，默认关——
    /// 有变焦镜头的型号认不全，命令对没有变焦的摄像头又只是没反应，所以一律由用户自己开。
    /// </summary>
    private static Dictionary<string, bool> _cameraZoom = new(StringComparer.Ordinal);

    /// <summary>这台摄像头的变焦键选择；null = 用户没选过。</summary>
    public static bool? GetCameraZoomChoice(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraZoom.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下变焦键的选择；传 null = 忘掉这个选择。</summary>
    public static void SetCameraZoomChoice(string did, bool? enabled)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (enabled == null)
        {
            if (!_cameraZoom.Remove(did)) return;
        }
        else
        {
            if (_cameraZoom.TryGetValue(did, out var old) && old == enabled.Value) return;
            _cameraZoom[did] = enabled.Value;
        }
        Save();
    }

    /// <summary>
    /// 双镜头开关的用户选择：key = 摄像头 did。缺键按型号默认（已知双摄型号打开、其余关闭）；
    /// 型号认不全，和云台一样最终以用户的选择为准。
    /// </summary>
    private static Dictionary<string, bool> _cameraDualLens = new(StringComparer.Ordinal);

    /// <summary>这台摄像头的双镜头选择；null = 用户没选过，调用方按型号默认。</summary>
    public static bool? GetCameraDualLensChoice(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraDualLens.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下双镜头开关的选择；传 null = 忘掉选择，回到型号默认。</summary>
    public static void SetCameraDualLensChoice(string did, bool? enabled)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (enabled == null)
        {
            if (!_cameraDualLens.Remove(did)) return;
        }
        else
        {
            if (_cameraDualLens.TryGetValue(did, out var old) && old == enabled.Value) return;
            _cameraDualLens[did] = enabled.Value;
        }
        Save();
    }

    /// <summary>
    /// 监控大屏上这台要不要拆成两格（双摄第二颗镜头单独占一格）：key = 摄像头 did。
    /// 缺键 = 用户没选过，按型号 / 名称认（IsCameraDualLensDefault）；型号认不全，用户想拆哪台就拆哪台。
    /// 和「双镜头」开关分开记：那个只控制画面上的镜头切换键，这里直接在大屏上铺两路。
    /// </summary>
    private static Dictionary<string, bool> _cameraWallSplit = new(StringComparer.Ordinal);

    /// <summary>这台摄像头在大屏上要不要拆成两格；null = 用户没选过，按型号 / 名称默认。</summary>
    public static bool? GetCameraWallSplitChoice(string did)
        => string.IsNullOrEmpty(did) ? null : (_cameraWallSplit.TryGetValue(did, out var v) ? v : null);

    /// <summary>记下大屏拆两格的选择；传 null = 忘掉选择，回到型号 / 名称默认。</summary>
    public static void SetCameraWallSplitChoice(string did, bool? enabled)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (enabled == null)
        {
            if (!_cameraWallSplit.Remove(did)) return;
        }
        else
        {
            if (_cameraWallSplit.TryGetValue(did, out var old) && old == enabled.Value) return;
            _cameraWallSplit[did] = enabled.Value;
        }
        Save();
    }

    /// <summary>
    /// 双镜头摄像头上次看的镜头：key = did，value = true 表示第二路镜头。
    /// 缺键 = 镜头 1；下次打开画面（详情 / 独立窗 / 大屏）照上次的来。
    /// </summary>
    private static Dictionary<string, bool> _cameraLens = new(StringComparer.Ordinal);

    /// <summary>这台摄像头现在选的是不是第二路镜头。</summary>
    public static bool GetCameraLens(string did)
        => !string.IsNullOrEmpty(did) && _cameraLens.TryGetValue(did, out var v) && v;

    /// <summary>记下镜头选择（true = 镜头 2）。</summary>
    public static void SetCameraLens(string did, bool second)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (!second)
        {
            if (!_cameraLens.Remove(did)) return;
        }
        else
        {
            if (_cameraLens.TryGetValue(did, out var old) && old) return;
            _cameraLens[did] = true;
        }
        Save();
    }

    /// <summary>卡片外显参数：key = 设备类型，value = 卡片副标题上要显示的规格属性短名。
    /// 空表示该类型还没调过，按 <see cref="CardMetricsCatalog.Defaults(string)"/> 兜底。</summary>
    public static IReadOnlyDictionary<string, string[]> CardMetrics => _cardMetrics;

    private static Dictionary<string, string[]> _cardMetrics = new(StringComparer.Ordinal);

    /// <summary>趋势卡选中的数据来源：key = temp / hum / power / water / tds，value = 设备 did；空串（缺键）= 全屋口径。</summary>
    private static Dictionary<string, string> _trendSources = new(StringComparer.Ordinal);

    /// <summary>温湿度卡放开多设备叠加后的迁移标记：老配置里的单个 did 清一次，回到「全部设备（叠加）」。</summary>
    private static bool _envTrendsOverlayMigrated;

    /// <summary>「监控显示所有家庭」默认打开的迁移标记：旧版默认关会把它落盘成 false，升级后按新默认打开一次。</summary>
    private static bool _cameraWallAllHomesDefaulted;

    /// <summary>首页趋势卡的显示开关：key = temp / hum / power / water / gas / tds；
    /// 缺键表示还没选过，默认全部铺出来（没有设备的卡展示预览数据）。</summary>
    private static Dictionary<string, bool> _trendCards = new(StringComparer.Ordinal);

    /// <summary>首页趋势卡的排列顺序（key 数组）；空表示还没拖过，按默认顺序铺。</summary>
    private static List<string> _trendCardOrder = new();

    /// <summary>
    /// 智能页卡片的手动顺序：key = "scene" / "automation"，value = scene_id 数组。
    /// 缺键表示还没拖过，按创建时间倒序铺；拖过之后新同步来的场景接在末尾。
    /// </summary>
    private static Dictionary<string, string[]> _sceneOrder = new(StringComparer.Ordinal);

    /// <summary>用户是否把整个「数据看板」从首页隐藏（与单卡显隐独立；隐藏后可从设置重新打开）。</summary>
    public static bool DataBoardHidden { get; private set; }

    /// <summary>
    /// 「所有家庭的数据源」：打开后看板的来源下拉会额外加载其他家庭的设备，
    /// 卡片照常放到首页或桌面组件。默认关闭，只看当前家庭。
    /// </summary>
    public static bool DataBoardAllHomes { get; private set; }

    /// <summary>
    /// 「监控显示所有家庭」：打开后监控大屏、桌面监控卡、回看换台、告警与 AI 抓拍
    /// 都能选到账号下其他家庭的摄像头，每路标出所属家庭。默认打开，只有一个家庭时不生效。
    /// </summary>
    public static bool CameraWallAllHomes { get; private set; } = true;

    /// <summary>
    /// 「数据看板」自己的重算间隔（分钟）：0 = 跟随设备轮询（约 40 秒一次），1 / 5 / 15 = 隔这么久才重算读数与曲线。
    /// 只影响这块看板，设备卡与首页统计照旧。
    /// </summary>
    public static int DataBoardRefreshMinutes { get; private set; }

    /// <summary>「预览数据」说明弹窗是否已经自动提示过：只自动弹一次，之后点卡片上的「预览」标识再看。</summary>
    public static bool TrendPreviewNoticeSeen { get; private set; }

    /// <summary>
    /// 设备状态轮询间隔（秒）：列表与详情共用这一拍，默认 10 秒。
    /// 只收 5 / 10 / 15 / 30 / 60 这几档：再快对云端是无谓压力，再慢界面就不跟手了。
    /// </summary>
    public static int PollIntervalSeconds { get; private set; } = 10;

    /// <summary>
    /// 主窗口收起、桌面上还有组件分区时的降频轮询间隔（秒），默认 30 秒。
    /// 只收 30 / 60 / 120 / 300 四档，且运行时会钳到不短于前台间隔。
    /// </summary>
    public static int BackgroundPollIntervalSeconds { get; private set; } = 30;

    /// <summary>
    /// 界面缩放：<c>auto</c> = 按当前屏幕工作区自动挑档；也可以写死成 1 / 0.95 / 0.9 / 0.85 / 0.8。
    /// 只影响主窗口的缩放基准，改完下次启动生效。
    /// </summary>
    public static string UiScale { get; private set; } = "auto";

    /// <summary>每盏灯自定义的色温区间：key = 设备 did，value = [最小K, 最大K]；没设过的灯按设备规格量程。</summary>
    private static Dictionary<string, int[]> _lightRanges = new(StringComparer.Ordinal);

    /// <summary>本地房间覆盖：key = 设备 did，value = 房间名。
    /// 只影响本机显示，不写回米家；灯组、共享设备、个人蓝牙设备都能靠它手动归位。</summary>
    private static Dictionary<string, string> _roomOverrides = new(StringComparer.Ordinal);

    /// <summary>本机设备名覆盖：key = 设备 did（多键子设备用父 did），value = 名字。
    /// 只影响本机显示，不写回米家；刷新云端列表后仍按这份名字显示。</summary>
    private static Dictionary<string, string> _deviceNames = new(StringComparer.Ordinal);

    /// <summary>
    /// 手动标成灯具的开关：key = 设备 did，value = 通道 siid 列表；
    /// 0 表示没有通道的整机开关（插座 / 通断器）整台算一盏灯。
    /// 米家把「控制灯的开关」归成 socket / switch，靠这一份本机标注补回「这是一盏灯」。
    /// </summary>
    private static Dictionary<string, int[]> _lightMarks = new(StringComparer.Ordinal);

    /// <summary>
    /// 本地「标为灯」是否已和米家灯光聚合对齐过一次：首次同步会把本机已有标注并进米家，
    /// 之后以米家为准双向同步。
    /// </summary>
    public static bool LightMarksSyncedWithMijia { get; private set; }

    public static void SetLightMarksSyncedWithMijia(bool synced)
    {
        if (LightMarksSyncedWithMijia == synced) return;
        LightMarksSyncedWithMijia = synced;
        Save();
    }

    /// <summary>
    /// 每台窗帘满程开合的动画时长（秒）：key = 设备 did，value 2–20，步进 0.5。
    /// 轨道长度差别大，统一 6 秒经常对不上；没设过的按 6 秒。
    /// </summary>
    private static Dictionary<string, double> _curtainTravel = new(StringComparer.Ordinal);

    /// <summary>窗帘满程动画的默认时长（秒）。</summary>
    public const double DefaultCurtainTravelSeconds = 6.0;

    static AppSettingsStore()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                _envTrendsOverlayMigrated = true;
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = doc.RootElement;
            if (root.TryGetProperty("autoStart", out var a))
                AutoStart = a.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("closeToTray", out var c))
                CloseToTray = c.ValueKind != JsonValueKind.False;
            // 缺键（老配置 / 首次安装）一律按显示：这张卡是新功能，不该因为配置文件里没这一项就消失
            if (root.TryGetProperty("showTrayQuick", out var stq))
                ShowTrayQuick = stq.ValueKind != JsonValueKind.False;
            // 双列是可选档，缺键 / 写坏都回落单列
            if (root.TryGetProperty("trayQuickTwoColumn", out var tq))
                TrayQuickTwoColumn = tq.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("trayLeftClickAction", out var tlc) && tlc.ValueKind == JsonValueKind.String)
                TrayLeftClickActionKey = TrayClickActions.Normalize(tlc.GetString(), TrayLeftClickActionKey);
            if (root.TryGetProperty("trayLeftDoubleClickAction", out var tld) && tld.ValueKind == JsonValueKind.String)
                TrayLeftDoubleClickActionKey = TrayClickActions.Normalize(tld.GetString(), TrayClickActions.QuickKey);
            if (root.TryGetProperty("trayRightClickAction", out var trc) && trc.ValueKind == JsonValueKind.String)
                TrayRightClickActionKey = TrayClickActions.Normalize(trc.GetString(), TrayClickActions.MenuKey);
            // 老配置迁移：旧版「启动后显示主界面」选过 true 的人本来就想看到窗口，
            // 换到开机自启口径后照样给他显示；其余（含没选过的）一律按新默认「开机时进托盘」。
            if (root.TryGetProperty("showOnAutostart", out var so))
                ShowOnAutostart = so.ValueKind == JsonValueKind.True;
            else if (root.TryGetProperty("showMainWindowOnStartup", out var w) && w.ValueKind == JsonValueKind.True)
                ShowOnAutostart = true;
            if (root.TryGetProperty("defaultSpeakerDid", out var s) && s.ValueKind == JsonValueKind.String)
                DefaultSpeakerDid = s.GetString() ?? "";
            if (root.TryGetProperty("voiceReplyMode", out var vrm) && vrm.ValueKind == JsonValueKind.String)
                VoiceReplyModeKey = VoiceReplyPolicy.ToKey(VoiceReplyPolicy.Parse(vrm.GetString()));
            if (root.TryGetProperty("desktopAcDid", out var ad) && ad.ValueKind == JsonValueKind.String)
                DesktopAcDid = ad.GetString() ?? "";
            if (root.TryGetProperty("cameraDid", out var cd) && cd.ValueKind == JsonValueKind.String)
                CameraDid = cd.GetString() ?? "";
            if (root.TryGetProperty("cardShadow", out var d))
                CardShadow = d.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("useGpu", out var ug))
                UseGpu = ug.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("doubleClickDesktopToggles", out var dc))
                DoubleClickDesktopToggles = dc.ValueKind != JsonValueKind.False && !OperatingSystem.IsMacOS();
            if (root.TryGetProperty("desktopToggleHotkey", out var dk) && dk.ValueKind == JsonValueKind.String)
            {
                // 空串是用户在设置页选的「无快捷键」，要原样保留；只有键缺失时才回落默认组合
                DesktopToggleHotkey = dk.GetString()?.Trim() ?? DefaultDesktopToggleHotkey;
            }
            if (root.TryGetProperty("hoverExpand", out var he))
                HoverExpandEnabled = he.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("desktopCardDetailsAlways", out var dcda))
                DesktopCardDetailsAlways = dcda.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("developerMode", out var dev))
                DeveloperMode = dev.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("arrangeScreenSig", out var asg) && asg.ValueKind == JsonValueKind.String)
                ArrangeScreenSig = asg.GetString() ?? "";
            if (root.TryGetProperty("arrangeLeftToRight", out var alr))
                ArrangeLeftToRight = alr.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("cameraMuteOnOpen", out var muteOnOpen)) 
                CameraMuteOnOpen = muteOnOpen.ValueKind != JsonValueKind.False;
            CameraLanOnly = CameraPrivacy.ReadLanOnly(root);
            if (root.TryGetProperty("cameraRouterTrusted", out var routerTrusted))
                CameraRouterTrusted = routerTrusted.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("timerRuntimeHintDismissed", out var timerHintDismissed))
                TimerRuntimeHintDismissed = timerHintDismissed.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("cameraEventAlerts", out var alertEvents))
                CameraEventAlerts = alertEvents.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("cameraAlertSound", out var alertSound))
                CameraAlertSound = alertSound.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("sensorAlerts", out var sensorAlerts))
                SensorAlerts = sensorAlerts.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("sensorAlertSound", out var sensorAlertSound))
                SensorAlertSound = sensorAlertSound.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("toastDismissSeconds", out var toastDismiss) && toastDismiss.ValueKind == JsonValueKind.Number)
                ToastDismissSeconds = NormalizeDismissSeconds(toastDismiss.GetInt32());
            else if (root.TryGetProperty("toastAutoDismiss", out var oldToastDismiss))
                // 旧版只存了开 / 关：开着就是 5 秒自动消失，关着是常驻
                ToastDismissSeconds = oldToastDismiss.ValueKind == JsonValueKind.False ? 0 : 5;
            if (root.TryGetProperty("toastDismissCustomSeconds", out var toastCustomSeconds) && toastCustomSeconds.ValueKind == JsonValueKind.Number)
                ToastDismissCustomSeconds = Math.Clamp(toastCustomSeconds.GetInt32(), 1, 3600);
            if (root.TryGetProperty("toastStackLimit", out var toastStack) && toastStack.ValueKind == JsonValueKind.Number)
                ToastStackLimit = Math.Clamp(toastStack.GetInt32(), 1, 10);
            if (root.TryGetProperty("toastPauseFullscreen", out var toastFullscreen))
                ToastPauseFullscreen = toastFullscreen.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("offlineReminderOnStart", out var offlineReminder))
                OfflineReminderOnStart = offlineReminder.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("offlineNotifiedDids", out var onDids) && onDids.ValueKind == JsonValueKind.Array)
            {
                var dids = new List<string>();
                foreach (var item in onDids.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } did)
                        dids.Add(did);
                OfflineNotifiedDids = dids.ToArray();
            }
            if (root.TryGetProperty("cameraAlertDismiss", out var camDismiss) && camDismiss.ValueKind == JsonValueKind.Number)
            {
                // 新版一定会连自定义秒数一起写盘；没有这个键的才是旧版 -1=跟随 的口径，不能再拿旧规则去改新值
                // （否则 -1 自定义会被换成 -2 跟随，-2 跟随又会被换成 -1 自定义，重启一次换一次）
                CameraAlertDismiss = root.TryGetProperty("cameraAlertDismissCustomSeconds", out _)
                    ? NormalizeCameraAlertDismiss(camDismiss.GetInt32())
                    : MigrateCameraAlertDismiss(camDismiss.GetInt32());
            }
            if (root.TryGetProperty("cameraAlertDismissCustomSeconds", out var camDismissCustom) && camDismissCustom.ValueKind == JsonValueKind.Number)
                CameraAlertDismissCustomSeconds = Math.Clamp(camDismissCustom.GetInt32(), 1, 3600);
            if (root.TryGetProperty("cameraAlertDids", out var camAlertDids) && camAlertDids.ValueKind == JsonValueKind.String)
                CameraAlertDids = camAlertDids.GetString() ?? "";
            if (root.TryGetProperty("cameraAlertEventTypes", out var camAlertTypes) && camAlertTypes.ValueKind == JsonValueKind.String)
                CameraAlertEventTypes = camAlertTypes.GetString() ?? "";
            if (root.TryGetProperty("cameraAlertPollSeconds", out var camAlertPoll) && camAlertPoll.ValueKind == JsonValueKind.Number)
            {
                var secs = camAlertPoll.GetInt32();
                if (secs is 1 or 5 or 10 or 15 or 30 or 60) CameraAlertPollSeconds = secs;
            }
            if (root.TryGetProperty("cameraAlertPauseFullscreen", out var camAlertFullscreen))
                CameraAlertPauseFullscreen = camAlertFullscreen.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("cameraAlertView", out var camAlertView) && camAlertView.ValueKind == JsonValueKind.Number)
                CameraAlertView = Math.Clamp(camAlertView.GetInt32(), CameraAlertViewToast, CameraAlertViewWindow);
            if (root.TryGetProperty("cameraAlertScreen", out var camAlertScreen) && camAlertScreen.ValueKind == JsonValueKind.Number)
                CameraAlertScreen = Math.Max(-1, camAlertScreen.GetInt32());
            if (root.TryGetProperty("cameraAlertCorner", out var camAlertCorner) && camAlertCorner.ValueKind == JsonValueKind.Number)
                CameraAlertCorner = Math.Clamp(camAlertCorner.GetInt32(), 0, 3);
            if (root.TryGetProperty("cameraAlertOffsetX", out var camAlertOffX) && camAlertOffX.ValueKind == JsonValueKind.Number)
                CameraAlertOffsetX = Math.Clamp(camAlertOffX.GetInt32(), 0, 600);
            if (root.TryGetProperty("cameraAlertOffsetY", out var camAlertOffY) && camAlertOffY.ValueKind == JsonValueKind.Number)
                CameraAlertOffsetY = Math.Clamp(camAlertOffY.GetInt32(), 0, 600);
            if (root.TryGetProperty("cameraAlertPosX", out var camAlertPosX) && camAlertPosX.ValueKind == JsonValueKind.Number)
                CameraAlertPosX = camAlertPosX.GetInt32();
            if (root.TryGetProperty("cameraAlertPosY", out var camAlertPosY) && camAlertPosY.ValueKind == JsonValueKind.Number)
                CameraAlertPosY = camAlertPosY.GetInt32();
            if (root.TryGetProperty("cameraAlertCardWidth", out var camAlertCardW) && camAlertCardW.ValueKind == JsonValueKind.Number)
                CameraAlertCardWidth = ResolveCameraAlertCardWidth(camAlertCardW.GetDouble());
            if (root.TryGetProperty("go2rtcBase", out var gb) && gb.ValueKind == JsonValueKind.String)
                Go2rtcBase = gb.GetString() ?? "";
            if (root.TryGetProperty("cameraCaptureDir", out var ccd) && ccd.ValueKind == JsonValueKind.String)
                CameraCaptureDir = ccd.GetString() ?? "";
            if (root.TryGetProperty("hubIps", out var hi) && hi.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in hi.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String &&
                        item.Value.GetString() is { Length: > 0 } ip)
                        _hubIps[item.Name] = ip;
            }
            if (root.TryGetProperty("cameraPtz", out var cptz) && cptz.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cptz.EnumerateObject())
                    if (item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _cameraPtz[item.Name] = item.Value.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("cameraViewpoints", out var cvp) && cvp.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cvp.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var list = new List<CameraViewpoint>();
                    foreach (var v in item.Value.EnumerateArray())
                    {
                        if (v.ValueKind != JsonValueKind.Object) continue;
                        // 兼容旧版存下来的 PascalCase（Angle / Elevation）与新版小写
                        if (!(v.TryGetProperty("angle", out var vpAngleEl) || v.TryGetProperty("Angle", out vpAngleEl))
                            || vpAngleEl.ValueKind != JsonValueKind.Number) continue;
                        if (!(v.TryGetProperty("elevation", out var vpElevEl) || v.TryGetProperty("Elevation", out vpElevEl))
                            || vpElevEl.ValueKind != JsonValueKind.Number) continue;
                        var vpAngle = vpAngleEl.GetDouble();
                        var vpElev = vpElevEl.GetDouble();
                        if (!double.IsFinite(vpAngle) || !double.IsFinite(vpElev)) continue;
                        var vpThumb = "";
                        if ((v.TryGetProperty("thumb", out var vpThumbEl) || v.TryGetProperty("Thumb", out vpThumbEl))
                            && vpThumbEl.ValueKind == JsonValueKind.String)
                            vpThumb = Path.GetFileName(vpThumbEl.GetString() ?? "");
                        list.Add(new CameraViewpoint { Angle = vpAngle, Elevation = vpElev, Thumb = vpThumb });
                        if (list.Count >= 6) break;
                    }
                    if (list.Count > 0) _cameraViewpoints[item.Name] = list;
                }
            }
            if (root.TryGetProperty("cameraZoom", out var czoom) && czoom.ValueKind == JsonValueKind.Object)
                ReadBoolMap(czoom, _cameraZoom);
            if (root.TryGetProperty("cameraZoom", out var cz) && cz.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cz, _cameraZoom);
            if (root.TryGetProperty("cameraWallMuted", out var cwm) && cwm.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cwm, _cameraWallMuted);
            if (root.TryGetProperty("cameraWallStopped", out var cws) && cws.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cws, _cameraWallStopped);
            if (root.TryGetProperty("desktopCameraSoundOn", out var dcso) && dcso.ValueKind == JsonValueKind.Object)
                ReadBoolMap(dcso, _desktopCameraSoundOn);
            if (root.TryGetProperty("cameraWallOrder", out var cwo) && cwo.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in cwo.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    if (item.GetString() is not { Length: > 0 } key) continue;
                    if (_cameraWallOrder.Contains(key, StringComparer.Ordinal)) continue;
                    _cameraWallOrder.Add(key);
                }
            }
            if (root.TryGetProperty("cameraWallHidden", out var cwh) && cwh.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cwh, _cameraWallHidden);
            if (root.TryGetProperty("cameraDualLens", out var cdl) && cdl.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cdl, _cameraDualLens);
            if (root.TryGetProperty("cameraWallSplit", out var cwsplit) && cwsplit.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cwsplit, _cameraWallSplit);
            if (root.TryGetProperty("cameraLens", out var cl) && cl.ValueKind == JsonValueKind.Object)
                ReadBoolMap(cl, _cameraLens);
            if (root.TryGetProperty("hideSwitches", out var hs))
                HideSwitches = hs.ValueKind == JsonValueKind.True;
            // 缺省是开：老配置文件里没有这一项时保持「第三方设备接入」可用
            if (root.TryGetProperty("thirdPartyEnabled", out var tpe))
                ThirdPartyEnabled = tpe.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("splitSwitchKeys", out var ssk))
                SplitSwitchKeys = ssk.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("switchSplit", out var ssp) && ssp.ValueKind == JsonValueKind.Object)
                ReadBoolMap(ssp, _switchSplit);
            if (root.TryGetProperty("channelNames", out var cn) && cn.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cn.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Object) continue;
                    var names = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var pair in item.Value.EnumerateObject())
                        if (pair.Value.ValueKind == JsonValueKind.String &&
                            pair.Value.GetString() is { Length: > 0 } name)
                            names[pair.Name] = name;
                    if (names.Count > 0) _channelNames[item.Name] = names;
                }
            }
            if (root.TryGetProperty("channelRooms", out var cr) && cr.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cr.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Object) continue;
                    var rooms = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var pair in item.Value.EnumerateObject())
                        if (pair.Value.ValueKind == JsonValueKind.String &&
                            pair.Value.GetString() is { Length: > 0 } room)
                            rooms[pair.Name] = room;
                    if (rooms.Count > 0) _channelRooms[item.Name] = rooms;
                }
            }
            if (root.TryGetProperty("channelBinds", out var cb) && cb.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cb.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Object) continue;
                    var binds = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var pair in item.Value.EnumerateObject())
                        if (pair.Value.ValueKind == JsonValueKind.String &&
                            pair.Value.GetString() is { Length: > 0 } did)
                            binds[pair.Name] = did;
                    if (binds.Count > 0) _channelBinds[item.Name] = binds;
                }
            }
            if (root.TryGetProperty("homeId", out var hid) && hid.ValueKind == JsonValueKind.String)
                HomeId = hid.GetString() ?? "";
            if (root.TryGetProperty("hiddenDids", out var hd) && hd.ValueKind == JsonValueKind.Array)
            {
                var dids = new List<string>();
                foreach (var item in hd.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } did)
                        dids.Add(did);
                HiddenDids = dids.ToArray();
            }
            if (root.TryGetProperty("deletedDids", out var dd) && dd.ValueKind == JsonValueKind.Array)
            {
                var dids = new List<string>();
                foreach (var item in dd.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } did)
                        dids.Add(did);
                DeletedDids = dids.ToArray();
            }
            if (root.TryGetProperty("hiddenRoomScenes", out var hrs) && hrs.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in hrs.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } key)
                        _hiddenRoomScenes.Add(key);
            }
            if (root.TryGetProperty("cardMetrics", out var cm) && cm.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in cm.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var names = new List<string>();
                    foreach (var n in item.Value.EnumerateArray())
                        if (n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } name)
                            names.Add(name);
                    _cardMetrics[item.Name] = names.ToArray();
                }
            }
            if (root.TryGetProperty("trendSources", out var ts) && ts.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in ts.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String &&
                        item.Value.GetString() is { Length: > 0 } did)
                        _trendSources[item.Name] = did;
            }
            if (root.TryGetProperty("utilitySelectedAccountId", out var usaid) && usaid.ValueKind == JsonValueKind.String)
                UtilitySelectedAccountId = usaid.GetString() ?? "";
            if (root.TryGetProperty("envTrendsOverlayMigrated", out var etom))
                _envTrendsOverlayMigrated = etom.ValueKind == JsonValueKind.True;
            if (!_envTrendsOverlayMigrated)
            {
                // 老版本温湿度单选时自动落下的单个 did：升级后放开多设备叠加，清掉一次让它回到默认全选
                _trendSources.Remove("temp");
                _trendSources.Remove("hum");
                _envTrendsOverlayMigrated = true;
            }
            if (root.TryGetProperty("trendCards", out var tc) && tc.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in tc.EnumerateObject())
                    if (item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _trendCards[item.Name] = item.Value.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("trendCardOrder", out var tco) && tco.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tco.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String &&
                        item.GetString() is { Length: > 0 } key &&
                        !_trendCardOrder.Contains(key))
                        _trendCardOrder.Add(key);
            }
            if (root.TryGetProperty("dataBoardHidden", out var dbh))
                DataBoardHidden = dbh.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("dataBoardAllHomes", out var dbah))
                DataBoardAllHomes = dbah.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("cameraWallAllHomes", out var cwah))
                CameraWallAllHomes = cwah.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("cameraWallAllHomesDefaulted", out var cwahd))
                _cameraWallAllHomesDefaulted = cwahd.ValueKind == JsonValueKind.True;
            if (!_cameraWallAllHomesDefaulted)
            {
                // 旧版这项默认关闭，落盘里多半是旧默认的 false：升级后按新默认打开一次，之后用户自己关掉就照用户选择
                CameraWallAllHomes = true;
                _cameraWallAllHomesDefaulted = true;
            }
            if (root.TryGetProperty("dataBoardRefreshMinutes", out var dbrm) && dbrm.ValueKind == JsonValueKind.Number)
            {
                var minutes = (int)Math.Round(dbrm.GetDouble());
                if (minutes is 1 or 5 or 15) DataBoardRefreshMinutes = minutes;
            }
            if (root.TryGetProperty("trendPreviewNoticeSeen", out var tpn))
                TrendPreviewNoticeSeen = tpn.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("pollIntervalSeconds", out var pis) && pis.ValueKind == JsonValueKind.Number)
            {
                var secs = (int)Math.Round(pis.GetDouble());
                if (secs is 5 or 10 or 15 or 30 or 60) PollIntervalSeconds = secs;
            }
            if (root.TryGetProperty("backgroundPollIntervalSeconds", out var bps) && bps.ValueKind == JsonValueKind.Number)
            {
                var secs = (int)Math.Round(bps.GetDouble());
                if (secs is 30 or 60 or 120 or 300) BackgroundPollIntervalSeconds = secs;
            }
            if (root.TryGetProperty("uiScale", out var uis))
            {
                // 数字与字符串两种写法都收：写成 0.9 或 "0.9" / "auto" 都算
                var raw = uis.ValueKind == JsonValueKind.Number
                    ? uis.GetDouble().ToString(CultureInfo.InvariantCulture)
                    : uis.ValueKind == JsonValueKind.String ? uis.GetString() : null;
                if (!string.IsNullOrWhiteSpace(raw)) UiScale = raw.Trim();
            }
            if (root.TryGetProperty("roomOrder", out var ro) && ro.ValueKind == JsonValueKind.Array)
            {
                var order = new List<string>();
                foreach (var item in ro.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                        order.Add(name);
                RoomOrder = order.ToArray();
            }
            if (root.TryGetProperty("automationGroupByRoom", out var agbr))
                AutomationGroupByRoom = agbr.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("floorPlanPlan", out var fpp) && fpp.ValueKind == JsonValueKind.String)
                FloorPlanPlan = (fpp.GetString() ?? "").Trim();
            if (root.TryGetProperty("floorPlanShowDevices", out var fpsd))
                FloorPlanShowDevices = fpsd.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanShowLabels", out var fpsl))
                FloorPlanShowLabels = fpsl.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanShowDoors", out var fpsdr))
                FloorPlanShowDoors = fpsdr.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanLock25D", out var fpl25))
                FloorPlanLock25D = fpl25.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("floorPlanAutoTheme", out var fpat))
                FloorPlanAutoTheme = fpat.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("floorPlanCeiling", out var fpch) && fpch.ValueKind == JsonValueKind.Number)
                FloorPlanCeiling = Math.Clamp(fpch.GetDouble(), 1.0, 3.0);
            if (root.TryGetProperty("floorPlanEditorShowGrid", out var fpeg))
                FloorPlanEditorShowGrid = fpeg.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanEditorShowFurniture", out var fpef))
                FloorPlanEditorShowFurniture = fpef.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanEditorShowDevices", out var fped))
                FloorPlanEditorShowDevices = fped.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanEditorShowLabels", out var fpel))
                FloorPlanEditorShowLabels = fpel.ValueKind != JsonValueKind.False;
            if (root.TryGetProperty("floorPlanPlanHintDismissed", out var fpph))
                FloorPlanPlanHintDismissed = fpph.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("roomDeviceOrder", out var rdo) && rdo.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in rdo.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var keys = new List<string>();
                    foreach (var key in item.Value.EnumerateArray())
                        if (key.ValueKind == JsonValueKind.String && key.GetString() is { Length: > 0 } value &&
                            !keys.Contains(value))
                            keys.Add(value);
                    if (keys.Count > 0) _roomDeviceOrder[item.Name] = keys.ToArray();
                }
            }
            if (root.TryGetProperty("sceneOrder", out var sord) && sord.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in sord.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var ids = new List<string>();
                    foreach (var id in item.Value.EnumerateArray())
                        if (id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } value &&
                            !ids.Contains(value))
                            ids.Add(value);
                    if (ids.Count > 0) _sceneOrder[item.Name] = ids.ToArray();
                }
            }
            if (root.TryGetProperty("lightRanges", out var lr) && lr.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in lr.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var pair = item.Value.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.Number)
                        .Select(v => (int)Math.Round(v.GetDouble()))
                        .ToArray();
                    if (pair.Length == 2 && pair[0] > 0 && pair[1] > pair[0])
                        _lightRanges[item.Name] = pair;
                }
            }
            if (root.TryGetProperty("roomOverrides", out var roomOv) && roomOv.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in roomOv.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String &&
                        item.Value.GetString() is { Length: > 0 } room)
                        _roomOverrides[item.Name] = room;
            }
            if (root.TryGetProperty("deviceNames", out var devNames) && devNames.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in devNames.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String &&
                        item.Value.GetString() is { Length: > 0 } name)
                        _deviceNames[item.Name] = name;
            }
            if (root.TryGetProperty("lightMarks", out var lm) && lm.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in lm.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Array) continue;
                    var siids = item.Value.EnumerateArray()
                        .Where(v => v.ValueKind == JsonValueKind.Number)
                        .Select(v => (int)Math.Round(v.GetDouble()))
                        .Where(v => v >= 0)
                        .Distinct()
                        .ToArray();
                    if (siids.Length > 0) _lightMarks[item.Name] = siids;
                }
            }
            if (root.TryGetProperty("lightMarksSyncedWithMijia", out var lms) && lms.ValueKind == JsonValueKind.True)
                LightMarksSyncedWithMijia = true;
            if (root.TryGetProperty("curtainTravel", out var ctv) && ctv.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in ctv.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.Number)
                        _curtainTravel[item.Name] = NormalizeCurtainTravel(item.Value.GetDouble());
            }
        }
        catch
        {
            // 偏好文件损坏时静默回落默认值
        }
    }

    /// <summary>读一份 did → bool 的映射（缺值 / 类型不对的项直接跳过）。</summary>
    private static void ReadBoolMap(JsonElement element, Dictionary<string, bool> target)
    {
        foreach (var item in element.EnumerateObject())
            if (item.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                target[item.Name] = item.Value.ValueKind == JsonValueKind.True;
    }

    public static void SetAutoStart(bool on)
    {
        AutoStart = on;
        Save();
    }

    /// <summary>界面缩放：<c>auto</c> 或 1 / 0.95 / 0.9 / 0.85 / 0.8（下次启动生效）。</summary>
    public static void SetUiScale(string value)
    {
        var v = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim();
        if (v.Equals(UiScale, StringComparison.Ordinal)) return;
        UiScale = v;
        Save();
    }

    public static void SetCloseToTray(bool on)
    {
        CloseToTray = on;
        Save();
    }

    /// <summary>托盘菜单左边那张「常用设备」卡要不要一起弹出来。</summary>
    public static void SetShowTrayQuick(bool on)
    {
        if (ShowTrayQuick == on) return;
        ShowTrayQuick = on;
        Save();
    }

    /// <summary>托盘组件中心切单列 / 双列。</summary>
    public static void SetTrayQuickTwoColumn(bool on)
    {
        if (TrayQuickTwoColumn == on) return;
        TrayQuickTwoColumn = on;
        Save();
    }

    public static void SetShowOnAutostart(bool on)
    {
        ShowOnAutostart = on;
        Save();
    }

    /// <summary>托盘图标左键单击的行为（存解析后的稳定 key）。</summary>
    public static void SetTrayLeftClickAction(string key)
    {
        var value = TrayClickActions.Normalize(key, TrayClickActions.MainKey);
        if (TrayLeftClickActionKey == value) return;
        TrayLeftClickActionKey = value;
        Save();
    }

    /// <summary>托盘图标左键双击的行为（Windows 专属）。</summary>
    public static void SetTrayLeftDoubleClickAction(string key)
    {
        var value = TrayClickActions.Normalize(key, TrayClickActions.QuickKey);
        if (TrayLeftDoubleClickActionKey == value) return;
        TrayLeftDoubleClickActionKey = value;
        Save();
    }

    /// <summary>托盘图标右键单击的行为（Windows 专属）。</summary>
    public static void SetTrayRightClickAction(string key)
    {
        var value = TrayClickActions.Normalize(key, TrayClickActions.MenuKey);
        if (TrayRightClickActionKey == value) return;
        TrayRightClickActionKey = value;
        Save();
    }

    public static void SetDefaultSpeakerDid(string did)
    {
        DefaultSpeakerDid = did;
        Save();
    }

    /// <summary>小爱的回话方式：控制类静默、问答类出声，或整档写死成静默 / 出声。</summary>
    public static void SetVoiceReplyMode(string? key)
    {
        var value = VoiceReplyPolicy.ToKey(VoiceReplyPolicy.Parse(key));
        if (VoiceReplyModeKey == value) return;
        VoiceReplyModeKey = value;
        Save();
    }

    public static void SetDesktopAcDid(string did)
    {
        DesktopAcDid = did;
        Save();
    }

    /// <summary>桌面监控分区看哪台摄像头；写空 = 自动取设备表里的第一台。</summary>
    public static void SetCameraDid(string did)
    {
        CameraDid = did;
        Save();
    }

    public static void SetCameraMuteOnOpen(bool on)
    {
        CameraMuteOnOpen = on;
        Save();
    }

    public static void SetCameraLanOnly(bool on)
    {
        if (CameraLanOnly == on) return;
        CameraLanOnly = on;
        Save();
    }

    public static void SetCameraEventAlerts(bool on)
    {
        CameraEventAlerts = on;
        Save();
    }

    /// <summary>用户已关掉路由器安全防护并信任该局域网：记住选择，之后直接按可信网络处理。</summary>
    public static void SetCameraRouterTrusted(bool on)
    {
        if (CameraRouterTrusted == on) return;
        CameraRouterTrusted = on;
        Save();
    }

    /// <summary>记住用户点掉了定时运行限制提醒：只往后不再显示，不再提供「重新打开」入口。</summary>
    public static void SetTimerRuntimeHintDismissed(bool on)
    {
        if (TimerRuntimeHintDismissed == on) return;
        TimerRuntimeHintDismissed = on;
        Save();
    }

    public static void SetCameraAlertSound(bool on)
    {
        if (CameraAlertSound == on) return;
        CameraAlertSound = on;
        Save();
    }

    public static void SetSensorAlerts(bool on)
    {
        if (SensorAlerts == on) return;
        SensorAlerts = on;
        Save();
    }

    public static void SetSensorAlertSound(bool on)
    {
        if (SensorAlertSound == on) return;
        SensorAlertSound = on;
        Save();
    }

    /// <summary>改「提示几秒后消失」：0 常驻 / &gt;0 秒数 / <see cref="DismissCustom"/> 自定义档。</summary>
    public static void SetToastDismissSeconds(int seconds)
    {
        var value = NormalizeDismissSeconds(seconds);
        if (ToastDismissSeconds == value) return;
        ToastDismissSeconds = value;
        Save();
    }

    /// <summary>改「自定义」档的秒数：限 1～3600。</summary>
    public static void SetToastDismissCustomSeconds(int seconds)
    {
        var value = Math.Clamp(seconds, 1, 3600);
        if (ToastDismissCustomSeconds == value) return;
        ToastDismissCustomSeconds = value;
        Save();
    }

    /// <summary>规范消失秒数：负数只认「自定义」这一档，正数夹进 1～3600。</summary>
    private static int NormalizeDismissSeconds(int seconds) =>
        seconds == DismissCustom ? DismissCustom : seconds <= 0 ? 0 : Math.Clamp(seconds, 1, 3600);

    /// <summary>
    /// 旧版告警消失方式换到新口径：-1 跟随 → -2，1 五秒 → 5；
    /// 其余按秒数收（0 常驻，负数自定义）。
    /// </summary>
    private static int MigrateCameraAlertDismiss(int mode) => mode switch
    {
        -1 => CameraAlertDismissFollow,
        0 => 0,
        1 => 5,
        < 0 => DismissCustom,
        _ => Math.Clamp(mode, 1, 3600)
    };

    /// <summary>新口径直接收：-2 跟随 / -1 自定义原样保留，0 常驻，正数按秒数夹进 1～3600。</summary>
    private static int NormalizeCameraAlertDismiss(int mode) => mode switch
    {
        CameraAlertDismissFollow => CameraAlertDismissFollow,
        DismissCustom => DismissCustom,
        <= 0 => 0,
        _ => Math.Clamp(mode, 1, 3600)
    };

    /// <summary>改「提示最多同时显示几条」：限 1～10，默认 5；改小后多出来的提示按最旧的先收。</summary>
    public static void SetToastStackLimit(int limit)
    {
        var value = Math.Clamp(limit, 1, 10);
        if (ToastStackLimit == value) return;
        ToastStackLimit = value;
        Save();
    }

    /// <summary>改「全屏游戏时不提示」：前台在游戏 / 全屏视频里时普通消息提示只记日志不弹。</summary>
    public static void SetToastPauseFullscreen(bool on)
    {
        if (ToastPauseFullscreen == on) return;
        ToastPauseFullscreen = on;
        Save();
    }

    public static void SetOfflineReminderOnStart(bool on)
    {
        if (OfflineReminderOnStart == on) return;
        OfflineReminderOnStart = on;
        Save();
    }

    /// <summary>整份换掉「已提醒离线」名单：内容没变就不写盘，轮询里每次都调也不心疼。</summary>
    public static void SetOfflineNotifiedDids(IEnumerable<string> dids)
    {
        var next = dids.Where(d => !string.IsNullOrEmpty(d))
                       .ToHashSet(StringComparer.Ordinal);
        if (next.SetEquals(OfflineNotifiedDids)) return;
        OfflineNotifiedDids = next.OrderBy(d => d, StringComparer.Ordinal).ToArray();
        Save();
    }

    public static void SetCameraAlertDismiss(int mode)
    {
        var value = mode switch
        {
            CameraAlertDismissFollow => CameraAlertDismissFollow,
            DismissCustom => DismissCustom,
            <= 0 => 0,
            _ => Math.Clamp(mode, 1, 3600)
        };
        if (CameraAlertDismiss == value) return;
        CameraAlertDismiss = value;
        Save();
    }

    /// <summary>改告警「自定义」档的秒数：限 1～3600。</summary>
    public static void SetCameraAlertDismissCustomSeconds(int seconds)
    {
        var value = Math.Clamp(seconds, 1, 3600);
        if (CameraAlertDismissCustomSeconds == value) return;
        CameraAlertDismissCustomSeconds = value;
        Save();
    }

    /// <summary>改「哪些摄像头弹告警提示」：值由 <c>OptionPicker</c> 多选写回（空 = 全部 / none = 都不用）。</summary>
    public static void SetCameraAlertDids(string dids)
    {
        if (CameraAlertDids == dids) return;
        CameraAlertDids = dids;
        Save();
    }

    /// <summary>改「哪些事件类型弹告警提示」：值由 <c>OptionPicker</c> 多选写回（空 = 全部 / none = 都不弹）。</summary>
    public static void SetCameraAlertEventTypes(string types)
    {
        if (CameraAlertEventTypes == types) return;
        CameraAlertEventTypes = types;
        Save();
    }

    /// <summary>改摄像头告警的检查间隔（秒）：只收 1 / 5 / 10 / 15 / 30 / 60，其它值钳到最近的合法档。</summary>
    public static void SetCameraAlertPollSeconds(int seconds)
    {
        var value = seconds switch
        {
            <= 1 => 1,
            <= 5 => 5,
            <= 10 => 10,
            <= 15 => 15,
            <= 30 => 30,
            _ => 60
        };
        if (CameraAlertPollSeconds == value) return;
        CameraAlertPollSeconds = value;
        Save();
    }

    /// <summary>改「全屏时不提醒」：前台在游戏 / 全屏视频里时摄像头告警只记日志不弹提示。</summary>
    public static void SetCameraAlertPauseFullscreen(bool on)
    {
        if (CameraAlertPauseFullscreen == on) return;
        CameraAlertPauseFullscreen = on;
        Save();
    }

    /// <summary>改告警弹出方式：0 = 消息卡 / 1 = 实时画面小窗。</summary>
    public static void SetCameraAlertView(int view)
    {
        var value = Math.Clamp(view, CameraAlertViewToast, CameraAlertViewWindow);
        if (CameraAlertView == value) return;
        CameraAlertView = value;
        Save();
    }

    /// <summary>改告警小窗落在哪块屏：-1 = 主屏，n = 该屏在系统里的索引。</summary>
    public static void SetCameraAlertScreen(int index)
    {
        var value = Math.Max(-1, index);
        if (CameraAlertScreen == value) return;
        CameraAlertScreen = value;
        ClearCameraAlertPosition();
        Save();
    }

    /// <summary>改告警小窗贴哪个角：0 左上 / 1 右上 / 2 左下 / 3 右下。</summary>
    public static void SetCameraAlertCorner(int corner)
    {
        var value = Math.Clamp(corner, 0, 3);
        if (CameraAlertCorner == value) return;
        CameraAlertCorner = value;
        ClearCameraAlertPosition();
        Save();
    }

    /// <summary>改告警小窗距角落的水平 / 垂直内缩（DIP），限 0～600。</summary>
    public static void SetCameraAlertOffset(int x, int y)
    {
        var nx = Math.Clamp(x, 0, 600);
        var ny = Math.Clamp(y, 0, 600);
        if (CameraAlertOffsetX == nx && CameraAlertOffsetY == ny) return;
        CameraAlertOffsetX = nx;
        CameraAlertOffsetY = ny;
        ClearCameraAlertPosition();
        Save();
    }

    /// <summary>记住告警小窗被拖到的落点（物理像素）；x / y 小于 0 时清除自定义落点、回到角落摆放。</summary>
    public static void SetCameraAlertPosition(int x, int y)
    {
        if (x < 0 || y < 0)
        {
            if (CameraAlertPosX < 0 && CameraAlertPosY < 0) return;
            CameraAlertPosX = -1;
            CameraAlertPosY = -1;
            Save();
            return;
        }

        if (CameraAlertPosX == x && CameraAlertPosY == y) return;
        CameraAlertPosX = x;
        CameraAlertPosY = y;
        Save();
    }

    /// <summary>记住告警小窗被拖边框改过的卡片宽度（DIP）：夹在 320～640 之间，16:9 由窗口自己按它换算。</summary>
    public static void SetCameraAlertCardWidth(double widthDip)
    {
        var value = ResolveCameraAlertCardWidth(widthDip);
        if (Math.Abs(CameraAlertCardWidth - value) < 0.05d) return;
        CameraAlertCardWidth = value;
        Save();
    }

    /// <summary>屏 / 角 / 边距设置被改动后：自定义拖动落点作废，下次弹出重新按设置摆。</summary>
    public static void ClearCameraAlertPosition()
    {
        if (CameraAlertPosX < 0 && CameraAlertPosY < 0) return;
        CameraAlertPosX = -1;
        CameraAlertPosY = -1;
    }
    public static void SetCardShadow(bool on)
    {
        CardShadow = on;
        Save();
    }

    /// <summary>硬件加速开关；下次启动构建渲染管线时读取，当前会话不切换。</summary>
    public static void SetUseGpu(bool on)
    {
        UseGpu = on;
        Save();
    }

    public static void SetDoubleClickDesktopToggles(bool on)
    {
        // macOS 上双击桌面这条路径不存在（见 DesktopDoubleClickHook.InstallMacOs），
        // 开关只可能来自别处回写，这里一律落成关闭，免得配置文件里留个假开启。
        DoubleClickDesktopToggles = on && !OperatingSystem.IsMacOS();
        Save();
    }

    /// <summary>
    /// 设置桌面分区卡片显隐的全局快捷键组合。
    /// 空串按「忽略」处理：设置页那个下拉框在当前值不在候选里时会把 SelectedItem 置空并回写，
    /// 结果就是用户的组合被悄悄抹掉、快捷键失效（真发生过一次）。
    /// 想真的取消绑定请用 <see cref="ClearDesktopToggleHotkey"/>。
    /// </summary>
    public static void SetDesktopToggleHotkey(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return;
        DesktopToggleHotkey = combo.Trim();
        Save();
    }

    /// <summary>明确取消桌面卡片显隐快捷键（不再注册任何组合）。</summary>
    public static void ClearDesktopToggleHotkey()
    {
        DesktopToggleHotkey = "";
        Save();
    }

    public static void SetHoverExpandEnabled(bool on)
    {
        HoverExpandEnabled = on;
        Save();
    }

    public static void SetDesktopCardDetailsAlways(bool on)
    {
        if (DesktopCardDetailsAlways == on) return;
        DesktopCardDetailsAlways = on;
        Save();
    }

    public static void SetDeveloperMode(bool on)
    {
        if (DeveloperMode == on) return;
        DeveloperMode = on;
        Save();
    }

    /// <summary>记住「一键智能排序」优先排在哪块屏；写空 = 回到自动（当前操作的那块屏优先）。</summary>
    public static void SetArrangeScreenSig(string? signature)
    {
        var raw = (signature ?? "").Trim();
        if (ArrangeScreenSig == raw) return;
        ArrangeScreenSig = raw;
        Save();
    }

    /// <summary>记住排列方向：true = 从左到右，false = 从右到左。</summary>
    public static void SetArrangeLeftToRight(bool on)
    {
        if (ArrangeLeftToRight == on) return;
        ArrangeLeftToRight = on;
        Save();
    }

    /// <summary>隐藏墙壁开关 / 场景按键类设备。</summary>
    public static void SetHideSwitches(bool on)
    {
        HideSwitches = on;
        Save();
    }

    /// <summary>第三方品牌设备的接入开关（关掉即停止局域网扫描）。</summary>
    public static void SetThirdPartyEnabled(bool on)
    {
        if (ThirdPartyEnabled == on) return;
        ThirdPartyEnabled = on;
        Save();
    }

    /// <summary>多键开关是否拆成「一个键一张卡」。</summary>
    public static void SetSplitSwitchKeys(bool on)
    {
        if (SplitSwitchKeys == on && _switchSplit.Count == 0) return;
        SplitSwitchKeys = on;
        // 设置页这颗是「全部设备」：切一次就把逐台的单独选择清掉，不然点了没反应
        _switchSplit.Clear();
        Save();
    }

    /// <summary>这台多键开关是不是单独选过「按键独立」；null = 没选过，跟全局。</summary>
    public static bool? GetSwitchSplit(string did)
        => string.IsNullOrEmpty(did) ? null : (_switchSplit.TryGetValue(did, out var v) ? v : null);

    /// <summary>单独记下这台开关拆不拆；设置页切全局时统一清空。</summary>
    public static void SetSwitchSplit(string did, bool on)
    {
        if (string.IsNullOrEmpty(did)) return;
        if (_switchSplit.TryGetValue(did, out var old) && old == on) return;
        _switchSplit[did] = on;
        Save();
    }

    /// <summary>取某一路按键的本机命名；没起过名返回空串。</summary>
    public static string GetChannelName(string did, int siid)
    {
        if (string.IsNullOrEmpty(did) || siid <= 0) return "";
        return _channelNames.TryGetValue(did, out var names) &&
               names.TryGetValue(siid.ToString(CultureInfo.InvariantCulture), out var name)
            ? name
            : "";
    }

    /// <summary>给某一路按键起名 / 清名（传空 = 恢复规格里的默认名）。</summary>
    public static void SetChannelName(string did, int siid, string? name)
    {
        if (string.IsNullOrWhiteSpace(did) || siid <= 0) return;
        var key = siid.ToString(CultureInfo.InvariantCulture);
        var value = (name ?? "").Trim();
        if (value.Length > 16) value = value[..16];

        if (!_channelNames.TryGetValue(did, out var names))
        {
            if (value.Length == 0) return;
            names = new Dictionary<string, string>(StringComparer.Ordinal);
            _channelNames[did] = names;
        }

        if (value.Length == 0)
        {
            if (!names.Remove(key)) return;
            if (names.Count == 0) _channelNames.Remove(did);
        }
        else
        {
            if (names.TryGetValue(key, out var old) && old == value) return;
            names[key] = value;
        }
        Save();
    }

    /// <summary>取某一路按键单独归到的房间；没设过返回空串（调用方回落到父设备房间）。</summary>
    public static string GetChannelRoom(string did, int siid)
    {
        if (string.IsNullOrEmpty(did) || siid <= 0) return "";
        return _channelRooms.TryGetValue(did, out var rooms) &&
               rooms.TryGetValue(siid.ToString(CultureInfo.InvariantCulture), out var room)
            ? room
            : "";
    }

    /// <summary>把某一路按键单独归到房间；传空 = 恢复跟随父设备。</summary>
    public static void SetChannelRoom(string did, int siid, string? room)
    {
        if (string.IsNullOrWhiteSpace(did) || siid <= 0) return;
        var key = siid.ToString(CultureInfo.InvariantCulture);
        var value = (room ?? "").Trim();

        if (!_channelRooms.TryGetValue(did, out var rooms))
        {
            if (value.Length == 0) return;
            rooms = new Dictionary<string, string>(StringComparer.Ordinal);
            _channelRooms[did] = rooms;
        }

        if (value.Length == 0)
        {
            if (!rooms.Remove(key)) return;
            if (rooms.Count == 0) _channelRooms.Remove(did);
        }
        else
        {
            if (rooms.TryGetValue(key, out var old) && old == value) return;
            rooms[key] = value;
        }
        Save();
    }

    /// <summary>取某一路按键绑定的真实设备 did；没绑过返回空串。</summary>
    public static string GetChannelBind(string did, int siid)
    {
        if (string.IsNullOrEmpty(did) || siid <= 0) return "";
        return _channelBinds.TryGetValue(did, out var binds) &&
               binds.TryGetValue(siid.ToString(CultureInfo.InvariantCulture), out var boundDid)
            ? boundDid
            : "";
    }

    /// <summary>给某一路按键绑定 / 解绑真实设备；传空 = 解绑。</summary>
    public static void SetChannelBind(string did, int siid, string? boundDid)
    {
        if (string.IsNullOrWhiteSpace(did) || siid <= 0) return;
        var key = siid.ToString(CultureInfo.InvariantCulture);
        var value = (boundDid ?? "").Trim();

        if (!_channelBinds.TryGetValue(did, out var binds))
        {
            if (value.Length == 0) return;
            binds = new Dictionary<string, string>(StringComparer.Ordinal);
            _channelBinds[did] = binds;
        }

        if (value.Length == 0)
        {
            if (!binds.Remove(key)) return;
            if (binds.Count == 0) _channelBinds.Remove(did);
        }
        else
        {
            if (binds.TryGetValue(key, out var old) && old == value) return;
            binds[key] = value;
        }
        Save();
    }
    public static void SetHiddenDids(IEnumerable<string> dids)
    {
        HiddenDids = dids.Where(d => d.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        Save();
    }

    public static void SetDeletedDids(IEnumerable<string> dids)
    {
        DeletedDids = dids.Where(d => d.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        Save();
    }

    /// <summary>记住当前选中的家庭，下次启动直接显示这个家的设备。</summary>
    public static void SetHomeId(string? id)
    {
        var raw = (id ?? "").Trim();
        if (HomeId == raw) return;
        HomeId = raw;
        Save();
    }

    /// <summary>侧栏房间拖拽后的新顺序；只存房间名，不存「全部」。</summary>
    /// <summary>记住智能页自动化的分类方式（按触发方式 / 按房间）。</summary>
    public static void SetAutomationGroupByRoom(bool byRoom)
    {
        if (AutomationGroupByRoom == byRoom) return;
        AutomationGroupByRoom = byRoom;
        Save();
    }

    public static void SetRoomOrder(IEnumerable<string> names)
    {
        RoomOrder = names.ToArray();
        Save();
    }

    /// <summary>记住当前选中的户型方案（空 = 默认户型）；总览与编辑器都按它对齐。</summary>
    public static void SetFloorPlanPlan(string? name)
    {
        var raw = (name ?? "").Trim();
        if (FloorPlanPlan == raw) return;
        FloorPlanPlan = raw;
        Save();
    }

    /// <summary>记住用户点掉了「还没有自己的户型方案」的弱提醒：之后不再提示。</summary>
    public static void SetFloorPlanPlanHintDismissed(bool on)
    {
        if (FloorPlanPlanHintDismissed == on) return;
        FloorPlanPlanHintDismissed = on;
        Save();
    }

    /// <summary>3D 总览顶栏：显不显示设备点位 / 房间名 / 门。</summary>
    public static void SetFloorPlanToggles(bool showDevices, bool showLabels, bool showDoors)
    {
        if (FloorPlanShowDevices == showDevices &&
            FloorPlanShowLabels == showLabels &&
            FloorPlanShowDoors == showDoors) return;
        FloorPlanShowDevices = showDevices;
        FloorPlanShowLabels = showLabels;
        FloorPlanShowDoors = showDoors;
        Save();
    }

    /// <summary>3D 总览是否锁定 2.5D 俯视；改一次记一次。</summary>
    public static void SetFloorPlanLock25D(bool locked)
    {
        if (FloorPlanLock25D == locked) return;
        FloorPlanLock25D = locked;
        Save();
    }

    /// <summary>3D 总览是否跟随日出日落自动切换昼夜；改一次记一次。</summary>
    public static void SetFloorPlanAutoTheme(bool on)
    {
        if (FloorPlanAutoTheme == on) return;
        FloorPlanAutoTheme = on;
        Save();
    }

    /// <summary>3D 层高：改一次记一次，下次打开还是这个高度。</summary>
    public static void SetFloorPlanCeiling(double height)
    {
        var value = Math.Clamp(height, 1.0, 3.0);
        if (Math.Abs(FloorPlanCeiling - value) < 0.001) return;
        FloorPlanCeiling = value;
        Save();
    }

    /// <summary>户型编辑器画布的三类内容显示开关；只记本机，下次进编辑器保持上次那一屏。</summary>
    public static void SetFloorPlanEditorLayers(bool showFurniture, bool showDevices, bool showLabels)
    {
        if (FloorPlanEditorShowFurniture == showFurniture &&
            FloorPlanEditorShowDevices == showDevices &&
            FloorPlanEditorShowLabels == showLabels) return;
        FloorPlanEditorShowFurniture = showFurniture;
        FloorPlanEditorShowDevices = showDevices;
        FloorPlanEditorShowLabels = showLabels;
        Save();
    }

    /// <summary>网格显隐单独记一笔，和三类内容一样下次进编辑器保持上次的选择。</summary>
    public static void SetFloorPlanEditorGrid(bool show)
    {
        if (FloorPlanEditorShowGrid == show) return;
        FloorPlanEditorShowGrid = show;
        Save();
    }

    /// <summary>摄像头桥接地址；写空表示回到默认 127.0.0.1:1984。</summary>
    public static void SetGo2rtcBase(string? url)
    {
        var raw = (url ?? "").Trim();
        if (raw.Length > 0 && !raw.Contains("://", StringComparison.Ordinal))
            raw = "http://" + raw;
        Go2rtcBase = raw.TrimEnd('/');
        Save();
    }

    /// <summary>截图 / 录像的保存目录；空 = 回到图片 / 视频文件夹各自的 MiHomeHub。</summary>
    public static void SetCameraCaptureDir(string? dir)
    {
        var raw = (dir ?? "").Trim();
        CameraCaptureDir = raw;
        Save();
    }

    /// <summary>极客版用的地址；写空 = 删掉这台设备的记录（下次重开抽屉按云端 localip 兜底）。
    /// 内置中枢的路由器地址带端口（IP:8086），独立网关连 80 端口就只存 IP。</summary>
    public static void SetHubIp(string did, string? ip)
    {
        if (string.IsNullOrWhiteSpace(did)) return;
        // 允许直接粘「http://192.168.x.x」或带端口，统一收敛成 IP 或 IP:端口
        var raw = HubGeek.NormalizeAddress(ip);
        if (raw.Length == 0)
        {
            if (_hubIps.Remove(did)) Save();
            return;
        }
        if (_hubIps.TryGetValue(did, out var old) && old == raw) return;
        _hubIps[did] = raw;
        Save();
    }

    public static string GetHubIp(string did) =>
        string.IsNullOrWhiteSpace(did) ? "" : (_hubIps.TryGetValue(did, out var ip) ? ip : "");

    /// <summary>趋势卡选中的数据来源；<paramref name="key"/> 取 temp / hum / power / water / gas / tds / gridRange 等。</summary>
    public static string GetTrendSource(string key) =>
        _trendSources.TryGetValue(key, out var did) ? did : "";

    /// <summary>这张卡的时间范围用户自己选过没有：没选过（缺键）就在首次打开时按家里现有的数据挑一个默认跨度。</summary>
    public static bool HasTrendRange(string key) => GetTrendSource(key).Length > 0;

    /// <summary>记住趋势卡用哪台设备的值；写空表示回到全屋口径。</summary>
    public static void SetTrendSource(string key, string? did)
    {
        var raw = (did ?? "").Trim();
        if (GetTrendSource(key) == raw) return;
        if (raw.Length == 0) _trendSources.Remove(key);
        else _trendSources[key] = raw;
        Save();
    }

    /// <summary>首页某张趋势卡用户选过显隐没有：null = 没选过，跟随设备自动决定。</summary>
    public static bool? GetTrendCardShown(string key) =>
        _trendCards.TryGetValue(key, out var on) ? on : null;

    /// <summary>记住某张趋势卡显不显示：关掉的卡不上首页；打开的卡没设备也会展示预览数据。</summary>
    public static void SetTrendCardShown(string key, bool on)
    {
        if (GetTrendCardShown(key) == on) return;
        _trendCards[key] = on;
        Save();
    }

    /// <summary>首页趋势卡当前的排列顺序；空数组表示还没拖过，按默认顺序走。</summary>
    public static IReadOnlyList<string> GetTrendCardOrder() => _trendCardOrder;

    /// <summary>记住用户拖出来的卡片顺序。去重并只留前 14 个 key（九张大卡 + 五枚空气小卡），顺序没变就不重复写盘。</summary>
    public static void SetTrendCardOrder(IEnumerable<string> keys)
    {
        var next = keys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .Take(14)
            .ToList();
        if (next.Count == 0 || _trendCardOrder.SequenceEqual(next)) return;

        _trendCardOrder.Clear();
        _trendCardOrder.AddRange(next);
        Save();
    }

    /// <summary>这个分段（场景 / 自动化）记下的手动顺序；没拖过返回空数组。</summary>
    public static IReadOnlyList<string> GetSceneOrder(bool automation) =>
        _sceneOrder.TryGetValue(automation ? "automation" : "scene", out var keys)
            ? keys
            : Array.Empty<string>();

    /// <summary>记住智能页拖出来的顺序；传空 = 回到按创建时间自动排。顺序没变就不重复写盘。</summary>
    public static void SetSceneOrder(bool automation, IEnumerable<string> keys)
    {
        var key = automation ? "automation" : "scene";
        var next = keys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (next.Length == 0)
        {
            if (_sceneOrder.Remove(key)) Save();
            return;
        }
        if (_sceneOrder.TryGetValue(key, out var old) && old.SequenceEqual(next)) return;
        _sceneOrder[key] = next;
        Save();
    }

    /// <summary>「恢复默认」一次清掉显隐、排序和整块隐藏：三件事只写一次盘，避免异步写互相覆盖。</summary>
    public static void ClearTrendCardLayout()    {
        if (_trendCards.Count == 0 && _trendCardOrder.Count == 0 && !DataBoardHidden) return;
        _trendCards.Clear();
        _trendCardOrder.Clear();
        DataBoardHidden = false;
        Save();
    }

    /// <summary>从设置重新打开数据看板：取消整块隐藏；showAllCards 为 true 时把所有卡片恢复显示（保留拖动顺序）。
    /// 两件事一次写盘，避免「取消隐藏」和「恢复卡片」两次异步写互相覆盖。</summary>
    public static void ShowDataBoard(bool showAllCards)
    {
        var changed = DataBoardHidden;
        DataBoardHidden = false;
        if (showAllCards && _trendCards.Count > 0)
        {
            _trendCards.Clear();
            changed = true;
        }
        if (changed) Save();
    }

    /// <summary>隐藏 / 显示整块「数据看板」；不改变每张卡自己的显隐选择。</summary>
    public static void SetDataBoardHidden(bool hidden)
    {
        if (DataBoardHidden == hidden) return;
        DataBoardHidden = hidden;
        Save();
    }

    /// <summary>记住「所有家庭的数据源」开关：下次启动仍按上次的选择加载。</summary>
    public static void SetDataBoardAllHomes(bool all)
    {
        if (DataBoardAllHomes == all) return;
        DataBoardAllHomes = all;
        Save();
    }

    /// <summary>记住「监控显示所有家庭」开关：下次启动仍按上次的选择加载。</summary>
    public static void SetCameraWallAllHomes(bool all)
    {
        _cameraWallAllHomesDefaulted = true;
        if (CameraWallAllHomes == all) return;
        CameraWallAllHomes = all;
        Save();
    }

    /// <summary>记下「预览数据说明」已经自动提示过。</summary>
    public static void SetTrendPreviewNoticeSeen()
    {
        if (TrendPreviewNoticeSeen) return;
        TrendPreviewNoticeSeen = true;
        Save();
    }

    /// <summary>「数据看板」刷新频率：0 = 跟随设备刷新，1 / 5 / 15 = 每分钟 / 每 5 分钟 / 每 15 分钟重算一次。</summary>
    public static int GetDataBoardRefreshMinutes() => DataBoardRefreshMinutes;

    /// <summary>记住看板的刷新节奏；非法值一律落回「跟随设备刷新」。</summary>
    public static void SetDataBoardRefreshMinutes(int minutes)
    {
        var value = minutes is 1 or 5 or 15 ? minutes : 0;
        if (DataBoardRefreshMinutes == value) return;
        DataBoardRefreshMinutes = value;
        Save();
    }

    /// <summary>前台状态轮询间隔（秒）：只认 5 / 10 / 15 / 30 / 60，其余落回 10 秒默认。</summary>
    public static void SetPollIntervalSeconds(int seconds)
    {
        var value = seconds is 5 or 10 or 15 or 30 or 60 ? seconds : 10;
        if (PollIntervalSeconds == value) return;
        PollIntervalSeconds = value;
        Save();
    }

    /// <summary>后台降频间隔（秒）：只认 30 / 60 / 120 / 300，其余落回 30 秒默认。</summary>
    public static void SetBackgroundPollIntervalSeconds(int seconds)
    {
        var value = seconds is 30 or 60 or 120 or 300 ? seconds : 30;
        if (BackgroundPollIntervalSeconds == value) return;
        BackgroundPollIntervalSeconds = value;
        Save();
    }

    /// <summary>用电卡选中的范围：0 = 今日逐小时，7 / 30 / 180 / 365 = 近几天逐日；没选过先按近 30 天，
    /// 首次打开时界面会按家里现有的用电记录再挑一个最合适的跨度。</summary>
    public static int GetPowerRange()
    {
        var raw = GetTrendSource("powerRange");
        return int.TryParse(raw, out var days) && days is 0 or 7 or 30 or 180 or 365 ? days : 30;
    }

    /// <summary>记住用电卡看的是今天的逐小时还是几天来的逐日。</summary>
    public static void SetPowerRange(int days) =>
        SetTrendSource("powerRange", (days is 7 or 30 or 180 or 365 ? days : 0).ToString());

    /// <summary>用水卡选中的范围：0 = 今日逐小时，7 / 30 / 180 = 近几天逐日，month = 本月；没选过先按今天，
    /// 首次打开时家里有近几天的用水记录就换成 7 天 / 30 天。</summary>
    public static string GetWaterRange()
    {
        var raw = GetTrendSource("waterRange");
        return raw is "7" or "30" or "180" or "month" ? raw : "0";
    }

    /// <summary>记住用水卡看今天、近几天、本月还是近半年。</summary>
    public static void SetWaterRange(string range) =>
        SetTrendSource("waterRange", range is "7" or "30" or "180" or "month" ? range : "0");

    /// <summary>用气卡选中的范围：0 = 今日逐小时，7 / 30 / 180 = 近几天逐日，month = 本月；没选过先按今天，
    /// 首次打开时家里有近几天的用气记录就换成 7 天 / 30 天。</summary>
    public static string GetGasRange()
    {
        var raw = GetTrendSource("gasRange");
        return raw is "7" or "30" or "180" or "month" ? raw : "0";
    }

    /// <summary>记住用气卡看今天、近几天、本月还是近半年。</summary>
    public static void SetGasRange(string range) =>
        SetTrendSource("gasRange", range is "7" or "30" or "180" or "month" ? range : "0");

    /// <summary>电网卡选中的范围：7 / 30 / 180 / 365 = 近几天逐日，month = 本月；没选过先按近 30 天。</summary>
    public static string GetGridRange()
    {
        var raw = GetTrendSource("gridRange");
        return raw is "7" or "30" or "180" or "365" or "month" ? raw : "30";
    }

    /// <summary>记住电网卡看近几天、本月、半年还是全年。</summary>
    public static void SetGridRange(string range) =>
        SetTrendSource("gridRange", range is "7" or "30" or "180" or "365" or "month" ? range : "30");

    /// <summary>记住水电网 / 电网卡当前选中的户号 id，重启后恢复到同一个户号。</summary>
    public static void SetUtilitySelectedAccountId(string? id)
    {
        var raw = (id ?? "").Trim();
        if (raw.Length == 0 || string.Equals(UtilitySelectedAccountId, raw, StringComparison.Ordinal)) return;
        UtilitySelectedAccountId = raw;
        Save();
    }

    /// <summary>卡片外显参数按设备类型写入；空数组表示这类设备一张读数都不外显。</summary>
    public static void SetCardMetrics(string typeKey, IEnumerable<string> names)
    {
        _cardMetrics[typeKey] = names
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Save();
    }

    /// <summary>去掉某类型的自定义外显，回到默认（插座=功率，其余=温度+湿度）。</summary>
    public static void ClearCardMetrics(string typeKey)
    {
        if (_cardMetrics.Remove(typeKey)) Save();
    }

    /// <summary>记住某盏灯的色温区间（只认 did：同一 physical 灯换 did 不共享，符合「每台设备各自设」）。</summary>
    public static bool TryGetLightRange(string did, out int min, out int max)
    {
        min = max = 0;
        if (string.IsNullOrEmpty(did) || !_lightRanges.TryGetValue(did, out var pair) || pair.Length != 2) return false;
        min = pair[0];
        max = pair[1];
        return min > 0 && max > min;
    }

    /// <summary>写入某盏灯的自定义色温区间。</summary>
    public static void SetLightRange(string did, int min, int max)
    {
        if (string.IsNullOrEmpty(did) || min <= 0 || max <= min) return;
        _lightRanges[did] = new[] { min, max };
        Save();
    }

    /// <summary>删掉某盏灯的自定义区间，回到设备规格量程。</summary>
    public static void ClearLightRange(string did)
    {
        if (!string.IsNullOrEmpty(did) && _lightRanges.Remove(did)) Save();
    }

    /// <summary>这台设备有没有本地房间覆盖；有则优先于米家 roomlist。</summary>
    public static bool TryGetRoomOverride(string did, out string room)
    {
        room = "";
        if (string.IsNullOrEmpty(did) || !_roomOverrides.TryGetValue(did, out var found) ||
            string.IsNullOrEmpty(found)) return false;
        room = found;
        return true;
    }

    /// <summary>记住这台设备显示在哪个房间。只写本机，不调米家接口。</summary>
    public static void SetRoomOverride(string did, string room)
    {
        if (string.IsNullOrWhiteSpace(did)) return;
        var value = (room ?? "").Trim();
        if (value.Length == 0)
        {
            if (_roomOverrides.Remove(did)) Save();
            return;
        }
        if (_roomOverrides.TryGetValue(did, out var old) && old == value) return;
        _roomOverrides[did] = value;
        Save();
    }

    /// <summary>清掉本地覆盖，回到米家下发的房间。</summary>
    public static void ClearRoomOverride(string did)
    {
        if (!string.IsNullOrEmpty(did) && _roomOverrides.Remove(did)) Save();
    }

    /// <summary>这台设备有没有本机改名；有则优先于米家下发的名字。</summary>
    public static bool TryGetDeviceName(string did, out string name)
    {
        name = "";
        if (string.IsNullOrEmpty(did) || !_deviceNames.TryGetValue(did, out var found) ||
            string.IsNullOrEmpty(found)) return false;
        name = found;
        return true;
    }

    /// <summary>记住这台设备在本机显示的名字。只写本机，不调米家接口。</summary>
    public static void SetDeviceName(string did, string name)
    {
        if (string.IsNullOrWhiteSpace(did)) return;
        var value = (name ?? "").Trim();
        if (value.Length == 0) return;
        if (_deviceNames.TryGetValue(did, out var old) && old == value) return;
        _deviceNames[did] = value;
        Save();
    }

    /// <summary>清掉本机改名，回到米家下发的设备名。</summary>
    public static void ClearDeviceName(string did)
    {
        if (!string.IsNullOrEmpty(did) && _deviceNames.Remove(did)) Save();
    }

    /// <summary>这台设备手动标了哪几路为灯具；没有标注返回空数组（0 = 整台开关）。</summary>
    public static IReadOnlyList<int> GetLightMarks(string did)
        => !string.IsNullOrEmpty(did) && _lightMarks.TryGetValue(did, out var found)
            ? found
            : Array.Empty<int>();

    /// <summary>记下这台设备的灯具标注；传空 = 取消全部标注。</summary>
    public static void SetLightMarks(string did, IEnumerable<int> siids)
    {
        if (string.IsNullOrWhiteSpace(did)) return;
        var value = siids.Where(s => s >= 0).Distinct().OrderBy(s => s).ToArray();
        if (value.Length == 0)
        {
            if (_lightMarks.Remove(did)) Save();
            return;
        }
        if (_lightMarks.TryGetValue(did, out var old) && old.SequenceEqual(value)) return;
        _lightMarks[did] = value;
        Save();
    }

    /// <summary>这台窗帘满程开合的动画时长（秒）；没设过返回默认 6 秒。</summary>
    public static double GetCurtainTravelSeconds(string did)
        => !string.IsNullOrEmpty(did) && _curtainTravel.TryGetValue(did, out var found)
            ? found
            : DefaultCurtainTravelSeconds;

    /// <summary>记下这台窗帘的满程动画时长；写默认值等于清掉这条记录。</summary>
    public static void SetCurtainTravelSeconds(string did, double seconds)
    {
        if (string.IsNullOrWhiteSpace(did)) return;
        var value = NormalizeCurtainTravel(seconds);
        if (Math.Abs(value - DefaultCurtainTravelSeconds) < 0.01)
        {
            if (_curtainTravel.Remove(did)) Save();
            return;
        }
        if (_curtainTravel.TryGetValue(did, out var old) && Math.Abs(old - value) < 0.01) return;
        _curtainTravel[did] = value;
        Save();
    }

    /// <summary>动画时长收成 2–20 秒、0.5 秒一档；配置里写坏的值也走这里兜底。</summary>
    private static double NormalizeCurtainTravel(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return DefaultCurtainTravelSeconds;
        return Math.Round(Math.Clamp(seconds, 2.0, 20.0) * 2) / 2;
    }

    /// <summary>这台设备在本机偏好里有没有留下记录（名字、房间、灯光范围、摄像头设置等）。</summary>
    public static bool HasDeviceReferences(string did)
    {
        if (string.IsNullOrEmpty(did)) return false;
        return _deviceNames.ContainsKey(did)
               || _roomOverrides.ContainsKey(did)
               || _lightRanges.ContainsKey(did)
               || _lightMarks.ContainsKey(did)
               || _curtainTravel.ContainsKey(did)
               || _cameraPtz.ContainsKey(did)
               || _cameraZoom.ContainsKey(did)
               || _cameraWallMuted.ContainsKey(did)
               || _cameraWallStopped.ContainsKey(did)
               || _desktopCameraSoundOn.ContainsKey(did)
               || _cameraDualLens.ContainsKey(did)
               || _cameraWallSplit.ContainsKey(did)
               || _cameraLens.ContainsKey(did)
               || _switchSplit.ContainsKey(did)
               || _channelNames.ContainsKey(did)
               || _channelRooms.ContainsKey(did)
               || _channelBinds.ContainsKey(did)
               || _hubIps.ContainsKey(did)
               || HiddenDids.Contains(did, StringComparer.Ordinal)
               || DeletedDids.Contains(did, StringComparer.Ordinal)
               || string.Equals(DefaultSpeakerDid, did, StringComparison.Ordinal)
               || string.Equals(DesktopAcDid, did, StringComparison.Ordinal)
               || string.Equals(CameraDid, did, StringComparison.Ordinal)
               || _roomDeviceOrder.Values.Any(list => list.Contains(did, StringComparer.Ordinal))
               || _cardMetrics.Values.Any(list => list.Contains(did, StringComparer.Ordinal))
               || _trendSources.Values.Any(value => string.Equals(value, did, StringComparison.Ordinal));
    }

    /// <summary>本机偏好里出现过的所有设备 did（用来给「替换设备」的旧设备候选兜底）。</summary>
    public static IReadOnlyCollection<string> ReferencedDeviceDids()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _deviceNames.Keys) set.Add(key);
        foreach (var key in _roomOverrides.Keys) set.Add(key);
        foreach (var key in _lightRanges.Keys) set.Add(key);
        foreach (var key in _lightMarks.Keys) set.Add(key);
        foreach (var key in _curtainTravel.Keys) set.Add(key);
        foreach (var key in _cameraPtz.Keys) set.Add(key);
        foreach (var key in _cameraZoom.Keys) set.Add(key);
        foreach (var key in _cameraWallMuted.Keys) set.Add(key);
        foreach (var key in _cameraWallStopped.Keys) set.Add(key);
        foreach (var key in _desktopCameraSoundOn.Keys) set.Add(key);
        foreach (var key in _cameraDualLens.Keys) set.Add(key);
        foreach (var key in _cameraWallSplit.Keys) set.Add(key);
        foreach (var key in _cameraLens.Keys) set.Add(key);
        foreach (var key in _switchSplit.Keys) set.Add(key);
        foreach (var key in _channelNames.Keys) set.Add(key);
        foreach (var key in _channelRooms.Keys) set.Add(key);
        foreach (var key in _channelBinds.Keys) set.Add(key);
        foreach (var key in _hubIps.Keys) set.Add(key);
        foreach (var did in HiddenDids) set.Add(did);
        foreach (var did in DeletedDids) set.Add(did);
        if (!string.IsNullOrEmpty(DefaultSpeakerDid)) set.Add(DefaultSpeakerDid);
        if (!string.IsNullOrEmpty(DesktopAcDid)) set.Add(DesktopAcDid);
        if (!string.IsNullOrEmpty(CameraDid)) set.Add(CameraDid);
        foreach (var list in _roomDeviceOrder.Values)
            foreach (var did in list) set.Add(did);
        foreach (var list in _cardMetrics.Values)
            foreach (var did in list) set.Add(did);
        foreach (var did in _trendSources.Values)
            if (!string.IsNullOrEmpty(did)) set.Add(did);
        return set;
    }

    /// <summary>
    /// 把本机偏好里指向旧设备 did 的记录全部挪到新设备上。
    /// <paramref name="includeSubChannelPrefs"/> 只在同型号时为 true：子通道名称 / 绑定、开关拆分
    /// 这些东西跟具体的 siid 走，跨型号搬过去只会错位。
    /// </summary>
    public static void ReplaceDevice(string oldDid, string newDid, bool includeSubChannelPrefs)
    {
        if (string.IsNullOrEmpty(oldDid) || string.IsNullOrEmpty(newDid)) return;

        RenameKey(_deviceNames, oldDid, newDid);
        RenameKey(_roomOverrides, oldDid, newDid);
        RenameKey(_cameraPtz, oldDid, newDid);
        RenameKey(_cameraZoom, oldDid, newDid);
        RenameKey(_cameraWallMuted, oldDid, newDid);
        RenameKey(_cameraWallStopped, oldDid, newDid);
        RenameKey(_desktopCameraSoundOn, oldDid, newDid);
        RenameKey(_cameraDualLens, oldDid, newDid);
        RenameKey(_cameraWallSplit, oldDid, newDid);
        RenameKey(_cameraLens, oldDid, newDid);
        RenameKey(_hubIps, oldDid, newDid);

        if (includeSubChannelPrefs)
        {
            RenameKey(_lightRanges, oldDid, newDid);
            RenameKey(_lightMarks, oldDid, newDid);
            RenameKey(_curtainTravel, oldDid, newDid);
            RenameKey(_switchSplit, oldDid, newDid);
            RenameKey(_channelNames, oldDid, newDid);
            RenameKey(_channelRooms, oldDid, newDid);
            RenameKey(_channelBinds, oldDid, newDid);
        }

        if (string.Equals(DefaultSpeakerDid, oldDid, StringComparison.Ordinal)) DefaultSpeakerDid = newDid;
        if (string.Equals(DesktopAcDid, oldDid, StringComparison.Ordinal)) DesktopAcDid = newDid;
        if (string.Equals(CameraDid, oldDid, StringComparison.Ordinal)) CameraDid = newDid;

        if (HiddenDids.Contains(oldDid, StringComparer.Ordinal))
            HiddenDids = HiddenDids.Select(d => string.Equals(d, oldDid, StringComparison.Ordinal) ? newDid : d)
                                   .Distinct(StringComparer.Ordinal).ToArray();
        if (DeletedDids.Contains(oldDid, StringComparer.Ordinal))
            DeletedDids = DeletedDids.Select(d => string.Equals(d, oldDid, StringComparison.Ordinal) ? newDid : d)
                                     .Distinct(StringComparer.Ordinal).ToArray();

        foreach (var key in _roomDeviceOrder.Keys.ToList())
            _roomDeviceOrder[key] = ReplaceInArray(_roomDeviceOrder[key], oldDid, newDid);
        foreach (var key in _cardMetrics.Keys.ToList())
            _cardMetrics[key] = ReplaceInArray(_cardMetrics[key], oldDid, newDid);
        foreach (var key in _trendSources.Keys.ToList())
            if (string.Equals(_trendSources[key], oldDid, StringComparison.Ordinal))
                _trendSources[key] = newDid;

        Save();
    }

    private static void RenameKey<T>(Dictionary<string, T> map, string oldDid, string newDid)
    {
        if (!map.TryGetValue(oldDid, out var value)) return;
        map.Remove(oldDid);
        map[newDid] = value;
    }

    private static string[] ReplaceInArray(string[] source, string oldDid, string newDid)
        => source.Select(d => string.Equals(d, oldDid, StringComparison.Ordinal) ? newDid : d)
                 .Distinct(StringComparer.Ordinal)
                 .ToArray();

    private static void Save()
    {
        var payload = JsonSerializer.Serialize(new
        {
            autoStart = AutoStart,
            closeToTray = CloseToTray,
            showTrayQuick = ShowTrayQuick,
            trayQuickTwoColumn = TrayQuickTwoColumn,
            trayLeftClickAction = TrayLeftClickActionKey,
            trayLeftDoubleClickAction = TrayLeftDoubleClickActionKey,
            trayRightClickAction = TrayRightClickActionKey,
            showOnAutostart = ShowOnAutostart,
            defaultSpeakerDid = DefaultSpeakerDid,
            voiceReplyMode = VoiceReplyModeKey,
            desktopAcDid = DesktopAcDid,
            cameraDid = CameraDid,
            cardShadow = CardShadow,
            useGpu = UseGpu,
            doubleClickDesktopToggles = DoubleClickDesktopToggles,
            desktopToggleHotkey = DesktopToggleHotkey,
            hoverExpand = HoverExpandEnabled,
            desktopCardDetailsAlways = DesktopCardDetailsAlways,
            developerMode = DeveloperMode,
            arrangeScreenSig = ArrangeScreenSig,
            arrangeLeftToRight = ArrangeLeftToRight,
            hideSwitches = HideSwitches,
            thirdPartyEnabled = ThirdPartyEnabled,
            splitSwitchKeys = SplitSwitchKeys,
            switchSplit = _switchSplit,
            channelNames = _channelNames,
            channelRooms = _channelRooms,
            channelBinds = _channelBinds,
            homeId = HomeId,
            hiddenDids = HiddenDids,
            deletedDids = DeletedDids,
            hiddenRoomScenes = _hiddenRoomScenes.ToArray(),
            roomOrder = RoomOrder,
            automationGroupByRoom = AutomationGroupByRoom,
            floorPlanPlan = FloorPlanPlan,
            floorPlanShowDevices = FloorPlanShowDevices,
            floorPlanShowLabels = FloorPlanShowLabels,
            floorPlanShowDoors = FloorPlanShowDoors,
            floorPlanLock25D = FloorPlanLock25D,
            floorPlanAutoTheme = FloorPlanAutoTheme,
            floorPlanCeiling = FloorPlanCeiling,
            floorPlanEditorShowGrid = FloorPlanEditorShowGrid,
            floorPlanEditorShowFurniture = FloorPlanEditorShowFurniture,
            floorPlanEditorShowDevices = FloorPlanEditorShowDevices,
            floorPlanEditorShowLabels = FloorPlanEditorShowLabels,
            floorPlanPlanHintDismissed = FloorPlanPlanHintDismissed,
            roomDeviceOrder = _roomDeviceOrder,
            sceneOrder = _sceneOrder,
            go2rtcBase = Go2rtcBase,
            cameraCaptureDir = CameraCaptureDir,
            cameraMuteOnOpen = CameraMuteOnOpen,
            cameraViewScope = CameraPrivacy.ToStoredValue(CameraLanOnly),
            cameraRouterTrusted = CameraRouterTrusted,
            timerRuntimeHintDismissed = TimerRuntimeHintDismissed,
            cameraEventAlerts = CameraEventAlerts,
            cameraAlertSound = CameraAlertSound,
            sensorAlerts = SensorAlerts,
            sensorAlertSound = SensorAlertSound,
            toastDismissSeconds = ToastDismissSeconds,
            toastDismissCustomSeconds = ToastDismissCustomSeconds,
            toastStackLimit = ToastStackLimit,
            toastPauseFullscreen = ToastPauseFullscreen,
            offlineReminderOnStart = OfflineReminderOnStart,
            offlineNotifiedDids = OfflineNotifiedDids,
            cameraAlertDismiss = CameraAlertDismiss,
            cameraAlertDismissCustomSeconds = CameraAlertDismissCustomSeconds,
            cameraAlertDids = CameraAlertDids,
            cameraAlertEventTypes = CameraAlertEventTypes,
            cameraAlertPollSeconds = CameraAlertPollSeconds,
            cameraAlertPauseFullscreen = CameraAlertPauseFullscreen,
            cameraAlertView = CameraAlertView,
            cameraAlertScreen = CameraAlertScreen,
            cameraAlertCorner = CameraAlertCorner,
            cameraAlertOffsetX = CameraAlertOffsetX,
            cameraAlertOffsetY = CameraAlertOffsetY,
            cameraAlertPosX = CameraAlertPosX,
            cameraAlertPosY = CameraAlertPosY,
            cameraAlertCardWidth = Math.Round(CameraAlertCardWidth, 2),
            hubIps = _hubIps,
            cameraPtz = _cameraPtz,
            cameraViewpoints = _cameraViewpoints,
            cameraZoom = _cameraZoom,
            cameraWallMuted = _cameraWallMuted,
            cameraWallStopped = _cameraWallStopped,
            desktopCameraSoundOn = _desktopCameraSoundOn,
            cameraWallOrder = _cameraWallOrder,
            cameraWallHidden = _cameraWallHidden,
            cameraDualLens = _cameraDualLens,
            cameraWallSplit = _cameraWallSplit,
            cameraLens = _cameraLens,
            cardMetrics = _cardMetrics,
            trendSources = _trendSources,
            utilitySelectedAccountId = UtilitySelectedAccountId,
            envTrendsOverlayMigrated = _envTrendsOverlayMigrated,
            trendCards = _trendCards,
            trendCardOrder = _trendCardOrder,
            dataBoardHidden = DataBoardHidden,
            dataBoardAllHomes = DataBoardAllHomes,
            cameraWallAllHomes = CameraWallAllHomes,
            cameraWallAllHomesDefaulted = _cameraWallAllHomesDefaulted,
            dataBoardRefreshMinutes = DataBoardRefreshMinutes,
            trendPreviewNoticeSeen = TrendPreviewNoticeSeen,
            pollIntervalSeconds = PollIntervalSeconds,
            backgroundPollIntervalSeconds = BackgroundPollIntervalSeconds,
            uiScale = UiScale,
            lightRanges = _lightRanges,
            roomOverrides = _roomOverrides,
            deviceNames = _deviceNames,
            lightMarks = _lightMarks,
            lightMarksSyncedWithMijia = LightMarksSyncedWithMijia,
            curtainTravel = _curtainTravel
        });
        // 写盘出 UI 线程；进程被强杀时可能丢最后一次偏好，可接受
        _ = Task.Run(() => JsonFile.TryWriteAllText(FilePath, payload));
    }
}

