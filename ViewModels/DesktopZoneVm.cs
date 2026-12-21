// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 桌面分区视图模型的公共部分：模型、位置/尺寸/折叠、外观画刷与危险操作二次确认。
/// 设备分区（<see cref="DesktopGroupVm"/>）与媒体分区（<see cref="DesktopMediaVm"/>）共用这一份，
/// 贴桌面窗的拖动、拉伸、磨砂重打都只认这里的成员，两种分区因此行为完全一致。
/// </summary>
public abstract partial class DesktopZoneVm : ObservableObject
{
    public MainViewModel Main { get; }

    public DesktopGroupModel Model { get; }

    /// <summary>「一键智能排序」的静息文案。</summary>
    private const string SmartSortText = "一键智能排序";

    /// <summary>
    /// 「一键智能排序」的确认文案：第一次点只换成这句，再点一次才真正动布局。
    /// 菜单是 SizeToContent，宽度由最长的那一项决定（「重置所有卡片大小」8 字）——
    /// 这句压到 7 字以内，进入确认态才不会把整块菜单撑宽。
    /// </summary>
    private const string SmartSortConfirmText = "确认重排布局？";

    [ObservableProperty] private string _name = "新分区";
    [ObservableProperty] private bool _collapsed;

    /// <summary>标题栏图钉：true 时这块分区脱离桌面层、浮在所有窗口之上。</summary>
    [ObservableProperty] private bool _isTopmost;

    /// <summary>锁定位置：锁上后不能拖动、不能拉边改尺寸，卡上只多一枚小锁当提示。</summary>
    [ObservableProperty] private bool _isLocked;

    /// <summary>重命名浮层是否正盖在名称上：为真时隐藏分区窗自己的名称文字，避免半透明浮层透出双重名称。</summary>
    [ObservableProperty] private bool _isRenaming;

    /// <summary>
    /// 内容区是否参与布局：折叠时先让 <see cref="ContentOpacity"/> 淡出（80ms），
    /// 淡完再收掉 —— 直接隐藏会让窗口高度先跳变，看起来像闪了一下。
    /// </summary>
    [ObservableProperty] private bool _contentVisible = true;

    [ObservableProperty] private double _width = DesktopGroupModel.DefaultWidth;
    [ObservableProperty] private IBrush _cardBrush = Brushes.Transparent;
    [ObservableProperty] private IBrush _borderBrush = Brushes.Transparent;
    [ObservableProperty] private IBrush _hoverBrush = Brushes.Transparent;

    /// <summary>危险操作按钮当前文案：第一次点只改文案，再点一次才真执行。</summary>
    [ObservableProperty] private string _dissolveLabel = "";

    /// <summary>「一键智能排序」当前文案：第一次点只改文案并把这一项标红，再点一次才真正重排。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAwaitingSmartSortConfirm))]
    private string _sortLabel = "";

    private IDisposable? _dissolveTimer;
    private IDisposable? _sortConfirmTimer;
    private IDisposable? _fadeTimer;

    protected DesktopZoneVm(MainViewModel main, DesktopGroupModel model)
    {
        Main = main;
        Model = model;
        _name = model.Name;
        _collapsed = model.Collapsed;
        _isTopmost = model.Topmost;
        _isLocked = model.Locked;
        _contentVisible = !model.Collapsed;
        // 构造器里不能调虚成员：DataCardVm 的 MaxWidthDip 依赖派生字段 _def，
        // 那时还没赋值，会直接 NRE。这里只做「配置坏了就收敛」——配置里没写宽度、或宽度越出
        // 所有组件共用的那一圈（空气小卡 150 ~ 分区 800），才把模型拉回合法值；
        // 配置里本来就是有效宽度（例如空气小卡的 162）一个字都不改，
        // 具体到各自那一档的上下限，由派生类拿到自己的定义后再夹一次（数据卡就是这么做的）。
        var raw = model.Width > 0 ? model.Width : DesktopGroupModel.DefaultWidth;
        _width = Math.Clamp(raw, DesktopCardSize.CompactMinWidth, DesktopGroupModel.MaxWidth);
        // 只有真的越界才写回模型，不触发 Save：下一轮落盘自然收敛。
        if (Math.Abs(model.Width - raw) > 0.5) model.Width = _width;
        _dissolveLabel = DangerText;
        _sortLabel = SmartSortText;
    }

