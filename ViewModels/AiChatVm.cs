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
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.FloorPlanAi;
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

    /// <summary>绑定场景的「执行一次」记住场景名与 id，翻回历史时还能接着点。</summary>
    public string SceneName { get; init; } = "";

    public string SceneId { get; init; } = "";
}


/// <summary>勾选卡里的一行候选设备：点一下勾上 / 取消，单选模式由气泡自动互斥。</summary>
public sealed partial class AiPickOption : ObservableObject
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public string Detail { get; init; } = "";

    /// <summary>false = 从历史翻回来的只读候选：保留勾选结果，但不能再改。</summary>
    public bool CanToggle { get; init; } = true;

    [ObservableProperty] private bool _isSelected;

    /// <summary>勾选状态变了，让气泡重算「确定」按钮能不能点。</summary>
    public Action? Changed;

    partial void OnIsSelectedChanged(bool value) => Changed?.Invoke();
}

/// <summary>换图标卡片里的一张候选图：单击选中，双击放大看，点「确认替换」才真正设为图标。</summary>
public sealed partial class AiImageOption : ObservableObject
{
    /// <summary>原始搜索结果：缩略图已解码到 <see cref="Image"/>，选中后按 <see cref="Hit"/> 再下原图。</summary>
    public required WebImageHit Hit { get; init; }

    /// <summary>界面预览用的缩略位图（双击看大图也直接放大这一张）。</summary>
    public required IImage Image { get; init; }

    public string Title => Hit.Title;

    public string ToolTip => string.IsNullOrWhiteSpace(Title)
        ? "单击选中 · 双击看大图"
        : $"{Title}\n单击选中 · 双击看大图";

    /// <summary>选中的那一张（描边高亮 + 右上角对勾）。</summary>
    [ObservableProperty] private bool _isSelected;

    /// <summary>单击格子：由对话循环接管选中态，不直接改图标。</summary>
    public Action? SelectRequested { get; set; }

    /// <summary>双击格子：把位图交给窗口放大查看。</summary>
    public Action? PreviewRequested { get; set; }
}

/// <summary>换图标卡「另存为…」的结果：窗口弹系统保存框并写文件，回来告诉对话是成功、取消还是失败。</summary>
public sealed record IconSaveAsResult(bool Ok, string? Path, string? Error)
{
    public static IconSaveAsResult Success(string path) => new(true, path, null);

    public static IconSaveAsResult Canceled { get; } = new(false, null, null);

    public static IconSaveAsResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// 确认卡里的一行：新建场景 / 自动化可改方案名（Kind + 名称输入框 + 说明），
/// 其余写操作只显示一行静态文字。
/// </summary>
public sealed partial class AiConfirmItem : ObservableObject
{
    /// <summary>「手动场景」或「自动化」；静态行为空。</summary>
    public string Kind { get; init; } = "";

    /// <summary>静态行的文字（不可改名项的标题），非空即表示这一行只读。</summary>
    public string StaticText { get; init; } = "";

    /// <summary>可改名项的说明：触发条件 → 动作 / 动作列表。</summary>
    public string Detail { get; init; } = "";

    public bool Editable => StaticText.Length == 0;

    /// <summary>方案名称，确认卡上可改。</summary>
    [ObservableProperty] private string _name = "";

    /// <summary>名称校验不通过时的提示；空表示可用。</summary>
    [ObservableProperty] private string _error = "";

    /// <summary>确认或取消后锁定输入框，不再让改。</summary>
    [ObservableProperty] private bool _isReadOnly;

    public bool HasError => Error.Length > 0;

    public string CountText => $"{Name.Trim().Length}/{AiHomeTools.MaxSceneNameLength}";

    /// <summary>名称变了，让确认卡重算校验与主按钮可用状态。</summary>
    public Action? Changed;

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(CountText));
        Changed?.Invoke();
    }

    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));
}

/// <summary>记录列表的一行：一段存档对话的摘要，归档与删除都作用在它背后的那份记录上。</summary>
public sealed partial class AiSessionItem : ObservableObject
{
    public AiSessionItem(AiStoredSession session, string? groupLabel, bool showDate)
    {
        Session = session;
        var chatCount = session.Messages.Count(m => m.Kind == "user");
        var drawCount = session.Messages.Count(m => m.Kind == "draw-user");
        IsDraw = drawCount > 0 && chatCount == 0;
        Title = string.IsNullOrWhiteSpace(session.Title) ? (IsDraw ? "未命名绘图" : "未命名对话") : session.Title;
        GroupLabel = groupLabel ?? "";

        var parts = new List<string>(2);
        if (chatCount > 0) parts.Add($"{chatCount} 个问题");
        if (drawCount > 0) parts.Add($"{drawCount} 次出图");
        var summary = parts.Count == 0 ? "空记录" : string.Join(" · ", parts);
        var meta = $"{session.UpdatedAt:HH:mm} · {summary}";
        if (showDate)
            meta = $"{session.UpdatedAt:MM-dd} {meta}";
        Meta = meta;
    }

    public AiStoredSession Session { get; }

    /// <summary>这段记录只画过图：列表上挂图片图标；聊过天的记录挂对话图标。</summary>
    public bool IsDraw { get; }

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
    public AiAttachment(AiImage image, Bitmap preview, string name, string storeName = "")
    {
        Image = image;
        Preview = preview;
        Name = name;
        StoreName = storeName;
    }

    public AiImage Image { get; }

    public Bitmap Preview { get; }

    public string Name { get; }

    /// <summary>在本机会话图片目录里的文件名；空 = 还没落盘（或者落盘失败）。</summary>
    public string StoreName { get; set; }
}

/// <summary>输入框旁「技能」浮层里的一行：点一下把技能名写进输入框。</summary>
public sealed class AiComposerSkillItem
{
    public AiComposerSkillItem(AiSkill skill)
    {
        Id = skill.Id;
        Name = skill.Name;
        Enabled = skill.Enabled;
        Description = Brief(skill.Description, 120);
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public bool Enabled { get; }

    public bool IsDisabled => !Enabled;

    public string Tip => IsDisabled ? "已停用，可在设置里启用" : "点击添加到输入框";

    /// <summary>写进输入框的短句；名称和 id 不同时把 id 也带上，模型一眼认出是哪个技能。</summary>
    public string Snippet
    {
        get
        {
            var label = string.Equals(Name, Id, StringComparison.OrdinalIgnoreCase)
                ? $"「{Name}」"
                : $"「{Name}」（{Id}）";
            return $"使用技能{label}";
        }
    }

    private static string Brief(string? text, int max)
    {
        var t = (text ?? "").Replace('\n', ' ').Trim();
        return t.Length > max ? t[..max] + "…" : t;
    }
}

/// <summary>
/// 对话流里的一条：对话气泡与绘图气泡共用这一条流，按出现顺序排在一起。
/// </summary>
public abstract partial class AiEntry : ObservableObject
{
    public required string Kind { get; init; }

    [ObservableProperty] private string _text = "";

    /// <summary>气泡下方操作条的提示文字：对话与绘图共用同一套按钮，只在两种气泡上换措辞。</summary>
    public virtual string EditTip => "编辑后发送";

    public virtual string RestartTip => "以这句话重新开始对话";
}

/// <summary>搜图卡片上排在前面的推荐对象：一个按钮对应 AI 对照本地清单挑出的一个候选。</summary>
public sealed class AiSuggestedIconOption : ObservableObject
{
    private readonly AiBubble _bubble;

    public AiSuggestedIconOption(AiBubble bubble, AiIconTarget target)
    {
        _bubble = bubble;
        Target = target;
        UseCommand = new RelayCommand(() => bubble.UseSuggestedIconTarget(Target));
    }

    public AiIconTarget Target { get; }

    public string ActionText => $"替换「{Target.Label}」图标";

    /// <summary>已经选中它了就不再重复列出这个按钮，改由「已选「XX」」显示。</summary>
    public bool IsSelected => _bubble.IsIconTargetSelected(Target);

    public IRelayCommand UseCommand { get; }

    public void RefreshSelected() => OnPropertyChanged(nameof(IsSelected));
}

/// <summary>对话里的一行气泡：用户、助手、工具调用记录或错误提示。</summary>
public partial class AiBubble : AiEntry
{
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

    /// <summary>单行思考提示：模型想的时候在工具行上方跳点，拿到正文或开始调工具就收掉。</summary>
    public bool IsThinking => Kind == "thinking";
    public bool IsError => Kind == "error";

    /// <summary>写操作的确认卡：列出将要执行的几项，等用户点确认。</summary>
    public bool IsConfirm => Kind == "confirm";

    /// <summary>选择卡：让用户勾选要控制的灯 / 设备，选完才继续。</summary>
    public bool IsPick => Kind == "pick";

    /// <summary>网上搜图换图标卡：铺出候选图片，点一张就设为图标。</summary>
    public bool IsImagePick => Kind == "imgpick";

    /// <summary>换图标完成后的反馈卡：单独叠在候选卡片后面显示「原图标 → 新图标 · 已替换」。</summary>
    public bool IsIconResult => Kind == "iconresult";

    /// <summary>助手一侧的气泡、确认卡与选择卡都挂 AI 头像。</summary>
    public bool FromAssistant => Kind is "assistant" or "confirm" or "pick" or "imgpick" or "iconresult";

    /// <summary>确认卡主按钮的字：新建场景 / 自动化时写「创建」，改已有写「保存」，其余写「执行」。</summary>
    [ObservableProperty] private string _confirmLabel = "执行";

    public bool ShowPickButtons => IsPick && IsPending;

    /// <summary>选择卡的候选列表。</summary>
    [ObservableProperty] private IReadOnlyList<AiPickOption> _pickOptions = [];

    public bool HasPickOptions => PickOptions.Count > 0;

    /// <summary>是否允许多选（false 时勾一个会自动取消其它）。</summary>
    [ObservableProperty] private bool _pickMulti = true;

    /// <summary>选择卡带输入框：允许用户不打勾、直接填内容（可与选项并存）。</summary>
    [ObservableProperty] private bool _pickAllowInput;

    /// <summary>输入框里的提示文字。</summary>
    [ObservableProperty] private string _pickInputHint = "也可以直接输入…";

    /// <summary>用户在输入框里填写的内容。</summary>
    [ObservableProperty] private string _pickInputText = "";

    /// <summary>选择卡是否显示输入框。</summary>
    public bool ShowPickInput => IsPick && PickAllowInput;

    // ===== 网上搜图换图标卡 =====

    /// <summary>候选图片格子。</summary>
    [ObservableProperty] private IReadOnlyList<AiImageOption> _imageOptions = [];

    public bool HasImageOptions => ImageOptions.Count > 0;

    /// <summary>当前选中的候选图：确认替换 / 另存为 / 下载都以它为准；换一批或重新搜图时清空。</summary>
    [ObservableProperty] private AiImageOption? _selectedImageOption;

    public bool HasSelectedImage => SelectedImageOption is not null;

    partial void OnImageOptionsChanged(IReadOnlyList<AiImageOption> value)
    {
        SelectedImageOption = null;
        OnPropertyChanged(nameof(HasImageOptions));
        OnPropertyChanged(nameof(ShowImagePickGrid));
        OnPropertyChanged(nameof(ShowImagePickHint));
        OnPropertyChanged(nameof(ShowImagePickPrimary));
    }

