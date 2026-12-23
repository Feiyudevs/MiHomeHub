// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 图标选择弹窗的状态：内置图库、贴 SVG 代码 / 导入 .svg 文件、选 PNG 等位图三种来源。
/// 预览与校验都在这里做，窗口只负责开文件选择器和关窗。
/// </summary>
public partial class IconPickerVm : ObservableObject, IDisposable
{
    private const int CropPreviewSize = 256;
    private const int CropFinalSize = 512;
    private const int CropIntervalMs = 70;

    private readonly CustomIconTarget _target;
    private readonly DispatcherTimer _svgDebounce;

    private string _pngName = "";
    private IconImageCrop? _cropSource;
    private DispatcherTimer? _cropTimer;
    private Rect _cropRect;
    private long _lastCropTick;
    private readonly string? _existingBuiltinId;
    private BuiltinIcon? _selectedBuiltin;
    private byte[]? _builtinBytes;
    private string _builtinName = "";
    private DownloadedIconItem? _selectedDownloaded;

    public IconPickerVm(CustomIconTarget target)
    {
        _target = target;
        Title = target.Label;
        Description = target.Description ?? (target.IsRoom
            ? "房间图标会同时用在侧栏、房间页和首页分组标题上，保存后立即生效"
            : target.IsDevice
                ? "设备图标会同时用在设备卡、房间列表和桌面组件上，保存后立即生效"
                : target.Scope == CustomIconStore.TimerScope
                    ? "定时图标会用在定时卡片上，保存后立即生效"
                    : "场景图标会同时用在智能页卡片、首页快捷场景和桌面分区上，保存后立即生效");

        var existing = CustomIconStore.Get(target.Scope, target.Key);
        HasExisting = existing is not null;
        _existingBuiltinId = existing?.BuiltinId;
        if (existing is { IsSvg: true, SvgText: not null })
        {
            _svgText = existing.SvgText;
            _svgColor = existing.ColorHex ?? "";
            _preview = existing.Image;
            _modeIndex = 1;
        }
        else if (existing is { Kind: CustomIconKind.Png, FilePath: not null })
        {
            _pngName = Path.GetFileName(existing.FilePath);
            _pngFileName = _pngName;
            _preview = existing.Image;
            try
            {
                var bytes = File.ReadAllBytes(existing.FilePath);
                _cropSource = IconImageCrop.TryCreate(bytes, out _);
                if (_cropSource is not null)
                    _cropRect = CenteredSquare(_cropSource.Width, _cropSource.Height);
                _cropImage = existing.Image;
            }
            catch
            {
                _cropSource = null;
            }
            // 来自内置图标的位图回到「内置图标」页并高亮，用户自选的 PNG 仍落在 PNG 页
            _modeIndex = string.IsNullOrEmpty(existing.BuiltinId) ? 2 : 0;
        }
        else
        {
            // 没有任何自定义图标时先给内置图库，贴代码 / 选图片随时能切
            _modeIndex = 0;
            // 预览直接铺对象当前的图标（真机图 / 品类图），别留一块「默认图标」占位
            _preview = target.CurrentIcon;
        }

        _svgDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _svgDebounce.Tick += (_, _) =>
        {
            _svgDebounce.Stop();
            ValidateSvgPreview();
        };

        UpdateColorSelection();
        UpdateCanApply();

        // 内置图库不阻塞弹窗：先让界面出来，图标下载完再铺格子
        _ = LoadBuiltinIconsAsync();
    }

    /// <summary>弹窗标题，直接用「房间图标 · 客厅」这种完整说法。</summary>
    public string Title { get; }

    /// <summary>预览右侧显示的对象名称：取标题里分隔点后面的那一段（没有分隔点就用整条标题）。</summary>
    public string SubjectName
    {
        get
        {
            var idx = Title.LastIndexOf(" · ", StringComparison.Ordinal);
            return idx >= 0 ? Title[(idx + 3)..] : Title;
        }
    }

    public string Description { get; }

    /// <summary>这个房间 / 场景现在有没有自定义图标：有才显示「恢复默认」。</summary>
    public bool HasExisting { get; }

    [ObservableProperty] private int _modeIndex;

    /// <summary>「AI下载」图标库来自小爱管家搜图功能：开发模式关闭时这一页连入口一起隐藏。</summary>
    public bool AiDownloadVisible => DeveloperFeatures.Visible;