    /// <summary>宽度下限（DIP）：分区 260（宫格最少一列的位置），空气小卡 150（由派生类覆盖）。</summary>
    protected virtual double MinWidthDip => DesktopGroupModel.MinWidth;

    /// <summary>宽度上限（DIP）：分区 800（两列大卡并排），数据卡由派生类覆盖。</summary>
    protected virtual double MaxWidthDip => DesktopGroupModel.MaxWidth;

    /// <summary>默认宽度（DIP）：右键菜单「恢复默认大小」回到的这一档。</summary>
    public virtual double DefaultWidthDip => DesktopGroupModel.DefaultWidth;

    /// <summary>
    /// 默认高度（DIP）：0 = 由内容撑高。设备 / 媒体 / 空调 / 监控分区都是这个语义
    /// （用户四角拉过才会在模型里留一个定高）；数据卡另按指标档位覆盖。
    /// </summary>
    public virtual double DefaultHeightDip => 0;

    /// <summary>是否接受用户定高：监控卡画面固定 16:9，高度永远由宽度推出来。</summary>
    public virtual bool AcceptsCustomHeight => !IsCamera;

    /// <summary>
    /// 尺寸是否已经不是默认档：右键菜单里的「恢复默认大小」始终列着，
    /// 只有真的拖过把手 / 四个角（或用了「切换大小」）才点亮，没改过就是禁用态。
    /// 锁定的组件不能改尺寸，这一项也一并灰掉。
    /// </summary>
    public virtual bool HasCustomSize
        => !IsLocked
           && (Math.Abs(Width - DefaultWidthDip) > 0.5
               || (AcceptsCustomHeight && Model.Height > 1
                   && (!IsLights || Math.Abs(Model.Height - DesktopCardSize.LightsDefaultHeight) > 0.5)));

    /// <summary>
    /// 桌面上是否还有（任何一块）组件不是默认尺寸：右键菜单「重置所有卡片大小」的启用条件。
    /// 全都本来就默认时这一项也照旧列着，只是灰着点不动。
    /// </summary>
    public bool HasAnyCustomSize => DesktopHost.AnyCustomSize;

    /// <summary>
    /// 桌面上至少有两块组件、且没有组件锁住时，「一键智能排序」才可点：
    /// 只有一块时排了也不会动；有锁定的组件则整组布局已经钉住，排序会先被拦下。
    /// 与 <see cref="HasAnyCustomSize"/> 一样，菜单打开时读一次即可。
    /// </summary>
    public bool CanSmartSort => DesktopHost.SortableCount > 1 && !DesktopHost.AnyLocked;

    /// <summary>这块分区是不是媒体（音响播放）分区。</summary>
    public bool IsMedia => Model.IsMedia;

    /// <summary>这块分区是不是数据卡（单指标卡窗，独立卡面）。</summary>
    public bool IsData => Model.IsData;

    /// <summary>这块分区是不是监控画面（摄像头实时画面卡，没有标题栏）。</summary>
    public bool IsCamera => Model.IsCamera;

    /// <summary>单卡锁定菜单项文案：按当前状态在「锁定 / 解锁此卡片」间切换。</summary>
    public string LockLabel => IsLocked ? "解锁此卡片" : "锁定此卡片";

    /// <summary>分区菜单里的置顶项文案：置顶后点它放回桌面层。</summary>
    public string TopmostLabel => IsTopmost ? "取消置顶" : "置顶窗口";

    // ===== 监控卡专属菜单项（只有 DesktopCameraVm 覆盖；其它分区的菜单不显示这些项） =====

    /// <summary>对讲菜单项文案；空串 = 这台不支持对讲，不显示。</summary>
    public virtual string CameraTalkActionText => "";

