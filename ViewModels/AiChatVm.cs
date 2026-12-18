// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Speech;

namespace MiHomeHub.ViewModels;

/// <summary>空态里的一枚建议问法。</summary>
public sealed record AiSuggestion(string Text);

/// <summary>
/// 回答末尾挂的一枚快捷动作。默认把一句自然语言指令塞进输入框再发送；
/// <see cref="Run"/> 有值时当场执行，不再绕一圈模型（建完场景的「执行一次」走这条）。
/// </summary>
public sealed partial class AiActionChip : ObservableObject
{
    public AiActionChip(string text, string command)
    {
        Text = text;
        Command = command;
    }

    public AiActionChip(string text, Func<Task> run)
    {
        Text = text;
        Command = "";
        Run = run;
    }

    [ObservableProperty] private string _text;

    public string Command { get; }

    /// <summary>直接执行的动作；点过就置空，连点不会重复下发。</summary>
    public Func<Task>? Run { get; set; }
}


/// <summary>勾选卡里的一行候选设备：点一下勾上 / 取消，单选模式由气泡自动互斥。</summary>
public sealed partial class AiPickOption : ObservableObject
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public string Detail { get; init; } = "";

    [ObservableProperty] private bool _isSelected;

    /// <summary>勾选状态变了，让气泡重算「确定」按钮能不能点。</summary>
    public Action? Changed;

    partial void OnIsSelectedChanged(bool value) => Changed?.Invoke();
}

/// <summary>记录列表的一行：一段存档对话的摘要，归档与删除都作用在它背后的那份记录上。</summary>
public sealed partial class AiSessionItem : ObservableObject
{
    public AiSessionItem(AiStoredSession session, string? groupLabel, bool showDate)
    {
        Session = session;
        Title = string.IsNullOrWhiteSpace(session.Title) ? "未命名对话" : session.Title;
        GroupLabel = groupLabel ?? "";
        var count = session.Messages.Count(m => m.Kind == "user");
        Meta = showDate
            ? $"{session.UpdatedAt:MM-dd HH:mm} · {count} 个问题"
            : $"{session.UpdatedAt:HH:mm} · {count} 个问题";
    }

    public AiStoredSession Session { get; }

    public string Title { get; }

    public string Meta { get; }

    /// <summary>同一天只在第一行写一次日期标题，后续行留空。</summary>
    public string GroupLabel { get; }

    public bool HasGroup => GroupLabel.Length > 0;

    public bool IsArchived => Session.Archived;

    /// <summary>删除的二次确认态：第一次点只亮确认条，再点才真删。</summary>
    [ObservableProperty] private bool _isConfirmingDelete;
}

/// <summary>用户发出去的一张图：给模型的那份 + 界面上的缩略图。</summary>
public sealed class AiAttachment
{
    public AiAttachment(AiImage image, Bitmap preview, string name)
    {
        Image = image;
        Preview = preview;
        Name = name;
    }

    public AiImage Image { get; }

    public Bitmap Preview { get; }

    public string Name { get; }
}

/// <summary>对话里的一行气泡：用户、助手、工具调用记录或错误提示。</summary>
public partial class AiBubble : ObservableObject
{
    public required string Kind { get; init; }

    [ObservableProperty] private string _text = "";

    /// <summary>用户这一轮带的图；其它气泡为空。</summary>
    public IReadOnlyList<AiAttachment> Images { get; init; } = [];

    public bool HasImages => Images.Count > 0;

    /// <summary>回答末尾挂的快捷动作（如「关闭全部」）；没有可操作设备时为空。</summary>
    [ObservableProperty] private IReadOnlyList<AiActionChip> _actions = [];

    public bool HasActions => Actions.Count > 0;

    partial void OnActionsChanged(IReadOnlyList<AiActionChip> value) => OnPropertyChanged(nameof(HasActions));

    public bool IsUser => Kind == "user";
    public bool IsAssistant => Kind == "assistant";
    public bool IsTool => Kind == "tool";
    public bool IsError => Kind == "error";

    /// <summary>写操作的确认卡：列出将要执行的几项，等用户点确认。</summary>
    public bool IsConfirm => Kind == "confirm";

    /// <summary>选择卡：让用户勾选要控制的灯 / 设备，选完才继续。</summary>
    public bool IsPick => Kind == "pick";

    /// <summary>助手一侧的气泡、确认卡与选择卡都挂 AI 头像。</summary>
    public bool FromAssistant => Kind is "assistant" or "confirm" or "pick";

    /// <summary>确认卡主按钮的字：新建场景 / 自动化时写「创建」，改已有写「保存」，其余写「执行」。</summary>
    [ObservableProperty] private string _confirmLabel = "执行";

    public bool ShowPickButtons => IsPick && IsPending;

    /// <summary>选择卡的候选列表。</summary>
    [ObservableProperty] private IReadOnlyList<AiPickOption> _pickOptions = [];

    public bool HasPickOptions => PickOptions.Count > 0;

    /// <summary>是否允许多选（false 时勾一个会自动取消其它）。</summary>
    [ObservableProperty] private bool _pickMulti = true;

    /// <summary>至少勾中一项，主按钮才可点。</summary>
    public bool CanPickConfirm => PickOptions.Any(o => o.IsSelected);

    /// <summary>选择卡主按钮的字：多选时「下一步」，单选时「确定」。</summary>
    public string PickConfirmLabel => PickMulti ? "下一步" : "确定";

    /// <summary>勾选变化后通知界面刷新按钮可用状态。</summary>
    public void NotifyPickChanged() => OnPropertyChanged(nameof(CanPickConfirm));

    /// <summary>用户点「下一步 / 确定」或「取消」，视图模型据此继续这一轮。</summary>
    public event Action<bool>? PickDecided;

    [RelayCommand]
    private void ConfirmPick()
    {
        if (!IsPending || !CanPickConfirm) return;
        IsPending = false;
        PickDecided?.Invoke(true);
    }

    [RelayCommand]
    private void CancelPick()
    {
        if (!IsPending) return;
        IsPending = false;
        PickDecided?.Invoke(false);
    }

    partial void OnPickMultiChanged(bool value) => OnPropertyChanged(nameof(PickConfirmLabel));

    partial void OnPickOptionsChanged(IReadOnlyList<AiPickOption> value)
    {
        OnPropertyChanged(nameof(HasPickOptions));
        OnPropertyChanged(nameof(CanPickConfirm));
    }

    /// <summary>只有用户与助手的话给悬停操作；工具行、错误行、确认卡不给。</summary>
    public bool ShowQuickActions => IsUser || IsAssistant;

    /// <summary>还等着用户点：按钮只在待确认时露出来，点过就收起。</summary>
    [ObservableProperty] private bool _isPending;

    public bool ShowConfirmButtons => IsConfirm && IsPending;

    partial void OnIsPendingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowConfirmButtons));
        OnPropertyChanged(nameof(ShowPickButtons));
    }

    /// <summary>用户点了执行 / 取消，视图模型据此继续这一轮。</summary>
    public event Action<bool>? Decided;

    [RelayCommand]
    private void Confirm()
    {
        if (!IsPending) return;
        IsPending = false;
        Decided?.Invoke(true);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsPending) return;
        IsPending = false;
        Decided?.Invoke(false);
    }

    /// <summary>工具气泡的动作名，用来把连续同一种调用并成一行。</summary>
    public string ToolLabel { get; init; } = "";

    /// <summary>连续同一种工具调用了几次。</summary>
    public int ToolCount { get; private set; } = 1;

    /// <summary>这一串调用里有没有失败的。</summary>
    public bool ToolFailed { get; private set; }

    private string _detail = "";
    private bool _running;

    /// <summary>开始一次新的调用。</summary>
    public void StartTool(string detail)
    {
        ToolCount = 1;
        _detail = detail;
        _running = true;
        Render();
    }

    /// <summary>并入下一次同类调用。</summary>
    public void AddTool(string detail)
    {
        ToolCount++;
        _detail = detail;
        _running = true;
        Render();
    }

    public void FinishTool(bool ok)
    {
        _running = false;
        ToolFailed |= !ok;
        Render();
    }

    /// <summary>一行中文进度，不带任何 JSON 原文。</summary>
    private void Render()
    {
        if (ToolCount > 1)
        {
            Text = $"{ToolLabel} · {ToolCount} 次" + (ToolFailed ? "，有失败" : "");
            return;
        }

        var body = string.IsNullOrEmpty(_detail) ? ToolLabel : $"{ToolLabel} · {_detail}";
        if (ToolFailed) Text = $"{body} · 失败";
        else Text = _running ? $"正在{body}" : body;
    }
}

/// <summary>
/// AI 对话面板的视图模型：一问一答 + 工具调用循环。
/// <para>
/// 只做四件事：把设备清单压成提示词、跑「模型 → 工具 → 模型」的循环、
/// 写操作先弹一张确认卡再下发、把每步摊在界面上。
/// </para>
/// </summary>
public partial class AiChatVm : ObservableObject
{
    /// <summary>一轮提问最多跑几次工具，防止模型在工具之间来回打转（选设备卡会占一轮）。</summary>
    private const int MaxRounds = 7;