    partial void OnSelectedImageOptionChanged(AiImageOption? value)
    {
        OnPropertyChanged(nameof(HasSelectedImage));
        OnPropertyChanged(nameof(ShowImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(CanConfirmImagePick));
    }

    /// <summary>AI 已经从用户的话里认出要换图标的对象：卡片主按钮直接写「设为 XX 图标」。</summary>
    [ObservableProperty] private bool _hasPresetIconTarget;

    /// <summary>明确换图标时 AI 识别出的对象名（确认提示文案用）。</summary>
    [ObservableProperty] private string _presetIconTargetLabel = "";

    /// <summary>通用搜图时家里有可选作图标的对象（设备 / 房间 / 场景）。</summary>
    [ObservableProperty] private bool _hasIconTargets;

    /// <summary>AI 对照本地清单选出的候选对象（可能一个，也可能找到多个都列出来）：卡片上并排给出，点哪个就当选中哪个。</summary>
    [ObservableProperty] private IReadOnlyList<AiSuggestedIconOption> _suggestedIconOptions = [];

    /// <summary>通用搜图里用户选中的图标对象；确认后就把选中的图设成它的图标。</summary>
    [ObservableProperty] private AiIconTarget? _selectedIconTarget;

    public bool HasSelectedIconTarget => SelectedIconTarget is not null;

    public bool ShowIconTargetPicker => IsImagePick && IsPending && !ImagePickLoading && !ImagePickBusy
                                        && !HasPresetIconTarget && HasIconTargets;

    /// <summary>还有没被选中的推荐对象时，选项行最前面亮出它们的「替换「XX」图标」。</summary>
    public bool ShowSuggestedIconOption => ShowIconTargetPicker && SuggestedIconOptions.Any(o => !o.IsSelected);

    public bool IsIconTargetSelected(AiIconTarget? target) => SameIconTarget(SelectedIconTarget, target);

    /// <summary>模型给出的一个或多个推荐对象（本地核对通过后才落到卡片上）。</summary>
    public void SetSuggestedIconTargets(IReadOnlyList<AiIconTarget> targets)
    {
        SuggestedIconOptions = targets.Select(t => new AiSuggestedIconOption(this, t)).ToList();
    }

    public string SelectedIconTargetText => SelectedIconTarget is { } picked ? $"已选「{picked.Label}」" : "";

    /// <summary>选对象入口的文案：还没选叫「选择…」，选过了叫「更换…」。</summary>
    public string IconTargetPickerText => HasSelectedIconTarget ? "更换…" : "选择其他设备 / 房间 / 场景…";

    /// <summary>AI 已识别目标时的主按钮文案：设为「客厅空调」图标。</summary>
    [ObservableProperty] private string _presetIconPrimaryText = "设为图标";

    public string ImagePickPrimaryText => HasPresetIconTarget
        ? PresetIconPrimaryText
        : SelectedIconTarget is { } picked ? $"设为「{picked.Label}」图标" : "设为图标";

    public bool ShowImagePickPrimary => ShowImagePickButtons && HasImageOptions;

    /// <summary>通用搜图卡片的关闭按钮文案；明确换图标时仍叫「取消」。</summary>
    [ObservableProperty] private string _imagePickCancelText = "取消";

    partial void OnHasPresetIconTargetChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowIconTargetPicker));
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
        OnPropertyChanged(nameof(CanConfirmImagePick));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(ImagePickPrimaryText));
        OnPropertyChanged(nameof(ImagePickConfirmHint));
    }

    partial void OnPresetIconTargetLabelChanged(string value)
    {
        OnPropertyChanged(nameof(ImagePickConfirmHint));
    }

    partial void OnPresetIconPrimaryTextChanged(string value)
        => OnPropertyChanged(nameof(ImagePickPrimaryText));

    partial void OnHasIconTargetsChanged(bool value)
        => OnPropertyChanged(nameof(ShowIconTargetPicker));

    partial void OnSuggestedIconOptionsChanged(IReadOnlyList<AiSuggestedIconOption> value)
    {
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
    }

    partial void OnSelectedIconTargetChanged(AiIconTarget? value)
    {
        foreach (var option in SuggestedIconOptions) option.RefreshSelected();
        OnPropertyChanged(nameof(HasSelectedIconTarget));
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
        OnPropertyChanged(nameof(SelectedIconTargetText));
        OnPropertyChanged(nameof(IconTargetPickerText));
        OnPropertyChanged(nameof(ImagePickPrimaryText));
        OnPropertyChanged(nameof(ImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(CanConfirmImagePick));
    }

    private static bool SameIconTarget(AiIconTarget? a, AiIconTarget? b)
        => a is not null && b is not null
           && a.Scope == b.Scope && string.Equals(a.Key, b.Key, StringComparison.Ordinal);

    /// <summary>通用搜图里选定 / 换掉图标对象：同时把对比条里的「原图标」换成新对象正在用的图标。</summary>
    public void SetIconTarget(AiIconTarget? target)
    {
        if (SameIconTarget(SelectedIconTarget, target) && (target is null || BeforeIconImage == target.BeforeImage)) return;
        BeforeIconImage = target?.BeforeImage;
        SelectedIconTarget = target;
        if (ImagePickStatus.Length > 0) ImagePickStatus = "";
    }

    /// <summary>点某个推荐对象：把它设为要换图标的对象。</summary>
    public void UseSuggestedIconTarget(AiIconTarget target)
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy) return;
        SetIconTarget(target);
    }

    /// <summary>点「选择 / 更换…」：由窗口弹出全局设备选择弹窗挑对象。</summary>
    [RelayCommand]
    private void PickIconTarget()
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy) return;
        PickIconTargetRequested?.Invoke();
    }

    /// <summary>用户点「选择 / 更换…」，由窗口弹出设备选择弹窗。</summary>
    public event Action? PickIconTargetRequested;

    /// <summary>单击候选图只是切换选中：不动任何图标，等用户点「确认替换」。</summary>
    public void SelectImage(AiImageOption option)
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy) return;
        foreach (var item in ImageOptions) item.IsSelected = ReferenceEquals(item, option);
        SelectedImageOption = option;
        if (ImagePickStatus.Length > 0) ImagePickStatus = "";
    }

    /// <summary>正在搜图 / 下载缩略图：显示一行加载提示，暂时收起按钮。</summary>
    [ObservableProperty] private bool _imagePickLoading;

    partial void OnImagePickLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowImagePickButtons));
        OnPropertyChanged(nameof(ShowImagePickHint));
        OnPropertyChanged(nameof(ShowImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(ShowIconTargetPicker));
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
        OnPropertyChanged(nameof(ShowImagePickPrimary));
        OnPropertyChanged(nameof(CanConfirmImagePick));
    }

    /// <summary>正在下载 / 保存 / 另存：操作期间按钮不可点，避免连点。</summary>
    [ObservableProperty] private bool _imagePickBusy;

    partial void OnImagePickBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowImagePickButtons));
        OnPropertyChanged(nameof(ShowImagePickHint));
        OnPropertyChanged(nameof(ShowImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(ShowIconTargetPicker));
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
        OnPropertyChanged(nameof(ShowImagePickPrimary));
        OnPropertyChanged(nameof(CanConfirmImagePick));
    }

    /// <summary>卡片底部的一行状态：加载 / 保存 / 已下载 / 另存为路径 / 没搜到 / 没有更多了 / 单张下载失败。</summary>
    [ObservableProperty] private string _imagePickStatus = "";

    public bool HasImagePickStatus => ImagePickStatus.Length > 0;

    partial void OnImagePickStatusChanged(string value) => OnPropertyChanged(nameof(HasImagePickStatus));

    /// <summary>明确告诉用户「确认替换」会把这个对象的图标换成选中的这张。</summary>
    public string ImagePickConfirmHint
    {
        get
        {
            var label = HasPresetIconTarget ? PresetIconTargetLabel : SelectedIconTarget?.Label;
            return !string.IsNullOrWhiteSpace(label)
                ? $"确认后会把「{label}」的图标换成选中的这张，并保存到图标库"
                : "确认后会把选中的图片设为所选对象的图标，并保存到图标库";
        }
    }

    /// <summary>还有下一页可以「换一批」；翻到尽头后按钮隐藏。</summary>
    [ObservableProperty] private bool _canMoreImagePick = true;

    /// <summary>「单击选中 · 双击看大图」提示只在等待挑选时显示。</summary>
    public bool ShowImagePickHint => IsImagePick && IsPending && !ImagePickLoading && !ImagePickBusy && HasImageOptions;

    public bool ShowImagePickButtons => IsImagePick && IsPending && !ImagePickLoading && !ImagePickBusy;

    /// <summary>选中了图才亮出提示与「设为图标」按钮；已经指定对象时才有原图标 → 新图标对比。</summary>
    public bool ShowImagePickConfirmHint => IsImagePick && IsPending && !ImagePickLoading && !ImagePickBusy && HasSelectedImage;

    /// <summary>已经有明确要换图标的对象（AI 认出的，或通用搜图里选好的）。</summary>
    public bool HasResolvedIconTarget => HasPresetIconTarget || SelectedIconTarget is not null;

    public bool ShowImagePickCompare => ShowImagePickConfirmHint && HasResolvedIconTarget;

    public bool CanConfirmImagePick => ShowImagePickConfirmHint && HasResolvedIconTarget;

    /// <summary>换图前这个对象正在用的图标：选中候选后跟新图并排对比；拿不到为空，界面显示占位。</summary>
    [ObservableProperty] private IImage? _beforeIconImage;

    public bool HasBeforeIconImage => BeforeIconImage is not null;

    partial void OnBeforeIconImageChanged(IImage? value) => OnPropertyChanged(nameof(HasBeforeIconImage));

    /// <summary>换完后的新图标：结果反馈卡展示「原图标 → 新图标」对比，回看存档也照这个样式摆。</summary>
    [ObservableProperty] private IImage? _afterIconImage;

    /// <summary>结果反馈卡上的「原图标 → 新图标」对比条。</summary>
    public bool ShowIconResultCompare => IsIconResult && AfterIconImage is not null;

    partial void OnAfterIconImageChanged(IImage? value) => OnPropertyChanged(nameof(ShowIconResultCompare));

    /// <summary>用户点了「取消」：流程停了、不替换图标，但候选图片卡片继续保留在对话里可看。</summary>
    [ObservableProperty] private bool _imagePickCancelled;

    partial void OnImagePickCancelledChanged(bool value) => OnPropertyChanged(nameof(ShowImagePickGrid));

    /// <summary>用户已确认替换：原候选卡片锁住不再操作，图片网格继续留在原位，下面另叠一张结果反馈卡。</summary>
    [ObservableProperty] private bool _imagePickFinished;

    partial void OnImagePickFinishedChanged(bool value) => OnPropertyChanged(nameof(ShowImagePickGrid));

    /// <summary>候选图网格在等待挑选、取消后保留查看、替换完成后原样保留时显示。</summary>
    public bool ShowImagePickGrid => IsImagePick && HasImageOptions && (IsPending || ImagePickCancelled || ImagePickFinished);

    /// <summary>用户确认替换后的图标 PNG（已保存成功），存档时随气泡一起落盘。</summary>
    public byte[]? PickedIconBytes { get; set; }

    /// <summary>用户点「换一批」，由对话循环再搜下一页。</summary>
    public event Action? ImagePickMoreRequested;

    /// <summary>用户点「取消」，由对话循环收尾。</summary>
    public event Action? ImagePickCancelRequested;

    /// <summary>用户点「确认替换」：下载并设为图标。</summary>
    public event Action? ImagePickConfirmRequested;

    /// <summary>用户点「另存为…」：下载原图后弹系统保存框。</summary>
    public event Action? ImagePickSaveAsRequested;

    /// <summary>用户点「下载」：保存到图标设置的「已下载」库。</summary>
    public event Action? ImagePickDownloadRequested;

    [RelayCommand]
    private void MoreImagePick()
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy) return;
        ImagePickMoreRequested?.Invoke();
    }

    [RelayCommand]
    private void CancelImagePick()
    {
        if (!IsImagePick || !IsPending) return;
        ImagePickCancelRequested?.Invoke();
    }

    [RelayCommand]
    private void ConfirmImagePick()
    {
        if (!CanConfirmImagePick) return;
        ImagePickConfirmRequested?.Invoke();
    }

    [RelayCommand]
    private void SaveImageAs()
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy || !HasSelectedImage) return;
        ImagePickSaveAsRequested?.Invoke();
    }

    [RelayCommand]
    private void DownloadImage()
    {
        if (!IsImagePick || !IsPending || ImagePickLoading || ImagePickBusy || !HasSelectedImage) return;
        ImagePickDownloadRequested?.Invoke();
    }

    /// <summary>至少勾中一项、或输入了内容，主按钮才可点。</summary>
    public bool CanPickConfirm => PickOptions.Any(o => o.IsSelected)
                                  || (PickAllowInput && !string.IsNullOrWhiteSpace(PickInputText));

    /// <summary>选择卡主按钮的字：多选且有候选时「下一步」，单选或只输入时「确定」。</summary>
    public string PickConfirmLabel => PickMulti && HasPickOptions ? "下一步" : "确定";

    /// <summary>勾选变化后通知界面刷新按钮可用状态。</summary>
    public void NotifyPickChanged() => OnPropertyChanged(nameof(CanPickConfirm));

    partial void OnPickInputTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanPickConfirm));
    }

    partial void OnPickAllowInputChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPickInput));
        OnPropertyChanged(nameof(CanPickConfirm));
    }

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
        OnPropertyChanged(nameof(PickConfirmLabel));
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
        OnPropertyChanged(nameof(ShowImagePickHint));
        OnPropertyChanged(nameof(ShowImagePickGrid));
        OnPropertyChanged(nameof(ShowImagePickButtons));
        OnPropertyChanged(nameof(ShowImagePickConfirmHint));
        OnPropertyChanged(nameof(ShowImagePickCompare));
        OnPropertyChanged(nameof(ShowIconTargetPicker));
        OnPropertyChanged(nameof(ShowSuggestedIconOption));
        OnPropertyChanged(nameof(ShowImagePickPrimary));
        OnPropertyChanged(nameof(ShowIconResultCompare));
        OnPropertyChanged(nameof(CanConfirmImagePick));
    }

    /// <summary>确认卡的明细行：可改方案名的创建项带输入框，其余写操作是一行静态说明。</summary>
    [ObservableProperty] private IReadOnlyList<AiConfirmItem> _confirmItems = [];

    public bool HasConfirmItems => ConfirmItems.Count > 0;

    /// <summary>所有可改名项都通过校验，主按钮才可点。</summary>
    public bool CanConfirm => ConfirmItems.All(i => !i.Editable || i.Error.Length == 0);

    /// <summary>名称校验变化后通知界面刷新按钮可用状态。</summary>
    public void NotifyConfirmChanged() => OnPropertyChanged(nameof(CanConfirm));

    partial void OnConfirmItemsChanged(IReadOnlyList<AiConfirmItem> value)
    {
        OnPropertyChanged(nameof(HasConfirmItems));
        OnPropertyChanged(nameof(CanConfirm));
    }

    /// <summary>用户点了执行 / 取消，视图模型据此继续这一轮。</summary>
    public event Action<bool>? Decided;

    [RelayCommand]
    private void Confirm()
    {
        if (!IsPending || !CanConfirm) return;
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

    /// <summary>这一行工具进度还在跑：界面据此显示转圈，跑完立刻停掉换成静态圆点。</summary>
    [ObservableProperty] private bool _toolRunning;

    /// <summary>落盘用的一行文字：还在跑的进度去掉「正在」前缀，回看时不会像卡住一样。</summary>
    public string SnapshotText => IsTool ? ComposeToolText(running: false) : Text;

    /// <summary>回看旧记录时把工具行的合并次数与失败标记摆回去。</summary>
    public void RestoreToolState(int count, bool failed)
    {
        ToolCount = Math.Max(1, count);
        ToolFailed = failed;
        ToolRunning = false;
    }

    private string _detail = "";
    private bool _running;
    private string _failReason = "";

    /// <summary>开始一次新的调用。</summary>
    public void StartTool(string detail)
    {
        ToolCount = 1;
        _detail = detail;
        _running = true;
        ToolRunning = true;
        Render();
    }

    /// <summary>并入下一次同类调用。</summary>
    public void AddTool(string detail)
    {
        ToolCount++;
        _detail = detail;
        _running = true;
        ToolRunning = true;
        Render();
    }

    /// <summary>同一行进度换个说法（如「正在校验户型…」），不增加次数。</summary>
    public void SetToolDetail(string detail)
    {
        _detail = detail;
        _running = true;
        ToolRunning = true;
        Render();
    }

    public void FinishTool(bool ok, string? failReason = null)
    {
        _running = false;
        ToolRunning = false;
        ToolFailed |= !ok;
        if (!ok && !string.IsNullOrWhiteSpace(failReason)) _failReason = failReason.Trim();
        Render();
    }

    public void CancelTool()
    {
        _running = false;
        ToolRunning = false;
        ToolFailed = false;
        _failReason = "";
        _detail = _detail.Length > 0 ? $"{_detail} · 已取消" : "已取消";
        Render();
    }

    /// <summary>一行中文进度，不带任何 JSON 原文。</summary>
    private void Render() => Text = ComposeToolText(_running);

    private string ComposeToolText(bool running)
    {
        if (ToolCount > 1)
        {
            return $"{ToolLabel} · {ToolCount} 次" + (ToolFailed ? "，有失败" : "");
        }

        var body = string.IsNullOrEmpty(_detail) ? ToolLabel : $"{ToolLabel} · {_detail}";
        if (ToolFailed) return $"{body} · 失败" + (_failReason.Length > 0 ? $"：{_failReason}" : "");
        return running ? $"正在{body}" : body;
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
    private const int MaxRounds = 10;

    [ObservableProperty] private bool _showLongChatHint;
    [ObservableProperty] private string _longChatHintText = "对话较长，建议新开一个对话";

    private const int LongChatSoftTokens = 24000;
    private const int LongChatHardTokens = 48000;

    /// <summary>粗估当前整段会话要带回模型的历史 token 数（中文按 1 字≈1 token，其余按 4 字符≈1 token）。</summary>
    private int EstimateHistoryTokens()
    {
        var total = 0;
        foreach (var turn in _history)
        {
            var text = turn.Text ?? "";
            var cjk = 0;
            var other = 0;
            foreach (var ch in text)
            {
                if (ch >= 0x2E80) cjk++;
                else other++;
            }
            total += cjk + other / 4 + 4;
            if (turn.Images is { Count: > 0 } imgs) total += imgs.Count * 1200;
        }
        return total;
    }

    private void RefreshHistoryHint()
    {
        var tokens = EstimateHistoryTokens();
        ShowLongChatHint = tokens >= LongChatSoftTokens;
        LongChatHintText = tokens >= LongChatHardTokens
            ? "对话很长了，继续聊会更慢，建议新开一个对话"
            : "对话较长，建议新开一个对话";
    }

    private readonly List<AiTurn> _history = new();
    private Func<AiHomeSnapshot>? _snapshot;
    private Func<MijiaClient?>? _client;
    private Action<string>? _log;
    private Action? _openSettings;
    private Func<Task>? _refresh;
    private Func<MijiaDevice, CancellationToken, Task<(string? Path, string? Error)>>? _captureCamera;
    private Func<MijiaDevice, CameraPtzMoveRequest, bool, CancellationToken, Task<CameraPtzMoveResult>>? _moveCameraPtz;
    private CancellationTokenSource? _cts;

    /// <summary>账号上下文版本：切号 / 退出时 +1，旧账号发出的确认卡 / 场景执行在这里失效。</summary>
    private int _accountEpoch;

    /// <summary>流式正文的缓冲：读取线程只往这里塞，UI 线程按帧取一次，避免每个 token 都排一次版。</summary>
    private readonly StringBuilder _streamBuffer = new();
    private readonly object _streamLock = new();
    private AiBubble? _streamBubble;
    private bool _streamFlushQueued;
    private AiBubble? _thinkingBubble;
    private DispatcherTimer? _thinkingTimer;
    private int _thinkingFrame;

    /// <summary>流式正文有新增：窗口据此把正文贴到底。</summary>
    public event Action? Streamed;

    /// <summary>全部存档（含已归档），界面上按当前分栏过滤。</summary>
    private readonly List<AiStoredSession> _sessions = new();

    /// <summary>当前这段对话对应的存档 id；首次落盘时才生成。</summary>
    private string? _sessionId;

    /// <summary>统一的对话消息流：对话气泡与绘图气泡按出现顺序排在一起。</summary>
    public ObservableCollection<AiEntry> Messages { get; } = new();

    /// <summary>AI 一侧的虚拟头像（内嵌资源）。</summary>
    public Bitmap? AiAvatar { get; }

    /// <summary>用户头像：账号头像拿不到时退回首字占位。</summary>
    public Bitmap? UserAvatar { get; }

    public bool HasUserAvatar => UserAvatar is not null;

    public bool ShowUserInitial => UserAvatar is null;

    public string UserInitial => "我";

    public ObservableCollection<AiSuggestion> Suggestions { get; } =
    [
        new("帮我写一条请假申请"),
        new("帮家里做一次体检"),
        new("哪些设备离线了"),
        new("把客厅的灯关掉"),
    ];

    [ObservableProperty] private string _input = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isConfigured;
    [ObservableProperty] private bool _hasMessages;
    [ObservableProperty] private string _selectedModelKey = "";
    [ObservableProperty] private bool _isPinned;
    [ObservableProperty] private bool _isChatOpen = true;
    [ObservableProperty] private bool _isHistoryOpen;

    /// <summary>能力清单整页：说明 AI 能做什么、做不到什么，从标题栏或欢迎卡进入。</summary>
    [ObservableProperty] private bool _isCapabilityOpen;

    /// <summary>绘图页：和对话共用这一个窗口与标题栏，配置和画好的图都留在视图模型上。</summary>
    public AiDrawVm Draw { get; } = new();

    /// <summary>对话模型设置：就地一页，和绘图设置同一层浮层，不再跳主设置窗口。</summary>
    public AiChatConfigVm Config { get; } = new();

    /// <summary>语音识别设置：和对话 / 绘图设置同一层浮层，凭证读写的是同一份语音识别配置（ai.db）。</summary>
    public SpeechSettingsVm Speech { get; } = new();

    /// <summary>功能开关：管家能做的事一项项列出来，每项一个开关，改动即时生效。</summary>
    public AiFeatureSettingsVm Features { get; } = new();

    /// <summary>true = 下一次操作是绘图；false = 下一次操作是对话。两种气泡同处一条消息流。</summary>
    [ObservableProperty] private bool _isDrawMode;

    /// <summary>true = 下一次操作是 3D Home 户型（生成 / 修改户型编辑器里的当前方案）。与绘图互斥。</summary>
    [ObservableProperty] private bool _isFloorPlanMode;

    /// <summary>普通对话模式（既不是绘图，也不是 3D Home）。</summary>
    public bool IsChatMode => !IsDrawMode && !IsFloorPlanMode;

    /// <summary>3D Home 专属标签是否露出：功能开关打开、且户型编辑器正开着（窗口间桥已挂上）。</summary>
    public bool FloorPlanEnabled => AiConfigStore.IsFeatureEnabled(AiFeatures.FloorPlanAi) && FloorPlanAiBridge.Host is not null;

    /// <summary>两个模型下拉各自什么时候露面：没配模型不占位置，另一种模式下也让位。</summary>
    public bool ShowChatModelPicker => HasModels && !IsDrawMode && IsConfigured;

    public bool ShowDrawModelPicker => IsDrawMode && Draw.ModelOptions.Count > 0;

    /// <summary>底栏对话部分（麦克风、图片、发送）：只在「对话模式 + 已配置」时露面。</summary>
    public bool ShowChatComposer => !IsDrawMode && IsConfigured;

    /// <summary>底栏外框：对话与绘图共用一块，切到谁下一步就做谁。</summary>
    public bool ShowComposer => IsDrawMode || ShowChatComposer;

    /// <summary>底栏「AI 能做什么」入口：只在对话模式且已有消息时占位，空态整块收起，不给底栏多留一段间距。</summary>
    public bool ShowFootLink => ShowChatComposer && HasMessages && !IsFloorPlanMode;

    /// <summary>空态卡片：未配置的引导只给对话模式；对话欢迎卡与绘图引导卡各按当前模式露一张。</summary>
    public bool ShowChatUnconfigured => !IsDrawMode && !IsConfigured;

    public bool ShowChatWelcome => IsChatMode && IsConfigured && !HasMessages;

    public bool ShowFloorPlanWelcome => IsFloorPlanMode && IsConfigured && !HasMessages;

    public bool ShowDrawWelcome => IsDrawMode && !HasMessages;

    /// <summary>语音输入法快捷键（如 Fn），由主视图模型在快捷键变动时同步过来；空串表示没绑 / 已停用。</summary>
    private string _voiceHotkeyHint = "";

    public void SetVoiceHotkeyHint(string hint)
    {
        hint ??= "";
        if (_voiceHotkeyHint == hint) return;
        _voiceHotkeyHint = hint;
        OnPropertyChanged(nameof(InputWatermark));
        OnPropertyChanged(nameof(VoiceMicTip));
    }

    /// <summary>麦克风按钮的悬停气泡：当前语音输入法有快捷键时把用法一起说清。</summary>
    public string VoiceMicTip => string.IsNullOrEmpty(_voiceHotkeyHint)
        ? "语音输入：点一下开始，再点一下停止；按住说话，松开结束"
        : $"语音输入：点一下开始，再点一下停止；按住说话，松开结束\n长按 {_voiceHotkeyHint} 说话，短按 {_voiceHotkeyHint} 开关";

    /// <summary>输入框占位文案：按当前模式换口径；语音输入法绑了快捷键时在气泡里顺手提示。</summary>
    public string InputWatermark => IsFloorPlanMode
        ? "让 AI 改户型：移动墙、加门窗、改房间名"
        : string.IsNullOrEmpty(_voiceHotkeyHint) || !ShowMicButton
            ? "说点什么：问知识、读链接、管家里"
            : $"说点什么：问知识、读链接、管家里 · 长按 {_voiceHotkeyHint} 说话";

    /// <summary>右上角的「清空」只要当前会话有内容就露头。</summary>
    public bool CanClearCurrent => HasMessages;

    /// <summary>标题栏三枚动作钮的提示与记录页文案：对话与绘图合并成一条会话后不再分两套。</summary>
    public string NewActionTip => "新建对话";

    public string HistoryActionTip => "历史记录";

    public string ClearActionTip => "清空会话";

    public string HistoryTitle => "历史记录";

    public string HistoryNewLabel => "新建对话";

    public string HistoryPrivacyText => "对话和绘图只保存在本机";

    /// <summary>整页浮层（能力清单 / 绘图设置 / 对话模型设置 / 语音设置）是否展开：共用一个 Overlay；
    /// 历史记录是窗口级的右侧侧边栏，独立在弹窗外层，不算在这里。</summary>
    public bool IsFullOverlayOpen => IsCapabilityOpen || Draw.IsConfigOpen || Config.IsConfigOpen
                                     || Speech.IsConfigOpen || Features.IsConfigOpen;

    partial void OnIsDrawModeChanged(bool value)
    {
        if (value && IsFloorPlanMode) IsFloorPlanMode = false;
        NotifyModeDependents();
        if (value)
        {
            if (!Draw.ModelReady) RevealModelHint(nudge: false);
        }
        else if (IsConfigured && !ChatModelReady)
        {
            RevealModelHint(nudge: false);
        }
    }

    partial void OnIsFloorPlanModeChanged(bool value)
    {
        if (value && IsDrawMode) IsDrawMode = false;
        NotifyModeDependents();
        if (value && IsConfigured && !ChatModelReady) RevealModelHint(nudge: false);
    }

    private void NotifyModeDependents()
    {
        IsSkillsMenuOpen = false;
        OnPropertyChanged(nameof(IsChatMode));
        OnPropertyChanged(nameof(ShowChatModelPicker));
        OnPropertyChanged(nameof(ShowDrawModelPicker));
        OnPropertyChanged(nameof(ShowChatComposer));
        OnPropertyChanged(nameof(ShowSkillsEntry));
        OnPropertyChanged(nameof(ShowComposer));
        OnPropertyChanged(nameof(ShowFootLink));
        OnPropertyChanged(nameof(ShowChatUnconfigured));
        OnPropertyChanged(nameof(ShowChatWelcome));
        OnPropertyChanged(nameof(ShowFloorPlanWelcome));
        OnPropertyChanged(nameof(ShowDrawWelcome));
        OnPropertyChanged(nameof(InputWatermark));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(CanClearCurrent));
        OnPropertyChanged(nameof(ShowModelHint));
        OnPropertyChanged(nameof(ModelHintText));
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

    /// <summary>绘图功能开关：关掉后底栏不再露「绘图」。</summary>
    public bool DrawEnabled => AiConfigStore.IsFeatureEnabled(AiFeatures.AiDraw);

    /// <summary>语音输入功能开关：关掉后麦克风收起。</summary>
    public bool ShowMicButton => AiConfigStore.IsFeatureEnabled(AiFeatures.VoiceInput);

    /// <summary>技能功能开关：关掉后输入框旁的「技能」入口收起。</summary>
    public bool ShowSkillsButton => AiConfigStore.IsFeatureEnabled(AiFeatures.Skills);

    /// <summary>底栏模型下拉右边的「技能」入口：仅对话模式且已配置时露面。</summary>
    public bool ShowSkillsEntry => ShowSkillsButton && ShowChatComposer && !IsFloorPlanMode;

    /// <summary>输入框旁「技能」浮层里列出的全部已安装技能。</summary>
    public ObservableCollection<AiComposerSkillItem> ComposerSkills { get; } = new();

    public bool HasComposerSkills => ComposerSkills.Count > 0;

    public bool NoComposerSkills => ComposerSkills.Count == 0;

    [ObservableProperty] private bool _isSkillsMenuOpen;

    /// <summary>重新扫描本机技能（含已停用的），供输入框旁的浮层展示。</summary>
    public void RefreshComposerSkills()
    {
        ComposerSkills.Clear();
        foreach (var skill in AiSkillStore.All())
            ComposerSkills.Add(new AiComposerSkillItem(skill));
        OnPropertyChanged(nameof(HasComposerSkills));
        OnPropertyChanged(nameof(NoComposerSkills));
    }

    /// <summary>点中浮层里的技能：把带技能名的短句加进输入框，光标跟到末尾。</summary>
    public void InsertComposerSkill(AiComposerSkillItem? skill)
    {
        if (skill is null || !skill.Enabled) return;
        var snippet = skill.Snippet;
        var text = (Input ?? "").TrimEnd();
        Input = text.Length == 0 ? snippet + "：" : text + " " + snippet + " ";
        IsSkillsMenuOpen = false;
        FocusInputRequested?.Invoke();
    }

    /// <summary>功能开关或总开关变了：把依赖开关的入口与提示一次性刷新，提示词按新开关重建。</summary>
    private void OnFeaturesChanged()
    {
        OnPropertyChanged(nameof(IsControlOff));
        OnPropertyChanged(nameof(DrawEnabled));
        OnPropertyChanged(nameof(FloorPlanEnabled));
        OnPropertyChanged(nameof(ShowMicButton));
        OnPropertyChanged(nameof(ShowSkillsButton));
        OnPropertyChanged(nameof(ShowSkillsEntry));
        if (!ShowSkillsButton) IsSkillsMenuOpen = false;
        OnPropertyChanged(nameof(CanAttachImage));
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(AttachHint));
        OnPropertyChanged(nameof(ShowVisionHint));

        if (!DrawEnabled && IsDrawMode) IsDrawMode = false;
        if (!FloorPlanEnabled && IsFloorPlanMode) IsFloorPlanMode = false;
        if (!ShowMicButton) AbortDictation();
        OnPropertyChanged(nameof(InputWatermark));
        OnPropertyChanged(nameof(VoiceMicTip));

        // 历史里的系统提示还是旧开关：下一轮 EnsureSystemPrompt 只替换不重建，这里先换掉
        if (_history.Count > 0 && _history[0].Role == "system")
            _history[0] = AiTurn.System(BuildSystemPrompt(_snapshot?.Invoke() ?? AiHomeSnapshot.Empty));
    }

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

    /// <summary>实时麦克风音量 0–1，驱动麦克风按钮里的流式声波动画。</summary>
    [ObservableProperty] private double _dictationLevel;

    private VolcAsrSession? _dictation;
    private bool _dictationConnecting;
    private bool _dictationStopPending;

    /// <summary>开始听之前输入框里已有的字，识别结果接在它后面。</summary>
    private string _dictationBase = "";

    /// <summary>点麦克风：没在听就开始，在听就收尾。识别结果只填输入框，发不发由用户决定。</summary>
    [RelayCommand]
    private async Task ToggleDictationAsync()
    {
        if (_dictation is not null)
        {
            await StopDictationAsync();
            return;
        }

        await StartDictationAsync();
    }

    /// <summary>语音输入法快捷键按下：切回对话页并立即开始收音；已经在听时不动，松手由调用方按短按 / 长按收尾。</summary>
    public void BeginHotkeyDictation()
    {
        if (IsDrawMode || IsFloorPlanMode) ShowChat();
        if (_dictation is null) _ = StartDictationAsync();
    }

    /// <summary>语音输入法快捷键松开 / 短按再按：结束本次收音，识别结果落回输入框。</summary>
    public void EndHotkeyDictation()
    {
        if (_dictation is not null) _ = StopDictationAsync();
    }

    /// <summary>系统入口 / 多步快捷键里的「语音输入法」：没在听就开始，在听就收尾。</summary>
    public void ToggleHotkeyDictation()
    {
        if (IsDrawMode || IsFloorPlanMode) ShowChat();
        if (_dictation is not null) _ = StopDictationAsync();
        else _ = StartDictationAsync();
    }

    /// <summary>窗口关掉时调用：别让麦克风留在后台继续听。</summary>
    public void AbortDictationOnClose() => AbortDictation();

    /// <summary>开始收音（轻点与按住共用）：连接期间就进入听的状态，界面立刻给反馈。</summary>
    [RelayCommand]
    private async Task StartDictationAsync()
    {
        if (_dictation is not null) return;
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.VoiceInput)) return;

        // 语音没配：底部提示按需出现，点麦克风才冒出来，再点就让那行抖一下
        if (!SpeechReady)
        {
            ShowSpeechHint = true;
            HideSpeechHintLater();
            SpeechHintNudge?.Invoke();
            return;
        }

        var session = new VolcAsrSession(SpeechConfigStore.Current);
        _dictationBase = (Input ?? "").Trim();
        session.PartialText += text => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_dictation, session))
                Input = _dictationBase.Length > 0 ? $"{_dictationBase} {text}" : text;
        });
        session.Level += level => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_dictation, session) && IsDictating) DictationLevel = level;
        });
        session.Completed += text => Dispatcher.UIThread.Post(() => FinishDictation(session, text));
        session.Failed += message => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_dictation, session)) return;
            FinishDictation(session, null);
            AddBubble("error", message);
        });

        _dictation = session;
        _dictationConnecting = true;
        _dictationStopPending = false;
        IsDictating = true;
        DictationLevel = 0;

        try
        {
            await session.StartAsync();
        }
        catch (Exception ex)
        {
            _dictationConnecting = false;
            if (!ReferenceEquals(_dictation, session)) return;   // 连接期间已被取消/收起
            _dictation = null;
            ClearDictationState();
            session.Dispose();
            AddBubble("error", ex is SpeechException ? ex.Message : $"语音输入起不来：{ex.Message}");
            return;
        }

        _dictationConnecting = false;
        if (!ReferenceEquals(_dictation, session)) return;

        // 连接期间用户已经松手/点了停止：连上后立刻收尾
        if (_dictationStopPending)
        {
            _dictationStopPending = false;
            ClearDictationState();
            VoiceBeep.PlayStop();
            await session.StopAsync();
            return;
        }

        VoiceBeep.PlayStart();
    }

    [RelayCommand]
    private async Task StopDictationAsync()
    {
        var session = _dictation;
        if (session is null) return;

        // 还在建连：先记下，等 Start 走完立即收尾
        if (_dictationConnecting)
        {
            _dictationStopPending = true;
            return;
        }
        if (!IsDictating) return;

        ClearDictationState();
        VoiceBeep.PlayStop();
        await session.StopAsync();
    }

    private void FinishDictation(VolcAsrSession session, string? text)
    {
        if (!ReferenceEquals(_dictation, session)) return;

        _dictation = null;
        _dictationConnecting = false;
        _dictationStopPending = false;
        ClearDictationState();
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
        _dictationConnecting = false;
        _dictationStopPending = false;
        ClearDictationState();
        session.Abort();
        session.Dispose();
    }

    private void ClearDictationState()
    {
        IsDictating = false;
        DictationLevel = 0;
    }

    /// <summary>当前模型收不收图：明显只吃文本的模型就不给发，免得白传一张再被拒；关了识图问答也不给发。</summary>
    public bool CanAttachImage => AiConfigStore.IsFeatureEnabled(AiFeatures.Vision) && AiVision.Supports(AiConfigStore.Current.Model);

    /// <summary>一次最多带几张，满了就把入口收起（模型收不收图不拦选图，换模型后还能直接发）。</summary>
    public bool CanAddImage => AiConfigStore.IsFeatureEnabled(AiFeatures.Vision) && Attachments.Count < AiImageCodec.MaxImages;

    /// <summary>当前模型的名字，提示用。</summary>
    public string CurrentModelName => AiConfigStore.Current.Model ?? "";

    /// <summary>发图按钮上的说明。</summary>
    public string AttachHint => AiConfigStore.IsFeatureEnabled(AiFeatures.Vision)
        ? $"发一张图（PNG / JPG，最多 {AiImageCodec.MaxImages} 张）：摄像头画面、设备铭牌、报错截图都能问"
        : "识图问答已关闭，可在 AI 管家设置 → AI能力里打开";

    /// <summary>语音识别有没有配好，面板底部据此给一行可点的引导。</summary>
    public bool SpeechReady => SpeechConfigStore.Current.IsConfigured;

    /// <summary>语音没配的提示：不常驻，点过麦克风才冒出来，也能手动关掉。</summary>
    [ObservableProperty] private bool _showSpeechHint;

    /// <summary>当前对话模型能不能直接用：地址和模型填了，非本机服务还要有 API Key。</summary>
    public bool ChatModelReady
    {
        get
        {
            var config = AiConfigStore.Current;
            if (!config.IsConfigured) return false;
            return IsLocalService(config) || !string.IsNullOrWhiteSpace(config.ApiKey);
        }
    }

    /// <summary>本机服务（Ollama / localhost）允许不填 Key。</summary>
    private static bool IsLocalService(AiProviderConfig config) =>
        string.Equals(config.Preset, AiPresets.Ollama, StringComparison.OrdinalIgnoreCase)
        || (Uri.TryCreate(config.BaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback);

    /// <summary>当前模式的模型没配好时，输入框上方提前亮出提示条，和语音未配置的提示同款。</summary>
    public bool ShowModelHint => IsDrawMode
        ? _showDrawModelHint && !Draw.ModelReady
        : _showChatModelHint && IsConfigured && !ChatModelReady;

    public string ModelHintText => IsDrawMode ? "当前绘图模型未配置，生成用不了" : "当前对话模型未配置，发送用不了";

    private bool _showChatModelHint = true;
    private bool _showDrawModelHint = true;
    private int _modelHintToken;

    /// <summary>模型没配好时又点了发送：不再真的发请求，让提示条亮出来并抖一下。</summary>
    public event Action? ModelHintNudge;

    [RelayCommand]
    private void OpenModelHintConfig()
    {
        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        CloseModelConfigPages();
        if (IsDrawMode) Draw.OpenConfigCommand.Execute(null);
        else Config.OpenConfigCommand.Execute(null);
    }

    [RelayCommand]
    private void DismissModelHint()
    {
        _modelHintToken++;
        if (IsDrawMode) _showDrawModelHint = false;
        else _showChatModelHint = false;
        OnPropertyChanged(nameof(ShowModelHint));
    }

    /// <summary>亮出当前模式的模型提示，12 秒后自己收起；nudge = 点发送时抖一下。</summary>
    private void RevealModelHint(bool nudge)
    {
        var draw = IsDrawMode;
        if (draw) _showDrawModelHint = true;
        else _showChatModelHint = true;
        OnPropertyChanged(nameof(ShowModelHint));
        var token = ++_modelHintToken;
        DispatcherTimer.RunOnce(() =>
        {
            if (token != _modelHintToken) return;
            if (draw) _showDrawModelHint = false;
            else _showChatModelHint = false;
            OnPropertyChanged(nameof(ShowModelHint));
        }, TimeSpan.FromSeconds(12));
        if (nudge) ModelHintNudge?.Invoke();
    }

    /// <summary>图选好了但当前模型不收图：提示换模型。</summary>
    public bool ShowVisionHint => Attachments.Count > 0 && !CanAttachImage;

    /// <summary>存图：解码、缩放到能发的大小，失败就往对话里说一句原因。</summary>
    public void AttachImage(string path) => AddAttachment(() => AiImageCodec.Load(path), Path.GetFileName(path));

    /// <summary>存剪贴板里粘进来的图：与选图同一个口径、同一排缩略图。</summary>
    public void AttachImageBytes(byte[] bytes) => AddAttachment(() => AiImageCodec.LoadBytes(bytes), "粘贴的图片");

    private void AddAttachment(Func<(AiImage Image, Bitmap Preview)> load, string name)
    {
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.Vision))
        {
            AddBubble("error", "识图问答已关闭，可在 AI 管家设置 → AI能力里打开");
            return;
        }

        if (Attachments.Count >= AiImageCodec.MaxImages)
        {
            AddBubble("error", $"一次最多发 {AiImageCodec.MaxImages} 张图");
            return;
        }

        try
        {
            var (image, preview) = load();
            Attachments.Add(new AiAttachment(image, preview, name));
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
        if (!ChatModelReady)
        {
            IsDrawMode = false;
            IsFloorPlanMode = false;
            CloseOverlays();
            RevealModelHint(nudge: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(prompt)) return;

        IsDrawMode = false;
        IsFloorPlanMode = false;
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

    public string HistoryEmptyText => ShowArchived ? "归档箱是空的" : "还没有记录";

    public string HistoryEmptyHint => ShowArchived ? "归档的内容会出现在这里" : "聊过的话、画过的图都会保存在这里";

    /// <summary>弹窗副标题：没配服务时写状态，配好了就让位给模型下拉。</summary>
    /// <summary>标题下的补充说明；留空时返回 null，模板里那一行整行不占高（空串会撑出一行空白）。</summary>
    public string? HeaderSubtitle => HasModels ? null : string.IsNullOrWhiteSpace(StatusText) ? null : StatusText;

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

    /// <summary>换图标卡里双击候选图：把位图交给窗口放大查看。</summary>
    public event Action<IImage>? ImagePreviewRequested;

    /// <summary>换图标卡点「另存为…」：窗口弹系统保存框写文件，返回成功路径 / 取消 / 失败原因。</summary>
    public event Func<byte[], string, string, Task<IconSaveAsResult>>? IconSaveAsRequested;

    /// <summary>换图标卡点「选择 / 更换…」：窗口弹出全局设备选择弹窗（设备 / 房间 / 场景），返回选中的对象。</summary>
    public event Func<IReadOnlyList<AiIconTarget>, AiIconTarget?, CancellationToken, Task<AiIconTarget?>>? IconTargetPickRequested;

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
            OnPropertyChanged(nameof(ShowFootLink));
            OnPropertyChanged(nameof(CanClearCurrent));
            OnPropertyChanged(nameof(ShowChatWelcome));
            OnPropertyChanged(nameof(ShowDrawWelcome));
        };

        // 绘图气泡直接排进同一条消息流：提示词、占位、出图、报错与对话气泡按时间混排
        Draw.AttachFeed(Messages);
        Draw.EnsureSessionId = () => _sessionId ??= Guid.NewGuid().ToString("N")[..12];
        Draw.SaveRequested = PersistNow;
        Draw.PromptProvider = () => Input;
        Draw.PromptClear = () => Input = "";
        Draw.IdeaChosen = idea =>
        {
            Input = idea;
            FocusInputRequested?.Invoke();
        };

        // 绘图设置浮层状态要透到窗口：Overlay 只有一层，记录页与设置页共用
        Draw.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AiDrawVm.IsConfigOpen))
                OnPropertyChanged(nameof(IsFullOverlayOpen));
            if (e.PropertyName == nameof(AiDrawVm.ModelReady))
            {
                OnPropertyChanged(nameof(ShowModelHint));
                if (IsDrawMode && !Draw.ModelReady) RevealModelHint(nudge: false);
            }
        };
        Draw.ModelOptions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowDrawModelPicker));
        Draw.ModelMissing += () => RevealModelHint(nudge: true);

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

        // 语音设置也是同一层浮层；关掉时重读一次凭证，麦克风立刻按新配置走
        Speech.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(SpeechSettingsVm.IsConfigOpen)) return;
            OnPropertyChanged(nameof(IsFullOverlayOpen));
            if (!Speech.IsConfigOpen) RefreshStatusFromDisk();
        };

        // 功能开关浮层：打开/关掉都同步整页状态，关掉时立刻按新开关刷新界面与下一轮工具
        Features.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AiFeatureSettingsVm.IsConfigOpen)) return;
            OnPropertyChanged(nameof(IsFullOverlayOpen));
            OnFeaturesChanged();
        };
        Features.Changed += OnFeaturesChanged;
        FloorPlanAiBridge.HostChanged += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(FloorPlanEnabled));
            if (!FloorPlanEnabled && IsFloorPlanMode) IsFloorPlanMode = false;
        });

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
        Func<MijiaDevice, CancellationToken, Task<(string? Path, string? Error)>>? captureCamera = null,
        Func<MijiaDevice, CameraPtzMoveRequest, bool, CancellationToken, Task<CameraPtzMoveResult>>? moveCameraPtz = null)
    {
        _snapshot = snapshot;
        _client = client;
        _log = log;
        _openSettings = openSettings;
        _refresh = refresh;
        _captureCamera = captureCamera;
        _moveCameraPtz = moveCameraPtz;
        // 其他实例可能刚改过配置，打开面板前先读一遍磁盘
        AiConfigStore.RefreshFromDisk();
        SpeechConfigStore.RefreshFromDisk();
        Draw.Reload();
        RefreshStatus();
        // 打开面板默认接着上次的对话：当前还是空白就翻回最近一段未归档记录
        RestoreLastSessionIfEmpty();
    }

    /// <summary>
    /// 切号 / 退出登录时调用：取消在途回答（含 3D 户型生成），换掉旧账号的设备上下文。
    /// 旧对话里残留的设备名不会再发给模型，旧确认卡上的操作也会因版本号变化被拒绝。
    /// </summary>
    public void OnAccountChanged()
    {
        _accountEpoch++;
        try { _cts?.Cancel(); } catch { /* 没有在途请求时不用管 */ }
        _history.Clear();
        _history.Add(AiTurn.System(BuildSystemPrompt(AiHomeSnapshot.Empty)));
    }

    /// <summary>窗口收起前调一次，别把最后一段回答或刚画好的图落下；整段统一会话一次落盘。</summary>
    public void PersistNow() => PersistSession();

    /// <summary>设置关掉时重读一遍配置：Key、模型、语音凭证都可能刚改过。</summary>
    public void RefreshStatusFromDisk()
    {
        AiConfigStore.RefreshFromDisk();
        SpeechConfigStore.RefreshFromDisk();
        // 主设置窗口里也可能改了「允许控制设备」：功能开关页跟着重读，界面入口按新开关刷新
        Features.Reload();
        RefreshStatus();
        OnFeaturesChanged();
    }

    private void RefreshStatus()
    {
        var config = AiConfigStore.Current;
        IsConfigured = AiConfigStore.IsConfigured;
        OnPropertyChanged(nameof(ShowChatComposer));
        OnPropertyChanged(nameof(ShowSkillsEntry));
        OnPropertyChanged(nameof(ShowComposer));
        OnPropertyChanged(nameof(ShowFootLink));
        OnPropertyChanged(nameof(ShowChatUnconfigured));
        OnPropertyChanged(nameof(ShowChatWelcome));
        SyncModels();
        OnPropertyChanged(nameof(CanAttachImage));
        OnPropertyChanged(nameof(CanAddImage));
        OnPropertyChanged(nameof(CurrentModelName));
        OnPropertyChanged(nameof(AttachHint));
        if (SpeechReady) ShowSpeechHint = false;
        OnPropertyChanged(nameof(InputWatermark));
        OnPropertyChanged(nameof(VoiceMicTip));
        OnPropertyChanged(nameof(SpeechReady));
        OnPropertyChanged(nameof(ShowVisionHint));
        OnPropertyChanged(nameof(ChatModelReady));
        OnPropertyChanged(nameof(ModelHintText));
        OnPropertyChanged(nameof(ShowModelHint));
        if (IsDrawMode)
        {
            if (!Draw.ModelReady) RevealModelHint(nudge: false);
        }
        else if (IsConfigured && !ChatModelReady)
        {
            RevealModelHint(nudge: false);
        }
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
        OnPropertyChanged(nameof(ShowDrawModelPicker));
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
        if (!ChatModelReady)
        {
            if (!IsConfigured)
            {
                Config.OpenConfigCommand.Execute(null);
                return;
            }
            RevealModelHint(nudge: true);
            return;
        }
        var text = (Input ?? "").Trim();
        if (text.Length == 0 && Attachments.Count == 0) return;

        if (Attachments.Count > 0 && !CanAttachImage)
        {
            // 底部已经有「当前模型不收图片 · 换模型」那行，这里只让它抖一下
            VisionHintNudge?.Invoke();
            return;
        }

        var images = Attachments.Select(a => a.Image).ToList();
        var previews = Attachments.ToList();
        if (text.Length == 0) text = IsFloorPlanMode ? "按这张户型图生成" : "看看这张图里有什么";

        // 在记录页里直接发消息：先回到对话，别让回答落在看不见的正文里
        IsHistoryOpen = false;
        IsSkillsMenuOpen = false;
        Input = "";
        Attachments.Clear();
        OnAttachmentsChanged();
        AddBubble("user", text, previews);

        IsBusy = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var accountEpoch = _accountEpoch;
        try
        {
            if (IsFloorPlanMode)
            {
                await RunFloorPlanTurnAsync(text, images, token);
                return;
            }

            var snapshot = _snapshot?.Invoke() ?? AiHomeSnapshot.Empty;
            EnsureSystemPrompt(snapshot);
            _history.Add(AiTurn.User(text, images.Count > 0 ? images : null));

            // 这轮里顺手攒的快捷动作（比如刚建完场景的「执行一次」），等最后的回答一起挂出来
            var extraChips = new List<AiActionChip>();
            // 推理模型偶尔只吐思考、不落正文也不调工具：内部再催一次，只催一轮
            var nudgedThinkOnly = false;

            for (var round = 0; round < MaxRounds; round++)
            {
                ResetStream();
                StartThinking();
                var tools = ActiveTools();
                var reply = await AiClient.ChatWithToolsStreamAsync(
                    AiConfigStore.Current, _history, tools, OnStreamDelta, token);
                StopThinking();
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

                if (reply.Calls.Count == 0)
                {
                    var answer = reply.Text.Trim();

                    // 只输出思考过程：收掉可能残留的空气泡，提醒模型直接动手，再跑一轮
                    if (answer.Length == 0 && reply.HasReasoning && !nudgedThinkOnly)
                    {
                        nudgedThinkOnly = true;
                        if (_streamBubble is { } thinkDraft)
                        {
                            Messages.Remove(thinkDraft);
                            _streamBubble = null;
                        }
                        _log?.Invoke("[AI] 模型只返回了思考内容，自动继续一轮");
                        _history.Add(AiTurn.User("请直接调用工具执行或给出最终答复，不要只输出思考过程。"));
                        continue;
                    }

                    if (answer.Length == 0)
                    {
                        if (_streamBubble is { } blankDraft)
                        {
                            Messages.Remove(blankDraft);
                            _streamBubble = null;
                        }
                        AddBubble("error", reply.HasReasoning
                            ? "模型只返回了思考过程，没有给出结果，请再发一次"
                            : "模型没有返回内容，请再发一次");
                        return;
                    }

                    _history.Add(AiTurn.Assistant(answer, reply.Calls));
                    var actions = extraChips.Count == 0
                        ? BuildActionChips(snapshot, text)
                        : extraChips.Concat(BuildActionChips(snapshot, text)).ToList();
                    if (_streamBubble is { } draft)
                    {
                        draft.Text = answer;
                        draft.Actions = actions;
                    }
                    else
                    {
                        AddBubble("assistant", answer, actions: actions);
                    }

                    return;
                }

                _history.Add(AiTurn.Assistant(reply.Text, reply.Calls));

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
                    MoveCameraPtz = _moveCameraPtz,
                    SupportsVision = CanAttachImage,
                };

                // 这一轮实际下发的工具：模型偶尔会凭旧上下文调一个已关掉的工具，统一挡回去
                var activeNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

                // 写操作先全部结成计划：设备、量程、能不能改都在本地校验完，一个字节还没发出去
                var plans = new Dictionary<AiToolCall, AiWritePlan>(ReferenceEqualityComparer.Instance);
                var writeCalls = reply.Calls.Where(c => AiHomeTools.IsWriteTool(c.Name) && activeNames.Contains(c.Name)).ToList();
                foreach (var call in writeCalls.Take(AiHomeTools.MaxWritesPerRound))
                    plans[call] = await AiHomeTools.PlanWriteAsync(call, context);

                // 一次提问只弹一张确认卡，几项改动一起给用户点；新建项可在卡上改方案名，改名结果记在这里
                var confirmable = plans.Values.Where(p => p.Ok).ToList();
                var confirmedNames = new Dictionary<AiToolCall, string>(ReferenceEqualityComparer.Instance);
                var approved = confirmable.Count == 0 || await ConfirmAsync(confirmable, snapshot, confirmedNames, token);

                // 这一轮工具抓到的图片（如摄像头当前画面）：所有工具结果都回完后再附成一条用户消息
                var capturedFrames = new List<(AiImage Image, string Caption)>();

                foreach (var call in reply.Calls)
                {
                    var label = ToolLabel(call.Name);

                    // 功能开关关掉了：不执行，直接告诉模型这项已关闭，让它请用户去设置里打开
                    if (!activeNames.Contains(call.Name))
                    {
                        var closedBubble = AppendToolBubble(label, "该功能已关闭");
                        _history.Add(AiTurn.Tool(call.Id, call.Name,
                            "该功能已在 AI 管家设置 → AI能力里关闭，这次没有执行；请直接告诉用户去打开对应开关。"));
                        closedBubble.FinishTool(false);
                        continue;
                    }

                    // 选择卡：让用户勾选要控制的灯 / 设备，选完把结果当工具结果回给模型继续这一轮
                    if (call.Name == "ask_user_select")
                    {
                        await HandlePickAsync(call, snapshot, token);
                        continue;
                    }

                    // 搜图换图标：对话里铺候选图，用户点哪张就设成哪张图标，选完把结果回给模型
                    if (call.Name == "search_icon_from_web")
                    {
                        await HandleIconFromWebAsync(call, snapshot, text, token);
                        continue;
                    }

                    // 安装技能：先从 GitHub 拉下预览，弹确认卡，用户点「安装」才写入本机
                    if (call.Name == "install_skill")
                    {
                        await HandleSkillInstallAsync(call, snapshot, token);
                        continue;
                    }

                    if (plans.TryGetValue(call, out var plan))
                    {
                        var writeTitle = plan.Ok && confirmedNames.TryGetValue(call, out var confirmedName)
                            ? plan.TitleWithName(confirmedName)
                            : plan.Title;

                        // 确认卡弹出后已经退出登录 / 切了账号：不再下发旧账号的操作（计划里的 client 也过期了）
                        if (plan.Ok && (accountEpoch != _accountEpoch || _client?.Invoke() is null))
                        {
                            var staleBubble = AppendToolBubble(label, writeTitle);
                            var stale = AiToolResult.Fail(call, "当前没有登录米家（或已切换账号），没有可控制的设备，这次没有执行");
                            _history.Add(AiTurn.Tool(call.Id, call.Name, stale.Content));
                            staleBubble.FinishTool(false, "没有设备");
                            continue;
                        }

                        // 用户点了取消：确认卡上已经写着「已取消」，这里不再补一条失败进度
                        if (plan.Ok && !approved)
                        {
                            _history.Add(AiTurn.Tool(call.Id, call.Name, "用户没有确认，这次什么都没改"));
                            continue;
                        }

                        var writeBubble = AppendToolBubble(label, writeTitle);
                        var result = plan.Ok
                            ? await plan.Run!(token)
                            : AiToolResult.Fail(call, plan.Error ?? "这项没通过校验");

                        // 新建的手动场景给一枚「执行一次」，用户点一下就能当场验效果
                        if (result.Ok && call.Name == "create_scene"
                            && TryReadCreatedScene(result.Content, out var sceneName, out var sceneId))
                            extraChips.Add(BuildRunSceneChip(sceneName, sceneId, accountEpoch));

                        _history.Add(AiTurn.Tool(call.Id, call.Name, result.Content));
                        var failWhy = result.Ok ? "" : ErrorBrief(result.Content);
                        writeBubble.FinishTool(result.Ok, failWhy);
                        _log?.Invoke($"[AI] {label}：{(result.Ok ? "完成" : "失败")}" + (failWhy.Length > 0 ? $" · {failWhy}" : ""));

                        // 写成功后立刻换一份最新快照：否则同一轮里接在后面调 update_scene / 再次 create_scene 时
                        // 还拿着写之前的场景清单，刚建好的场景会被判「没找到」或重复建
                        if (result.Ok)
                        {
                            try
                            {
                                snapshot = _snapshot?.Invoke() ?? snapshot;
                                context.Snapshot = snapshot;
                                EnsureSystemPrompt(snapshot);
                            }
                            catch { }
                        }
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
            StopThinking();
            StopRunningTools();
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
            RefreshHistoryHint();
            // 一轮问完就落盘：断网、崩溃都不至于把这次回答丢掉
            PersistSession();
        }
    }

    /// <summary>
    /// 3D Home 标签下的一轮：带图 → 识别生成新方案并在户型编辑器里打开；纯文字 → 在当前方案上修改并写回。
    /// 聊天窗与编辑器在同一个 UI 线程，直接经 <see cref="FloorPlanAiBridge"/> 读写编辑器里的当前方案。
    /// </summary>
    private async Task RunFloorPlanTurnAsync(
        string text, IReadOnlyList<AiImage> images, CancellationToken ct)
    {
        var host = FloorPlanAiBridge.Host;
        if (host is null)
        {
            AddBubble("error", "没找到打开的户型编辑器：先打开 3D Home 户型编辑器，再从那里的「AI 生成」进来。");
            return;
        }
        if (!AiConfigStore.IsFeatureEnabled(AiFeatures.FloorPlanAi))
        {
            AddBubble("error", "「AI 生成户型」已在 AI 管家设置 → AI能力里关掉，打开后可以再用。");
            return;
        }

        if (images.Count > 0)
        {
            var image = images[0];
            if (!AiVision.Supports(AiConfigStore.Current.Model))
            {
                AddBubble("error", $"当前模型「{AiConfigStore.Current.Model}」不支持图片识别，请换一个支持视觉的模型（如 deepseek-flash、qwen3-vl-plus）。");
                return;
            }

            // 每次上传户型图识别都从一套新建的方案开始，不动用户原来的方案
            string newPlanPath;
            try
            {
                newPlanPath = host.BeginGeneratedPlan();
            }
            catch (Exception ex)
            {
                AddBubble("error", $"新建方案失败：{ex.Message}");
                return;
            }

            var step = AppendToolBubble("生成户型", "已新建方案，正在识别户型图…");
            ResetStream();
            FloorPlanGenResult result;
            try
            {
                result = await FloorPlanGenerator.GenerateAsync(
                    image,
                    p => Dispatcher.UIThread.Post(() => step.SetToolDetail(p)),
                    ct,
                    onDelta: OnStreamDelta,
                    createPlanFile: false);
            }
            catch
            {
                host.AbortGeneratedPlan(newPlanPath);
                throw;
            }
            StopThinking();
            FlushStream();

            if (result.Ok && result.Draft is not null)
            {
                step.FinishTool(true);
                var finalName = host.CompleteGeneratedPlan(newPlanPath, result.Draft);
                if (string.IsNullOrEmpty(finalName))
                {
                    host.AbortGeneratedPlan(newPlanPath);
                    AddBubble("error", "方案已经生成，但在户型编辑器里写入新方案失败了。");
                    return;
                }
                var reply = $"已生成并打开新方案「{finalName}」，编辑器里已经显示出来了。接下来可以直接告诉我要怎么改，比如移墙、加门窗或改房间名。";
                if (_streamBubble is { } draft) draft.Text = reply;
                else AddBubble("assistant", reply);
                _history.Add(AiTurn.User(text, images));
                _history.Add(AiTurn.Assistant(reply));
                return;
            }

            if (string.Equals(result.Error, "已取消", StringComparison.Ordinal))
            {
                step.CancelTool();
                host.AbortGeneratedPlan(newPlanPath);
                RemoveBlankStreamBubble();
                AddBubble("error", "已取消本次生成");
                return;
            }

            step.FinishTool(false, result.Error);
            host.AbortGeneratedPlan(newPlanPath);
            RemoveBlankStreamBubble();
            AddBubble("error", result.Error ?? "生成失败");
            return;
        }

        var doc = host.CurrentDocument;
        if (doc is null || doc.Walls.Count == 0)
        {
            AddBubble("error", "当前方案还是空的：发一张户型图给我，我会生成新方案；也可以先在编辑器里手动画墙。");
            return;
        }

        var mod = AppendToolBubble("修改户型", "正在理解修改要求…");
        ResetStream();
        var modResult = await FloorPlanGenerator.ModifyAsync(
            doc,
            text,
            p => Dispatcher.UIThread.Post(() => mod.SetToolDetail(p)),
            ct,
            onDelta: OnStreamDelta);
        StopThinking();
        FlushStream();

        if (modResult.Ok && modResult.Draft is not null)
        {
            mod.FinishTool(true);
            var summary = host.ApplyDraft(modResult.Draft);
            if (_streamBubble is { } draft) draft.Text = summary;
            else AddBubble("assistant", summary);
            _history.Add(AiTurn.User(text));
            _history.Add(AiTurn.Assistant(summary));
            return;
        }

        if (string.Equals(modResult.Error, "已取消", StringComparison.Ordinal))
        {
            mod.CancelTool();
            RemoveBlankStreamBubble();
            AddBubble("error", "已取消本次修改");
            return;
        }

        mod.FinishTool(false, modResult.Error);
        RemoveBlankStreamBubble();
        AddBubble("error", modResult.Error ?? "修改失败");
    }

    /// <summary>请求没拿到正文时把残留的空气泡收掉，别在报错上方留一块空白。</summary>
    private void RemoveBlankStreamBubble()
    {
        if (_streamBubble is { Text.Length: 0 } blank)
        {
            Messages.Remove(blank);
            _streamBubble = null;
        }
    }

    [RelayCommand]
    private void TogglePin() => IsPinned = !IsPinned;

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Clear()
    {
        // 清空等于开一段新会话：上一段先存进记录，再把对话与绘图内容一起收拾干净
        PersistSession();
        ResetConversation();
        CloseOverlays();
    }

    /// <summary>清空当前会话：绘图气泡（连着位图）、对话气泡、上下文、待发图与输入框一起清掉。</summary>
    private void ResetConversation()
    {
        _cts?.Cancel();
        Draw.ResetState();
        Messages.Clear();
        _history.Clear();
        RefreshHistoryHint();
        Attachments.Clear();
        OnAttachmentsChanged();
        AbortDictation();
        Input = "";
        _sessionId = null;
    }

    /// <summary>开一段空白对话；当前这段先存盘。绘图与对话共用同一条会话。</summary>
    [RelayCommand]
    private void NewChat()
    {
        PersistSession();
        ResetConversation();
        CloseOverlays();
    }

    /// <summary>气泡上的「编辑」点完，窗口把焦点还给输入框。</summary>
    public event Action? FocusInputRequested;

    /// <summary>把这句话抄进剪贴板。</summary>
    [RelayCommand]
    private async Task CopyBubbleAsync(AiEntry? bubble) => await CopyTextAsync(bubble?.Text);

    private static async Task CopyTextAsync(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (window?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch
        {
            // 写不进剪贴板不影响对话，静默放过
        }
    }

    
    /// <summary>把这句话放回输入框，改一改再发：对话气泡回到对话，绘图提示词回到绘图输入框。</summary>
    [RelayCommand]
    private void EditBubble(AiEntry? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.Text)) return;
        if (bubble is DrawBubble)
            ShowDrawCommand.Execute(null);
        else
            IsHistoryOpen = false;
        Input = bubble.Text;
        FocusInputRequested?.Invoke();
    }

    /// <summary>以这句话开一段新会话，一键发出去；对话走发送，绘图直接用这句提示词重画。</summary>
    [RelayCommand]
    private async Task RestartBubbleAsync(AiEntry? bubble)
    {
        if (bubble is null || string.IsNullOrWhiteSpace(bubble.Text)) return;

        if (bubble is DrawBubble)
        {
            if (Draw.IsBusy) return;
            ShowDrawCommand.Execute(null);
            NewChat();
            Input = bubble.Text.Trim();
            Draw.GenerateCommand.Execute(null);
            return;
        }

        if (IsBusy) return;
        if (!AiConfigStore.IsConfigured)
        {
            Config.OpenConfigCommand.Execute(null);
            return;
        }
        if (!ChatModelReady)
        {
            RevealModelHint(nudge: true);
            return;
        }

        var text = bubble.Text.Trim();
        // 只从这句话往后重来：保留上面的对话和当前这条记录，不新建会话
        var index = Messages.IndexOf(bubble);
        if (index < 0) index = Messages.Count - 1;
        for (var i = Messages.Count - 1; i >= index; i--) Messages.RemoveAt(i);
        RebuildHistoryAfterTruncate();
        Input = text;
        await SendAsync();
    }

    /// <summary>「以这句话重新开始对话」删掉点击之后的轮次后，按剩下的气泡重建模型上下文。</summary>
    private void RebuildHistoryAfterTruncate()
    {
        var snapshot = _snapshot?.Invoke() ?? AiHomeSnapshot.Empty;
        _history.Clear();
        EnsureSystemPrompt(snapshot);
        foreach (var entry in Messages)
        {
            if (entry is not AiBubble b) continue;
            if (b.IsUser && !string.IsNullOrWhiteSpace(b.Text))
            {
                var images = b.Images.Count > 0 ? b.Images.Select(a => a.Image).ToList() : null;
                _history.Add(AiTurn.User(b.Text, images));
            }
            else if ((b.IsAssistant || b.IsError) && !string.IsNullOrWhiteSpace(b.Text))
            {
                _history.Add(AiTurn.Assistant(b.Text));
            }
        }
    }

    /// <summary>设置浮层里的四页互斥：开其中一页前先把另外几页收掉。</summary>
    private void CloseModelConfigPages()
    {
        Config.IsConfigOpen = false;
        Draw.IsConfigOpen = false;
        Speech.IsConfigOpen = false;
        Features.IsConfigOpen = false;
    }

    [RelayCommand]
    private void ToggleHistory()
    {
        // 打开记录页时把设置浮层收掉，两层浮层不叠在一起
        if (!IsHistoryOpen)
        {
            CloseModelConfigPages();
            IsCapabilityOpen = false;
            RefreshHistory();
        }
        IsHistoryOpen = !IsHistoryOpen;
    }

    /// <summary>标题栏 / 欢迎卡上的「能做什么」：打开能力清单整页，和其它整页浮层互斥。</summary>
    [RelayCommand]
    private void ToggleCapability()
    {
        if (!IsCapabilityOpen)
        {
            CloseModelConfigPages();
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

    /// <summary>打开一段存档：当前这段先存盘，对话与绘图气泡按原来的顺序一起翻回来，并切到这段的最后一步。</summary>
    [RelayCommand]
    private void OpenSession(AiSessionItem? item)
    {
        if (item is null) return;
        LoadSession(item.Session);
    }

    /// <summary>打开面板时调一次：当前还是空白对话就翻回最近一段未归档的记录，直接接着上次聊。</summary>
    public void RestoreLastSessionIfEmpty()
    {
        if (Messages.Count > 0 || IsBusy) return;
        var last = _sessions
            .Where(s => !s.Archived && s.Messages.Count > 0)
            .OrderByDescending(s => s.UpdatedAt)
            .FirstOrDefault();
        if (last is not null) LoadSession(last);
    }

    /// <summary>
    /// 把一段存档摆回当前会话：当前这段先存盘，界面上出现过的内容按原来的顺序一起翻回来——
    /// 对话气泡、工具进度、确认卡、选择卡、快捷按钮、发过的图与抓到的画面、绘图气泡都在，
    /// 只有「正在思考」这类瞬时提示不留。
    /// </summary>
    private void LoadSession(AiStoredSession session)
    {
        PersistNow();
        ResetConversation();
        _sessionId = session.Id;

        Draw.BeginRestore();
        foreach (var message in session.Messages)
        {
            switch (message.Kind)
            {
                case "user":
                case "assistant":
                {
                    var images = RestoreAttachments(session.Id, message.Images);
                    if (string.IsNullOrWhiteSpace(message.Text) && images.Count == 0) continue;
                    var actions = RestoreActions(message.Actions);
                    AddBubble(message.Kind, message.Text, images: images, actions: actions);
                    _history.Add(message.Kind == "user" ? AiTurn.User(message.Text) : AiTurn.Assistant(message.Text));
                    break;
                }

                case "error":
                    if (string.IsNullOrWhiteSpace(message.Text)) continue;
                    AddBubble("error", message.Text);
                    _history.Add(AiTurn.Assistant(message.Text));
                    break;

                case "tool":
                {
                    if (string.IsNullOrWhiteSpace(message.Text)) continue;
                    var tool = new AiBubble
                    {
                        Kind = "tool",
                        Text = message.Text,
                        ToolLabel = message.ToolLabel ?? "",
                    };
                    tool.RestoreToolState(message.ToolCount ?? 1, message.ToolFailed ?? false);
                    Messages.Add(tool);
                    break;
                }

                case "confirm":
                    RestoreConfirm(message);
                    break;

                case "pick":
                    RestorePick(message);
                    break;

                case "imgpick":
                    RestoreImagePick(message);
                    break;

                case "iconresult":
                    RestoreIconResult(message);
                    break;

                case "draw-user":
                    Draw.RestoreDrawMessage(session.Id, message, RestoreAttachments(session.Id, message.Images));
                    break;

                case "draw-result":
                case "draw-error":
                    Draw.RestoreDrawMessage(session.Id, message);
                    break;
            }
        }

        // 点谁就切到谁：这段最后一步是画图就停在绘图，最后一步是聊天就停在对话
        var last = session.Messages.LastOrDefault(m =>
            m.Kind is "user" or "assistant" or "error" or "tool" or "confirm" or "pick" or "imgpick" or "iconresult"
                or "draw-user" or "draw-result" or "draw-error");
        IsDrawMode = DrawEnabled && last is not null && last.Kind.StartsWith("draw-", StringComparison.Ordinal);
        IsFloorPlanMode = false;
        RefreshHistoryHint();
        IsHistoryOpen = false;
    }

    /// <summary>把存档里的确认卡摆回只读的完成态：明细、改过的方案名与「已确认 / 已取消」原样显示。</summary>
    private void RestoreConfirm(AiStoredMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text) && (message.ConfirmItems is null || message.ConfirmItems.Count == 0))
            return;

        var bubble = new AiBubble
        {
            Kind = "confirm",
            Text = message.Text,
            ConfirmLabel = message.ConfirmLabel ?? "执行",
            IsPending = false,
        };
        var items = new List<AiConfirmItem>();
        foreach (var stored in message.ConfirmItems ?? [])
        {
            items.Add(new AiConfirmItem
            {
                Kind = stored.Kind,
                StaticText = stored.StaticText,
                Name = stored.Name,
                Detail = stored.Detail,
                Error = stored.Error,
                IsReadOnly = true,
            });
        }
        bubble.ConfirmItems = items;
        Messages.Add(bubble);
    }

    /// <summary>把存档里已完成的换图标卡按原样摆回来：还是同一张卡，原图标 → 新图标对比都在。</summary>
    private void RestoreImagePick(AiStoredMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text)
            && string.IsNullOrWhiteSpace(message.IconAfter)
            && string.IsNullOrWhiteSpace(message.IconBefore)) return;

        var meta = message.Meta ?? "";
        // 旧版本存档的完成态（没带 picked / cancelled 标记但存了新图）：按结果反馈卡恢复
        if (meta is not ("picked" or "cancelled")
            && (!string.IsNullOrWhiteSpace(message.IconAfter) || !string.IsNullOrWhiteSpace(message.IconBefore)))
        {
            RestoreIconResult(message);
            return;
        }

        var cancelled = meta == "cancelled";
        var picked = meta == "picked";
        var chosenPreview = picked ? DecodeStoredIcon(message.IconAfter) : null;

        var bubble = new AiBubble
        {
            Kind = "imgpick",
            Text = message.Text,
            IsPending = false,
            ImagePickCancelled = cancelled,
            ImagePickFinished = picked,
            ImagePickStatus = cancelled ? "已取消，没有替换图标" : "",
        };

        if (picked && chosenPreview is not null)
        {
            var option = new AiImageOption
            {
                Hit = new WebImageHit("选中的图片", "", "", ""),
                Image = chosenPreview,
                IsSelected = true,
            };
            option.PreviewRequested = () => ImagePreviewRequested?.Invoke(option.Image);
            bubble.ImageOptions = [option];
            bubble.SelectedImageOption = option;
        }
        if (picked && !string.IsNullOrWhiteSpace(message.IconAfter))
            bubble.PickedIconBytes = AiChatStore.LoadImage(_sessionId ?? "", message.IconAfter);

        Messages.Add(bubble);
    }

    /// <summary>把存档里的替换结果反馈卡摆回来：原图标 → 新图标对比与已替换标记都在。</summary>
    private void RestoreIconResult(AiStoredMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text) && string.IsNullOrWhiteSpace(message.IconAfter)) return;

        var after = DecodeStoredIcon(message.IconAfter);
        var before = DecodeStoredIcon(message.IconBefore);
        var bubble = new AiBubble
        {
            Kind = "iconresult",
            Text = message.Text,
            IsPending = false,
            BeforeIconImage = before,
            AfterIconImage = after,
            PickedIconBytes = after is null ? null : AiChatStore.LoadImage(_sessionId ?? "", message.IconAfter!),
        };
        Messages.Add(bubble);
    }

    /// <summary>把存档里的选择卡摆回只读态：候选、勾选结果与填写的文字都还在，按钮不再出现。</summary>
    private void RestorePick(AiStoredMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text) && (message.PickOptions is null || message.PickOptions.Count == 0))
            return;

        var bubble = new AiBubble
        {
            Kind = "pick",
            Text = message.Text,
            PickMulti = message.PickMulti ?? true,
            PickAllowInput = message.PickAllowInput ?? false,
            PickInputHint = message.PickInputHint ?? "也可以直接输入…",
            PickInputText = message.PickInputText ?? "",
            IsPending = false,
        };
        var options = new List<AiPickOption>();
        foreach (var stored in message.PickOptions ?? [])
        {
            options.Add(new AiPickOption
            {
                Name = stored.Name,
                Label = stored.Label,
                Detail = stored.Detail,
                IsSelected = stored.Selected,
                CanToggle = false,
            });
        }
        bubble.PickOptions = options;
        Messages.Add(bubble);
    }

    /// <summary>把附件里的图落到当前会话的图片目录并返回文件名；已经落过就复用，不再多写一份。</summary>
    private static string EnsureAttachmentStored(string sessionId, AiAttachment attachment)
    {
        if (attachment.StoreName.Length > 0 && AiChatStore.HasImage(sessionId, attachment.StoreName))
            return attachment.StoreName;
        try
        {
            var bytes = Convert.FromBase64String(attachment.Image.Base64);
            var name = AiChatStore.SaveImage(sessionId, bytes, ExtensionForMime(attachment.Image.MimeType)) ?? "";
            if (name.Length > 0) attachment.StoreName = name;
            return name;
        }
        catch
        {
            // 落盘失败就少留这张图，文字记录不受影响
            return "";
        }
    }

    private static string ExtensionForMime(string mime) => (mime ?? "").ToLowerInvariant() switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        "image/bmp" => "bmp",
        _ => "png",
    };

    /// <summary>按文件名把会话目录里的图重新解码成界面缩略图；缺图或坏图直接跳过。</summary>
    private static IReadOnlyList<AiAttachment> RestoreAttachments(string sessionId, List<string>? names)
    {
        if (names is null || names.Count == 0) return [];
        var list = new List<AiAttachment>(names.Count);
        foreach (var name in names)
        {
            var bytes = AiChatStore.LoadImage(sessionId, name);
            if (bytes is null) continue;
            try
            {
                var (image, preview) = AiImageCodec.LoadBytes(bytes);
                list.Add(new AiAttachment(image, preview, "图片", name));
            }
            catch
            {
                // 图坏了就当没存过，不影响其余内容翻回来
            }
        }
        return list;
    }

    /// <summary>把回答末尾的快捷按钮摆回去：指令按钮还能再发，没点过的「执行一次」还能再跑。</summary>
    private IReadOnlyList<AiActionChip> RestoreActions(List<AiStoredAction>? stored)
    {
        if (stored is null || stored.Count == 0) return [];
        var list = new List<AiActionChip>(stored.Count);
        foreach (var item in stored)
        {
            if (string.IsNullOrWhiteSpace(item.Text)) continue;
            if (!string.IsNullOrEmpty(item.Command))
            {
                list.Add(new AiActionChip(item.Text, item.Command));
                continue;
            }
            if (item.Runnable && (!string.IsNullOrEmpty(item.SceneName) || !string.IsNullOrEmpty(item.SceneId)))
            {
                var chip = BuildRunSceneChip(item.SceneName ?? "", item.SceneId ?? "");
                chip.Text = item.Text;
                list.Add(chip);
                continue;
            }
            // 点过的「执行一次」或已经没动作可做的按钮：原样摆着，点不动
            list.Add(new AiActionChip(item.Text, "") { Run = null });
        }
        return list;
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

    /// <summary>
    /// 把界面上的整段会话收进存档：对话与绘图内容按原来的顺序一起入库，
    /// 除「正在思考」与出图占位这类瞬时提示外，界面上出现过的都原样保留
    /// （工具进度、确认卡、选择卡、快捷按钮、发过的图与抓到的画面）；
    /// 位图不进 JSON，只记本机文件名。
    /// </summary>
    private void PersistSession()
    {
        var stored = new List<AiStoredMessage>();
        var pendingImages = new List<(AiStoredMessage Message, IReadOnlyList<AiAttachment> Attachments)>();
        var pendingRawImages = new List<(AiStoredMessage Message, byte[]? After, byte[]? Before)>();
        string? firstPrompt = null;
        var hasChat = false;
        var hasDraw = false;

        foreach (var entry in Messages)
        {
            switch (entry)
            {
                case AiBubble bubble:
                    switch (bubble.Kind)
                    {
                        case "user":
                        case "assistant":
                            if (string.IsNullOrWhiteSpace(bubble.Text) && bubble.Images.Count == 0) break;
                            if (bubble.Kind == "user") firstPrompt ??= bubble.Text;
                            hasChat = true;
                            var chatMessage = new AiStoredMessage
                            {
                                Kind = bubble.Kind,
                                Text = bubble.Text,
                            };
                            if (bubble.Actions.Count > 0)
                            {
                                chatMessage.Actions = bubble.Actions.Select(a => new AiStoredAction
                                {
                                    Text = a.Text,
                                    Command = a.Command,
                                    SceneName = a.SceneName,
                                    SceneId = a.SceneId,
                                    Runnable = a.Run is not null,
                                }).ToList();
                            }
                            if (bubble.Images.Count > 0) pendingImages.Add((chatMessage, bubble.Images));
                            stored.Add(chatMessage);
                            break;

                        case "error":
                            if (string.IsNullOrWhiteSpace(bubble.Text)) break;
                            hasChat = true;
                            stored.Add(new AiStoredMessage { Kind = "error", Text = bubble.Text });
                            break;

                        case "tool":
                            if (string.IsNullOrWhiteSpace(bubble.Text)) break;
                            hasChat = true;
                            stored.Add(new AiStoredMessage
                            {
                                Kind = "tool",
                                Text = bubble.SnapshotText,
                                ToolLabel = bubble.ToolLabel,
                                ToolCount = bubble.ToolCount,
                                ToolFailed = bubble.ToolFailed,
                            });
                            break;

                        case "confirm":
                            hasChat = true;
                            stored.Add(new AiStoredMessage
                            {
                                Kind = "confirm",
                                Text = bubble.Text,
                                ConfirmLabel = bubble.ConfirmLabel,
                                ConfirmItems = bubble.ConfirmItems.Select(i => new AiStoredConfirmItem
                                {
                                    Kind = i.Kind,
                                    StaticText = i.StaticText,
                                    Name = i.Name,
                                    Detail = i.Detail,
                                    Error = i.Error,
                                }).ToList(),
                            });
                            break;

                        case "pick":
                            hasChat = true;
                            stored.Add(new AiStoredMessage
                            {
                                Kind = "pick",
                                Text = bubble.Text,
                                PickMulti = bubble.PickMulti,
                                PickAllowInput = bubble.PickAllowInput,
                                PickInputHint = bubble.PickInputHint,
                                PickInputText = bubble.PickInputText,
                                PickOptions = bubble.PickOptions.Select(o => new AiStoredPickOption
                                {
                                    Name = o.Name,
                                    Label = o.Label,
                                    Detail = o.Detail,
                                    Selected = o.IsSelected,
                                }).ToList(),
                            });
                            break;

                        case "imgpick":
                        {
                            // 还等着用户挑的卡片只是过程状态，不落盘（免得下次打开变成一条怪消息）
                            if (bubble.IsPending) break;
                            if (string.IsNullOrWhiteSpace(bubble.Text)
                                && bubble.PickedIconBytes is not { Length: > 0 }
                                && bubble.AfterIconImage is null) break;
                            hasChat = true;

                            if (bubble.ImagePickCancelled)
                            {
                                stored.Add(new AiStoredMessage
                                {
                                    Kind = "imgpick",
                                    Text = bubble.Text,
                                    Meta = "cancelled",
                                });
                            }
                            else if (bubble.ImagePickFinished)
                            {
                                // 已确认替换：候选卡片保留标题 + 选中的那张图，结果反馈卡在它后面另存一条
                                var picked = new AiStoredMessage
                                {
                                    Kind = "imgpick",
                                    Text = bubble.Text,
                                    Meta = "picked",
                                };
                                stored.Add(picked);
                                pendingRawImages.Add((picked, bubble.PickedIconBytes, null));
                            }
                            else
                            {
                                // 旧版本遗留的完成态：按结果反馈卡恢复，保证回看样式统一
                                var legacy = new AiStoredMessage { Kind = "iconresult", Text = bubble.Text };
                                stored.Add(legacy);
                                pendingRawImages.Add((legacy, bubble.PickedIconBytes, TryEncodePng(bubble.BeforeIconImage)));
                            }
                            break;
                        }

                    case "iconresult":
                        {
                            if (string.IsNullOrWhiteSpace(bubble.Text) && bubble.AfterIconImage is null) break;
                            hasChat = true;
                            var result = new AiStoredMessage { Kind = "iconresult", Text = bubble.Text };
                            stored.Add(result);
                            pendingRawImages.Add((result, bubble.PickedIconBytes, TryEncodePng(bubble.BeforeIconImage)));
                            break;
                        }
                    }
                    break;

                case DrawBubble draw:
                    switch (draw.Kind)
                    {
                        case "user":
                            if (string.IsNullOrWhiteSpace(draw.Text)) break;
                            firstPrompt ??= draw.Text;
                            hasDraw = true;
                            var drawMessage = new AiStoredMessage { Kind = "draw-user", Text = draw.Text };
                            if (draw.Images.Count > 0) pendingImages.Add((drawMessage, draw.Images));
                            stored.Add(drawMessage);
                            break;

                        case "result":
                            var names = draw.Results
                                            .Select(r => r.StoreName)
                                            .Where(name => name.Length > 0)
                                            .ToList();
                            if (names.Count == 0) break;
                            hasDraw = true;
                            stored.Add(new AiStoredMessage
                            {
                                Kind = "draw-result",
                                Meta = draw.Results[0].Meta,
                                Images = names,
                            });
                            break;

                        case "error":
                            if (string.IsNullOrWhiteSpace(draw.Text)) break;
                            hasDraw = true;
                            stored.Add(new AiStoredMessage { Kind = "draw-error", Text = draw.Text });
                            break;
                    }
                    break;
            }
        }

        if (stored.Count == 0) return;

        _sessionId ??= Guid.NewGuid().ToString("N")[..12];
        // 图跟着会话目录落盘：消息里只记文件名，回看时按名重新解码
        foreach (var (message, attachments) in pendingImages)
        {
            var names = new List<string>(attachments.Count);
            foreach (var attachment in attachments)
            {
                var name = EnsureAttachmentStored(_sessionId, attachment);
                if (name.Length > 0) names.Add(name);
            }
            if (names.Count > 0) message.Images = names;
        }
        // 换图标卡的原图 / 新图是现成的 PNG 字节：直接写进会话图片目录，回看时还是同一张对比卡
        foreach (var (message, afterBytes, beforeBytes) in pendingRawImages)
        {
            if (afterBytes is { Length: > 0 })
                message.IconAfter = AiChatStore.SaveImage(_sessionId, afterBytes, "png");
            if (beforeBytes is { Length: > 0 })
                message.IconBefore = AiChatStore.SaveImage(_sessionId, beforeBytes, "png");
        }

        var existing = _sessions.FirstOrDefault(s => s.Id == _sessionId);
        var first = (firstPrompt ?? (hasDraw ? "未命名绘图" : "未命名对话")).Split('\n')[0].Trim();
        if (first.Length == 0) first = hasDraw ? "未命名绘图" : "未命名对话";
        if (first.Length > 22) first = first[..22] + "…";

        var session = new AiStoredSession
        {
            Id = _sessionId!,
            // 只有绘图时记 draw；混有聊天记 chat，读取时不会把对话的 user / error 误当老绘图存档改写
            Kind = hasDraw && !hasChat ? "draw" : "chat",
            Title = first,
            UpdatedAt = DateTime.Now,
            Archived = existing?.Archived ?? false,
            Messages = stored,
        };

        _sessions.RemoveAll(s => s.Id == session.Id);
        _sessions.Insert(0, session);
        AiChatStore.Save(session);
        RefreshHistory();
    }

    /// <summary>重新铺记录列表：对话与绘图合并显示，只按归档分栏过滤，最近更新的排前面，同一天只在首行写日期。</summary>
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

    /// <summary>切到别的页面前先把记录页、设置浮层都收掉，别让它们压在新页面上。</summary>
    private void CloseOverlays()
    {
        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        CloseModelConfigPages();
    }

    /// <summary>切到「对话」：不换会话，只决定下一步发出去的是聊天。</summary>
    [RelayCommand]
    private void ShowChat()
    {
        CloseOverlays();
        IsDrawMode = false;
        IsFloorPlanMode = false;
    }

    /// <summary>切到「3D Home」：专属标签，下一步发出去的话直接交给户型编辑器里的 AI 助手处理。</summary>
    [RelayCommand]
    private void ShowFloorPlan()
    {
        if (!FloorPlanEnabled) return;
        EnterFloorPlanMode();
    }

    /// <summary>从户型编辑器顶栏的「AI 生成」进来：先开一段空白对话，再切到 3D Home 标签。</summary>
    public void StartFloorPlanConversation()
    {
        NewChat();
        EnterFloorPlanMode();
    }

    /// <summary>3D Home 空态示例：直接说要改什么就会改回编辑器里的当前方案。</summary>
    public ObservableCollection<AiSuggestion> FloorPlanSuggestions { get; } =
    [
        new("把客厅和阳台之间的墙打通"),
        new("把主卧的门改到右边，加一扇窗"),
        new("按房间用途把房间名改清楚"),
    ];

    /// <summary>从户型编辑器顶栏的「AI 生成」进来：打开专属的 3D Home 标签。</summary>
    public void EnterFloorPlanMode()
    {
        CloseOverlays();
        IsDrawMode = false;
        IsFloorPlanMode = true;
    }

    /// <summary>切到「绘图」：不换会话，进来先读一遍配置，别拿着旧 Key 出图。</summary>
    [RelayCommand]
    private void ShowDraw()
    {
        // 绘图功能关掉了：不切到绘图页
        if (!DrawEnabled) return;
        CloseOverlays();
        Draw.Reload();
        IsFloorPlanMode = false;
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

            // 点过 / 失败都立刻落盘：下次翻回来看得到「已执行」或那条报错
            PersistSession();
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
            CloseModelConfigPages();
            Draw.OpenConfigCommand.Execute(null);
            return;
        }

        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        CloseModelConfigPages();
        Config.OpenConfigCommand.Execute(null);
    }

    /// <summary>设置页顶部的三页切换：同一层浮层里直接换对话模型 / 绘图模型 / 语音识别，各配各的。</summary>
    [RelayCommand]
    private void ShowChatModelConfig()
    {
        CloseModelConfigPages();
        Config.OpenConfigCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowDrawModelConfig()
    {
        CloseModelConfigPages();
        Draw.OpenConfigCommand.Execute(null);
    }

    [RelayCommand]
    private void ShowSpeechConfig()
    {
        CloseModelConfigPages();
        Speech.OpenConfigCommand.Execute(null);
    }

    /// <summary>功能开关页：和其他设置页同一层浮层，点顶部分页或能力清单里的入口都走这里。</summary>
    [RelayCommand]
    private void ShowFeatureConfig()
    {
        CloseModelConfigPages();
        Features.OpenConfigCommand.Execute(null);
    }

    /// <summary>从能力清单直接跳到功能开关页，两处说的是同一批能力。</summary>
    [RelayCommand]
    private void OpenFeatureSettings()
    {
        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        CloseModelConfigPages();
        Features.OpenConfigCommand.Execute(null);
    }

    /// <summary>语音没配时的「去配置」：就在本窗里打开语音识别设置页，不跳去主设置窗口。</summary>
    [RelayCommand]
    private void OpenSpeechSettings()
    {
        IsHistoryOpen = false;
        IsCapabilityOpen = false;
        CloseModelConfigPages();
        Speech.OpenConfigCommand.Execute(null);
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

    /// <summary>等模型回复时挂一行「正在思考·」循环跳点；正文一出来或开始调工具就收掉。</summary>
    private void StartThinking()
    {
        StopThinking();
        _thinkingFrame = 0;
        _thinkingBubble = new AiBubble { Kind = "thinking", Text = "正在思考" };
        Messages.Add(_thinkingBubble);
        _thinkingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        _thinkingTimer.Tick += (_, _) =>
        {
            if (_thinkingBubble is null) return;
            _thinkingFrame = (_thinkingFrame + 1) % 4;
            _thinkingBubble.Text = "正在思考" + new string('·', _thinkingFrame);
        };
        _thinkingTimer.Start();
    }

    private void StopThinking()
    {
        _thinkingTimer?.Stop();
        _thinkingTimer = null;
        if (_thinkingBubble is not null)
        {
            Messages.Remove(_thinkingBubble);
            _thinkingBubble = null;
        }
    }

    /// <summary>轮次被取消或异常中断时，把还挂着转圈的工具行收掉，别让加载动画一直停在界面上。</summary>
    private void StopRunningTools()
    {
        foreach (var bubble in Messages.OfType<AiBubble>())
            if (bubble.IsTool && bubble.ToolRunning) bubble.CancelTool();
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

        StopThinking();
        var bubble = _streamBubble ??= AddBubble("assistant", "");
        bubble.Text += piece;
        Streamed?.Invoke();
    }

    /// <summary>这一轮能给模型的工具：按功能开关逐项过滤，关掉的能力整组不下发；总开关关掉时写工具全不放。</summary>
    internal static IReadOnlyList<AiToolSpec> ActiveTools() =>
        AiFeatures.FilterTools(AiConfigStore.AllowControl, AiConfigStore.IsFeatureEnabled);

    /// <summary>
    /// 处理一次 ask_user_select：把参数翻成选择卡（单选 / 多选 / 可带输入框），等用户点「下一步 / 确定」或「取消」，
    /// 再把选中的项和输入内容当作工具结果写回历史，模型据此继续创建场景、建自动化或控制设备。
    /// </summary>
    private async Task HandlePickAsync(AiToolCall call, AiHomeSnapshot snapshot, CancellationToken ct)
    {
        const string label = "询问用户";
        if (!AiHomeTools.TryBuildPickRequest(call, snapshot, out var request, out var error) || request is null)
        {
            var failBubble = AppendToolBubble(label, "无法列出选项");
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                new JsonObject { ["error"] = error }.ToJsonString()));
            failBubble.FinishTool(false);
            _log?.Invoke($"[AI] 询问用户：失败 {error}");
            return;
        }

        var progress = AppendToolBubble(label, request.Title);
        var bubble = AddBubble("pick", request.Title);
        bubble.PickMulti = request.Multi;
        bubble.PickAllowInput = request.AllowInput;
        bubble.PickInputHint = request.InputHint;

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
        var typed = approved && request.AllowInput ? (bubble.PickInputText ?? "").Trim() : "";
        if (approved)
        {
            var parts = new List<string>();
            if (selected.Count > 0) parts.Add("已选：" + string.Join("、", selected));
            if (typed.Length > 0) parts.Add("输入：" + typed);
            bubble.Text += "\n" + (parts.Count > 0 ? string.Join("；", parts) : "已确认");
            progress.FinishTool(true);
            _log?.Invoke($"[AI] 询问用户：{string.Join("；", parts)}");
        }
        else
        {
            bubble.Text += "\n已取消";
            progress.FinishTool(false);
            _log?.Invoke("[AI] 询问用户：用户取消");
        }

        // 选完就落盘：选择卡连同勾选结果与进度行一起留在记录里
        PersistSession();

        var result = new JsonObject
        {
            ["selected"] = new JsonArray(selected.Select(s => (JsonNode?)s).ToArray()),
            ["count"] = selected.Count,
            ["multi"] = request.Multi,
            ["cancelled"] = !approved,
        };
        if (request.AllowInput) result["input"] = typed;
        result["note"] = approved
            ? "用户已确认。按 selected（勾选的项）和 input（用户自己输入的文字）继续后续操作，选中的设备一台都不能漏，也不要再次询问；需要新建或修改时会弹确认卡，主按钮写「创建」或「保存」。"
            : "用户取消了选择。不要再执行任何写操作，简短说明已取消即可。";
        _history.Add(AiTurn.Tool(call.Id, call.Name, result.ToJsonString()));
    }

    // ===== 网上搜图换图标 =====

    /// <summary>换图标卡一页最多铺几张候选图（4 列 × 3 行）。</summary>
    private const int MaxIconCandidates = 12;

    private enum IconPickAction { None, More, Cancel, Confirm, SaveAs, Download }

    /// <summary>
    /// 处理一次 search_icon_from_web：先解析目标（设备 / 房间 / 场景），再从网上搜一页图片铺成候选格子。
    /// 单击格子只是选中，双击看大图；点「确认替换」才下载原图并规整成 PNG（或矢量 SVG）写进 CustomIconStore。
    /// 「另存为…」把原图存到用户选的位置；「下载」存进本地图标库（图标设置里的「已下载」页可再用）；
    /// 「换一批」翻下一页，「取消」不改任何图标。结束把结果当工具结果回给模型继续这一轮。
    /// </summary>
    private async Task HandleIconFromWebAsync(AiToolCall call, AiHomeSnapshot snapshot, string userText, CancellationToken ct)
    {
        var label = "搜图";
        if (!AiHomeTools.TryResolveIconTarget(call, snapshot, userText, out var target, out var query, out var error))
        {
            var failBubble = AppendToolBubble(label, "无法确定搜图关键词");
            _history.Add(AiTurn.Tool(call.Id, call.Name, new JsonObject { ["error"] = error }.ToJsonString()));
            failBubble.FinishTool(false, error);
            _log?.Invoke($"[AI] {label}：失败 {error}");
            return;
        }
        var generic = target is null;
        label = generic ? "搜图" : "搜图换图标";

        var progress = AppendToolBubble(label, generic ? query : $"{target!.Label} · {query}");
        var beforeImage = target?.BeforeImage;
        // 通用搜图不预设对象：把家里能设图标的对象列出来供用户自己挑；
        // 首选推荐由模型先对照本地清单挑出（suggest_targets，找到多个或拿不准时可以给多个），这里只核对本地确有这些对象，没给或对不上就只留选择入口
        var allTargets = generic ? AiHomeTools.EnumerateIconTargets(snapshot) : [];
        var suggestedTargets = generic ? AiHomeTools.ReadSuggestedIconTargets(call, snapshot) : [];

        var bubble = AddBubble("imgpick", $"搜图 · {query}");
        bubble.IsPending = true;
        bubble.BeforeIconImage = beforeImage;
        bubble.HasPresetIconTarget = !generic;
        bubble.PresetIconTargetLabel = generic ? "" : target!.Label;
        if (!generic) bubble.PresetIconPrimaryText = $"设为「{target!.Label}」图标";
        bubble.HasIconTargets = allTargets.Count > 0;
        bubble.SetSuggestedIconTargets(suggestedTargets);
        bubble.ImagePickCancelText = generic ? "关闭" : "取消";
        bubble.ImagePickLoading = true;
        bubble.CanMoreImagePick = true;

        // 点「选择 / 更换…」：弹出全局设备选择弹窗，挑中谁就把谁设为图标对象
        bubble.PickIconTargetRequested += async () =>
        {
            if (!bubble.IsPending || bubble.ImagePickLoading || bubble.ImagePickBusy || IconTargetPickRequested is null) return;
            bubble.ImagePickBusy = true;
            try
            {
                var picked = await IconTargetPickRequested(allTargets,
                    bubble.SelectedIconTarget ?? bubble.SuggestedIconOptions.FirstOrDefault()?.Target, ct);
                if (picked is not null && bubble.IsPending) bubble.SetIconTarget(picked);
            }
            catch (OperationCanceledException)
            {
                // 整轮对话被取消：弹窗跟着收掉即可
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[AI] {label}：打开对象选择窗失败 {ex.Message}");
            }
            finally
            {
                bubble.ImagePickBusy = false;
            }
        };

        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var page = 0;
        var signal = new SemaphoreSlim(0);
        var action = IconPickAction.None;

        void Wake()
        {
            try { signal.Release(); }
            catch (ObjectDisposedException) { /* 卡片已收尾，晚到的点击直接丢掉 */ }
        }

        bubble.ImagePickMoreRequested += () =>
        {
            if (!bubble.IsPending || bubble.ImagePickLoading || bubble.ImagePickBusy) return;
            action = IconPickAction.More;
            bubble.ImagePickLoading = true;
            Wake();
        };
        bubble.ImagePickCancelRequested += () =>
        {
            if (!bubble.IsPending) return;
            action = IconPickAction.Cancel;
            bubble.ImagePickBusy = true;
            Wake();
        };
        bubble.ImagePickConfirmRequested += () =>
        {
            if (!bubble.CanConfirmImagePick) return;
            action = IconPickAction.Confirm;
            bubble.ImagePickBusy = true;
            Wake();
        };
        bubble.ImagePickSaveAsRequested += () =>
        {
            if (!bubble.IsPending || bubble.ImagePickLoading || bubble.ImagePickBusy || !bubble.HasSelectedImage) return;
            action = IconPickAction.SaveAs;
            bubble.ImagePickBusy = true;
            Wake();
        };
        bubble.ImagePickDownloadRequested += () =>
        {
            if (!bubble.IsPending || bubble.ImagePickLoading || bubble.ImagePickBusy || !bubble.HasSelectedImage) return;
            action = IconPickAction.Download;
            bubble.ImagePickBusy = true;
            Wake();
        };

        void AttachOption(AiImageOption option)
        {
            option.SelectRequested = () => bubble.SelectImage(option);
            option.PreviewRequested = () => ImagePreviewRequested?.Invoke(option.Image);
        }

        try
        {
            // 第一页：一张都搜不到就直接收掉卡片，把原因回给模型
            var first = await FillIconCandidatesAsync(query, page, bubble, shown, ct);
            bubble.ImagePickLoading = false;
            if (!first)
            {
                Messages.Remove(bubble);
                var failContent = new JsonObject
                {
                    ["error"] = $"没搜到「{query}」的图片，换个更简洁的关键词（如「空调 图标」）再试，或如实告诉用户没搜到",
                }.ToJsonString();
                _history.Add(AiTurn.Tool(call.Id, call.Name, failContent));
                progress.FinishTool(false, "没搜到图片");
                _log?.Invoke($"[AI] 搜图换图标：没搜到「{query}」");
                return;
            }
            foreach (var option in bubble.ImageOptions) AttachOption(option);
            bubble.ImagePickStatus = "";
            bubble.CanMoreImagePick = true;
            // 候选图已经铺出来了：顶部这行进度到此收住，不再一直转圈等用户操作
            progress.FinishTool(true);

            while (true)
            {
                await signal.WaitAsync(ct);
                var act = action;
                action = IconPickAction.None;

                switch (act)
                {
                    case IconPickAction.Cancel:
                    {
                        // 只停流程、不替换：清掉选中态，候选卡片和图片继续留在对话里
                        bubble.IsPending = false;
                        bubble.ImagePickBusy = false;
                        bubble.ImagePickCancelled = true;
                        bubble.SelectedImageOption = null;
                        foreach (var item in bubble.ImageOptions) item.IsSelected = false;
                        bubble.ImagePickStatus = generic ? "已关闭" : "已取消，没有替换图标";
                        progress.CancelTool();
                        _log?.Invoke($"[AI] {label}：用户关闭");
                        PersistSession();
                        var cancelContent = new JsonObject
                        {
                            ["ok"] = false,
                            ["cancelled"] = true,
                            ["note"] = generic
                                ? "用户关闭了搜图卡片，没有改动任何图标；简短确认即可，不要说图片网址。"
                                : "用户取消了这次换图标，没有改动任何图标；简短说明已取消即可，不要说图片网址。",
                        }.ToJsonString();
                        _history.Add(AiTurn.Tool(call.Id, call.Name, cancelContent));
                        return;
                    }

                    case IconPickAction.More:
                    {
                        var next = await FillIconCandidatesAsync(query, page + 1, bubble, shown, ct);
                        bubble.ImagePickLoading = false;
                        if (next)
                        {
                            page++;
                            bubble.ImagePickStatus = "";
                            bubble.CanMoreImagePick = true;
                            foreach (var option in bubble.ImageOptions) AttachOption(option);
                        }
                        else
                        {
                            bubble.CanMoreImagePick = false;
                            bubble.ImagePickStatus = "没有更多了";
                        }
                        break;
                    }

                    case IconPickAction.SaveAs:
                    {
                        var chosen = bubble.SelectedImageOption;
                        bubble.ImagePickStatus = "正在准备图片…";
                        var asset = chosen is null ? WebIconAsset.Fail : await LoadWebIconAssetAsync(chosen.Hit, ct);
                        if (!asset.Ok)
                        {
                            bubble.ImagePickStatus = asset.Error ?? "这张图下载失败，换一张试试";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        var bytes = asset.RawBytes ?? asset.PngBytes;
                        if (bytes is not { Length: > 0 })
                        {
                            bubble.ImagePickStatus = "这张图下载失败，换一张试试";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        var suggested = $"图片-{SafeFileStem(target?.Label ?? query)}-{DateTime.Now:yyyyMMdd-HHmmss}.{asset.Ext}";
                        var saved = IconSaveAsRequested is null
                            ? IconSaveAsResult.Fail("当前窗口不支持另存为")
                            : await IconSaveAsRequested(bytes, asset.Ext, suggested);
                        bubble.ImagePickStatus = saved.Ok && saved.Path is { Length: > 0 }
                            ? $"已另存为：{saved.Path}"
                            : saved.Error is { Length: > 0 } ? "另存失败：" + saved.Error : "";
                        bubble.ImagePickBusy = false;
                        break;
                    }

                    case IconPickAction.Download:
                    {
                        var chosen = bubble.SelectedImageOption;
                        bubble.ImagePickStatus = "正在下载到图标库…";
                        var asset = chosen is null ? WebIconAsset.Fail : await LoadWebIconAssetAsync(chosen.Hit, ct);
                        if (!asset.Ok)
                        {
                            bubble.ImagePickStatus = asset.Error ?? "这张图下载失败，换一张试试";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        var stored = ArchiveDownloadedIcon(asset, chosen!.Hit.Title);
                        bubble.ImagePickStatus = stored is not null
                            ? "已下载到图标库：可在「图标设置 → AI下载」里选用"
                            : "下载失败：图片存不进本地图标库";
                        bubble.ImagePickBusy = false;
                        break;
                    }

                    case IconPickAction.Confirm:
                    {
                        var chosen = bubble.SelectedImageOption;
                        var applyTarget = target ?? bubble.SelectedIconTarget;
                        if (chosen is null || applyTarget is null)
                        {
                            if (applyTarget is null) bubble.ImagePickStatus = "先选一个要设成图标的对象";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        bubble.ImagePickStatus = "正在保存这张图…";
                        var asset = await LoadWebIconAssetAsync(chosen.Hit, ct);
                        if (!asset.Ok)
                        {
                            bubble.ImagePickStatus = asset.Error ?? "这张图下载失败，换一张试试";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        if (!TryApplyIconAsset(applyTarget, asset, out var applyError))
                        {
                            bubble.ImagePickStatus = applyError ?? "图标保存失败";
                            bubble.ImagePickBusy = false;
                            break;
                        }

                        // 换上的图标也顺手收进「AI下载」库，之后改别的设备可以直接再选
                        ArchiveDownloadedIcon(asset, chosen.Hit.Title);
                        chosen.IsSelected = true;

                        // 结果对比图：优先用规整后的 PNG，SVG 现渲染一张预览，实在不行退回候选缩略图
                        var afterImage = DecodePng(asset.PngBytes)
                                         ?? (asset.SvgText is { Length: > 0 } svgText
                                             ? CustomIconStore.PreviewSvg(svgText, "", out _)
                                             : null)
                                         ?? chosen.Image;
                        var afterBytes = asset.PngBytes ?? TryEncodePng(afterImage) ?? TryEncodePng(chosen.Image);

                        // 原候选卡片保留图片网格，只锁住不再操作；替换完成的反馈另起一张卡叠在它后面
                        bubble.ImagePickStatus = "";
                        bubble.ImagePickBusy = false;
                        bubble.ImagePickFinished = true;
                        bubble.IsPending = false;
                        bubble.PickedIconBytes = TryEncodePng(chosen.Image);
                        Messages.Add(new AiBubble
                        {
                            Kind = "iconresult",
                            Text = $"「{applyTarget.Label}」的图标已换成选中的这张",
                            IsPending = false,
                            BeforeIconImage = applyTarget.BeforeImage,
                            AfterIconImage = afterImage,
                            PickedIconBytes = afterBytes,
                        });
                        progress.FinishTool(true);
                        _log?.Invoke($"[AI] {label}：{applyTarget.Label} 已换好");
                        PersistSession();
                        var okContent = new JsonObject
                        {
                            ["ok"] = true,
                            ["applied"] = true,
                            ["target"] = applyTarget.Label,
                            ["kind"] = applyTarget.KindLabel,
                            ["query"] = query,
                            ["note"] = $"已把「{applyTarget.Label}」的图标换成用户选中的那张图片，简短告诉用户已换好即可，不要说图片网址。",
                        }.ToJsonString();
                        _history.Add(AiTurn.Tool(call.Id, call.Name, okContent));
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            bubble.ImagePickLoading = false;
            bubble.ImagePickBusy = false;
            bubble.IsPending = false;
            bubble.ImagePickCancelled = true;
            bubble.ImagePickStatus = generic ? "已关闭" : "已取消，没有替换图标";
            progress.CancelTool();
            throw;
        }
    }

    /// <summary>搜一页候选图并铺进卡片：搜不到 / 缩略图全解不开返回 false，保留卡片原有内容。</summary>
    private async Task<bool> FillIconCandidatesAsync(
        string query, int page, AiBubble bubble, HashSet<string> shown, CancellationToken ct)
    {
        List<WebImageHit> hits;
        try
        {
            hits = await WebImageSearch.SearchAsync(query, page, MaxIconCandidates, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[AI] 搜图失败：{ex.Message}");
            hits = [];
        }

        var filtered = hits.Where(h => shown.Add(h.FullUrl)).Take(MaxIconCandidates).ToList();
        if (filtered.Count == 0) return false;

        var thumbs = await WebImageSearch.LoadThumbnailsAsync(filtered, ct);
        var options = new List<AiImageOption>();
        foreach (var (hit, bytes) in thumbs)
        {
            try
            {
                Bitmap bitmap;
                using (var stream = new MemoryStream(bytes))
                    bitmap = new Bitmap(stream);
                options.Add(new AiImageOption { Hit = hit, Image = bitmap });
            }
            catch
            {
                // 缩略图解不开就少显示一张
            }
        }

        if (options.Count == 0) return false;
        bubble.ImageOptions = options;
        return true;
    }

    /// <summary>
    /// 下载候选图并整理成「图标素材」：
    /// <see cref="PngBytes"/> 是规整后的 PNG（长边 ≤256，保留透明）；
    /// <see cref="SvgText"/> 是原图本来就是 SVG 时的矢量源码；
    /// <see cref="RawBytes"/> + <see cref="Ext"/> 是原图本身（「另存为…」按原格式落盘用）。
    /// 原图被防盗链拦下 / 解不开时退回搜图站缩略图。
    /// </summary>
    private sealed record WebIconAsset(bool Ok, byte[]? PngBytes, string? SvgText, byte[]? RawBytes, string Ext, string? Error)
    {
        public static WebIconAsset Fail { get; } = new(false, null, null, null, "png", null);
    }

    private static async Task<WebIconAsset> LoadWebIconAssetAsync(WebImageHit hit, CancellationToken ct)
    {
        // ① 原图：图标站常见透明 PNG / WebP，少数直接给 SVG 源码
        var full = await DownloadIconBytesAsync(hit.FullUrl, hit.Referer, ct);
        if (full is { Length: > 0 })
        {
            if (WebImageSearch.TryReadSvg(full, out var svg))
                return new WebIconAsset(true, null, svg, full, "svg", null);

            var png = await Task.Run(() => WebImageSearch.ToIconPng(full), ct);
            if (png is { Length: > 0 })
                return new WebIconAsset(true, png, null, full, GuessImageExt(hit.FullUrl), null);
        }

        // ② 原图下不动或解不开：退回搜图站缓存的缩略图
        if (!string.Equals(hit.ThumbUrl, hit.FullUrl, StringComparison.OrdinalIgnoreCase))
        {
            var thumb = await DownloadIconBytesAsync(hit.ThumbUrl, hit.Referer, ct);
            if (thumb is { Length: > 0 })
            {
                var png = await Task.Run(() => WebImageSearch.ToIconPng(thumb), ct);
                if (png is { Length: > 0 })
                    return new WebIconAsset(true, png, null, thumb, GuessImageExt(hit.ThumbUrl), null);
                return new WebIconAsset(false, null, null, null, "png", "这张图解不开，换一张试试");
            }
        }

        return WebIconAsset.Fail;
    }

    /// <summary>把整理好的素材写成自定义图标：SVG 存矢量原文，位图存 PNG。</summary>
    private static bool TryApplyIconAsset(AiIconTarget target, WebIconAsset asset, out string? error)
    {
        error = null;
        if (asset.SvgText is { Length: > 0 } svg)
            return CustomIconStore.SetSvg(target.Scope, target.Key, svg, null, out error);
        if (asset.PngBytes is { Length: > 0 } png)
            return CustomIconStore.SetPng(target.Scope, target.Key, "web-icon.png", png, out error);
        error = "没有可用的图片";
        return false;
    }

    /// <summary>把换好 / 下载的图标收进本地「已下载」库（内容相同会自动去重）。</summary>
    private static DownloadedIconItem? ArchiveDownloadedIcon(WebIconAsset asset, string? title)
    {
        if (asset.PngBytes is { Length: > 0 } png)
            return DownloadedIconStore.SavePng(png, title);
        if (asset.SvgText is { Length: > 0 } svg)
            return DownloadedIconStore.SaveSvg(svg, title);
        return null;
    }

    private static string GuessImageExt(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return ext is "png" or "jpg" or "jpeg" or "webp" or "gif" or "bmp" or "svg" ? ext : "jpg";
    }

    /// <summary>把一段 PNG 字节现解成位图；空或坏图返回 null。</summary>
    private static Bitmap? DecodePng(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把位图编成 PNG 字节（落盘存档 / 对比图用）；不是位图或编码失败返回 null。</summary>
    private static byte[]? TryEncodePng(IImage? image)
    {
        if (image is not Bitmap bitmap) return null;
        try
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream);
            return stream.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按会话 id + 文件名把存档里的图标字节解回位图。</summary>
    private Bitmap? DecodeStoredIcon(string? fileName)
    {
        if (_sessionId is null || string.IsNullOrWhiteSpace(fileName)) return null;
        return DecodePng(AiChatStore.LoadImage(_sessionId, fileName));
    }

    private static string SafeFileStem(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (text ?? "")
            .Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c)
            .ToArray();
        var stem = new string(chars).Trim('_');
        if (stem.Length == 0) return "图标";
        return stem.Length > 30 ? stem[..30] : stem;
    }

    /// <summary>下载候选图字节：每路 12 秒超时，http 直链失败时顺手试一次 https。</summary>
    private static async Task<byte[]?> DownloadIconBytesAsync(string url, string referer, CancellationToken ct)
    {
        var candidates = new List<string> { url };
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            candidates.Add("https://" + url[7..]);

        foreach (var candidate in candidates)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                var bytes = await WebImageSearch.DownloadAsync(candidate, referer, 12 * 1024 * 1024, timeout.Token);
                if (bytes is { Length: > 0 }) return bytes;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 这一路超时就试下一条
            }
        }
        return null;
    }

    /// <summary>
    /// 安装技能：先从 GitHub 拉下技能预览（只读不写盘），弹确认卡让用户看清来源与用途，
    /// 点「安装」才写入本机技能目录；装好后立刻刷新系统提示，下一轮就能用上新技能。
    /// </summary>
    private async Task HandleSkillInstallAsync(AiToolCall call, AiHomeSnapshot snapshot, CancellationToken ct)
    {
        const string label = "安装技能";
        if (!AiHomeTools.TryReadSkillInstallArgs(call, out var url, out var path, out var argError))
        {
            var bad = AppendToolBubble(label, "参数不完整");
            bad.FinishTool(false, argError);
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                new JsonObject { ["ok"] = false, ["error"] = argError }.ToJsonString()));
            return;
        }

        var progress = AppendToolBubble(label, BriefUrl(url));
        AiSkillInstallPreview preview;
        try
        {
            preview = await AiSkillStore.FetchFromGitHubAsync(url, path, ct);
        }
        catch (OperationCanceledException)
        {
            progress.CancelTool();
            throw;
        }
        catch (Exception ex)
        {
            var message = $"下载技能失败：{ex.Message}";
            progress.FinishTool(false, ErrorBrief(message));
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString()));
            return;
        }

        if (!preview.Ok)
        {
            var payload = new JsonObject
            {
                ["ok"] = false,
                ["error"] = preview.Error,
            };
            if (preview.Candidates.Count > 0)
            {
                payload["candidates"] = new JsonArray(preview.Candidates.Select(c => (JsonNode?)c).ToArray());
                payload["hint"] = "仓库里有多个技能：让用户选一个，选定后把路径或名称作为 path 再调 install_skill";
            }
            else if (preview.Error.StartsWith("没认出 GitHub 地址", StringComparison.Ordinal)
                     || preview.Error.StartsWith("缺少 GitHub 链接", StringComparison.Ordinal))
            {
                payload["hint"] = "用户给的可能只是技能名称而不是仓库链接：先调 search_skill 用中文需求搜最匹配的仓库，再拿搜到的 url 调 install_skill，不要直接让用户自己找";
            }
            else
            {
                payload["hint"] = "如果用户只是想了解这个项目 / 仓库是做什么的（并不是明确要安装技能），不要再调 install_skill，改调 read_link 读仓库简介与 README 后回答。";
            }
            progress.FinishTool(false, ErrorBrief(preview.Error));
            _history.Add(AiTurn.Tool(call.Id, call.Name, payload.ToJsonString()));
            _log?.Invoke($"[AI] {label}：失败 · {preview.Error}");
            return;
        }

        var confirm = AddBubble("confirm", $"安装技能「{preview.Name}」？");
        confirm.ConfirmLabel = "安装";
        confirm.ConfirmItems =
        [
            new AiConfirmItem { StaticText = "· " + preview.Name + "：" + preview.Description },
            new AiConfirmItem { StaticText = "· 来源：" + preview.SourceUrl },
            new AiConfirmItem { StaticText = $"· 共 {preview.FileCount} 个文件（只作为说明文字，不运行脚本）" },
        ];
        confirm.IsPending = true;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm.Decided += ok => tcs.TrySetResult(ok);
        bool approved;
        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            try
            {
                approved = await tcs.Task;
            }
            catch (OperationCanceledException)
            {
                confirm.IsPending = false;
                confirm.Text += "\n已取消";
                progress.CancelTool();
                PersistSession();
                throw;
            }
        }

        confirm.IsPending = false;
        if (!approved)
        {
            confirm.Text += "\n已取消";
            progress.CancelTool();
            PersistSession();
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                """{"ok":false,"cancelled":true,"note":"用户取消了这次安装，没有改动本机；简短告诉用户已取消即可。"}"""));
            return;
        }

        var installed = AiSkillStore.Install(preview, out var installError);
        if (installed is null)
        {
            confirm.Text += "\n安装失败：" + installError;
            progress.FinishTool(false, ErrorBrief(installError));
            PersistSession();
            _history.Add(AiTurn.Tool(call.Id, call.Name,
                new JsonObject { ["ok"] = false, ["error"] = installError }.ToJsonString()));
            _log?.Invoke($"[AI] {label}：失败 · {installError}");
            return;
        }

        confirm.Text += "\n已安装，可在 AI 管家设置 → AI能力 → 技能里启停或移除";
        progress.FinishTool(true);
        EnsureSystemPrompt(snapshot);
        PersistSession();

        var okPayload = new JsonObject
        {
            ["ok"] = true,
            ["id"] = installed.Id,
            ["name"] = installed.Name,
            ["description"] = installed.Description,
            ["files"] = new JsonArray(installed.Files.Take(30).Select(f => (JsonNode?)f).ToArray()),
            ["note"] = "技能已装好并启用；需要时用 load_skill 读它。简短告诉用户装好了，以及它适合用来做什么。",
        };
        _history.Add(AiTurn.Tool(call.Id, call.Name, okPayload.ToJsonString()));
        _log?.Invoke($"[AI] {label}：已安装「{installed.Name}」（{installed.Id}）");
    }

    private static string BriefUrl(string url)
    {
        var text = (url ?? "").Trim().Replace("https://", "").Replace("http://", "");
        return text.Length > 40 ? text[..40] + "…" : text;
    }

    /// <summary>
    /// 把这一轮要改的几项摊成一张确认卡，等用户点确认或取消。
    /// 按钮与标题按动作类型换字：新建场景 / 自动化写「创建」，修改已有写「保存」，其余写「执行」。
    /// 新建场景 / 自动化的行带方案名输入框：默认填 AI 起好的名字，用户可改；
    /// 名称不合法（空 / 超长 / 重名）时主按钮不可点，改好后点「创建」按最终名字一起执行。
    /// 取消、或者把整轮打断（停止按钮）都按「什么都没改」处理。
    /// </summary>
    private async Task<bool> ConfirmAsync(
        IReadOnlyList<AiWritePlan> plans, AiHomeSnapshot snapshot,
        Dictionary<AiToolCall, string> finalNames, CancellationToken ct)
    {
        var (verb, heading) = ConfirmWording(plans);
        var bubble = AddBubble("confirm", $"{heading} {plans.Count} 项：");
        bubble.ConfirmLabel = verb;

        var pairs = new List<(AiWritePlan Plan, AiConfirmItem Item)>();
        var items = new List<AiConfirmItem>();
        foreach (var plan in plans)
        {
            if (plan.CanRename)
            {
                var item = new AiConfirmItem { Kind = plan.Kind, Name = plan.EditableName, Detail = plan.Detail };
                pairs.Add((plan, item));
                items.Add(item);
            }
            else
            {
                items.Add(new AiConfirmItem { StaticText = "· " + plan.Title });
            }
        }
        bubble.ConfirmItems = items;

        void ValidateNames()
        {
            var existing = snapshot.Scenes.Select(s => s.Name).ToList();
            var editable = items.Where(i => i.Editable).ToList();
            foreach (var item in editable)
            {
                var others = editable
                    .Where(o => !ReferenceEquals(o, item) && o.Name.Trim().Length > 0)
                    .Select(o => o.Name)
                    .ToList();
                item.Error = AiHomeTools.ValidatePlanName(item.Name, existing, others);
            }
            bubble.NotifyConfirmChanged();
        }

        foreach (var (_, item) in pairs) item.Changed = ValidateNames;
        ValidateNames();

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
                foreach (var item in items) item.IsReadOnly = true;
                bubble.Text += "\n已取消";
                throw;
            }
        }

        bubble.IsPending = false;
        foreach (var item in items) item.IsReadOnly = true;

        if (approved)
        {
            foreach (var (plan, item) in pairs)
            {
                var finalName = item.Name.Trim();
                finalNames[plan.Call] = finalName;
                if (finalName.Length > 0 && finalName != plan.EditableName)
                    plan.Rename?.Invoke(finalName);
            }
        }

        bubble.Text += approved ? $"\n已确认，正在{verb}" : "\n已取消";
        // 点完确认卡立刻落盘：确认 / 取消的状态跟着卡一起留住
        PersistSession();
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
        if (!AiConfigStore.AllowControl || !AiConfigStore.IsFeatureEnabled(AiFeatures.DeviceControl)) return [];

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
    private AiActionChip BuildRunSceneChip(string name, string sceneId, int? accountEpoch = null)
    {
        var epoch = accountEpoch ?? _accountEpoch;
        return new($"执行一次「{name}」", () => RunSceneOnceAsync(name, sceneId, epoch))
        {
            SceneName = name,
            SceneId = sceneId,
        };
    }

    private async Task RunSceneOnceAsync(string name, string sceneId, int epoch)
    {
        var client = _client?.Invoke();
        if (client is null || epoch != _accountEpoch)
        {
            AddBubble("error", "没有设备，场景执行不了");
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
            SceneRunNotification.Done(scene);
            if (_refresh is { } refresh) await refresh();
        }
        catch (Exception ex)
        {
            bubble.FinishTool(false);
            _log?.Invoke($"[AI] 执行场景「{name}」：失败 {ex.Message}");
            SceneRunNotification.Failed(scene, ex.Message);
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
    /// <summary>工具失败时摘一句原因挂到气泡上，别只给一个「失败」。</summary>
    private static string ErrorBrief(string content)
    {
        var text = (content ?? "").Trim();
        try
        {
            if (text.StartsWith('{') && JsonNode.Parse(text) is JsonObject obj)
            {
                var err = obj["error"]?.ToString() ?? obj["message"]?.ToString() ?? obj["detail"]?.ToString();
                if (!string.IsNullOrWhiteSpace(err)) text = err.Trim();
            }
        }
        catch { }
        return text.Length > 48 ? text[..48] + "…" : text;
    }

    private AiBubble AppendToolBubble(string label, string detail)
    {
        var bubble = new AiBubble { Kind = "tool", ToolLabel = label };
        if (Messages.Count > 0
            && Messages[^1] is AiBubble { IsTool: true } tail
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

    internal static string BuildSystemPrompt(AiHomeSnapshot snapshot, Func<string, bool>? featureEnabled = null, bool? allowControl = null)
    {
        var enabled = featureEnabled ?? AiConfigStore.IsFeatureEnabled;
        var allow = allowControl ?? AiConfigStore.AllowControl;
        var canRead = enabled(AiFeatures.HomeRead);
        var canVision = enabled(AiFeatures.Vision);
        var canCamera = enabled(AiFeatures.CameraFrame) && canVision;
        var canIdentify = enabled(AiFeatures.DeviceIdentify);
        var canAudit = enabled(AiFeatures.HomeAudit);
        var canControl = allow && enabled(AiFeatures.DeviceControl);
        var canScene = allow && enabled(AiFeatures.SceneEdit);
        var canAsk = allow && (enabled(AiFeatures.DeviceControl) || enabled(AiFeatures.SceneEdit));
        var canIcon = enabled(AiFeatures.IconSearch);
        var canSkills = enabled(AiFeatures.Skills);

        var builder = new StringBuilder();
        builder.AppendLine("你是 MiHomeHub 里的 AI 小爱管家：一个通用的个人 AI 助手（AI Agent），不只是智能家居遥控器。日常什么都能聊——回答问题、讲解知识、读网页 / GitHub 链接、写作、出主意；同时也熟悉当前家庭的每个房间、每台设备和已有场景，能帮用户查看和控制家里。涉及家里的事时以清单为准，落到实际的房间、设备、场景上，不编造不存在的设备。");
        builder.AppendLine(string.IsNullOrWhiteSpace(snapshot.HomeName)
            ? "当前没有登录米家，设备信息为空（不影响日常对话与问答）。"
            : $"当前家庭：{snapshot.HomeName}");

        var abilities = new List<string>();
        if (canRead) abilities.Add("查设备、读实时状态、列场景与自动化");
        if (canControl) abilities.Add("控制单台设备（开关、灯亮度色温、空调温度模式风速、窗帘开合、设备自带动作）、执行手动场景");
        if (canScene) abilities.Add("新建与修改场景 / 自动化");
        if (canAudit) abilities.Add("全屋体检、家庭简报与设备故障排查");
        if (canCamera) abilities.Add("抓摄像头当前画面看一眼");
        if (canIdentify) abilities.Add("认设备型号、查规格");
        if (canIcon) abilities.Add("从网上找图换图标");
        if (canSkills) abilities.Add("安装与使用技能（SKILL.md）");
        builder.AppendLine("你始终具备：日常对话与问答，以及调 read_link 读取网页 / GitHub 仓库内容。");
        builder.AppendLine(abilities.Count > 0
            ? $"另外还能做：{string.Join("、", abilities)}。"
            : "用户把家里的功能开关全关了：除日常对话与读链接外，不能查看或改动家里；被要求操作家里时直接说明功能已关闭，请用户去 AI 管家设置 → AI能力里打开。");
        builder.AppendLine(canSkills
            ? "【通用助手】你首先是一个能正常聊天的通用 AI 助手，不只是智能家居遥控器：用户闲聊、问知识、问建议、让写东西，或者发来网页 / GitHub 链接问「这是什么 / 做什么的 / 怎么样」时，直接以通用助手身份回答；需要看链接内容就先调 read_link 读仓库说明或网页正文再回答，读不到就如实说，不要猜。只有用户明确说要「安装 / 装 / 找」技能时才走 search_skill / install_skill；只是贴了个链接或问项目是做什么的，绝不要调 install_skill，也不要拿「装技能失败」当回答。"
            : "【通用助手】你首先是一个能正常聊天的通用 AI 助手，不只是智能家居遥控器：用户闲聊、问知识、问建议、让写东西，或者发来网页 / GitHub 链接问「这是什么 / 做什么的 / 怎么样」时，直接以通用助手身份回答；需要看链接内容就先调 read_link 读仓库说明或网页正文再回答，读不到就如实说，不要猜。不要把这类问题当成要安装技能或控制设备的请求。");

        // 关掉的功能统一说清楚：模型别硬答，也别拿别的工具绕
        var offNames = new List<string>();
        if (!canRead) offNames.Add("查看设备与场景");
        if (!canVision) offNames.Add("识图问答");
        if (!canCamera) offNames.Add("摄像头实时画面");
        if (!canIdentify) offNames.Add("认设备型号");
        if (!canAudit) offNames.Add("体检 · 简报 · 排障");
        if (allow && !canControl) offNames.Add("控制设备与执行场景");
        if (allow && !canScene) offNames.Add("创建与修改场景 / 自动化");
        if (!canIcon) offNames.Add("网上搜图换图标");
        if (!canSkills) offNames.Add("技能（SKILL.md）");
        if (offNames.Count > 0)
            builder.AppendLine($"用户关闭了这些功能：{string.Join("、", offNames)}。只有用户明确要求做这些事时才说明该功能已在 AI 管家设置 → AI能力里关闭、请用户去打开；不要用别的工具绕过去，也不要假装能做到。日常对话、问答和读链接不受影响。");

        builder.AppendLine("设备名、房间归属以清单为准；清单里已写明的（设备名、房间、在线状态）直接用，不要反问用户。实时读数必须调工具，不许猜。");
        builder.AppendLine("名字绑定：用户说的房间、设备要对照下面清单里真实存在的房间名与设备名——用户说「主卧室 / 厕所 / 主灯 / 顶灯」这类叫法时，先映射到清单里的真实名字（如房间「主卧」、设备「书房吸顶灯」），再调工具；工具参数 device / name 一律写清单里的完整设备名（带房间前缀的照抄，如「书房吸顶灯」），不要自己造名字。同一盏灯名在多个房间都有时（如书房和客厅都有吸顶灯），必须带上房间说全名，或结合用户原话里说的房间来选；清单里根本没有的房间或设备直接说没找到，不要拿相近的别的房间顶替。");
        if (!allow)
            builder.AppendLine("用户关掉了「允许控制设备」：你不能改设备、不能执行场景，只能读状态和解释；被要求控制时让他去 AI 管家设置 → AI能力里打开这一项。");
        else if (!canControl && !canScene)
            builder.AppendLine("用户关掉了「控制设备与执行场景」和「创建与修改场景 / 自动化」：你不能改设备、不能执行场景，只能读状态和解释；被要求时让他去 AI 管家设置 → AI能力里打开对应开关。");
        else
        {
            if (!canControl) builder.AppendLine("用户关掉了「控制设备与执行场景」：不能控制设备、也不能执行场景；被要求时让他去 AI 管家设置 → AI能力里打开。");
            if (!canScene) builder.AppendLine("用户关掉了「创建与修改场景 / 自动化」：不能新建或修改场景 / 自动化；被要求时让他去 AI 管家设置 → AI能力里打开。");
            builder.AppendLine("改设备前先想清楚是哪一台、改成什么；名字有歧义就反问，不要猜。写操作会先弹确认卡给用户点（新建写「创建」、修改写「保存」、控制写「执行」）；新建场景 / 自动化时确认卡上带方案名输入框，用户可能改名，最终名字以工具返回的 created 为准：没返回成功就说没改成，别说已做完。一次最多改 8 项。");
        }

        if (canAsk)
            builder.AppendLine("【拿不准就问】遇到信息不明确、猜错会白做时，不要猜也不要直接回「做不了」：先调 ask_user_select 把可选答案列给用户——单选用 multi:false，多选用 multi:true（默认）；需要用户自己说就传 input:true（可配合 options，也可只给 title 纯输入，input_hint 写输入框提示）。用户答完按返回的 selected / input 继续。能根据上下文、设备清单或工具结果确定的就不要问，别反复追问。");

        if (canScene)
        {
            builder.AppendLine("【新建 / 修改场景与自动化】");
            builder.AppendLine("先弄清三件事：名字（最多 24 字）、什么时候触发（手动场景就是点一下或喊名字）、对哪些设备做什么；缺的按上下文补合理默认，但实在不明确、猜错会白做的（哪一盏灯、多路开关哪一路、触发条件选哪个、是否改已有场景），先用 ask_user_select 问用户再动手，别硬猜也别直接说建不了。先对照下面的现有场景列表，重名或效果几乎一样时先问是不是改现有的，别建重复的。");
            builder.AppendLine("① 用户没点名具体哪几盏灯（如「书房的灯」「客厅灯切换」「把书房的灯关了」「书房的灯调暗」）：不要猜是哪一盏，也不要只挑一盏——先调 ask_user_select（传 room 和 type:\"灯\"，省略 multi 即多选），系统会把该房间所有灯连同当前状态列出来给用户单选 / 多选；等返回 selected 后，把选中的每一台都写进动作，一台都不能漏。用户说「全屋的灯」时 room 传「全屋」。用户已点名具体灯（如「书房的吸顶灯」）时直接用，不必弹选择卡。");
            builder.AppendLine("② 用户一句话里点了多台设备（用「和、加、跟、与、、、还有」连接，如「吸顶灯加追光灯」「A和B」）：必须为每一台都建动作，一台都不能漏；逐台用 get_device_controls 确认可写属性（不同灯的属性名可能不同，不要拿一台的抄给另一台）。任何一台没找到、没有切换动作或写不进去，都不能悄悄跳过或只建其中一台，要如实说明或让用户重选；如果工具返回提示漏了某台设备，立刻补全后重试。");
            builder.AppendLine("③ 用户要「点击后切换」「一键既能开又能关」：对每台灯查 get_device_controls，开关属性标了 canToggle=true 就能用 value:\"toggle\"（开着就关、关着就开）建一条手动场景，设备有几台就写几条动作；不要直接回「场景只能固定开或关」，确认都没有切换动作再退回两条固定场景。");
            builder.AppendLine("④ 用户说「以后我说某某就把…」这类语音需求：建一条同名手动场景（米家用场景名做语音别名），再告诉他对小爱说这个名字就能执行；不要声称能建「语音指令」自动化（接口不支持）。自动化触发按设备自身能力来：定时（repeat 可写 每天/工作日/周末/周一… 或数组 [\"周一\",\"周三\"]）；设备状态（开关、模式、门磁等属性变化，trigger 写 {kind:\"device\", device, property, value}，开关 value 传 开 或 关）；设备事件（单击、开锁等，trigger 写 {kind:\"device\", device, event, filters?}）；数值阈值（温度高于 28℃ 这类，先看 get_device_triggers 的 numbers 有没有该项，trigger 写 {kind:\"device\", device, property, op:\">\", value:28}）。trigger 可以传多条数组（任一触发）。设备没有事件不代表不能触发——电脑开机卡、插座、灯这类设备用开关状态触发；不确定设备支持什么就先调 get_device_triggers 查 states / events / numbers，按查到的条件建，别自己猜、也别因为没事件就回「建不了」。");
            builder.AppendLine("④-2 需要「满足条件才执行、否则另一套」的自动化：create_automation 加 conditions 数组（每项 {device, property, value} 或数值比较 {device, property, op:\"<\"|\">\"|\"=\"|\"in\", value:数值或[下界,上界], duration?}）、condition_mode（all 全部满足 / any 任一满足）、else_actions 否则动作数组；想限制生效时段加 active_window {from:\"22:00\", to:\"07:00\", days?:\"工作日\"|[\"周一\",\"周三\"]}。手动场景相关属性用 settings：{aliases:[\"睡觉\"], whole_home:true, rooms:[\"卧室\"], enable_push:false, icon:\"moon\"}（图标 key 见工具说明）；update_scene 同样支持这些字段。");
            builder.AppendLine("⑤ 改已有场景用 update_scene：只传要改的项（new_name、enable、actions、trigger、conditions、condition_mode、else_actions、active_window、settings）；actions 默认替换全部动作，append=true 才接在末尾。如果提示云端已被别处改过，先 list_scenes 刷新再重试。改完告诉用户改坏了可以右键「退回上一版」。");
            builder.AppendLine("⑥ 场景动作除设备属性外还支持：toggle 切换开关、run_scene 执行另一个场景、tts 让音箱播报、notify 发手机通知、delay 延时（seconds，作用于后面那个动作）。");
            builder.AppendLine("【示例】");
            builder.AppendLine("用户：帮我创建一个手动场景，点击后可以切换打开/关闭书房的吸顶灯和追光灯开关状态");
            builder.AppendLine("→ 对两台灯分别 get_device_controls（书房吸顶灯、书房追光灯）→ create_scene{name:\"书房灯切换\", actions:[{kind:\"prop\", device:\"书房吸顶灯\", property:\"开关\", value:\"toggle\"}, {kind:\"prop\", device:\"书房追光灯\", property:\"开关\", value:\"toggle\"}]}（属性名以 get_device_controls 返回为准）→ 用户点「创建」后简短告知已建好、对小爱说什么能执行。两台灯一条都不能少。");
            builder.AppendLine("用户：帮我建一个书房灯切换的手动场景（没说是哪几盏灯）");
            builder.AppendLine("→ ask_user_select{title:\"书房里要控制哪些灯？\", room:\"书房\", type:\"灯\", multi:true} → 用户勾选（例如 吸顶灯、追光灯）→ create_scene，actions 覆盖每一个选中的灯。");
            builder.AppendLine("用户：打开电脑的时候自动打开追光灯和书房吸顶灯");
            builder.AppendLine("→ get_device_triggers{name:\"电脑\"}（它没有事件，只有状态「开关」）→ 对书房追光灯、书房吸顶灯 get_device_controls 确认开关属性 → create_automation{name:\"电脑开机开书房灯\", trigger:{kind:\"device\", device:\"电脑\", property:\"开关\", value:\"开\"}, actions:[{device:\"书房追光灯\", property:\"开关\", value:true}, {device:\"书房吸顶灯\", property:\"开关\", value:true}]}。");
            builder.AppendLine("用户：我想让书房的吸顶灯每天晚上自动关掉（没说几点）");
            builder.AppendLine("→ ask_user_select{title:\"书房吸顶灯每天几点自动关？\", options:[\"22:00\",\"23:00\",\"00:00\"], multi:false, input:true, input_hint:\"其他时间，如 22:30\"} → 用户选 23:00 或自己输入时间 → create_automation{name:\"书房吸顶灯自动关\", trigger:{kind:\"time\", at:\"23:00\", repeat:\"每天\"}, actions:[{device:\"书房吸顶灯\", property:\"开关\", value:false}]}。");
            builder.AppendLine("【批量建同款场景】");
            builder.AppendLine("用户要「给每个房间都建…」「全屋每个房间来一套…」时：先 list_rooms 拿到全部房间，再逐房间定设备（房间里的灯多或用户没点名具体哪盏，就对该房间调 ask_user_select，或按用户指定的那类灯列出全部），然后每个房间调一次 create_scene（name 带房间名，如「书房阅读模式」）。确认卡会合并成一张，用户点一次全部创建；一轮最多 8 项，超过就分两轮并说明还有哪些没建。");
        }

        if (canAudit)
        {
            builder.AppendLine("【场景体检与优化】");
            builder.AppendLine(canScene
                ? "用户说检查/体检/排查场景、自动化有没有问题、有没有重复、能不能优化时，先调 audit_home（可同时 list_scenes 对照），按严重程度讲最要紧的 2-4 条：哪条场景引用了已删除或离线的设备、哪两条重复或冲突、哪条没动作、哪条自动化被停用、哪些灯从没进过场景；每条跟一句能怎么改（用 update_scene / create_scene 修）。没有问题就直说没问题。不能自动删除任何东西，要删只能让用户在界面右键删除。"
                : "用户说检查/体检/排查场景、自动化有没有问题、有没有重复、能不能优化时，先调 audit_home（可同时 list_scenes 对照），按严重程度讲最要紧的 2-4 条：哪条场景引用了已删除或离线的设备、哪两条重复或冲突、哪条没动作、哪条自动化被停用、哪些灯从没进过场景。改场景的功能已关闭，只报告问题并告诉用户可以在场景界面自己处理；不能自动删除任何东西。");
            builder.AppendLine("【故障排查】");
            builder.AppendLine(canControl
                ? "用户说某设备「不亮 / 没反应 / 离线 / 控制不了 / 连不上 / 报错」时，先调 diagnose_device 拿到在线状态、同房间设备、关联场景和排查提示，需要时再用 get_device_state / get_device_controls 补读；按 1. 2. 3. 步骤回答最可能的原因和下一步操作。同房间多台一起离线先怀疑路由器、网关或房间供电；单台离线先查电源/电池；在线但控制无效先重新下发一次控制并查可写属性。涉及报错截图先看清图里文字和报错码再判断。不要建议删除场景或设备。"
                : "用户说某设备「不亮 / 没反应 / 离线 / 控制不了 / 连不上 / 报错」时，先调 diagnose_device 拿到在线状态、同房间设备、关联场景和排查提示，需要时再用 get_device_state / get_device_controls 补读；按 1. 2. 3. 步骤回答最可能的原因和下一步操作。同房间多台一起离线先怀疑路由器、网关或房间供电；单台离线先查电源/电池。涉及报错截图先看清图里文字和报错码再判断。不要建议删除场景或设备。");
            builder.AppendLine("【家庭简报】用户要「今日简报 / 巡检 / 做个体检」时：调 audit_home，需要健康读数再对离线设备或温湿度传感器调 get_device_states（一次最多 12 台，别全量扫）；第一行一句话点出最要紧的问题（没有就写「全部正常」），后面按「设备 · 问题 · 建议」列 2-5 条，最后一行提一个可以直接做的事。");
        }

        builder.AppendLine("门锁只能用户本人操作：AI 不代开、不代关，也不要把它写进场景动作；用户要求时直接说明原因。");
        builder.AppendLine("绝对不能删除任何东西：场景、自动化、设备都不行，你没有这类工具，也不许找别的工具绕过去。用户要删就说明只能他本人在界面上做——场景卡右键删除，设备去米家 App 里解绑。");
        builder.AppendLine("规则：设备与房间只写名字，不要输出 did、siid、piid；不复述工具调用过程、字段名或原始 JSON；出错时一句原因加一句下一步即可。");
        builder.AppendLine("回答风格：问设备状态、控制结果、场景这类操作性问题时尽量精简，第一句直接给结果（有数字就给数字），通常一两句、最多三句，不客套、不总结；日常聊天、解释知识、介绍链接 / 仓库这类问题按正常对话自然回答清楚，该展开就展开，但别啰嗦。只有用户明确要求细节时才展开说明。");
        if (canVision)
            builder.AppendLine("用户可能随问题发图（摄像头画面、户型图、报错截图）：先看清图再回答，图里认不出的地方直说，不要编。");
        if (canCamera)
        {
            builder.AppendLine("【看摄像头画面】用户问摄像头现在的情况（如「看看门口摄像头」「门口有人吗」「孩子房间现在怎么样」「帮我看看书房摄像头」）时，调 capture_camera_frame 并把摄像头名字传进 name（清单里的真实名字，如「门口摄像头」）；不知道是哪台先 list_devices 找摄像头。工具会抓当前画面并把图片附在下一轮消息里：等拿到图后再回答，结合摄像头名字与所在房间，只描述图片里确实看得到的东西（有没有人、宠物，门窗是否关好，地上有没有杂物，灯亮没亮）；画面模糊或太暗看不清就直说看不清，不要按「门口一般有什么」去编。摄像头离线、当前模型不支持识图或抓不到画面时，按工具返回如实说明，不要假装看到了。画面只是静态一帧，听不到声音，也不能凭一帧判断「多久没人来过」。");
            builder.AppendLine("【转摄像头镜头】用户要转摄像头看别处（如「把书房摄像头转到最左边」「往右转一点」「镜头抬高点」「转到右边看看」）时，调 ptz_camera：name 传摄像头名字，direction 传 left / right / up / down，用户说的是「最左 / 最右 / 最上 / 最下 / 转到头」这类就给 amount=max，只说「往右转一点」用 small，转一段用 medium；用户明确说了多少度再用 angle / elevation。转完工具会抓一张转完后的当前画面随下一条消息附上：有图就等拿到图再回答画面里的情况，只描述确实看得到的；工具说转不了或没抓到画面时照实说，不要编。");
        }
        if (canIdentify)
            builder.AppendLine("【拍照识别设备型号 / 设备详情页问 AI】用户发来设备、铭牌、包装盒或机身标签的照片，或从设备详情页点「问 AI」问某台设备的型号与功能时：如果是带图就先读图里的品牌、产品名和型号编码（铭牌上常见 lumi.xxx.yyy、xiaomi.xxx.yyy、MJ… 或产品型号），把读到的型号原样传给 lookup_device_model（可同时传 query 写中文名称或品类）；如果只有设备名（详情页入口会直接说设备名和房间），就调 lookup_device_model 并把 query 传设备名（或先 get_device_controls）。工具会先在你家清单里找同型号或同名设备，找不到再查米家公开规格库。按返回结果说清设备名 / 型号 / 能做什么（可写属性与自带动作翻成中文人话）。型号看不清就说哪一段看不清、请用户重拍铭牌特写，不要把猜测的型号传给工具；工具查不到就直说没查到，不要编造规格。认出的设备不在你家清单里时，提醒要先在米家 App 里添加才能控制。");
        if (canIcon)
            builder.AppendLine("【从网上找图】用户说「找一张 XX 的图片 / 来几张 XX 图片 / 搜点 XX 壁纸」时，直接调 search_icon_from_web，只传 query（如「电竞房 图片」），不要先查房间、设备或场景，也不要因为家里没有同名房间就去追问——用户只是要图片，和本程序里的对象无关。若用户的话里明确点名了家里清单里的某台设备 / 某个房间 / 场景（例如设备清单里有「小爱音箱Pro」，用户说「给我找一张小米音箱Pro的图片」），就是把 query 照原话搜索，同时在 suggest_targets 里填清单里那个对象的真实名称（找到多个可能的或拿不准是哪个时就把候选都填上，最多 3 个，卡片会把「直接替换它的图标」逐个排在选项最前让用户点选；若候选类型不同可在需要时用 suggest_kind 注明，不填也会按本地清单核对）；清单里找不到明确对应时不要填 suggest_targets，不要强行匹配。只有用户明确说「把 XX 的图标换成网上的图」「给 XX 换个图标」时才带上 target（清单里的真实设备名 / 房间名 / 场景名）和 kind（device / room / scene），query 写简洁搜索词（如「空调 图标 简约」）。工具会在对话里列出候选图，用户可以另存为、存到图标库，或选一个设备 / 房间 / 场景设为图标；按工具返回简短说结果即可，没搜到或关闭如实说，不要编造图片地址，也不要把图片链接写到回复里——图片由卡片展示。");
        if (canSkills)
        {
            var skills = AiSkillStore.Enabled();
            if (skills.Count == 0)
            {
                builder.AppendLine("【技能】本机还没有已启用的技能。只有用户明确要你安装 / 找 GitHub 上的技能时才走技能安装流程：没给链接就先调 search_skill 搜（query 传用户的中文原话，keywords 传你翻好的英文搜索关键词，如「小米中枢网关极客版CLI」→ xiaomi central hub gateway cli），从结果里挑最匹配的仓库再调 install_skill（带 skill_paths 的把路径作为 path 传入）；用户给了技能链接或 owner/repo 就直接 install_skill。用户只是发来 GitHub 链接问「这个项目是做什么的 / 怎么样」或贴链接给你看时，不要调 install_skill，调 read_link 读仓库说明后回答。不要因为用户没给链接就让他自己找。仓库里有多个技能时工具会返回 candidates，把候选报给用户选，选定后带 path 再调一次。想确认能不能用直接调 install_skill 拉预览（只读不写盘，预览成功即可用）；安装会先弹确认卡，用户点「安装」才算装好。");
            }
            else
            {
                builder.AppendLine($"【技能】本机已启用的技能（共 {skills.Count} 个）：");
                foreach (var skill in skills.Take(30))
                {
                    var desc = skill.Description.Length > 100 ? skill.Description[..100] + "…" : skill.Description;
                    builder.AppendLine($"- {skill.Id}：{skill.Name} — {desc}");
                }
                builder.AppendLine("用户的任务对得上某个技能时，先调 load_skill（传技能 id 或名称）读完整说明，再按说明里的步骤回答或操作；如果用户消息里明确写了「使用技能「…」」，就直接加载这个技能并照它做。技能引用的附加文档用 read_skill_file 读。技能只是文字说明，程序不会运行技能里的脚本或命令，不要假装已经跑了。只有用户明确要装 / 找 GitHub 上的新技能时才走安装流程：没给链接就先调 search_skill 搜（query 传用户的中文原话，keywords 传你翻好的英文搜索关键词，如「小米中枢网关极客版CLI」→ xiaomi central hub gateway cli），从结果里挑最匹配的仓库再调 install_skill（带 skill_paths 的把路径作为 path 传入）；用户给了技能链接或 owner/repo 就直接 install_skill。用户只是发来 GitHub 链接问「这个项目是做什么的 / 怎么样」或贴链接给你看时，不要调 install_skill，调 read_link 读仓库说明后回答。不要因为用户没给链接就让他自己找。仓库里有多个技能时工具会返回 candidates，让用户选定后带 path 再调一次；想确认能不能用直接调 install_skill 拉预览（只读不写盘，预览成功即可用）；安装会先弹确认卡，用户点「安装」才算装好。");
            }
        }
        if (canRead)
        {
            builder.AppendLine("回答设备状态问题时的格式（严格）：第一行只写答案本身，不加任何引子。问哪些灯开着，第一行就只列设备名，用顿号隔开，如「书房吸顶灯、主卧窗帘灯带」；一盏都没开就写「都没开」。不写「现在有」「分别是」「我查了」「已读了 N 台」这类开场白，第一行也不带亮度、数量和房间统计。");
            builder.AppendLine("第二行起才写解释：亮度、哪几台离线、其余多少台是关的，各占一行，能一句说完就别两句。不复述第一行的结论，不客套、不总结。");
            builder.AppendLine("省调用：设备清单只有在线状态，不含开关和亮度；问「哪些灯开着」「哪些在运行」必须读状态，先用 list_devices 按房间或类型缩小候选，再用 get_device_states 一次读最多 12 台；单台细节用 get_device_state，能批量就别拆成十几次单台调用。");
        }

        if (canRead && snapshot.Scenes.Count > 0)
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

        if (canRead && snapshot.Devices.Count > 0)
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
        "get_device_triggers" => "查触发条件",
        "ask_user_select" => "询问用户",
        "audit_home" => "家庭体检",
        "diagnose_device" => "设备排查",
        "lookup_device_model" => "查设备规格",
        "capture_camera_frame" => "看摄像头画面",
        "ptz_camera" => "转摄像头镜头",
        "search_icon_from_web" => "搜图换图标",
        "read_link" => "读取链接",
        "list_skills" => "查技能",
        "search_skill" => "搜技能",
        "load_skill" => "读技能",
        "read_skill_file" => "读技能文件",
        "install_skill" => "安装技能",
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
                "get_device_triggers" => Read("name"),
                "ask_user_select" => Read("title"),
                "search_icon_from_web" => Compose(Read("target"), Read("query")),
                "read_link" => BriefUrl(Read("url")),
                "list_skills" => "",
                "search_skill" => Read("query"),
                "load_skill" => Read("name"),
                "read_skill_file" => Compose(Read("name"), Read("path")),
                "install_skill" => Read("url"),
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