    /// <summary>对讲菜单项是否可点（画面在播、对讲通路就绪才可点）。</summary>
    public virtual bool CameraTalkEnabled => false;

    /// <summary>云台方向键菜单项文案；非摄像头为空串。</summary>
    public virtual string CameraPtzActionText => "";

    /// <summary>云台方向键是否打开（菜单行尾打勾）；非摄像头恒为 false。</summary>
    public virtual bool CameraPtzOn => false;

    /// <summary>双镜头切换键菜单项文案；非摄像头为空串。</summary>
    public virtual string CameraLensActionText => "";

    /// <summary>双镜头切换键是否打开（菜单行尾打勾）；非摄像头恒为 false。</summary>
    public virtual bool CameraLensOn => false;

    /// <summary>哪些桌面组件能展开：只有带折叠按钮的分区（设备分区、全屋灯光分区）才有「移入展开」开关。</summary>
    public bool CanHoverExpand => ShowCollapse;

    /// <summary>桌面组件菜单里的「移入展开」开关状态：打开时菜单行尾打勾。</summary>
    public bool HoverExpandOn => Main.HoverExpand;

    /// <summary>菜单里的「移入展开」快捷开关：切换全局「移入自动展开」。</summary>
    [RelayCommand]
    private void ToggleHoverExpand() => Main.HoverExpand = !Main.HoverExpand;

    /// <summary>改名浮层覆盖的这块标题区（名称文字 + 设备数徽标）透明度：浮层盖上来时置 0（保留占位不回流），半透明浮层就不会透出双重名称。</summary>
    public double TitleOpacity => IsRenaming ? 0 : 1;

    partial void OnIsRenamingChanged(bool value) => OnPropertyChanged(nameof(TitleOpacity));

    /// <summary>标题栏右侧的计数徽标：媒体分区没有「几台设备」可数，不显示。</summary>
    public virtual bool ShowCount => false;

    public virtual string CountText => "";

    /// <summary>危险操作的原始文案（设备分区=解散分区，媒体分区=关闭媒体分区）。</summary>
    protected abstract string DangerText { get; }

    /// <summary>第一次点击后的确认文案。</summary>
    protected abstract string DangerConfirmText { get; }

    /// <summary>危险操作是否已进入「再点一次确认」态：菜单据此决定是留着还是关掉。</summary>
    public bool IsAwaitingDangerConfirm => DissolveLabel == DangerConfirmText;

    /// <summary>一键智能排序是否已进入「再点一次确认」态：菜单据此决定是留着还是关掉，并把这一项标成危险色。</summary>
    public bool IsAwaitingSmartSortConfirm => SortLabel == SmartSortConfirmText;

    /// <summary>内容透明度：展开 1、折叠 0。折叠时内容已被裁掉，纯做淡出。</summary>
    public double ContentOpacity => Collapsed ? 0 : 1;

    /// <summary>
    /// 上下两条边的高度热区是否显示：折叠时只剩一条标题栏、拖高度没有意义；
    /// 监控卡的高度由 16:9 画面按宽度推出来，不接受手拉，所以也不显示；锁定后同样不显示。
    /// </summary>
    public bool ShowHeightGrips => !Collapsed && AcceptsCustomHeight && !IsLocked;

    /// <summary>左右缘与四角宽度热区是否显示：锁定时整圈都不露，免得给出「还能拉」的错觉。</summary>
    public bool CanResize => !Collapsed && !IsLocked;

    /// <summary>菜单里的批量锁定项是否可用：桌面上有组件才可点。</summary>
    public bool CanBulkLock => DesktopHost.GroupList.Count > 0;

    /// <summary>
    /// 批量锁定的方向：锁着的比没锁的多才给「全部解锁」，否则给「全部锁定」。
    /// 一样多时按「锁定」算，先把桌面钉住更稳妥。
    /// </summary>
    public bool ShouldUnlockAll
    {
        get
        {
            var total = DesktopHost.GroupList.Count;
            var locked = DesktopHost.GroupList.Count(g => g.IsLocked);
            return locked > total - locked;
        }
    }