    private readonly List<AiTurn> _history = new();
    private Func<AiHomeSnapshot>? _snapshot;
    private Func<MijiaClient?>? _client;
    private Action<string>? _log;
    private Action? _openSettings;
    private Action? _openSpeechSettings;
    private Func<Task>? _refresh;
    private Func<MijiaDevice, CancellationToken, Task<(string? Path, string? Error)>>? _captureCamera;
    private CancellationTokenSource? _cts;

    /// <summary>流式正文的缓冲：读取线程只往这里塞，UI 线程按帧取一次，避免每个 token 都排一次版。</summary>
    private readonly StringBuilder _streamBuffer = new();
    private readonly object _streamLock = new();
    private AiBubble? _streamBubble;
    private bool _streamFlushQueued;

    /// <summary>流式正文有新增：窗口据此把正文贴到底。</summary>
    public event Action? Streamed;

    /// <summary>全部存档（含已归档），界面上按当前分栏过滤。</summary>
    private readonly List<AiStoredSession> _sessions = new();

    /// <summary>当前这段对话对应的存档 id；首次落盘时才生成。</summary>
    private string? _sessionId;

    public ObservableCollection<AiBubble> Messages { get; } = new();

    /// <summary>AI 一侧的虚拟头像（内嵌资源）。</summary>
    public Bitmap? AiAvatar { get; }

    /// <summary>用户头像：账号头像拿不到时退回首字占位。</summary>
    public Bitmap? UserAvatar { get; }

    public bool HasUserAvatar => UserAvatar is not null;

    public bool ShowUserInitial => UserAvatar is null;

    public string UserInitial => "我";

    public ObservableCollection<AiSuggestion> Suggestions { get; } =
    [
        new("帮家里做一次体检"),
        new("生成今天的家庭简报"),
        new("看看门口摄像头现在什么情况"),
        new("书房灯不亮帮我排查"),
        new("哪些设备离线了"),
        new("把客厅的灯关掉"),
    ];

    [ObservableProperty] private string _input = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isConfigured;
    [ObservableProperty] private bool _hasMessages;
    [ObservableProperty] private string _selectedModelKey = "";
    [ObservableProperty] private bool _isPinned = true;
    [ObservableProperty] private bool _isChatOpen = true;
    [ObservableProperty] private bool _isHistoryOpen;

    /// <summary>能力清单整页：说明 AI 能做什么、做不到什么，从标题栏或欢迎卡进入。</summary>
    [ObservableProperty] private bool _isCapabilityOpen;

    /// <summary>绘图页：和对话共用这一个窗口与标题栏，配置和画好的图都留在视图模型上。</summary>
    public AiDrawVm Draw { get; } = new();

    /// <summary>对话模型设置：就地一页，和绘图设置同一层浮层，不再跳主设置窗口。</summary>
    public AiChatConfigVm Config { get; } = new();

    /// <summary>true = 正文切到绘图页；false = 对话页。</summary>
    [ObservableProperty] private bool _isDrawMode;

    /// <summary>两个模型下拉各自什么时候露面：没配模型不占标题栏的位置，另一种模式下也让位。</summary>
    public bool ShowChatModelPicker => HasModels && !IsDrawMode;

    public bool ShowDrawModelPicker => IsDrawMode && Draw.ModelOptions.Count > 0;

    /// <summary>对话输入区只在「对话页 + 已配置」时露面，绘图页整块让位。</summary>
    public bool ShowChatComposer => !IsDrawMode && IsConfigured;

    /// <summary>底栏外框：对话与绘图共用一块，内部只换行布局。</summary>
    public bool ShowComposer => IsDrawMode || ShowChatComposer;

    /// <summary>整页浮层（记录页 / 绘图设置 / 对话模型设置）是否展开：共用一个 Overlay。</summary>
    public bool IsFullOverlayOpen => IsHistoryOpen || IsCapabilityOpen || Draw.IsConfigOpen || Config.IsConfigOpen;