    /// <summary>0 = 内置图标，1 = SVG，2 = PNG，3 = 已下载（小爱管家搜图换图标时下载到本地的图片）。</summary>
    public bool IsBuiltinMode => ModeIndex == 0;

    public bool IsSvgMode => ModeIndex == 1;

    public bool IsPngMode => ModeIndex == 2;

    public bool IsDownloadedMode => AiDownloadVisible && ModeIndex == 3;

    partial void OnModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsBuiltinMode));
        OnPropertyChanged(nameof(IsSvgMode));
        OnPropertyChanged(nameof(IsPngMode));
        OnPropertyChanged(nameof(IsDownloadedMode));
        OnPropertyChanged(nameof(ShowPngFileName));
        OnPropertyChanged(nameof(ShowBuiltinLabel));
        OnPropertyChanged(nameof(ShowDownloadedLabel));
        OnPropertyChanged(nameof(ShowDownloadedEmpty));
        UpdateCanApply();
    }

    [ObservableProperty] private string _svgText = "";

    partial void OnSvgTextChanged(string value)
    {
        // 连续输入 / 粘贴时别每个字符都跑一遍 SVG 解析，静默 260ms 再出预览
        _svgDebounce.Stop();
        _svgDebounce.Start();
        UpdateCanApply();
    }

    /// <summary>SVG 统一颜色（#RRGGBB）；空 = 保留原图颜色。</summary>
    [ObservableProperty] private string _svgColor = "";

    public bool IsOriginalColor => string.IsNullOrWhiteSpace(SvgColor);

    /// <summary>
    /// 色板末尾的「自定义颜色」圆点：选了非常用色就显示这个颜色，
    /// 没选 / 选了常用色则显示一圈彩色渐变，提示这里能打开调色盘。
    /// </summary>
    public IBrush CustomColorBrush
    {
        get
        {
            var hex = ExpandHex(SvgColor);
            if (hex is not null)
            {
                try { return new SolidColorBrush(Color.Parse(hex)); }
                catch { /* 颜色坏了就用渐变兜底 */ }
            }
            return CustomColorGradient;
        }
    }

    /// <summary>当前颜色不是预设里的任何一枚时，自定义圆点才带选中环。</summary>
    public bool IsCustomColorSelected => ExpandHex(SvgColor) is not null
        && !ColorOptions.Any(o => string.Equals(o.Hex, ExpandHex(SvgColor), StringComparison.OrdinalIgnoreCase));

    private static readonly IBrush CustomColorGradient = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#F87171"), 0),
            new GradientStop(Color.Parse("#FCD34D"), 0.3),
            new GradientStop(Color.Parse("#4ADE80"), 0.55),
            new GradientStop(Color.Parse("#7FABFF"), 0.8),
            new GradientStop(Color.Parse("#ED43BD"), 1),
        }
    };

    private static string? ExpandHex(string? raw)
    {
        var hex = CustomIconStore.NormalizeColor(raw);
        if (string.IsNullOrEmpty(hex)) return null;
        return hex.Length == 4
            ? $"#{hex[1]}{hex[1]}{hex[2]}{hex[2]}{hex[3]}{hex[3]}".ToUpperInvariant()
            : hex.ToUpperInvariant();
    }

    public ObservableCollection<IconColorOption> ColorOptions { get; } = new()
    {
        new("#FFFFFF", "白色"),
        new("#D8DEEA", "浅灰"),
        new("#8A93A6", "灰色"),
        new("#7E76E0", "靛紫"),
        new("#7FABFF", "蓝色"),
        new("#4ADE80", "绿色"),
        new("#FCD34D", "琥珀"),
        new("#F87171", "红色"),
        new("#111827", "近黑"),
    };

    partial void OnSvgColorChanged(string value)
    {
        OnPropertyChanged(nameof(IsOriginalColor));
        OnPropertyChanged(nameof(CustomColorBrush));
        OnPropertyChanged(nameof(IsCustomColorSelected));
        UpdateColorSelection();
        _svgDebounce.Stop();
        _svgDebounce.Start();
    }

    [RelayCommand]
    private void SetSvgColor(string? hex) => SvgColor = (hex ?? "").Trim();

    [RelayCommand]
    private void ResetSvgColor() => SvgColor = "";

    private void UpdateColorSelection()
    {
        var current = string.IsNullOrWhiteSpace(SvgColor) ? "" : "#" + SvgColor.Trim().TrimStart('#');
        foreach (var option in ColorOptions)
            option.IsSelected = !string.IsNullOrEmpty(current) &&
                                string.Equals(current, option.Hex, StringComparison.OrdinalIgnoreCase);
    }

    [ObservableProperty] private string _pngFileName = "";

    public bool HasPngFile => !string.IsNullOrEmpty(PngFileName);

    /// <summary>PNG 文件名只在 PNG 页显示，切到内置图库时别把上一次的文件名带过去。</summary>
    public bool ShowPngFileName => IsPngMode && HasPngFile;

    partial void OnPngFileNameChanged(string value)
    {
        OnPropertyChanged(nameof(HasPngFile));
        OnPropertyChanged(nameof(ShowPngFileName));
    }

    [ObservableProperty] private IImage? _cropImage;

    /// <summary>选了图之后裁切框才有内容；PNG 页的裁切框、滚轮与滑杆都跟着它显隐。</summary>
    public bool HasCropImage => CropImage is not null;

    public string PngPickButtonText => HasCropImage ? "换一张图片…" : "选择 PNG 图片…";

    partial void OnCropImageChanged(IImage? value)
    {
        OnPropertyChanged(nameof(HasCropImage));
        OnPropertyChanged(nameof(PngPickButtonText));
    }

    [ObservableProperty] private IImage? _preview;

    public bool HasPreview => Preview is not null;

    partial void OnPreviewChanged(IImage? value) => OnPropertyChanged(nameof(HasPreview));

    // ===== 已下载（小爱管家搜图换图标时下载到本地的图片） =====

    /// <summary>下载到本地图标库的图片，新的在前。</summary>
    public ObservableCollection<DownloadedIconOption> DownloadedIcons { get; } = new();

    public bool HasDownloadedIcons => DownloadedIcons.Count > 0;

    /// <summary>「已下载」页没有内容时的空态提示。</summary>
    public bool ShowDownloadedEmpty => IsDownloadedMode && !HasDownloadedIcons;

    [ObservableProperty] private string _downloadedLabel = "";

    public bool HasDownloadedLabel => DownloadedLabel.Length > 0;

    partial void OnDownloadedLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasDownloadedLabel));
        OnPropertyChanged(nameof(ShowDownloadedLabel));
    }

    public bool ShowDownloadedLabel => IsDownloadedMode && HasDownloadedLabel;

    [RelayCommand]
    private void ShowDownloaded()
    {
        if (!AiDownloadVisible) return;
        ModeIndex = 3;
        ReloadDownloadedIcons();
    }

    private void ReloadDownloadedIcons()
    {
        var items = DownloadedIconStore.LoadAll();
        DownloadedIcons.Clear();
        foreach (var item in items)
            DownloadedIcons.Add(new DownloadedIconOption(item));
        OnPropertyChanged(nameof(HasDownloadedIcons));
        OnPropertyChanged(nameof(ShowDownloadedEmpty));

        // 换图标弹窗开着时又下载了新图，重新进本页仍把之前选中的那枚续上
        if (_selectedDownloaded is not null)
        {
            var match = DownloadedIcons.FirstOrDefault(o =>
                string.Equals(o.Item.FileName, _selectedDownloaded.FileName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                match.IsSelected = true;
                _selectedDownloaded = match.Item;
            }
            else
            {
                ClearDownloadedSelection();
            }
        }
        UpdateCanApply();
    }

    /// <summary>点「已下载」里的一枚格子：更新预览与高亮，应用时按 PNG / SVG 原样写入自定义图标。</summary>
    public void SelectDownloaded(DownloadedIconOption option)
    {
        if (!AiDownloadVisible) return;
        foreach (var item in DownloadedIcons) item.IsSelected = ReferenceEquals(item, option);
        ClearBuiltinSelection();
        _selectedDownloaded = option.Item;
        DownloadedLabel = option.Item.Title;
        Preview = option.Item.Preview;
        Status = "";
        UpdateCanApply();
    }

    private void ClearDownloadedSelection()
    {
        _selectedDownloaded = null;
        DownloadedLabel = "";
        foreach (var item in DownloadedIcons) item.IsSelected = false;
        UpdateCanApply();
    }

    // ===== 内置图库 =====

    /// <summary>米家「更换图标」里的通用设备图标；加载失败时为空，状态行给出原因。</summary>
    public ObservableCollection<BuiltinIconOption> BuiltinIcons { get; } = new();

    public bool HasBuiltinIcons => BuiltinIcons.Count > 0;

    [ObservableProperty] private bool _isBuiltinLoading;

    [ObservableProperty] private string _builtinStatus = "";

    public bool HasBuiltinStatus => !string.IsNullOrEmpty(BuiltinStatus);

    partial void OnBuiltinStatusChanged(string value) => OnPropertyChanged(nameof(HasBuiltinStatus));

    /// <summary>选中内置图标后，预览右侧显示它的米家名称；用户自选图片不显示。</summary>
    [ObservableProperty] private string _builtinLabel = "";

    public bool HasBuiltinLabel => !string.IsNullOrEmpty(BuiltinLabel);

    public bool ShowBuiltinLabel => IsBuiltinMode && HasBuiltinLabel;

    partial void OnBuiltinLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasBuiltinLabel));
        OnPropertyChanged(nameof(ShowBuiltinLabel));
    }

    [ObservableProperty] private string _status = "";

    public bool HasStatus => !string.IsNullOrEmpty(Status);

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    [ObservableProperty] private bool _canApply;

    public Action? CloseRequested { get; set; }

    /// <summary>窗口选完 PNG 后回填：解码原图、切到 PNG 分段，裁切框先居中铺满整个短边。</summary>
    public void SetPngFile(string fileName, byte[] bytes)
    {
        var image = CustomIconStore.PreviewBitmap(bytes, out var error);
        if (image is null)
        {
            Status = error ?? "图片读不出来，换一张 PNG 试试";
            return;
        }

        var crop = IconImageCrop.TryCreate(bytes, out error);
        if (crop is null)
        {
            Status = error ?? "图片读不出来，换一张 PNG 试试";
            return;
        }

        _cropSource?.Dispose();
        _cropSource = crop;
        _pngName = Path.GetFileNameWithoutExtension(fileName) + ".png";
        if (_pngName == ".png") _pngName = "icon.png";
        PngFileName = fileName;
        _cropTimer?.Stop();
        _cropRect = CenteredSquare(crop.Width, crop.Height);
        ClearBuiltinSelection();
        ClearDownloadedSelection();
        CropImage = image;
        Status = "";
        ModeIndex = 2;
        UpdateCanApply();
    }

    /// <summary>
    /// 裁切框里拖动 / 缩放后回传的原图选区（单位是原图像素，正方形）。
    /// 连续拖动时把预览裁切压到约 15 次/秒，避免每一帧都做一次缩放编码。
    /// </summary>
    public void UpdateCrop(Rect rect)
    {
        if (_cropSource is null || rect.Width <= 0 || rect.Height <= 0) return;
        _cropRect = new Rect(rect.X, rect.Y, rect.Width, rect.Width);

        var wait = CropIntervalMs - (Environment.TickCount64 - _lastCropTick);
        if (wait <= 0)
        {
            RefreshCropPreview();
            return;
        }

        _cropTimer ??= CreateCropTimer();
        _cropTimer.Stop();
        _cropTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(10, wait));
        _cropTimer.Start();
    }

    private DispatcherTimer CreateCropTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RefreshCropPreview();
        };
        return timer;
    }

    /// <summary>按当前选区裁一张小图刷新左上角预览。</summary>
    private void RefreshCropPreview()
    {
        if (_cropSource is null) return;
        _lastCropTick = Environment.TickCount64;
        var bytes = _cropSource.CropSquarePng(_cropRect.X, _cropRect.Y, _cropRect.Width,
            CropPreviewSize, out _);
        if (bytes is null) return;
        var preview = CustomIconStore.PreviewBitmap(bytes, out _);
        if (preview is not null) Preview = preview;
    }

    private static Rect CenteredSquare(int width, int height)
    {
        var side = Math.Max(1, Math.Min(width, height));
        return new Rect((width - side) / 2d, (height - side) / 2d, side, side);
    }

    public void Dispose()
    {
        _cropTimer?.Stop();
        _cropTimer = null;
        _cropSource?.Dispose();
        _cropSource = null;
    }

    /// <summary>窗口选完 .svg 文件后回填：直接验证并预览，不等防抖。</summary>
    public void SetSvgFile(string text)
    {
        _svgDebounce.Stop();
        ClearBuiltinSelection();
        ClearDownloadedSelection();
        ModeIndex = 1;
        SvgText = text.Trim();
        _svgDebounce.Stop();
        ValidateSvgPreview();
    }

    [RelayCommand]
    private void ShowBuiltin() => ModeIndex = 0;

    [RelayCommand]
    private void ShowSvg() => ModeIndex = 1;

    [RelayCommand]
    private void ShowPng() => ModeIndex = 2;

    [RelayCommand]
    private void Apply()
    {
        if (IsBuiltinMode)
        {
            if (_selectedBuiltin is null || _builtinBytes is null)
            {
                Status = "先选一个内置图标";
                return;
            }

            if (!CustomIconStore.SetPng(_target.Scope, _target.Key,
                    _builtinName + ".png", _builtinBytes, out var builtinError,
                    _selectedBuiltin.Id.ToString()))
            {
                Status = builtinError ?? "图标保存失败";
                return;
            }
        }
        else if (IsSvgMode)
        {
            if (string.IsNullOrWhiteSpace(SvgText))
            {
                Status = "先粘贴 SVG 代码，或从 .svg 文件导入";
                return;
            }

            if (!CustomIconStore.SetSvg(_target.Scope, _target.Key, SvgText, SvgColor, out var error))
            {
                Status = error ?? "SVG 保存失败";
                return;
            }
        }
        else if (IsDownloadedMode)
        {
            if (_selectedDownloaded is null)
            {
                Status = "先选一张 AI 下载的图片";
                return;
            }

            string? error;
            var ok = _selectedDownloaded.IsSvg
                ? CustomIconStore.SetSvg(_target.Scope, _target.Key, _selectedDownloaded.SvgText ?? "", "", out error)
                : CustomIconStore.SetPng(_target.Scope, _target.Key, _selectedDownloaded.FileName,
                    _selectedDownloaded.PngBytes ?? [], out error);
            if (!ok)
            {
                Status = error ?? "图标保存失败";
                return;
            }
        }
        else
        {
            if (_cropSource is null)
            {
                Status = "先选一张 PNG 图片";
                return;
            }

            _cropTimer?.Stop();
            var cropped = _cropSource.CropSquarePng(_cropRect.X, _cropRect.Y, _cropRect.Width,
                CropFinalSize, out var cropError);
            if (cropped is null)
            {
                Status = cropError ?? "裁切图片失败";
                return;
            }

            if (!CustomIconStore.SetPng(_target.Scope, _target.Key, _pngName, cropped, out var error))
            {
                Status = error ?? "图片保存失败";
                return;
            }
        }

        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Clear()
    {
        if (!CustomIconStore.Clear(_target.Scope, _target.Key))
        {
            Status = "这个对象本来就没有自定义图标";
            return;
        }
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();

    /// <summary>点内置图标格子：更新预览和高亮；应用时把原始 PNG 字节存进自定义图标目录。</summary>
    public void SelectBuiltin(BuiltinIconOption option)
    {
        foreach (var item in BuiltinIcons) item.IsSelected = ReferenceEquals(item, option);
        ClearDownloadedSelection();

        _selectedBuiltin = option.Icon;
        _builtinBytes = option.Icon.Bytes;
        _builtinName = option.Icon.Name;

        Preview = option.Icon.Image;
        BuiltinLabel = LabelFor(option.Icon);
        Status = "";
        UpdateCanApply();
    }

    /// <summary>随包的品类图写「通用图标」，米家图库里的写「米家图标」，用户一眼知道图从哪来。</summary>
    private static string LabelFor(BuiltinIcon icon) =>
        (icon.IsLocal ? "通用图标 · " : "米家图标 · ") + icon.Name;

    /// <summary>改用 SVG / 自选 PNG 时，把内置图标的高亮和待保存数据一起收掉，避免应用时存错来源。</summary>
    private void ClearBuiltinSelection()
    {
        _selectedBuiltin = null;
        _builtinBytes = null;
        _builtinName = "";
        BuiltinLabel = "";
        foreach (var item in BuiltinIcons) item.IsSelected = false;
        UpdateCanApply();
    }

    /// <summary>加载内置图库；首次从米家 CDN 取图，之后读本地缓存，失败项下次打开会重试。</summary>
    private async Task LoadBuiltinIconsAsync()
    {
        IsBuiltinLoading = true;
        BuiltinStatus = "";
        try
        {
            var result = await Task.Run(BuiltinIconCatalog.LoadAsync);
            foreach (var icon in result.Icons)
                BuiltinIcons.Add(new BuiltinIconOption(icon));
            OnPropertyChanged(nameof(HasBuiltinIcons));

            // 重开一个已用内置图标的对象：把原来那一枚继续选中，预览保持原样
            if (!string.IsNullOrEmpty(_existingBuiltinId))
            {
                var current = BuiltinIcons.FirstOrDefault(o =>
                    string.Equals(o.Id.ToString(), _existingBuiltinId, StringComparison.Ordinal));
                if (current is not null)
                {
                    current.IsSelected = true;
                    _selectedBuiltin = current.Icon;
                    _builtinBytes = current.Icon.Bytes;
                    _builtinName = current.Icon.Name;
                    BuiltinLabel = LabelFor(current.Icon);
                }
            }

            if (result.Icons.Count == 0)
                BuiltinStatus = result.Hint ?? "没取到内置图标，检查网络后再打开";
            else if (result.Failed > 0)
                BuiltinStatus = $"有 {result.Failed} 枚图标没加载出来，检查网络后再打开";
        }
        catch (Exception ex)
        {
            BuiltinStatus = "内置图标加载失败：" + ex.Message;
        }
        finally
        {
            IsBuiltinLoading = false;
            UpdateCanApply();
        }
    }

    private void ValidateSvgPreview()
    {
        if (string.IsNullOrWhiteSpace(SvgText))
        {
            Preview = null;
            Status = "";
            UpdateCanApply();
            return;
        }

        var color = CustomIconStore.NormalizeColor(SvgColor);
        if (color is null)
        {
            Preview = null;
            Status = "颜色格式不对，用 #RGB 或 #RRGGBB";
            UpdateCanApply();
            return;
        }

        var image = CustomIconStore.PreviewSvg(SvgText, SvgColor, out var error);
        if (image is null)
        {
            Preview = null;
            Status = error ?? "SVG 解析失败";
        }
        else
        {
            Preview = image;
            Status = "";
        }
        UpdateCanApply();
    }

    private void UpdateCanApply()
    {
        CanApply = ModeIndex switch
        {
            0 => _selectedBuiltin is not null && _builtinBytes is { Length: > 0 },
            1 => !string.IsNullOrWhiteSpace(SvgText) && CustomIconStore.NormalizeColor(SvgColor) is not null,
3 => _selectedDownloaded is not null &&
                 (_selectedDownloaded.IsSvg || _selectedDownloaded.PngBytes is { Length: > 0 }),
            _ => _cropSource is not null,
        };
    }
}

/// <summary>内置图库里的一枚格子：包住图标数据，只额外带一个选中态给界面描边。</summary>
public partial class BuiltinIconOption : ObservableObject
{
    public BuiltinIconOption(BuiltinIcon icon) => Icon = icon;

    public BuiltinIcon Icon { get; }

    public uint Id => Icon.Id;

    public string Name => Icon.Name;

    public IImage Image => Icon.Image;

    public string ToolTip => Icon.Name;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>「已下载」页里的一枚格子：包住下载记录，额外带选中态给界面描边。</summary>
public partial class DownloadedIconOption : ObservableObject
{
    public DownloadedIconOption(DownloadedIconItem item) => Item = item;

    public DownloadedIconItem Item { get; }

    public string Title => Item.Title;

    public IImage? Image => Item.Preview;

    public string ToolTip => Item.Title;

    [ObservableProperty] private bool _isSelected;
}

/// <summary>弹窗里的一枚预设色块。</summary>
public partial class IconColorOption : ObservableObject
{
    public IconColorOption(string hex, string label)
    {
        Hex = hex;
        Label = label;
        Brush = new SolidColorBrush(Color.Parse(hex));
    }

    public string Hex { get; }

    public string Label { get; }

    public IBrush Brush { get; }

    [ObservableProperty] private bool _isSelected;
}