    /// <summary>批量锁定菜单项文案：按哪边多自动切换，只留一项。</summary>
    public string BulkLockLabel => ShouldUnlockAll ? "全部解锁" : "全部锁定";

    /// <summary>折叠箭头角度：折叠时朝下（点了会展开），展开时旋 180° 朝上。</summary>
    public double CollapseArrowAngle => Collapsed ? 0 : 180;

    /// <summary>没有可用内容时的提示文案；与 <see cref="IsEmpty"/> 同时生效。</summary>
    public abstract string EmptyHint { get; }

    public abstract bool IsEmpty { get; }

    /// <summary>这块分区是不是空调分区（决定标题栏隐藏、内容面板类型与默认宽高）。</summary>
    public virtual bool IsAc => false;

    /// <summary>这块分区是不是全屋灯光分区（有标题栏，但没有「＋ 添加设备」按钮）。</summary>
    public bool IsLights => Model.IsLights;

    /// <summary>是否设备分区（标题栏「＋」按钮只在这里出现）。</summary>
    public bool IsDevice => !IsData && !IsMedia && !IsAc && !IsCamera && !IsLights;

    /// <summary>标题栏是否带折叠按钮：设备分区与全屋灯光分区都有标题栏可以折叠。</summary>
    public bool ShowCollapse => IsDevice || IsLights;

    /// <summary>是否允许重命名：只有设备分区可以；全屋灯光 / 媒体 / 空调 / 监控都是固定用途的分区，不能改名。</summary>
    public bool CanRename => IsDevice;

    /// <summary>标题栏「全开 / 全关」按钮是否可用（目前只有全屋灯光分区有）。</summary>
    public virtual bool CanTurnAllOn => false;

    public virtual bool CanTurnAllOff => false;

    public virtual string TurnAllOnTip => "";

    public virtual string TurnAllOffTip => "";