    partial void OnIsDrawModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowChatModelPicker));
        OnPropertyChanged(nameof(ShowDrawModelPicker));
        OnPropertyChanged(nameof(ShowChatComposer));
        OnPropertyChanged(nameof(ShowComposer));
        OnPropertyChanged(nameof(HeaderSubtitle));
    }

    partial void OnIsHistoryOpenChanged(bool value) => OnPropertyChanged(nameof(IsFullOverlayOpen));

    partial void OnIsCapabilityOpenChanged(bool value) => OnPropertyChanged(nameof(IsFullOverlayOpen));

    /// <summary>能力清单：一组一墙胶囊，默认只露标题，点开才展开那条的说明。</summary>
    public IReadOnlyList<AiCapabilitySectionVm> CapabilityGroups { get; } =
        AiCapabilityGuide.Groups
            .Select(g => new AiCapabilitySectionVm(g.Title, g.Hint, g.Items))
            .ToList();

    public AiCapabilitySectionVm CapabilityLimits { get; } =
        new("它的上限（先看这一节）", "这些是程序里的硬约束，不是模型偶尔发挥不好", AiCapabilityGuide.Limits);

    public AiCapabilitySectionVm CapabilitySafety { get; } =
        new("安全与隐私", "控制权始终在你手里", AiCapabilityGuide.Safety);

    /// <summary>收起能力清单里所有展开的条目。</summary>
    private void CollapseCapabilities()
    {
        foreach (var group in CapabilityGroups) group.Collapse();
        CapabilityLimits.Collapse();
        CapabilitySafety.Collapse();
    }

    /// <summary>当前关了「允许控制设备」：能力清单顶部要提示只能读不能改。</summary>
    public bool IsControlOff => !AiConfigStore.AllowControl;

    /// <summary>面板收起就别继续占着麦克风。</summary>
    partial void OnIsChatOpenChanged(bool value)
    {
        if (!value) AbortDictation();
    }

    /// <summary>这一轮准备发出去、还没发出去的图。</summary>
    public ObservableCollection<AiAttachment> Attachments { get; } = new();

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>正在听：输入框里的文字会被识别结果实时替换。</summary>
    [ObservableProperty] private bool _isDictating;

    private VolcAsrSession? _dictation;

    /// <summary>开始听之前输入框里已有的字，识别结果接在它后面。</summary>
    private string _dictationBase = "";

    /// <summary>点麦克风：没在听就开始，在听就收尾。识别结果只填输入框，发不发由用户决定。</summary>
    [RelayCommand]
    private async Task ToggleDictationAsync()
    {
        if (_dictation is { IsRunning: true })
        {
            await StopDictationAsync();
            return;
        }

        // 语音没配：底部提示按需出现，点麦克风才冒出来，再点就让那行抖一下
        if (!SpeechReady)
        {
            ShowSpeechHint = true;
            HideSpeechHintLater();
            SpeechHintNudge?.Invoke();
            return;
        }

        await StartDictationAsync();
    }

    private async Task StartDictationAsync()
    {
        if (_dictation is not null) return;

        var session = new VolcAsrSession(SpeechConfigStore.Current);
        _dictationBase = (Input ?? "").Trim();
        session.PartialText += text => Dispatcher.UIThread.Post(() =>
            Input = _dictationBase.Length > 0 ? $"{_dictationBase} {text}" : text);
        session.Completed += text => Dispatcher.UIThread.Post(() => FinishDictation(session, text));
        session.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_dictation, session)) return;
            FinishDictation(session, null);
            AddBubble("error", message);
        });

        _dictation = session;
        try
        {
            await session.StartAsync();
            IsDictating = true;
        }
        catch (Exception ex)
        {
            _dictation = null;
            session.Dispose();
            AddBubble("error", ex is SpeechException ? ex.Message : $"语音输入起不来：{ex.Message}");
        }
    }

    private async Task StopDictationAsync()
    {
        var session = _dictation;
        if (session is null) return;
        await session.StopAsync();
    }

    private void FinishDictation(VolcAsrSession session, string? text)
    {
        if (!ReferenceEquals(_dictation, session)) return;

        _dictation = null;
        IsDictating = false;
        session.Dispose();

        if (!string.IsNullOrWhiteSpace(text))
            Input = _dictationBase.Length > 0 ? $"{_dictationBase} {text}" : text;
        else if (_dictationBase.Length == 0 && (Input ?? "").Trim().Length == 0)
            Input = "";
    }

    private void AbortDictation()
    {
        var session = _dictation;
        if (session is null) return;

        _dictation = null;
        IsDictating = false;
        session.Abort();
        session.Dispose();
    }

    /// <summary>当前模型收不收图：明显只吃文本的模型就不给发，免得白传一张再被拒。</summary>
    public bool CanAttachImage => AiVision.Supports(AiConfigStore.Current.Model);

    /// <summary>一次最多带几张，满了就把入口收起（模型收不收图不拦选图，换模型后还能直接发）。</summary>
    public bool CanAddImage => Attachments.Count < AiImageCodec.MaxImages;

    /// <summary>当前模型的名字，提示用。</summary>
    public string CurrentModelName => AiConfigStore.Current.Model ?? "";

    /// <summary>发图按钮上的说明。</summary>
    public string AttachHint => $"发一张图（PNG / JPG，最多 {AiImageCodec.MaxImages} 张）：摄像头画面、设备铭牌、报错截图都能问";

    /// <summary>语音识别有没有配好，面板底部据此给一行可点的引导。</summary>
    public bool SpeechReady => SpeechConfigStore.Current.IsConfigured;

    /// <summary>语音没配的提示：不常驻，点过麦克风才冒出来，也能手动关掉。</summary>
    [ObservableProperty] private bool _showSpeechHint;

    /// <summary>图选好了但当前模型不收图：提示换模型。</summary>
    public bool ShowVisionHint => Attachments.Count > 0 && !CanAttachImage;

    /// <summary>存图：解码、缩放到能发的大小，失败就往对话里说一句原因。</summary>
    public void AttachImage(string path)
    {
        if (Attachments.Count >= AiImageCodec.MaxImages)
        {
            AddBubble("error", $"一次最多发 {AiImageCodec.MaxImages} 张图");
            return;
        }

        try
        {
            var (image, preview) = AiImageCodec.Load(path);
            Attachments.Add(new AiAttachment(image, preview, Path.GetFileName(path)));
            OnAttachmentsChanged();
        }
        catch (AiImageException ex)
        {
            AddBubble("error", ex.Message);
        }
        catch (Exception ex)
        {
            AddBubble("error", $"图片没读进来：{ex.Message}");
        }
    }

    /// <summary>选图这一步就失败（对话框没开起来等），照实说一句。</summary>
    public void AttachImageFailed(string message) => AddBubble("error", message);

    /// <summary>
    /// 从别处带一句话直接问一轮（设备详情页点「问 AI」这类入口）：
    /// 切回对话页把问题发出去；没配模型就只打开配置页，不丢话也不发。
    /// </summary>
    public async Task AskTextAsync(string prompt)
    {
        if (!AiConfigStore.IsConfigured)
        {
            Config.OpenConfigCommand.Execute(null);
            return;
        }
        if (string.IsNullOrWhiteSpace(prompt)) return;

        IsDrawMode = false;
        CloseOverlays();
        if (IsBusy)
        {
            // 上一轮还没答完：只把问题放进输入框，不打断它
            Input = prompt;
            return;
        }

        Input = prompt;
        await SendAsync();
    }

    [RelayCommand]
    private void RemoveAttachment(AiAttachment? item)
    {
        if (item is null) return;
        Attachments.Remove(item);
        OnAttachmentsChanged();
    }

    [RelayCommand]
    private void ClearAttachments()
    {
        Attachments.Clear();
        OnAttachmentsChanged();
    }

    private void OnAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(ShowVisionHint));
    }

    /// <summary>记录面板看的是「归档」那一栏还是「最近」那一栏。</summary>
    [ObservableProperty] private bool _showArchived;

    partial void OnShowArchivedChanged(bool value) => RefreshHistory();

    /// <summary>当前分栏里要显示的记录。</summary>
    public ObservableCollection<AiSessionItem> HistoryItems { get; } = new();

    public bool HasHistory => HistoryItems.Count > 0;

    public string HistoryCountText => $"{HistoryItems.Count} 段";

    public string HistoryEmptyText => ShowArchived ? "归档箱是空的" : "还没有对话";

    public string HistoryEmptyHint => ShowArchived ? "归档的对话会出现在这里" : "聊过的内容会保存在这里";

    /// <summary>弹窗副标题：没配服务时写状态，配好了就让位给标题栏的模型下拉。</summary>
    /// <summary>标题下的补充说明；留空时返回 null，模板里那一行整行不占高（空串会撑出一行空白）。</summary>
    public string? HeaderSubtitle => IsDrawMode || HasModels ? null : string.IsNullOrWhiteSpace(StatusText) ? null : StatusText;

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HeaderSubtitle));

    /// <summary>配置好的「服务商 × 模型」，交给自绘下拉；Value 是 providerId|model。</summary>
    public ObservableCollection<OptionItem> ModelOptions { get; } = new();

    public bool HasModels => ModelOptions.Count > 0;

    private bool _syncingModel;

    partial void OnSelectedModelKeyChanged(string value)
    {
        if (_syncingModel || string.IsNullOrEmpty(value)) return;
        var sep = value.IndexOf('|', StringComparison.Ordinal);
        if (sep <= 0) return;
        AiConfigStore.SetActiveModel(value[..sep], value[(sep + 1)..]);
        RefreshStatus();
    }

    public event Action? CloseRequested;

    /// <summary>语音没配时又点了麦克风：不再刷一条红字，让底部那行提示抖一下。</summary>
    public event Action? SpeechHintNudge;

    /// <summary>模型不收图又要发：同样不再刷气泡，抖一下底部「换模型」那行。</summary>
    public event Action? VisionHintNudge;

    public AiChatVm()
    {
        AiAvatar = LoadAsset("avares://MiHomeHub/Assets/ai-avatar-256.png");
        UserAvatar = LoadUserAvatar();
        Messages.CollectionChanged += (_, _) =>
        {
            HasMessages = Messages.Count > 0;
            OnPropertyChanged(nameof(HasMessages));
        };

        // 绘图页的两个浮层状态要透到窗口：Overlay 只有一层，记录页与设置页共用
        Draw.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AiDrawVm.IsConfigOpen))
                OnPropertyChanged(nameof(IsFullOverlayOpen));
        };
        Draw.ModelOptions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowDrawModelPicker));

        Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AiChatConfigVm.IsConfigOpen))
                OnPropertyChanged(nameof(IsFullOverlayOpen));
        };
        Config.Saved += () =>
        {
            SyncModels();
            RefreshStatus();
        };

        _sessions.AddRange(AiChatStore.Load());
        RefreshHistory();
    }

    private static Bitmap? LoadAsset(string uri)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(uri));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用户名下发一张 avatar.png 进配置目录就用它，没有就退回「我」。</summary>
    private static Bitmap? LoadUserAvatar()
    {
        try
        {
            foreach (var name in new[] { "avatar.png", "avatar.jpg" })
            {
                var path = Path.Combine(AppPaths.ConfigDir, name);
                if (File.Exists(path)) return new Bitmap(path);
            }
        }
        catch
        {
            // 图坏了就当没有
        }

        return null;
    }

    /// <summary>打开面板时注入上下文；重复打开只更新委托，不丢当前会话。</summary>
    public void Attach(
        Func<AiHomeSnapshot> snapshot,
        Func<MijiaClient?> client,
        Action<string> log,
        Action openSettings,
        Func<Task>? refresh = null,
        Action? openSpeechSettings = null,
        Func<MijiaDevice, CancellationToken, Task<(string? Path, string? Error)>>? captureCamera = null)
    {
        _snapshot = snapshot;
        _client = client;
        _log = log;
        _openSettings = openSettings;
        _openSpeechSettings = openSpeechSettings ?? openSettings;
        _refresh = refresh;
        _captureCamera = captureCamera;
        // 其他实例可能刚改过配置，打开面板前先读一遍磁盘
        AiConfigStore.RefreshFromDisk();
        SpeechConfigStore.RefreshFromDisk();
        Draw.Reload();
        RefreshStatus();
    }

    /// <summary>窗口收起前调一次，别把最后一段回答落下。</summary>
    public void PersistNow() => PersistSession();

    /// <summary>设置关掉时重读一遍配置：Key、模型、语音凭证都可能刚改过。</summary>
    public void RefreshStatusFromDisk()
    {
        AiConfigStore.RefreshFromDisk();
        SpeechConfigStore.RefreshFromDisk();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var config = AiConfigStore.Current;
        IsConfigured = AiConfigStore.IsConfigured;
        OnPropertyChanged(nameof(ShowChatComposer));
        OnPropertyChanged(nameof(ShowComposer));
        SyncModels();
        OnPropertyChanged(nameof(CanAttachImage));
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(CurrentModelName));
        OnPropertyChanged(nameof(AttachHint));
        if (SpeechReady) ShowSpeechHint = false;
        OnPropertyChanged(nameof(SpeechReady));
        OnPropertyChanged(nameof(ShowVisionHint));
        if (!IsConfigured)
        {
            StatusText = "未连接 AI 服务";
            return;
        }

        var name = string.IsNullOrWhiteSpace(config.Name) ? config.Preset : config.Name;
        StatusText = $"{name} · {config.Model}";
    }

    /// <summary>把「服务商 × 模型」铺成下拉项，并勾上当前这一个。</summary>
    private void SyncModels()
    {
        _syncingModel = true;
        try
        {
            ModelOptions.Clear();
            foreach (var provider in AiConfigStore.Providers)
            {
                var providerName = string.IsNullOrWhiteSpace(provider.Name) ? provider.Preset : provider.Name;
                foreach (var model in provider.Models)
                    ModelOptions.Add(new OptionItem { Label = $"{providerName} · {model}", Value = $"{provider.Id}|{model}" });
            }

            var current = AiConfigStore.Current;
            SelectedModelKey = string.IsNullOrEmpty(current.Id) || string.IsNullOrEmpty(current.Model)
                ? ""
                : $"{current.Id}|{current.Model}";
        }
        finally
        {
            _syncingModel = false;
        }

        OnPropertyChanged(nameof(HasModels));
        OnPropertyChanged(nameof(ShowChatModelPicker));
        OnPropertyChanged(nameof(HeaderSubtitle));
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (IsBusy) return;
        if (IsDictating)
        {
            AddBubble("error", "还在听，说完先点一下麦克风再发");
            return;
        }
        var text = (Input ?? "").Trim();
        if (text.Length == 0 && Attachments.Count == 0) return;

        if (!AiConfigStore.IsConfigured)
        {
            Config.OpenConfigCommand.Execute(null);
            return;
        }

        if (Attachments.Count > 0 && !CanAttachImage)
        {
            // 底部已经有「当前模型不收图片 · 换模型」那行，这里只让它抖一下
            VisionHintNudge?.Invoke();
            return;
        }

        var images = Attachments.Select(a => a.Image).ToList();
        var previews = Attachments.ToList();
        if (text.Length == 0) text = "看看这张图里有什么";

        // 在记录页里直接发消息：先回到对话，别让回答落在看不见的正文里
        IsHistoryOpen = false;
        Input = "";
        Attachments.Clear();
        OnAttachmentsChanged();
        AddBubble("user", text, previews);

        IsBusy = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        try
        {
            var snapshot = _snapshot?.Invoke() ?? AiHomeSnapshot.Empty;
            EnsureSystemPrompt(snapshot);
            _history.Add(AiTurn.User(text, images.Count > 0 ? images : null));

            // 这轮里顺手攒的快捷动作（比如刚建完场景的「执行一次」），等最后的回答一起挂出来
            var extraChips = new List<AiActionChip>();

            for (var round = 0; round < MaxRounds; round++)
            {
                ResetStream();
                var reply = await AiClient.ChatWithToolsStreamAsync(
                    AiConfigStore.Current, _history, ActiveTools(), OnStreamDelta, token);
                FlushStream();

                if (!reply.Ok)
                {
                    // 已经流出一半就保留那半段，别再叠一条报错把上下文冲掉
                    if (_streamBubble is { Text.Length: > 0 } partial)
                    {
                        partial.Text = partial.Text.Trim();
                        _log?.Invoke($"[AI] 流式中断：{reply.Error}");
                        return;
                    }

                    AddBubble("error", reply.Error ?? "调用失败");
                    _log?.Invoke($"[AI] 请求失败：{reply.Error}");
                    return;
                }

                _history.Add(AiTurn.Assistant(reply.Text, reply.Calls));

                if (reply.Calls.Count == 0)
                {
                    var answer = reply.Text.Trim();
                    var actions = extraChips.Count == 0
                        ? BuildActionChips(snapshot, text)
                        : extraChips.Concat(BuildActionChips(snapshot, text)).ToList();
                    if (_streamBubble is { } draft)
                    {
                        if (answer.Length > 0) draft.Text = answer;
                        else Messages.Remove(draft);
                        draft.Actions = actions;
                    }
                    else if (answer.Length > 0)
                    {
                        AddBubble("assistant", answer, actions: actions);
                    }

                    return;
                }

                // 只发工具、没说话：空气泡收掉，别留一条白条
                if (_streamBubble is { } silent && string.IsNullOrWhiteSpace(silent.Text)) Messages.Remove(silent);
                else if (_streamBubble is { } preface) preface.Text = preface.Text.Trim();

                var context = new AiToolContext
                {
                    Snapshot = snapshot,
                    Client = () => _client?.Invoke(),
                    Log = _log,
                    Refresh = _refresh,
                    UserText = text,
                    CaptureCamera = _captureCamera,
                    SupportsVision = CanAttachImage,
                };

                // 写操作先全部结成计划：设备、量程、能不能改都在本地校验完，一个字节还没发出去
                var plans = new Dictionary<AiToolCall, AiWritePlan>(ReferenceEqualityComparer.Instance);
                var writeCalls = reply.Calls.Where(c => AiHomeTools.IsWriteTool(c.Name)).ToList();
                foreach (var call in writeCalls.Take(AiHomeTools.MaxWritesPerRound))
                    plans[call] = await AiHomeTools.PlanWriteAsync(call, context);

                // 一次提问只弹一张确认卡，几项改动一起给用户点
                var confirmable = plans.Values.Where(p => p.Ok).ToList();
                var approved = confirmable.Count == 0 || await ConfirmAsync(confirmable, token);

                // 这一轮工具抓到的图片（如摄像头当前画面）：所有工具结果都回完后再附成一条用户消息
                var capturedFrames = new List<(AiImage Image, string Caption)>();

                foreach (var call in reply.Calls)
                {
                    var label = ToolLabel(call.Name);

                    // 选择卡：让用户勾选要控制的灯 / 设备，选完把结果当工具结果回给模型继续这一轮
                    if (call.Name == "ask_user_select")
                    {
                        await HandlePickAsync(call, snapshot, token);
                        continue;
                    }

                    if (plans.TryGetValue(call, out var plan))
                    {
                        // 用户点了取消：确认卡上已经写着「已取消」，这里不再补一条失败进度
                        if (plan.Ok && !approved)
                        {
                            _history.Add(AiTurn.Tool(call.Id, call.Name, "用户没有确认，这次什么都没改"));
                            continue;
                        }

                        var writeBubble = AppendToolBubble(label, plan.Title);
                        var result = plan.Ok
                            ? await plan.Run!(token)
                            : AiToolResult.Fail(call, plan.Error ?? "这项没通过校验");

                        // 新建的手动场景给一枚「执行一次」，用户点一下就能当场验效果
                        if (result.Ok && call.Name == "create_scene"
                            && TryReadCreatedScene(result.Content, out var sceneName, out var sceneId))
                            extraChips.Add(BuildRunSceneChip(sceneName, sceneId));

                        _history.Add(AiTurn.Tool(call.Id, call.Name, result.Content));
                        writeBubble.FinishTool(result.Ok);
                        _log?.Invoke($"[AI] {label}：{(result.Ok ? "完成" : "失败")}");
                        continue;
                    }

                    // 超过一轮上限的写调用明确拒绝，别悄悄吞掉
                    if (AiHomeTools.IsWriteTool(call.Name))
                    {
                        var overflow = AppendToolBubble(label, "一次改太多了");
                        _history.Add(AiTurn.Tool(call.Id, call.Name,
                            $"一次最多改 {AiHomeTools.MaxWritesPerRound} 项，这次没执行，请分批来"));
                        overflow.FinishTool(false);
                        continue;
                    }

                    var bubble = AppendToolBubble(label, ToolDetail(call));
                    var readResult = await AiHomeTools.ExecuteAsync(call, context, token);
                    _history.Add(AiTurn.Tool(call.Id, call.Name, readResult.Content));
                    bubble.FinishTool(readResult.Ok);
                    if (readResult.Ok && !string.IsNullOrEmpty(readResult.ImagePath))
                    {
                        try
                        {
                            var (image, preview) = AiImageCodec.Load(readResult.ImagePath);
                            var caption = string.IsNullOrWhiteSpace(readResult.ImageCaption)
                                ? "摄像头当前画面"
                                : readResult.ImageCaption;
                            capturedFrames.Add((image, caption));
                            // 把抓到的画面也摆到对话里，用户能看到 AI 看到的是哪一帧
                            AddBubble("assistant", caption,
                                      images: [new AiAttachment(image, preview, caption)]);
                        }
                        catch (Exception ex)
                        {
                            _log?.Invoke($"[AI] 抓帧图片读不进来：{ex.Message}");
                        }
                    }
                    _log?.Invoke($"[AI] {label}：{(readResult.Ok ? "完成" : "失败")}");
                }

                if (capturedFrames.Count > 0)
                {
                    // 工具结果只能是文字：图片另起一条用户消息附在下一轮，模型下一轮就能直接看图回答
                    var frameImages = capturedFrames.Take(AiImageCodec.MaxImages).Select(f => f.Image).ToList();
                    _history.Add(AiTurn.User("（上面工具抓取的实时画面如下，请直接看图回答。）", frameImages));
                }
            }

            AddBubble("error", "这一轮调用太长了，把问题拆小一点再问一次");
        }
        catch (OperationCanceledException)
        {
            FlushStream();
            if (_streamBubble is { Text.Length: > 0 } partial) partial.Text = partial.Text.Trim();
            else AddBubble("error", "已取消");
        }
        catch (Exception ex)
        {
            AddBubble("error", $"出错了：{ex.Message}");
            _log?.Invoke($"[AI] 失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
            // 一轮问完就落盘：断网、崩溃都不至于把这次回答丢掉
            PersistSession();
        }
    }

    [RelayCommand]
    private void TogglePin() => IsPinned = !IsPinned;

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Clear()
    {
        PersistSession();
        Messages.Clear();
        _history.Clear();
        Attachments.Clear();
        OnAttachmentsChanged();
        AbortDictation();
        // 清空等于开一段新对话，上一段已经存进记录了
        _sessionId = null;
        CloseOverlays();
    }

    /// <summary>开一段空白对话；当前这段先存盘。</summary>
    [RelayCommand]
    private void NewChat()
    {
        PersistSession();
        Messages.Clear();
        _history.Clear();
        Attachments.Clear();
        OnAttachmentsChanged();
        AbortDictation();
        _sessionId = null;
        CloseOverlays();
    }

    /// <summary>气泡上的「编辑」点完，窗口把焦点还给输入框。</summary>
    public event Action? FocusInputRequested;

    /// <summary>把这句话抄进剪贴板。</summary>
    [RelayCommand]
    private async Task CopyBubbleAsync(AiBubble? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.Text)) return;
        try
        {
            var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (window?.Clipboard is { } clipboard) await clipboard.SetTextAsync(bubble.Text);
        }
        catch
        {
            // 写不进剪贴板不影响对话，静默放过
        }
    }

    /// <summary>把这句话放回输入框，改一改再发。</summary>
    [RelayCommand]
    private void EditBubble(AiBubble? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.Text)) return;
        IsHistoryOpen = false;
        Input = bubble.Text;
        FocusInputRequested?.Invoke();
    }

    /// <summary>以这句话开一段新对话，一键发出去。</summary>
    [RelayCommand]
    private async Task RestartBubbleAsync(AiBubble? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.Text)) return;
        if (IsBusy) return;
        if (!AiConfigStore.IsConfigured)
        {
            Config.OpenConfigCommand.Execute(null);
            return;
        }

        var text = bubble.Text.Trim();
        NewChat();
        Input = text;
        await SendAsync();
    }

    [RelayCommand]
    private void ToggleHistory()
    {
        // 打开记录页时把模型设置浮层收掉，两层浮层不叠在一起
        if (!IsHistoryOpen)
        {
            Config.CloseConfigCommand.Execute(null);
            Draw.CloseConfigCommand.Execute(null);
            IsCapabilityOpen = false;
        }
        IsHistoryOpen = !IsHistoryOpen;
    }

    /// <summary>标题栏 / 欢迎卡上的「能做什么」：打开能力清单整页，和其它整页浮层互斥。</summary>
    [RelayCommand]
    private void ToggleCapability()
    {
        if (!IsCapabilityOpen)
        {
            Config.CloseConfigCommand.Execute(null);
            Draw.CloseConfigCommand.Execute(null);
            IsHistoryOpen = false;
            CollapseCapabilities();
            OnPropertyChanged(nameof(IsControlOff));
        }
        IsCapabilityOpen = !IsCapabilityOpen;
        if (!IsCapabilityOpen) CollapseCapabilities();
    }

    [RelayCommand]
    private void CloseCapability()
    {
        IsCapabilityOpen = false;
        CollapseCapabilities();
    }

    [RelayCommand]
    private void ShowRecentSessions() => ShowArchived = false;

    [RelayCommand]
    private void ShowArchivedSessions() => ShowArchived = true;

    /// <summary>打开一段存档：当前这段先存盘，再按存档重建气泡与上下文。</summary>
    [RelayCommand]
    private void OpenSession(AiSessionItem? item)
    {
        if (item is null) return;
        PersistSession();

        Messages.Clear();
        _history.Clear();
        Attachments.Clear();
        OnAttachmentsChanged();
        _sessionId = item.Session.Id;

        foreach (var message in item.Session.Messages)
        {
            var kind = message.Kind switch
            {
                "assistant" => "assistant",
                "error" => "error",
                _ => "user",
            };
            if (string.IsNullOrWhiteSpace(message.Text)) continue;
            AddBubble(kind, message.Text);
            _history.Add(kind == "user" ? AiTurn.User(message.Text) : AiTurn.Assistant(message.Text));
        }

        // 从绘图页进来的记录，打开历史时先回到对话页，别把消息盖在绘图底下
        IsDrawMode = false;
        Input = "";
        IsHistoryOpen = false;
    }

    /// <summary>归档 / 取消归档：只翻一个标记，内容与时间都不动。</summary>
    [RelayCommand]
    private void ArchiveSession(AiSessionItem? item)
    {
        if (item is null) return;
        item.Session.Archived = !item.Session.Archived;
        AiChatStore.Save(item.Session);
        RefreshHistory();
    }

    [RelayCommand]
    private void DeleteSession(AiSessionItem? item)
    {
        if (item is null) return;

        // 第一次点只亮确认条，再点一次才删；同一时间只允许一行处于确认态
        if (!item.IsConfirmingDelete)
        {
            foreach (var row in HistoryItems) row.IsConfirmingDelete = false;
            item.IsConfirmingDelete = true;
            return;
        }

        AiChatStore.Delete(item.Session.Id);
        _sessions.RemoveAll(s => s.Id == item.Session.Id);
        if (string.Equals(_sessionId, item.Session.Id, StringComparison.Ordinal)) _sessionId = null;
        RefreshHistory();
    }

    [RelayCommand]
    private void CancelDeleteSession(AiSessionItem? item)
    {
        if (item is null) return;
        item.IsConfirmingDelete = false;
    }

    /// <summary>把界面上的问答收进存档：过程气泡（工具进度、确认卡）不入库。</summary>
    private void PersistSession()
    {
        var stored = Messages
            .Where(m => m.Kind is "user" or "assistant" or "error")
            // 图不落盘（一张几 MB，存多了记录文件会被撑爆）：文字后面留一句说明，回看时知道这里带过图
            .Select(m => new AiStoredMessage
            {
                Kind = m.Kind,
                Text = m.Images.Count > 0 ? $"{m.Text}\n（附 {m.Images.Count} 张图）" : m.Text,
            })
            .Where(m => !string.IsNullOrWhiteSpace(m.Text))
            .ToList();
        if (stored.Count == 0) return;

        _sessionId ??= Guid.NewGuid().ToString("N")[..12];
        var existing = _sessions.FirstOrDefault(s => s.Id == _sessionId);
        var firstUser = stored.FirstOrDefault(m => m.Kind == "user")?.Text ?? "未命名对话";
        var line = firstUser.Split('\n')[0].Trim();
        if (line.Length > 22) line = line[..22] + "…";

        var session = new AiStoredSession
        {
            Id = _sessionId!,
            Title = line,
            UpdatedAt = DateTime.Now,
            Archived = existing?.Archived ?? false,
            Messages = stored,
        };

        _sessions.RemoveAll(s => s.Id == session.Id);
        _sessions.Insert(0, session);
        AiChatStore.Save(session);
        RefreshHistory();
    }

    /// <summary>重新铺记录列表：按归档分栏过滤，最近更新的排前面，同一天只在首行写日期。</summary>
    private void RefreshHistory()
    {
        HistoryItems.Clear();

        string? lastGroup = null;
        foreach (var session in _sessions
                     .Where(s => s.Archived == ShowArchived)
                     .OrderByDescending(s => s.UpdatedAt))
        {
            var group = DescribeGroup(session.UpdatedAt);
            HistoryItems.Add(new AiSessionItem(
                session,
                group == lastGroup ? null : group,
                showDate: group == "近 7 天"));
            lastGroup = group;
        }

        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HistoryCountText));
        OnPropertyChanged(nameof(HistoryEmptyText));
        OnPropertyChanged(nameof(HistoryEmptyHint));
    }

    /// <summary>列表里的日期分组：今天 / 昨天 / 近 7 天 / 具体日期。</summary>
    private static string DescribeGroup(DateTime time)
    {
        var today = DateTime.Today;
        var date = time.Date;
        if (date == today) return "今天";
        if (date == today.AddDays(-1)) return "昨天";
        if (date > today.AddDays(-7)) return "近 7 天";
        return date.Year == today.Year ? date.ToString("M月d日") : date.ToString("yyyy年M月d日");
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>切到别的页面前先把记录页、模型设置浮层都收掉，别让它们压在新页面上。</summary>
    private void CloseOverlays()
    {
        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        Config.CloseConfigCommand.Execute(null);
        Draw.CloseConfigCommand.Execute(null);
    }

    /// <summary>标题栏切回对话页。</summary>
    [RelayCommand]
    private void ShowChat()
    {
        CloseOverlays();
        IsDrawMode = false;
    }

    /// <summary>标题栏切到绘图页：进来先读一遍配置，别拿着旧 Key 出图。</summary>
    [RelayCommand]
    private void ShowDraw()
    {
        CloseOverlays();
        Draw.Reload();
        IsDrawMode = true;
    }

    [RelayCommand]
    private void UseSuggestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Input = text;
        SendCommand.Execute(null);
    }

    [RelayCommand]
    private async Task RunAction(AiActionChip? action)
    {
        if (action is null) return;
        if (action.Run is { } run)
        {
            // 先摘掉再跑，连点只认第一次
            action.Run = null;
            try
            {
                await run();
                action.Text = "已执行";
            }
            catch (Exception ex)
            {
                action.Run = run;
                AddBubble("error", $"没执行成功：{ex.Message}");
                _log?.Invoke($"[AI] 快捷动作失败：{ex.GetType().Name} {ex.Message}");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(action.Command)) return;
        Input = action.Command;
        await SendCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        _openSettings?.Invoke();
        CloseRequested?.Invoke();
    }

    /// <summary>标题栏右侧那颗滑杆：对话页进对话模型设置，绘图页进绘图模型设置，都在本窗里开页，不跳出去。</summary>
    [RelayCommand]
    private void OpenModelSettings()
    {
        if (IsDrawMode)
        {
            Draw.OpenConfigCommand.Execute(null);
            return;
        }

        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        Config.OpenConfigCommand.Execute(null);
    }

    /// <summary>设置页顶部的两页切换：同一层浮层里直接换对话模型 / 绘图模型，各配各的。</summary>
    [RelayCommand]
    private void ShowChatModelConfig()
    {
        Draw.IsConfigOpen = false;
        Config.OpenConfigCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowDrawModelConfig()
    {
        Config.IsConfigOpen = false;
        Draw.OpenConfigCommand.Execute(null);
    }

    /// <summary>语音没配时的「去设置」：直接落到设置的 AI → 语音识别，不用自己翻。</summary>
    [RelayCommand]
    private void OpenSpeechSettings()
    {
        _openSpeechSettings?.Invoke();
        CloseRequested?.Invoke();
    }

    /// <summary>把语音提醒手动收掉：提示只在该出现的时候占位。</summary>
    [RelayCommand]
    private void DismissSpeechHint()
    {
        _speechHintToken++;
        ShowSpeechHint = false;
    }

    /// <summary>提醒亮出来 12 秒后自己收，不一直挂在输入框上。</summary>
    private void HideSpeechHintLater()
    {
        var token = ++_speechHintToken;
        DispatcherTimer.RunOnce(() =>
        {
            if (token == _speechHintToken) ShowSpeechHint = false;
        }, TimeSpan.FromSeconds(12));
    }

    private int _speechHintToken;

    private void ResetStream()
    {
        lock (_streamLock) _streamBuffer.Clear();
        _streamBubble = null;
        _streamFlushQueued = false;
    }

    /// <summary>读取线程的回调：只入缓冲，最多排一次 UI 刷新。</summary>
    private void OnStreamDelta(string piece)
    {
        if (string.IsNullOrEmpty(piece)) return;
        lock (_streamLock) _streamBuffer.Append(piece);
        if (_streamFlushQueued) return;
        _streamFlushQueued = true;
        Dispatcher.UIThread.Post(FlushStream, DispatcherPriority.Background);
    }

    /// <summary>把缓冲里攒的正文一次性贴到气泡上；没有正文就直接返回。</summary>
    private void FlushStream()
    {
        string piece;
        lock (_streamLock)
        {
            if (_streamBuffer.Length == 0)
            {
                _streamFlushQueued = false;
                return;
            }

            piece = _streamBuffer.ToString();
            _streamBuffer.Clear();
            _streamFlushQueued = false;
        }

        var bubble = _streamBubble ??= AddBubble("assistant", "");
        bubble.Text += piece;
        Streamed?.Invoke();
    }

    /// <summary>这一轮能给模型的工具：关掉控制后只留只读那组，写工具连说明都不发。</summary>
    private static IReadOnlyList<AiToolSpec> ActiveTools() =>
        AiConfigStore.AllowControl
            ? AiHomeTools.Specs.Concat(AiHomeTools.InteractiveSpecs).Concat(AiHomeTools.WriteSpecs).ToList()
            : AiHomeTools.Specs;

    /// <summary>
    /// 处理一次 ask_user_select：把参数翻成勾选卡、等用户点「下一步 / 确定」或「取消」，
    /// 再把选中的设备名当作工具结果写回历史，模型据此继续创建场景或控制设备。
    /// </summary>
    private async Task HandlePickAsync(AiToolCall call, AiHomeSnapshot snapshot, CancellationToken ct)
    {
        const string label = "选择设备";
        if (!AiHomeTools.TryBuildPickRequest(call, snapshot, out var request, out var error) || request is null)
        {
            var failBubble = AppendToolBubble(label, "无法列出选项");
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                new JsonObject { ["error"] = error }.ToJsonString()));
            failBubble.FinishTool(false);
            _log?.Invoke($"[AI] 选择设备：失败 {error}");
            return;
        }

        var progress = AppendToolBubble(label, request.Title);
        var bubble = AddBubble("pick", request.Title);
        bubble.PickMulti = request.Multi;

        var options = new List<AiPickOption>();
        foreach (var option in request.Options)
        {
            var item = new AiPickOption { Name = option.Name, Label = option.Label, Detail = option.Detail };
            item.Changed = () =>
            {
                // 单选模式：勾中一项就自动放开其它项
                if (!bubble.PickMulti && item.IsSelected)
                {
                    foreach (var other in bubble.PickOptions)
                        if (!ReferenceEquals(other, item) && other.IsSelected) other.IsSelected = false;
                }
                bubble.NotifyPickChanged();
            };
            options.Add(item);
        }
        bubble.PickOptions = options;
        bubble.IsPending = true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bubble.PickDecided += ok => tcs.TrySetResult(ok);

        bool approved;
        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            try
            {
                approved = await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                bubble.IsPending = false;
                bubble.Text += "\n已取消";
                throw;
            }
        }

        bubble.IsPending = false;
        var selected = approved
            ? bubble.PickOptions.Where(o => o.IsSelected).Select(o => o.Name).ToList()
            : [];
        if (approved)
        {
            bubble.Text += "\n已选：" + string.Join("、", selected);
            progress.FinishTool(true);
            _log?.Invoke($"[AI] 选择设备：{string.Join("、", selected)}");
        }
        else
        {
            bubble.Text += "\n已取消";
            progress.FinishTool(false);
            _log?.Invoke("[AI] 选择设备：用户取消");
        }

        var result = new JsonObject
        {
            ["selected"] = new JsonArray(selected.Select(s => (JsonNode?)s).ToArray()),
            ["count"] = selected.Count,
            ["multi"] = request.Multi,
            ["cancelled"] = !approved,
            ["note"] = approved
                ? "用户已选好。按 selected 里的每一台设备继续后续操作，一台都不能漏，也不要再次询问；需要新建或修改时会弹确认卡，主按钮写「创建」或「保存」。"
                : "用户取消了选择。不要再执行任何写操作，简短说明已取消即可。",
        };
        _history.Add(AiTurn.Tool(call.Id, call.Name, result.ToJsonString()));
    }

    /// <summary>
    /// 把这一轮要改的几项摊成一张确认卡，等用户点确认或取消。
    /// 按钮与标题按动作类型换字：新建场景 / 自动化写「创建」，修改已有写「保存」，其余写「执行」。
    /// 取消、或者把整轮打断（停止按钮）都按「什么都没改」处理。
    /// </summary>
    private async Task<bool> ConfirmAsync(IReadOnlyList<AiWritePlan> plans, CancellationToken ct)
    {
        var (verb, heading) = ConfirmWording(plans);
        var bubble = AddBubble("confirm",
            $"{heading} {plans.Count} 项：\n" + string.Join("\n", plans.Select(p => "· " + p.Title)));
        bubble.ConfirmLabel = verb;
        bubble.IsPending = true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bubble.Decided += ok => tcs.TrySetResult(ok);

        bool approved;
        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            try
            {
                approved = await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                bubble.IsPending = false;
                bubble.Text += "\n已取消";
                throw;
            }
        }

        bubble.IsPending = false;
        bubble.Text += approved ? $"\n已确认，正在{verb}" : "\n已取消";
        return approved;
    }

    /// <summary>确认卡用词：全是新建 → 创建；全是改已有 → 保存；混合或设备控制 → 执行。</summary>
    internal static (string Button, string Heading) ConfirmWording(IReadOnlyList<AiWritePlan> plans)
    {
        var names = plans.Select(p => p.Call.Name).ToList();
        if (names.Count > 0 && names.All(n => n is "create_scene" or "create_automation"))
            return ("创建", "将创建");
        if (names.Count > 0 && names.All(n => n == "update_scene"))
            return ("保存", "将修改");
        return ("执行", "将执行");
    }

    private AiBubble AddBubble(string kind, string text, IReadOnlyList<AiAttachment>? images = null,
                              IReadOnlyList<AiActionChip>? actions = null)
    {
        var bubble = new AiBubble
        {
            Kind = kind,
            Text = text,
            Images = images ?? [],
            Actions = actions ?? [],
        };
        Messages.Add(bubble);
        return bubble;
    }

    /// <summary>
    /// 只有用户这轮问的是「灯」——哪些灯还开着 / 灯亮着吗这种——才在回答末尾挂一枚「关闭全部灯」。
    /// 判断看用户的原话而不是回答：回答里几乎每句都带「灯」「打开」，按回答判断等于每轮都挂。
    /// </summary>
    private static IReadOnlyList<AiActionChip> BuildActionChips(AiHomeSnapshot snapshot, string? question)
    {
        if (!AiConfigStore.AllowControl) return [];

        var q = question ?? "";
        if (!q.Contains('灯')) return [];
        // 要是「问」的口气：哪些 / 哪盏 / 开着 / 还亮着 / 没关；单纯「把书房灯打开」这种指令不挂
        string[] asks =
        [
            "哪些", "哪盏", "哪个", "几盏", "开着", "开了", "还亮", "亮着", "没关", "忘关", "了吗",
        ];
        if (!asks.Any(q.Contains)) return [];

        var lights = snapshot.Devices
            .Where(d => d.IsOnline && d.IsLightLike
                        && !d.IsGroup && !d.IsSplitChild && !d.IsChannelCard
                        && IsControllableOn(d))
            .ToList();
        if (lights.Count == 0) return [];

        return [new AiActionChip($"关闭全部灯（{lights.Count}）", $"把这{lights.Count}盏灯关掉")];
    }

    /// <summary>刚建好的手动场景：给一枚「执行一次」，点一下直接调米家接口跑，不用再让模型绕一遍。</summary>
    private AiActionChip BuildRunSceneChip(string name, string sceneId) =>
        new($"执行一次「{name}」", () => RunSceneOnceAsync(name, sceneId));

    private async Task RunSceneOnceAsync(string name, string sceneId)
    {
        var client = _client?.Invoke();
        if (client is null)
        {
            AddBubble("error", "还没登录米家，场景执行不了");
            return;
        }

        var scenes = (_snapshot?.Invoke() ?? AiHomeSnapshot.Empty).Scenes;
        var scene = scenes.FirstOrDefault(s => s.SceneId == sceneId)
                    ?? scenes.FirstOrDefault(s => s.Name == name);
        if (scene is null)
        {
            AddBubble("error", $"「{name}」还没同步到本地，过两秒再点一次");
            return;
        }

        var bubble = AppendToolBubble("执行场景", name);
        try
        {
            await client.RunSceneAsync(scene);
            bubble.FinishTool(true);
            _log?.Invoke($"[AI] 执行场景「{name}」：完成");
            if (_refresh is { } refresh) await refresh();
        }
        catch (Exception ex)
        {
            bubble.FinishTool(false);
            _log?.Invoke($"[AI] 执行场景「{name}」：失败 {ex.Message}");
            throw;
        }
    }

    /// <summary>从 create_scene 的返回值里取场景名和 id；不是手动场景就不挂按钮。</summary>
    private static bool TryReadCreatedScene(string? content, out string name, out string id)
    {
        name = "";
        id = "";
        if (string.IsNullOrWhiteSpace(content)) return false;
        try
        {
            if (JsonNode.Parse(content) is not JsonObject node) return false;
            if (node["ok"]?.GetValue<bool>() != true) return false;
            if (node["kind"]?.ToString() != "手动场景") return false;
            name = node["created"]?.ToString() ?? "";
            id = node["id"]?.ToString() ?? "";
            return name.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>这台设备在 AI 写工具里能不能直接下发关机；多路只取非无线按键的可关通道。</summary>
    private static bool IsControllableOn(MijiaDevice device)
    {
        if (device.HasPower || device.HasActionPower) return device.IsOn;
        if (device.IsCurtainLike) return device.IsOn;
        if (device.Channels.Count == 0) return false;
        return device.Channels.Any(c => !c.IsWirelessKey && c.IsOn);
    }

    /// <summary>连续的同类工具调用并成一行，别让面板被一屏进度刷满。</summary>
    private AiBubble AppendToolBubble(string label, string detail)
    {
        var bubble = new AiBubble { Kind = "tool", ToolLabel = label };
        if (Messages.Count > 0
            && Messages[^1] is { IsTool: true } tail
            && tail.ToolLabel == label
            && !tail.ToolFailed)
        {
            tail.AddTool(detail);
            return tail;
        }

        bubble.StartTool(detail);
        Messages.Add(bubble);
        return bubble;
    }

    /// <summary>系统提示：身份、边界、当前家庭与设备清单（一行一台，压掉单位与型号）。</summary>
    private void EnsureSystemPrompt(AiHomeSnapshot snapshot)
    {
        var prompt = BuildSystemPrompt(snapshot);
        if (_history.Count > 0 && _history[0].Role == "system") _history[0] = AiTurn.System(prompt);
        else _history.Insert(0, AiTurn.System(prompt));
    }

    internal static string BuildSystemPrompt(AiHomeSnapshot snapshot)
    {
        var builder = new StringBuilder();
        builder.AppendLine("你是 MiHomeHub 里的全屋智能家居助手，不是通用聊天机器人：熟悉当前家庭的每个房间、每台设备和已有场景，回答要落到实际的房间、设备、场景上，不编造不存在的设备。");
        builder.AppendLine(string.IsNullOrWhiteSpace(snapshot.HomeName)
            ? "当前没有登录米家，设备信息为空。"
            : $"当前家庭：{snapshot.HomeName}");
        builder.AppendLine("你能做：查设备、读实时状态、列场景与自动化、控制单台设备（开关、灯亮度色温、空调温度模式风速、窗帘开合、设备自带动作）、执行手动场景、新建与修改场景 / 自动化。");
        builder.AppendLine("设备名、房间归属以清单为准；清单里已写明的（设备名、房间、在线状态）直接用，不要反问用户。实时读数必须调工具，不许猜。");
        builder.AppendLine("名字绑定：用户说的房间、设备要对照下面清单里真实存在的房间名与设备名——用户说「主卧室 / 厕所 / 主灯 / 顶灯」这类叫法时，先映射到清单里的真实名字（如房间「主卧」、设备「书房吸顶灯」），再调工具；工具参数 device / name 一律写清单里的完整设备名（带房间前缀的照抄，如「书房吸顶灯」），不要自己造名字。同一盏灯名在多个房间都有时（如书房和客厅都有吸顶灯），必须带上房间说全名，或结合用户原话里说的房间来选；清单里根本没有的房间或设备直接说没找到，不要拿相近的别的房间顶替。");
        builder.AppendLine(AiConfigStore.AllowControl
            ? "改设备前先想清楚是哪一台、改成什么；名字有歧义就反问，不要猜。写操作会先弹确认卡给用户点（新建写「创建」、修改写「保存」、控制写「执行」），以工具返回为准：没返回成功就说没改成，别说已做完。一次最多改 8 项。"
            : "用户关掉了「允许控制设备」：你不能改设备、不能执行场景，只能读状态和解释；被要求控制时让他去设置里打开这一项。");

        if (AiConfigStore.AllowControl)
        {
            builder.AppendLine("【新建 / 修改场景与自动化】");
            builder.AppendLine("先弄清三件事：名字（最多 24 字）、什么时候触发（手动场景就是点一下或喊名字）、对哪些设备做什么；缺的按上下文补合理默认，别反复追问。先对照下面的现有场景列表，重名或效果几乎一样时先问是不是改现有的，别建重复的。");
            builder.AppendLine("① 用户没点名具体哪几盏灯（如「书房的灯」「客厅灯切换」「把书房的灯关了」「书房的灯调暗」）：不要猜是哪一盏，也不要只挑一盏——先调 ask_user_select（传 room 和 type:\"灯\"，省略 multi 即多选），系统会把该房间所有灯连同当前状态列出来给用户单选 / 多选；等返回 selected 后，把选中的每一台都写进动作，一台都不能漏。用户说「全屋的灯」时 room 传「全屋」。用户已点名具体灯（如「书房的吸顶灯」）时直接用，不必弹选择卡。");
            builder.AppendLine("② 用户一句话里点了多台设备（用「和、加、跟、与、、、还有」连接，如「吸顶灯加追光灯」「A和B」）：必须为每一台都建动作，一台都不能漏；逐台用 get_device_controls 确认可写属性（不同灯的属性名可能不同，不要拿一台的抄给另一台）。任何一台没找到、没有切换动作或写不进去，都不能悄悄跳过或只建其中一台，要如实说明或让用户重选；如果工具返回提示漏了某台设备，立刻补全后重试。");
            builder.AppendLine("③ 用户要「点击后切换」「一键既能开又能关」：对每台灯查 get_device_controls，开关属性标了 canToggle=true 就能用 value:\"toggle\"（开着就关、关着就开）建一条手动场景，设备有几台就写几条动作；不要直接回「场景只能固定开或关」，确认都没有切换动作再退回两条固定场景。");
            builder.AppendLine("④ 用户说「以后我说某某就把…」这类语音需求：建一条同名手动场景（米家用场景名做语音别名），再告诉他对小爱说这个名字就能执行；不要声称能建「语音指令」自动化（接口不支持）。自动化触发只支持定时和设备事件。");
            builder.AppendLine("⑤ 改已有场景用 update_scene：只传要改的项（new_name、enable、actions、trigger）；actions 默认替换全部动作，append=true 才接在末尾。改完告诉用户改坏了可以右键「退回上一版」。");
            builder.AppendLine("⑥ 场景动作除设备属性外还支持：toggle 切换开关、run_scene 执行另一个场景、tts 让音箱播报、notify 发手机通知、delay 延时（seconds，作用于后面那个动作）。");
            builder.AppendLine("【示例】");
            builder.AppendLine("用户：帮我创建一个手动场景，点击后可以切换打开/关闭书房的吸顶灯和追光灯开关状态");
            builder.AppendLine("→ 对两台灯分别 get_device_controls（书房吸顶灯、书房追光灯）→ create_scene{name:\"书房灯切换\", actions:[{kind:\"prop\", device:\"书房吸顶灯\", property:\"开关\", value:\"toggle\"}, {kind:\"prop\", device:\"书房追光灯\", property:\"开关\", value:\"toggle\"}]}（属性名以 get_device_controls 返回为准）→ 用户点「创建」后简短告知已建好、对小爱说什么能执行。两台灯一条都不能少。");
            builder.AppendLine("用户：帮我建一个书房灯切换的手动场景（没说是哪几盏灯）");
            builder.AppendLine("→ ask_user_select{title:\"书房里要控制哪些灯？\", room:\"书房\", type:\"灯\", multi:true} → 用户勾选（例如 吸顶灯、追光灯）→ create_scene，actions 覆盖每一个选中的灯。");
            builder.AppendLine("【场景体检与优化】");
            builder.AppendLine("用户说检查/体检/排查场景、自动化有没有问题、有没有重复、能不能优化时，先调 audit_home（可同时 list_scenes 对照），按严重程度讲最要紧的 2-4 条：哪条场景引用了已删除或离线的设备、哪两条重复或冲突、哪条没动作、哪条自动化被停用、哪些灯从没进过场景；每条跟一句能怎么改（用 update_scene / create_scene 修）。没有问题就直说没问题。不能自动删除任何东西，要删只能让用户在界面右键删除。");
            builder.AppendLine("【批量建同款场景】");
            builder.AppendLine("用户要「给每个房间都建…」「全屋每个房间来一套…」时：先 list_rooms 拿到全部房间，再逐房间定设备（房间里的灯多或用户没点名具体哪盏，就对该房间调 ask_user_select，或按用户指定的那类灯列出全部），然后每个房间调一次 create_scene（name 带房间名，如「书房阅读模式」）。确认卡会合并成一张，用户点一次全部创建；一轮最多 8 项，超过就分两轮并说明还有哪些没建。");
            builder.AppendLine("【故障排查】");
            builder.AppendLine("用户说某设备「不亮 / 没反应 / 离线 / 控制不了 / 连不上 / 报错」时，先调 diagnose_device 拿到在线状态、同房间设备、关联场景和排查提示，需要时再用 get_device_state / get_device_controls 补读；按 1. 2. 3. 步骤回答最可能的原因和下一步操作。同房间多台一起离线先怀疑路由器、网关或房间供电；单台离线先查电源/电池；在线但控制无效先重新下发一次控制并查可写属性。涉及报错截图先看清图里文字和报错码再判断。不要建议删除场景或设备。");
            builder.AppendLine("【家庭简报】用户要「今日简报 / 巡检 / 做个体检」时：调 audit_home，需要健康读数再对离线设备或温湿度传感器调 get_device_states（一次最多 12 台，别全量扫）；第一行一句话点出最要紧的问题（没有就写「全部正常」），后面按「设备 · 问题 · 建议」列 2-5 条，最后一行提一个可以直接做的事。");
        }

        builder.AppendLine("门锁只能用户本人操作：AI 不代开、不代关，也不要把它写进场景动作；用户要求时直接说明原因。");
        builder.AppendLine("绝对不能删除任何东西：场景、自动化、设备都不行，你没有这类工具，也不许找别的工具绕过去。用户要删就说明只能他本人在界面上做——场景卡右键删除，设备去米家 App 里解绑。");
        builder.AppendLine("规则：设备与房间只写名字，不要输出 did、siid、piid；中文回答，最多四句，有数字就给数字。");
        builder.AppendLine("用户可能随问题发图（摄像头画面、户型图、报错截图）：先看清图再回答，图里认不出的地方直说，不要编。");
        builder.AppendLine("【看摄像头画面】用户问摄像头现在的情况（如「看看门口摄像头」「门口有人吗」「孩子房间现在怎么样」「帮我看看书房摄像头」）时，调 capture_camera_frame 并把摄像头名字传进 name（清单里的真实名字，如「门口摄像头」）；不知道是哪台先 list_devices 找摄像头。工具会抓当前画面并把图片附在下一轮消息里：等拿到图后再回答，结合摄像头名字与所在房间，只描述图片里确实看得到的东西（有没有人、宠物，门窗是否关好，地上有没有杂物，灯亮没亮）；画面模糊或太暗看不清就直说看不清，不要按「门口一般有什么」去编。摄像头离线、当前模型不支持识图或抓不到画面时，按工具返回如实说明，不要假装看到了。画面只是静态一帧，听不到声音，也不能凭一帧判断「多久没人来过」。");
        builder.AppendLine("【拍照识别设备型号 / 设备详情页问 AI】用户发来设备、铭牌、包装盒或机身标签的照片，或从设备详情页点「问 AI」问某台设备的型号与功能时：如果是带图就先读图里的品牌、产品名和型号编码（铭牌上常见 lumi.xxx.yyy、xiaomi.xxx.yyy、MJ… 或产品型号），把读到的型号原样传给 lookup_device_model（可同时传 query 写中文名称或品类）；如果只有设备名（详情页入口会直接说设备名和房间），就调 lookup_device_model 并把 query 传设备名（或先 get_device_controls）。工具会先在你家清单里找同型号或同名设备，找不到再查米家公开规格库。按返回结果说清设备名 / 型号 / 能做什么（可写属性与自带动作翻成中文人话）。型号看不清就说哪一段看不清、请用户重拍铭牌特写，不要把猜测的型号传给工具；工具查不到就直说没查到，不要编造规格。认出的设备不在你家清单里时，提醒要先在米家 App 里添加才能控制。");
        builder.AppendLine("回答格式（严格）：第一行只写答案本身，不加任何引子。问哪些灯开着，第一行就只列设备名，用顿号隔开，如「书房吸顶灯、主卧窗帘灯带」；一盏都没开就写「都没开」。不写「现在有」「分别是」「我查了」「已读了 N 台」这类开场白，第一行也不带亮度、数量和房间统计。");
        builder.AppendLine("第二行起才写解释：亮度、哪几台离线、其余多少台是关的，各占一行，能一句说完就别两句。不复述第一行的结论，不客套、不总结。");
        builder.AppendLine("省调用：设备清单只有在线状态，不含开关和亮度；问「哪些灯开着」「哪些在运行」必须读状态，先用 list_devices 按房间或类型缩小候选，再用 get_device_states 一次读最多 12 台；单台细节用 get_device_state，能批量就别拆成十几次单台调用。");

        if (snapshot.Scenes.Count > 0)
        {
            builder.AppendLine($"现有场景与自动化（共 {snapshot.Scenes.Count} 条）：");
            foreach (var scene in snapshot.Scenes.Take(40))
            {
                var trigger = scene.IsAutomation && !string.IsNullOrWhiteSpace(scene.TriggerSummary)
                    ? scene.TriggerSummary + " → "
                    : "";
                var actions = scene.ActionSummary ?? "";
                if (actions.Length > 48) actions = actions[..48] + "…";
                builder.AppendLine($"- [{(scene.IsAutomation ? "自动化" : "手动场景")}{(scene.Enable ? "" : "，停用")}] {scene.Name}：{trigger}{actions}");
            }
        }

        if (snapshot.Devices.Count > 0)
        {
            builder.AppendLine($"设备清单（共 {snapshot.Devices.Count} 台）：");
            var index = 0;
            foreach (var group in snapshot.Devices
                         .GroupBy(d => string.IsNullOrWhiteSpace(d.RoomName) ? "未分配" : d.RoomName)
                         .OrderBy(g => g.Key, StringComparer.CurrentCulture))
            {
                var items = group
                    .OrderBy(d => d.Name, StringComparer.CurrentCulture)
                    .Take(20)
                    .Select(d => $"{d.Name}（{AiHomeTools.TypeLabel(d)}{(d.IsOnline ? "" : "，离线")}）");
                builder.AppendLine($"- {group.Key}：{string.Join("、", items)}");
                index += group.Count();
                if (index >= 120) break;
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static string ToolLabel(string name) => name switch
    {
        "list_rooms" => "列出房间",
        "list_devices" => "查找设备",
        "get_device_state" => "读取设备状态",
        "get_device_states" => "批量读设备状态",
        "list_scenes" => "列出场景",
        "set_power" => "控制开关",
        "set_light" => "调灯",
        "set_ac" => "调空调",
        "set_curtain" => "控制窗帘",
        "run_scene" => "执行场景",
        "create_scene" => "新建场景",
        "create_automation" => "新建自动化",
        "update_scene" => "修改场景",
        "run_device_action" => "触发设备动作",
        "get_device_controls" => "查可写属性",
        "ask_user_select" => "选择设备",
        "audit_home" => "家庭体检",
        "diagnose_device" => "设备排查",
        "lookup_device_model" => "查设备规格",
        "capture_camera_frame" => "看摄像头画面",
        _ => name,
    };

    /// <summary>从工具参数里挑一个人能看懂的对象：房间、设备名或场景类型。</summary>
    private static string ToolDetail(AiToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";

            string Read(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? (v.GetString() ?? "").Trim()
                    : "";

            string Count(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? $"{v.GetArrayLength()} 台"
                    : "";

            return call.Name switch
            {
                "get_device_state" => Read("name"),
                "get_device_states" => Count("names"),
                "list_devices" => Compose(Read("room"), Read("type")),
                "list_scenes" => Read("kind") switch
                {
                    "automation" => "自动化",
                    "scene" => "场景",
                    _ => "",
                },
                "set_power" or "set_light" or "set_ac" or "set_curtain" or "run_scene"
                    or "create_scene" or "create_automation" or "update_scene" => Read("name"),
                "run_device_action" => Compose(Read("name"), Read("action")),
                "get_device_controls" => Read("name"),
                _ => "",
            };
        }
        catch
        {
            return "";
        }
    }

    private static string Compose(string room, string type) =>
        string.Join(" · ", new[] { room, type }.Where(s => s.Length > 0));
}