    partial void OnCollapsedChanged(bool value)
    {
        Model.Collapsed = value;
        OnPropertyChanged(nameof(ContentOpacity));
        OnPropertyChanged(nameof(CollapseArrowAngle));
        // 折叠 / 展开时上下两条高度热区、四角热区一起换显隐
        OnPropertyChanged(nameof(ShowHeightGrips));
        OnPropertyChanged(nameof(CanResize));
        DesktopHost.Save();

        _fadeTimer?.Dispose();
        if (value)
        {
            // 折叠：先淡出，淡完再收起内容（窗口随后收紧到标题栏高度）
            _fadeTimer = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                _fadeTimer = null;
                ContentVisible = false;
            }, TimeSpan.FromMilliseconds(90));
        }
        else
        {
            // 展开：内容立刻回来，由 Opacity 过渡做淡入
            ContentVisible = true;
            // 展开即对齐一次真实状态，避免看到最多 30 秒前的旧读数（含温湿度）
            Main.RequestZoneRefresh(includeMetrics: true);
        }
    }

    /// <summary>
    /// 鼠标移入分区（视图层转发进来）：只在展开状态下补一拍状态。
    /// 折叠的分区只剩标题栏、看不到设备，没必要为它发请求。
    /// </summary>
    public void OnPointerEnteredZone()
    {
        if (Collapsed) return;
        Main.RequestZoneRefresh(includeMetrics: false);
    }

    partial void OnNameChanged(string value)
    {
        Model.Name = value;
        DesktopHost.Save();
    }

    partial void OnWidthChanged(double value)
    {
        Model.Width = value;
        // 数据卡拖右下角缩放时每帧都会走这里：落盘留给卡窗松手后统一做，
        // 否则一次拖动会把 desktop.json 连写几十遍。
        if (!Model.IsData) DesktopHost.Save();
    }

    partial void OnIsTopmostChanged(bool value)
    {
        Model.Topmost = value;
        OnPropertyChanged(nameof(TopmostLabel));
        DesktopHost.Save();
    }

    partial void OnIsLockedChanged(bool value)
    {
        Model.Locked = value;
        OnPropertyChanged(nameof(LockLabel));
        OnPropertyChanged(nameof(HasCustomSize));
        OnPropertyChanged(nameof(ShowHeightGrips));
        OnPropertyChanged(nameof(CanResize));
        DesktopHost.Save();
    }

    /// <summary>
    /// 外观（主题 / 背景色 / 透明度 / 毛玻璃）变更后重算画刷。
    /// 子类若还有依赖设备的显示内容，在这里一并重算。
    /// </summary>
    public virtual void RefreshAppearance()
    {
        var look = DesktopHost.Look;
        CardBrush = DesktopPalette.CardBrush(look);
        BorderBrush = new SolidColorBrush(DesktopPalette.CardBorderColor(look));
        HoverBrush = DesktopPalette.HoverBrush(look);
    }

    /// <summary>设备列表换代（切家庭 / 刷新 / 缓存上屏）后重绑内容，由 DesktopHost 统一广播。</summary>
    public virtual void LoadDevices() { }

    [RelayCommand]
    protected void ToggleCollapse() => Collapsed = !Collapsed;

    [RelayCommand]
    private void OpenAppearance() => DesktopHost.OpenAppearance();

    [RelayCommand]
    private void Rename() => DesktopHost.RequestRename(this);

    /// <summary>一键智能排序：首次点击只进入确认态（3 秒后自动撤回），再点才真正改动布局。</summary>
    [RelayCommand]
    private void SmartSort()
    {
        if (SortLabel != SmartSortText)
        {
            _sortConfirmTimer?.Dispose();
            _sortConfirmTimer = null;
            SortLabel = SmartSortText;
            DesktopHost.SmartSort(this);
            return;
        }

        SortLabel = SmartSortConfirmText;
        _sortConfirmTimer?.Dispose();
        _sortConfirmTimer = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            _sortConfirmTimer = null;
            SortLabel = SmartSortText;
        }, TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// 菜单收起时把「一键智能排序」退回静息文案：点了第一下却没点第二下就关掉菜单，
    /// 下次打开必须还是「一键智能排序」（不是红字的确认态），否则看着像上一轮的提醒一直挂着。
    /// 撤回计时也一并停掉。
    /// </summary>
    public void ResetSortConfirm()
    {
        _sortConfirmTimer?.Dispose();
        _sortConfirmTimer = null;
        SortLabel = SmartSortText;
    }

    /// <summary>
    /// 菜单里的批量锁定：锁着的多就全部解锁，否则全部锁定。
    /// 一个入口按当前分布切换，菜单不会同时摆两条互相相反的项。
    /// </summary>
    [RelayCommand]
    private void BulkLock() => DesktopHost.SetAllLocked(!ShouldUnlockAll);

    /// <summary>菜单里的单卡锁定：只锁 / 解锁这一块组件，不动桌面上其它组件。</summary>
    [RelayCommand]
    private void ToggleLock() => DesktopHost.ToggleLock(this);

    /// <summary>菜单里的置顶：浮到所有窗口之上 / 放回桌面层。</summary>
    [RelayCommand]
    private void ToggleTopmost() => IsTopmost = !IsTopmost;

    /// <summary>危险操作：首次点击只进入确认态（3 秒后自动撤回），再点才真正移除。</summary>
    [RelayCommand]
    private void Dissolve()
    {
        if (DissolveLabel != DangerText)
        {
            _dissolveTimer?.Dispose();
            _dissolveTimer = null;
            RemoveZone();
            return;
        }

        DissolveLabel = DangerConfirmText;
        _dissolveTimer?.Dispose();
        _dissolveTimer = Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            _dissolveTimer = null;
            DissolveLabel = DangerText;
        }, TimeSpan.FromSeconds(3));
    }

    /// <summary>确认之后到底做什么：解散分区或关闭媒体分区。</summary>
    protected abstract void RemoveZone();

    /// <summary>打开分区菜单（外观设置 / 重命名 / 关闭分区）；由面板把触发控件的屏幕矩形传进来。</summary>
    public void OpenMenu(PixelRect anchor) => DesktopHost.OpenGroupMenu(this, anchor);
}
