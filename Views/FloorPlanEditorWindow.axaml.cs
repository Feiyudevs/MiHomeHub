// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Platform.Storage;
using MiHomeHub.Controls;
using MiHomeHub.FloorPlan;
using HA = Avalonia.Layout.HorizontalAlignment;
using VA = Avalonia.Layout.VerticalAlignment;
using MiHomeHub.Services;
using SkiaSharp;

namespace MiHomeHub.Views;

/// <summary>
/// 户型编辑器：2D 俯视画布，支持导入底图描图、画房间 / 墙体、
/// 放家具与设备点位，保存为 JSON 并一键推给 2.5D 总览。
/// 坐标单位米；家具记录左上角，设备记录中心点（与场景模型一致）。
/// </summary>
public partial class FloorPlanEditorWindow : CustomWindow
{
    private FloorPlanDocument _doc;
    private string? _filePath;
    private Action<FloorPlanScene>? _onApply;
    private static WeakReference<FloorPlanEditorWindow>? _shared;
    private string _tool = "select";

    // ---------- 视图（逻辑像素） ----------
    private double _scale = 60;            // 像素 / 米
    private Point _pan = new(60, 60);      // 世界原点(0,0) 的像素位置
    private double _renderScale = 1;
    private bool _showGrid = true;
    private bool _fitted;

    // ---------- 拖拽状态 ----------
    private enum DragMode { None, Pan, DrawRoom, DrawWall, MoveItem }
    private DragMode _drag = DragMode.None;
    private Point _lastPixel;
    private Point? _pointerMeters;   // 放置类工具的鼠标位置（画幽灵预览）
    private Point _drawFrom;
    private Point _drawTo;
    private (string Type, int Index)? _selection;
    private (string Type, int Index, Point Start, double[] Orig)? _moving;
    private bool _movePushed;

    // ---------- 底图 ----------
    private SKBitmap? _baseBitmap;

    // ---------- 历史 ----------
    private readonly List<string> _undoStack = new();
    private readonly List<string> _redoStack = new();
    private string? _propsBaseline;
    private bool _propsDirty;

    private static readonly SKTypeface TextFace = LoadFace();

    private static readonly (string Label, FurnitureKind Kind)[] FurnitureItems =
    {
        ("床", FurnitureKind.Bed),
        ("床头柜", FurnitureKind.Nightstand),
        ("斗柜", FurnitureKind.Dresser),
        ("沙发", FurnitureKind.Sofa),
        ("茶几", FurnitureKind.CoffeeTable),
        ("电视柜", FurnitureKind.TvCabinet),
        ("电视", FurnitureKind.Tv),
        ("地毯", FurnitureKind.Rug),
        ("餐桌", FurnitureKind.DiningTable),
        ("餐凳", FurnitureKind.Stool),
        ("椅子", FurnitureKind.Chair),
        ("橱柜", FurnitureKind.KitchenCounter),
        ("冰箱", FurnitureKind.Fridge),
        ("马桶", FurnitureKind.Toilet),
        ("洗手台", FurnitureKind.Vanity),
        ("镜面", FurnitureKind.Mirror),
        ("淋浴盘", FurnitureKind.Shower),
        ("洗衣机", FurnitureKind.WashingMachine),
        ("书桌", FurnitureKind.Desk),
        ("显示器", FurnitureKind.Monitor),
        ("书架", FurnitureKind.Bookshelf),
        ("落地灯", FurnitureKind.FloorLamp),
        ("台灯", FurnitureKind.TableLamp),
        ("吊灯", FurnitureKind.PendantLamp),
        ("挂机空调", FurnitureKind.AirConditioner),
        ("置物架", FurnitureKind.Shelf),
        ("挂画", FurnitureKind.WallArt),
        ("窗帘", FurnitureKind.Curtain)
    };

    private static readonly (string Label, DeviceIconKind Kind)[] DeviceItems =
    {
        ("灯", DeviceIconKind.Light),
        ("空调", DeviceIconKind.Ac),
        ("窗帘机", DeviceIconKind.Curtain),
        ("摄像头", DeviceIconKind.Camera),
        ("浴霸", DeviceIconKind.BathHeater)
    };

    private static readonly (string Label, double W, double D, double H)[] FurnitureDefaults =
    {
        ("床", 1.5, 2.0, 0.55), ("床头柜", 0.4, 0.4, 0.5), ("斗柜", 0.5, 1.0, 0.8),
        ("沙发", 1.8, 0.85, 0.78), ("茶几", 0.95, 0.55, 0.38), ("电视柜", 1.45, 0.35, 0.45),
        ("电视", 1.1, 0.05, 0.62), ("地毯", 2.3, 1.75, 0.01), ("餐桌", 1.0, 0.7, 0.74),
        ("餐凳", 0.38, 0.38, 0.45), ("椅子", 0.42, 0.42, 0.48), ("橱柜", 1.75, 0.55, 0.9),
        ("冰箱", 0.5, 0.6, 1.75), ("马桶", 0.42, 0.62, 0.72), ("洗手台", 0.6, 0.5, 0.82),
        ("镜面", 0.5, 0.05, 0.9), ("淋浴盘", 0.85, 0.9, 0.06), ("洗衣机", 0.5, 0.55, 0.85),
        ("书桌", 0.85, 0.55, 0.74), ("显示器", 0.5, 0.05, 0.38), ("书架", 0.32, 1.1, 2.1),
        ("落地灯", 0.3, 0.3, 1.55), ("台灯", 0.16, 0.16, 0.3), ("吊灯", 0.36, 0.36, 0.18),
        ("挂机空调", 0.8, 0.18, 0.28), ("置物架", 1.5, 0.22, 0.04), ("挂画", 0.9, 0.04, 0.6),
        ("窗帘", 0.18, 0.06, 2.15)
    };

    private static readonly string[] FloorColors =
    {
        "#C9CED4", "#BFC5CC", "#D6D0C4", "#AAB7BD", "#8FA3B8", "#9AA8B5"
    };

    public FloorPlanEditorWindow(Action<FloorPlanScene>? onApply)
    {
        InitializeComponent();
        _onApply = onApply;
        _doc = FloorPlanDocument.LoadDefault();

        BuildTypeGrids();
        RefreshPlans();
        BaseOpacitySlider.ValueChanged += (_, _) => OnBaseOpacityChanged();
        GridCheck.Checked += (_, _) => { _showGrid = true; RenderCanvas(); };
        GridCheck.Unchecked += (_, _) => { _showGrid = false; RenderCanvas(); };

        SelectTool("select");
        LoadBaseBitmap();
        UpdateStatus();

        // 首帧必须主动出图：Image 没有 Source 时既看不见内容，也接不到点击（用户反馈「点画家具没反应」）
        Opened += (_, _) => FitIfNeeded(force: true);
        CanvasHost.SizeChanged += (_, _) => FitIfNeeded();
        ActualThemeVariantChanged += (_, _) => { RenderCanvas(); BuildTypeGrids(); };
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
    }

    private void OnMinPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        WindowState = Avalonia.Controls.WindowState.Minimized;
    }

    private void OnClosePressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    /// <summary>打开编辑器；onApply 在点「2.5D 预览」时收到最新场景。</summary>
    public static void ShowEditor(Window? owner, Action<FloorPlanScene>? onApply = null)
    {
        // 复用已开的编辑器：再次点「编辑户型」只把它还原到前台，不另开一扇可能藏在后面的窗口
        FloorPlanEditorWindow? existing = null;
        _shared?.TryGetTarget(out existing);
        if (existing is not null)
        {
            if (onApply is not null) existing._onApply = onApply;
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Show();
            existing.Activate();
            return;
        }

        var win = new FloorPlanEditorWindow(onApply);
        _shared = new WeakReference<FloorPlanEditorWindow>(win);
        win.Closed += (_, _) => _shared = null;
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    // ================= 左侧面板 =================

    private FurnitureKind _furnitureKind = FurnitureKind.Bed;
    private DeviceIconKind _deviceIcon = DeviceIconKind.Light;
    private bool _doorMain = true;

    private FurnitureKind CurrentFurnitureKind => _furnitureKind;
    private DeviceIconKind CurrentDeviceKind => _deviceIcon;

    /// <summary>左栏图形化类型网格：每个格子 = 图标 + 名称，选中的高亮。</summary>
    private void BuildTypeGrids()
    {
        FurnitureGrid.Children.Clear();
        foreach (var (label, kind) in FurnitureItems)
        {
            FurnitureGrid.Children.Add(CreateTile(
                PlanIconRenderer.CreateFurniture(kind.ToString(), 44, IsLightTheme), label,
                kind == _furnitureKind,
                () =>
                {
                    _furnitureKind = kind;
                    BuildTypeGrids();
                    SelectTool("furniture");
                }));
        }

        DeviceGrid.Children.Clear();
        foreach (var (label, kind) in DeviceItems)
        {
            DeviceGrid.Children.Add(CreateTile(
                PlanIconRenderer.CreateDevice(kind.ToString(), 44, IsLightTheme), label,
                kind == _deviceIcon,
                () =>
                {
                    _deviceIcon = kind;
                    BuildTypeGrids();
                    SelectTool("device");
                }));
        }
    }

    private Border CreateTile(SKBitmap bitmap, string label, bool selected, Action onClick)
    {
        var image = new Image
        {
            Source = ToAvaloniaBitmap(bitmap),
            Width = 36,
            Height = 36,
            Stretch = Stretch.Uniform
        };
        var text = new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 58
        };

        var stack = new StackPanel { Spacing = 1, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        stack.Children.Add(image);
        stack.Children.Add(text);

        var tile = new Border { Classes = { "Tile" }, Child = stack };
        if (selected) tile.Classes.Add("on");
        tile.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        ToolTip.SetTip(tile, label);
        return tile;
    }

    private static Bitmap ToAvaloniaBitmap(SKBitmap bitmap)
    {
        using var stream = new MemoryStream();
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
        {
            data?.SaveTo(stream);
        }
        stream.Position = 0;
        return new Bitmap(stream);
    }

    private bool IsLightTheme => Application.Current?.ActualThemeVariant == ThemeVariant.Light;

    private void OnToolSelect(object? s, PointerPressedEventArgs e) => SelectTool("select");
    private void OnToolRoom(object? s, PointerPressedEventArgs e) => SelectTool("room");
    private void OnToolWall(object? s, PointerPressedEventArgs e) => SelectTool("wall");
    private void OnToolFurniture(object? s, PointerPressedEventArgs e) => SelectTool("furniture");
    private void OnToolDevice(object? s, PointerPressedEventArgs e) => SelectTool("device");
    private void OnToolErase(object? s, PointerPressedEventArgs e) => SelectTool("erase");
    private void OnToolDoor(object? s, PointerPressedEventArgs e) => SelectTool("door");

    private void OnDoorMain(object? s, PointerPressedEventArgs e)
    {
        _doorMain = true;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void OnDoorInner(object? s, PointerPressedEventArgs e)
    {
        _doorMain = false;
        UpdateDoorButtons();
        SelectTool("door");
    }

    private void UpdateDoorButtons()
    {
        SetToolOn(DoorMain, _doorMain);
        SetToolOn(DoorInner, !_doorMain);
    }

    private void SelectTool(string tool)
    {
        _tool = tool;
        SetToolOn(ToolSelect, tool == "select");
        SetToolOn(ToolRoom, tool == "room");
        SetToolOn(ToolWall, tool == "wall");
        SetToolOn(ToolFurniture, tool == "furniture");
        SetToolOn(ToolDevice, tool == "device");
        SetToolOn(ToolDoor, tool == "door");
        SetToolOn(ToolErase, tool == "erase");
        DoorKindPanel.IsVisible = tool == "door";
        CanvasHost.Cursor = tool is "furniture" or "device" or "door"
            ? new Cursor(StandardCursorType.Cross)
            : Cursor.Default;
        UpdateStatus();
    }

    private static void SetToolOn(Border btn, bool on)
    {
        if (on) btn.Classes.Add("on");
        else btn.Classes.Remove("on");
    }

    // ================= 文件操作 =================

    /// <summary>保存：已有方案就地覆盖；没命名过就先起名字存成方案。保存后立刻推给 2.5D 并刷新方案列表。</summary>
    private async void OnSave(object? s, PointerPressedEventArgs e)
    {
        if (_filePath is null)
        {
            await SaveAsNewPlanAsync();
            return;
        }
        await SaveToAsync(_filePath);
    }

    private async void OnSaveAs(object? s, PointerPressedEventArgs e)
    {
        await SaveAsNewPlanAsync();
    }

    private async System.Threading.Tasks.Task SaveAsNewPlanAsync()
    {
        var name = await PromptAsync("保存为新方案", "方案名称", string.IsNullOrWhiteSpace(_doc.Name) ? "新户型" : _doc.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            _doc.Name = name;
            _filePath = _doc.SaveAsPlan(name);
            RefreshPlans();
            PushToPreview();
            UpdateStatus($"已保存方案：{name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"保存失败：{ex.Message}");
        }
    }

    /// <summary>单个输入框的小弹窗。</summary>
    private async System.Threading.Tasks.Task<string?> PromptAsync(string title, string label, string initial)
    {
        var tcs = new System.Threading.Tasks.TaskCompletionSource<string?>();
        var dlg = new Window
        {
            Title = title,
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        var box = new TextBox { Text = initial, Watermark = label };
        var ok = new Button { Content = "确定", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        dlg.Content = panel;

        ok.Click += (_, _) => { tcs.TrySetResult(box.Text); dlg.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(null); dlg.Close(); };
        box.KeyDown += (_, ev) =>
        {
            if (ev.Key == Key.Enter) { tcs.TrySetResult(box.Text); dlg.Close(); }
        };
        dlg.Closed += (_, _) => tcs.TrySetResult(null);
        await dlg.ShowDialog(this);
        return await tcs.Task;
    }

    /// <summary>我的方案列表：点一行就切换过去。</summary>
    private void RefreshPlans()
    {
        PlanList.Children.Clear();
        var plans = FloorPlanDocument.ListPlans();
        if (plans.Count == 0)
        {
            PlanList.Children.Add(new TextBlock
            {
                Text = "还没有保存过方案",
                FontSize = 11.5,
                Foreground = BrushOf("Text3Brush", "#646C7E"),
                Margin = new Thickness(2, 2, 0, 2)
            });
            return;
        }

        foreach (var (name, path) in plans)
        {
            var isCurrent = string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase);
            var label = new TextBlock
            {
                Text = name,
                FontSize = 12.5,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Foreground = BrushOf(isCurrent ? "AccentBrush" : "TextBrush", isCurrent ? "#83F0FF" : "#EEF1F6"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var row = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 0, 8, 0),
                Background = BrushOf(isCurrent ? "AccentSoftBrush" : "FieldBgBrush", "#00000000"),
                BorderBrush = BrushOf(isCurrent ? "AccentBrush" : "LineBrush", "#12FFFFFF"),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            row.Child = label;
            row.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                LoadPlan(path);
            };
            PlanList.Children.Add(row);
        }
    }

    private void LoadPlan(string path)
    {
        try
        {
            PushHistory();
            _doc = FloorPlanDocument.Load(path);
            _filePath = path;
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RefreshPlans();
            PushToPreview();
            UpdateStatus($"已切换到方案：{_doc.Name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开方案失败：{ex.Message}");
        }
    }

    /// <summary>保存/切换后立刻让 2.5D 总览生效。</summary>
    private void PushToPreview()
    {
        try
        {
            _onApply?.Invoke(_doc.ToScene());
        }
        catch { }
    }

    private async System.Threading.Tasks.Task SaveToAsync(string path)
    {
        try
        {
            _doc.Save(path);
            _filePath = path;
            RefreshPlans();
            PushToPreview();   // 点保存即生效：写盘后立刻同步 2.5D
            UpdateStatus($"已保存：{_doc.Name}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"保存失败：{ex.Message}");
        }
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private async void OnOpenFile(object? s, PointerPressedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "打开户型文件",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("户型 JSON") { Patterns = ["*.json"] }]
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            PushHistory();
            _doc = FloorPlanDocument.Load(path);
            _filePath = path;
            ClearSelection();
            LoadBaseBitmap();
            FitIfNeeded(force: true);
            RenderCanvas();
            UpdateStatus($"已打开：{path}");
        }
        catch (Exception ex)
        {
            UpdateStatus($"打开失败：{ex.Message}");
        }
    }

    private void OnNewBlank(object? s, PointerPressedEventArgs e)
    {
        PushHistory();
        _doc = FloorPlanDocument.CreateBlank();
        _doc.Name = "未命名户型";
        _filePath = null;
        RefreshPlans();
        ClearSelection();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        BaseOpacitySlider.Value = 0.45;
        FitIfNeeded(force: true);
        RenderCanvas();
        UpdateStatus("已新建空白户型");
    }

    // ================= 底图 =================

    private async void OnImportBaseImage(object? s, PointerPressedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择描图底图",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp"] }
            ]
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var bmp = SKBitmap.Decode(path);
            if (bmp is null)
            {
                UpdateStatus("底图解析失败");
                return;
            }
            PushHistory();
            _baseBitmap?.Dispose();
            _baseBitmap = bmp;
            _doc.BaseImage = path;
            _doc.BaseImageScale = _doc.Width / Math.Max(1, bmp.Width);
            _doc.BaseImageOffsetX = 0;
            _doc.BaseImageOffsetY = 0;
            BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
            RenderCanvas();
            UpdateStatus("底图已导入，可调整透明度与户型尺寸对齐");
        }
        catch (Exception ex)
        {
            UpdateStatus($"导入失败：{ex.Message}");
        }
    }

    private void LoadBaseBitmap()
    {
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        var path = _doc.BaseImage;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (!Path.IsPathRooted(path))
            {
                var alt = Path.Combine(AppPaths.Dir, path);
                if (File.Exists(alt)) path = alt;
            }
            if (File.Exists(path)) _baseBitmap = SKBitmap.Decode(path);
        }
        catch { }
        BaseOpacitySlider.Value = Math.Clamp(_doc.BaseImageOpacity, 0.1, 1);
    }

    private void OnBaseOpacityChanged()
    {
        _doc.BaseImageOpacity = BaseOpacitySlider.Value;
        BaseOpacityLabel.Text = $"底图透明度 {(int)(_doc.BaseImageOpacity * 100)}%";
        RenderCanvas();
    }

    private void OnClearBaseImage(object? s, PointerPressedEventArgs e)
    {
        if (_doc.BaseImage is null && _baseBitmap is null) return;
        PushHistory();
        _baseBitmap?.Dispose();
        _baseBitmap = null;
        _doc.BaseImage = null;
        RenderCanvas();
        UpdateStatus("底图已清除");
    }

    // ================= 户型设置 =================

    private void OnSceneSettings(object? s, PointerPressedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "户型设置",
            Width = 320,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Padding = new Thickness(16)
        };
        var name = new TextBox { Text = _doc.Name, Watermark = "户型名称" };
        var subtitle = new TextBox { Text = _doc.Subtitle, Watermark = "副标题（面积等）" };
        var w = Num(_doc.Width, 1, 200, 0.5, "0.0");
        var d = Num(_doc.Depth, 1, 200, 0.5, "0.0");
        var ok = new Button { Content = "确定", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HA.Right };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "名称", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(name);
        panel.Children.Add(new TextBlock { Text = "副标题", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(subtitle);
        panel.Children.Add(new TextBlock { Text = "宽度（米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(w);
        panel.Children.Add(new TextBlock { Text = "深度（米）", Foreground = BrushOf("Text2Brush","#99A1B3") });
        panel.Children.Add(d);
        panel.Children.Add(ok);
        dlg.Content = panel;
        ok.Click += (_, _) =>
        {
            PushHistory();
            _doc.Name = name.Text ?? "";
            _doc.Subtitle = subtitle.Text ?? "";
            _doc.Width = (double)(w.Value ?? (decimal)_doc.Width);
            _doc.Depth = (double)(d.Value ?? (decimal)_doc.Depth);
            FitIfNeeded(force: true);
            RenderCanvas();
            dlg.Close();
        };
        dlg.Show(this);
    }

    // ================= 撤销 / 重做 =================

    private void OnUndo(object? s, PointerPressedEventArgs e) => Undo();
    private void OnRedo(object? s, PointerPressedEventArgs e) => Redo();

    private void PushHistory()
    {
        _undoStack.Add(_doc.ToJson());
        if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
        _redoStack.Clear();
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        _redoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_undoStack[^1]);
        _undoStack.RemoveAt(_undoStack.Count - 1);
        ClearSelection();
        LoadBaseBitmap();
        RenderCanvas();
        UpdateStatus("已撤销");
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        _undoStack.Add(_doc.ToJson());
        _doc = FloorPlanDocument.FromJson(_redoStack[^1]);
        _redoStack.RemoveAt(_redoStack.Count - 1);
        ClearSelection();
        LoadBaseBitmap();
        RenderCanvas();
        UpdateStatus("已重做");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Z or Key.Y && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.Z) Undo();
            else Redo();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && _selection is { } sel)
        {
            PushHistory();
            DeleteItem(sel);
            ClearSelection();
            RenderCanvas();
            UpdateStatus("已删除");
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    // ================= 视图与坐标 =================

    private Point PixelToMeters(Point p) => new((p.X - _pan.X) / _scale, (p.Y - _pan.Y) / _scale);

    private static double Snap(double v) => Math.Round(v * 10) / 10;

    /// <summary>画墙时把点吸到已有墙线（同一槽线）与墙体端点上，方便拼成整体。</summary>
    private Point SnapWallPoint(Point m)
    {
        const double tol = 0.3;
        double x = Snap(m.X), y = Snap(m.Y);
        double bestX = tol, bestY = tol;

        foreach (var w in _doc.Walls)
        {
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            if (w.AlongX)
            {
                if (x >= lo - tol && x <= hi + tol && Math.Abs(y - w.At) < bestY)
                {
                    bestY = Math.Abs(y - w.At);
                    y = w.At;
                }
                if (Math.Abs(x - lo) < bestX) { bestX = Math.Abs(x - lo); x = lo; }
                if (Math.Abs(x - hi) < bestX) { bestX = Math.Abs(x - hi); x = hi; }
            }
            else
            {
                if (y >= lo - tol && y <= hi + tol && Math.Abs(x - w.At) < bestX)
                {
                    bestX = Math.Abs(x - w.At);
                    x = w.At;
                }
                if (Math.Abs(y - lo) < bestY) { bestY = Math.Abs(y - lo); y = lo; }
                if (Math.Abs(y - hi) < bestY) { bestY = Math.Abs(y - hi); y = hi; }
            }
        }
        return new Point(x, y);
    }

    /// <summary>把同一槽线上相接或重叠的墙体并成一段，门洞随之汇总。</summary>
    private int MergeWalls()
    {
        var merged = 0;
        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = 0; i < _doc.Walls.Count && !changed; i++)
            {
                for (var j = i + 1; j < _doc.Walls.Count; j++)
                {
                    var a = _doc.Walls[i];
                    var b = _doc.Walls[j];
                    if (a.AlongX != b.AlongX) continue;
                    if (Math.Abs(a.At - b.At) > 0.03) continue;

                    var alo = Math.Min(a.From, a.To);
                    var ahi = Math.Max(a.From, a.To);
                    var blo = Math.Min(b.From, b.To);
                    var bhi = Math.Max(b.From, b.To);
                    if (bhi < alo - 0.1 || blo > ahi + 0.1) continue;

                    a.From = Math.Min(alo, blo);
                    a.To = Math.Max(ahi, bhi);
                    a.At = Math.Round((a.At + b.At) / 2, 3);
                    a.Thickness = Math.Max(a.Thickness, b.Thickness);
                    a.Height = Math.Max(a.Height, b.Height);
                    foreach (var op in b.Openings)
                    {
                        if (!a.Openings.Any(o => Math.Abs(o.From - op.From) < 0.02 && Math.Abs(o.To - op.To) < 0.02))
                            a.Openings.Add(op);
                    }
                    a.Openings = a.Openings.OrderBy(o => o.From).ToList();
                    _doc.Walls.RemoveAt(j);
                    merged++;
                    changed = true;
                    break;
                }
            }
        }
        return merged;
    }

    private (double X0, double Y0, double X1, double Y1) ContentBounds()
    {
        double x0 = _doc.MinX, y0 = _doc.MinY, x1 = _doc.MinX + _doc.Width, y1 = _doc.MinY + _doc.Depth;
        var any = false;
        void Ext(double x, double y)
        {
            if (!any) { x0 = x; y0 = y; x1 = x; y1 = y; any = true; }
            else { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        }
        foreach (var r in _doc.Rooms)
            foreach (var p in r.Polygon) Ext(p.X, p.Y);
        foreach (var w in _doc.Walls)
        {
            if (w.AlongX) { Ext(w.From, w.At); Ext(w.To, w.At); }
            else { Ext(w.At, w.From); Ext(w.At, w.To); }
        }
        foreach (var f in _doc.Furniture) { Ext(f.X, f.Y); Ext(f.X + f.W, f.Y + f.D); }
        foreach (var dv in _doc.Devices) { Ext(dv.X - 1, dv.Y - 1); Ext(dv.X + 1, dv.Y + 1); }
        // 始终并入户型声明边界
        Ext(_doc.MinX, _doc.MinY);
        Ext(_doc.MinX + _doc.Width, _doc.MinY + _doc.Depth);
        return (x0, y0, x1, y1);
    }

    private void FitIfNeeded(bool force = false)
    {
        if (!force && _fitted) return;
        var b = CanvasHost.Bounds;
        if (b.Width < 10 || b.Height < 10) return;
        var (x0, y0, x1, y1) = ContentBounds();
        var pad = 1.2;
        var w = Math.Max(1, x1 - x0) + pad * 2;
        var h = Math.Max(1, y1 - y0) + pad * 2;
        _scale = Math.Clamp(Math.Min(b.Width / w, b.Height / h), 15, 220);
        _pan = new Point(
            (b.Width - w * _scale) / 2 - (x0 - pad) * _scale,
            (b.Height - h * _scale) / 2 - (y0 - pad) * _scale);
        _fitted = true;
        RenderCanvas();
    }

    // ================= 画布渲染 =================

    // ---------- 主题刷子（属性面板跟随明暗主题） ----------

    private IBrush BrushOf(string key, string fallback)
    {
        if (this.TryFindResource(key, out var local) && local is IBrush lb) return lb;
        if (Application.Current is { } app && app.TryFindResource(key, out var global) && global is IBrush gb) return gb;
        return new SolidColorBrush(Color.Parse(fallback));
    }
    // ---------- 画布配色：跟随应用明暗主题 ----------

    private sealed record CanvasPalette(
        SKColor Background,
        SKColor GridMinor,
        SKColor GridMajor,
        SKColor GridAxis,
        SKColor Boundary,
        SKColor RoomStroke,
        SKColor WallGlass,
        SKColor WallGlassLine,
        SKColor WallSolid,
        SKColor WallSolidLine,
        SKColor FurnFill,
        SKColor FurnStroke,
        SKColor FurnLabel,
        SKColor DeviceOff,
        SKColor DeviceOn,
        SKColor DeviceLine,
        SKColor DeviceLabel,
        SKColor RoomLabel,
        SKColor Selection,
        SKColor Preview);

    private static readonly CanvasPalette DarkPalette = new(
        new SKColor(0x0C, 0x10, 0x16),
        new SKColor(0x2C, 0x38, 0x4A),
        new SKColor(0x44, 0x54, 0x6A),
        new SKColor(0x6A, 0x82, 0xA0),
        new SKColor(0x3A, 0x4C, 0x60),
        new SKColor(0xFF, 0xFF, 0xFF, 0x55),
        new SKColor(0xA8, 0xC6, 0xE0, 0x66),
        new SKColor(0xFF, 0xFF, 0xFF, 0x44),
        new SKColor(0x4E, 0x5B, 0x68, 0xE0),
        new SKColor(0x20, 0x28, 0x33),
        new SKColor(0xB9, 0xC2, 0xCC, 0x8C),
        new SKColor(0xE6, 0xEE, 0xF6, 0x66),
        new SKColor(0x10, 0x18, 0x24, 0x99),
        new SKColor(0x5A, 0x7A, 0x9C, 0xD8),
        new SKColor(0xFF, 0xC4, 0x6B, 0xE0),
        new SKColor(0xFF, 0xFF, 0xFF, 0x88),
        new SKColor(0x10, 0x18, 0x24),      // 设备字形：深字压在浅底上
        new SKColor(0xC8, 0xEA, 0xF0, 0xFA),
        new SKColor(0x66, 0xB3, 0xFF),
        new SKColor(0x66, 0xB3, 0xFF, 0xB4));

    private static readonly CanvasPalette LightPalette = new(
        new SKColor(0xF4, 0xF7, 0xFB),
        new SKColor(0xE2, 0xE8, 0xF0),
        new SKColor(0xD3, 0xDC, 0xE7),
        new SKColor(0xB4, 0xC2, 0xD2),
        new SKColor(0xC2, 0xCB, 0xD8),
        new SKColor(0x1A, 0x24, 0x33, 0x33),
        new SKColor(0x7C, 0x9C, 0xBE, 0x7A),
        new SKColor(0x0F, 0x17, 0x2A, 0x2E),
        new SKColor(0x93, 0x9E, 0xAC, 0xE0),
        new SKColor(0x6E, 0x7A, 0x8A),
        new SKColor(0xFF, 0xFF, 0xFF, 0xF0),
        new SKColor(0x50, 0x5E, 0x70, 0x40),
        new SKColor(0x33, 0x3D, 0x4B, 0xCC),
        new SKColor(0x74, 0x88, 0xA4, 0xE0),
        new SKColor(0xE0, 0x98, 0x44, 0xFF),
        new SKColor(0xFF, 0xFF, 0xFF, 0xEE),
        new SKColor(0x1A, 0x24, 0x33),
        new SKColor(0x1E, 0x2A, 0x38, 0xE6),
        new SKColor(0x3D, 0x82, 0xE0),
        new SKColor(0x3D, 0x82, 0xE0, 0xB4));

    private CanvasPalette Palette =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light ? LightPalette : DarkPalette;

    // ---------- 画布渲染 ----------

    private void RenderCanvas()
    {
        try { RenderCanvasCore(); }
        catch (Exception ex) { EditorLog($"RenderCanvas 失败：{ex}"); }
    }

    private static void EditorLog(string msg)
    {
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Feiyu", "MiHomeHub");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "editor-debug.log"), $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private void RenderCanvasCore()
    {
        var bounds = CanvasHost.Bounds;
        if (bounds.Width < 10 || bounds.Height < 10) return;
        _renderScale = VisualRoot?.RenderScaling ?? 1;
        var pw = Math.Clamp((int)(bounds.Width * _renderScale), 16, 2600);
        var ph = Math.Clamp((int)(bounds.Height * _renderScale), 16, 2600);

        using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return;
        var canvas = surface.Canvas;
        var pal = Palette;
        canvas.Clear(pal.Background);

        float S = (float)_scale;
        float PX(float meters) => (float)((_pan.X + meters * _scale) * _renderScale);
        float PY(float meters) => (float)((_pan.Y + meters * _scale) * _renderScale);
        float SL(float meters) => meters * S * (float)_renderScale;

        DrawBaseImage(canvas, PX, PY, SL);
        if (_showGrid) DrawGrid(canvas, PX, PY, SL, pal);

        // 户型声明边界（虚线）
        using var dashPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f,
            Color = pal.Boundary,
            PathEffect = SKPathEffect.CreateDash([6, 5], 0)
        };
        canvas.DrawRect(PX((float)_doc.MinX), PY((float)_doc.MinY),
            SL((float)_doc.Width), SL((float)_doc.Depth), dashPaint);

        // ---------- 房间 ----------
        foreach (var room in _doc.Rooms)
        {
            if (room.Polygon.Count < 3) continue;
            var fill = FloorPlanDocument.HexToColor(room.FloorColor) ?? new SKColor(0xC9, 0xCE, 0xD4);
            using var path = new SKPath();
            path.MoveTo(PX((float)room.Polygon[0].X), PY((float)room.Polygon[0].Y));
            for (var i = 1; i < room.Polygon.Count; i++)
                path.LineTo(PX((float)room.Polygon[i].X), PY((float)room.Polygon[i].Y));
            path.Close();

            using (var fillPaint = new SKPaint { Color = fill.WithAlpha(190) })
                canvas.DrawPath(path, fillPaint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                Color = pal.RoomStroke
            })
                canvas.DrawPath(path, stroke);

            var cx = room.Polygon.Average(p => p.X);
            var cy = room.Polygon.Average(p => p.Y);
            DrawLabel(canvas, room.Name, PX((float)cx), PY((float)cy), 15, pal.RoomLabel);
        }

        // ---------- 墙体（带门洞：开口处断开并画门弧） ----------
        Func<double, float> wpx = m => PX((float)m);
        Func<double, float> wpy = m => PY((float)m);
        Func<double, float> wsl = m => SL((float)m);
        foreach (var wall in _doc.Walls)
            DrawWall(canvas, wall, pal, wpx, wpy, wsl);

        // ---------- 家具 ----------
        foreach (var f in _doc.Furniture)
        {
            var x = PX((float)f.X);
            var y = PY((float)f.Y);
            var w = Math.Max(2, SL((float)f.W));
            var h = Math.Max(2, SL((float)f.D));
            var radius = Math.Min(Math.Min(w, h) * 0.24f, 14 * (float)_renderScale);
            using (var paint = new SKPaint { Color = pal.FurnFill })
                canvas.DrawRoundRect(x, y, w, h, radius, radius, paint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                Color = pal.FurnStroke
            })
                canvas.DrawRoundRect(x, y, w, h, radius, radius, stroke);
            DrawLabel(canvas, KindShortName(f.Kind), x + w / 2, y + h / 2, 11, pal.FurnLabel);
        }

        // ---------- 设备 ----------
        foreach (var dv in _doc.Devices)
        {
            var cx = PX((float)dv.X);
            var cy = PY((float)dv.Y);
            var r = Math.Max(5, SL(0.22f));
            using (var paint = new SKPaint { Color = dv.IsOn ? pal.DeviceOn : pal.DeviceOff })
                canvas.DrawCircle(cx, cy, r, paint);
            using (var stroke = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.4f,
                Color = pal.DeviceLine
            })
                canvas.DrawCircle(cx, cy, r, stroke);
            DrawLabel(canvas, DeviceGlyph(dv.Icon), cx, cy, 10, pal.DeviceLabel);
        }

        // ---------- 选中高亮 ----------
        if (_selection is { } sel)
        {
            var (rx, ry, rw, rh) = SelectionRect(sel);
            if (rw > 0 && rh > 0)
            {
                using var selPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 2,
                    Color = pal.Selection
                };
                canvas.DrawRect(rx, ry, rw, rh, selPaint);
                foreach (var (hx, hy) in new[]
                         {
                             (rx, ry), (rx + rw, ry), (rx, ry + rh), (rx + rw, ry + rh)
                         })
                {
                    using var handle = new SKPaint { Color = pal.Selection };
                    canvas.DrawRect(hx - 4, hy - 4, 8, 8, handle);
                }
            }
        }

        // ---------- 放置幽灵预览（跟着鼠标走，松手前就能看到落点） ----------
        if (_pointerMeters is { } pm)
        {
            if (_tool == "furniture")
            {
                var idx = Array.FindIndex(FurnitureItems, i => i.Kind == _furnitureKind);
                var (label, fw, fd, _) = idx >= 0 ? FurnitureDefaults[idx] : ("家具", 0.5, 0.5, 0.5);
                var gx = PX((float)(pm.X - fw / 2));
                var gy = PY((float)(pm.Y - fd / 2));
                var gw = Math.Max(2, SL((float)fw));
                var gh = Math.Max(2, SL((float)fd));
                var rr = Math.Min(Math.Min(gw, gh) * 0.24f, 14 * (float)_renderScale);
                using (var fill = new SKPaint { Color = pal.FurnFill.WithAlpha(0x88) })
                    canvas.DrawRoundRect(gx, gy, gw, gh, rr, rr, fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    Color = pal.Preview,
                    PathEffect = SKPathEffect.CreateDash([6, 4], 0)
                })
                    canvas.DrawRoundRect(gx, gy, gw, gh, rr, rr, dash);
                DrawLabel(canvas, label, gx + gw / 2, gy + gh / 2, 11, pal.FurnLabel);
            }
            else if (_tool == "device")
            {
                var cx = PX((float)pm.X);
                var cy = PY((float)pm.Y);
                var r = Math.Max(5, SL(0.22f));
                using (var glow = new SKPaint { Color = pal.DeviceOn.WithAlpha(0x44) })
                    canvas.DrawCircle(cx, cy, r * 1.8f, glow);
                using (var fill = new SKPaint { Color = pal.DeviceOff.WithAlpha(0xDD) })
                    canvas.DrawCircle(cx, cy, r, fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    Color = pal.Preview,
                    PathEffect = SKPathEffect.CreateDash([5, 3], 0)
                })
                    canvas.DrawCircle(cx, cy, r, dash);
            }
            else if (_tool == "door" && FindWallForDoor(pm) is { } doorHit)
            {
                var dw = doorHit.Wall;
                var width = _doorMain ? 1.0 : 0.82;
                var lo = Math.Min(dw.From, dw.To);
                var hi = Math.Max(dw.From, dw.To);
                var from = Math.Clamp(doorHit.At - width / 2, lo, hi);
                var to2 = Math.Clamp(from + width, lo, hi);
                from = Math.Max(lo, to2 - width);
                float dx1, dy1, dwid, dhei;
                if (dw.AlongX)
                {
                    dx1 = PX((float)from);
                    dy1 = PY((float)dw.At);
                    dwid = SL((float)(to2 - from));
                    dhei = SL((float)dw.Thickness);
                    dy1 -= dhei / 2;
                }
                else
                {
                    dx1 = PX((float)dw.At);
                    dx1 -= SL((float)dw.Thickness) / 2;
                    dy1 = PY((float)from);
                    dwid = SL((float)dw.Thickness);
                    dhei = SL((float)(to2 - from));
                }
                using (var fill = new SKPaint { Color = pal.Preview.WithAlpha(0x33) })
                    canvas.DrawRect(dx1, dy1, Math.Max(2, dwid), Math.Max(2, dhei), fill);
                using (var dash = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    Color = pal.Preview,
                    PathEffect = SKPathEffect.CreateDash([5, 3], 0)
                })
                    canvas.DrawRect(dx1, dy1, Math.Max(2, dwid), Math.Max(2, dhei), dash);
            }
        }

        // ---------- 绘制预览 ----------
        if (_drag is DragMode.DrawRoom or DragMode.DrawWall)
        {
            var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
            var (tx, ty) = (_drawTo.X, _drawTo.Y);
            using var preview = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.6f,
                Color = pal.Preview,
                PathEffect = SKPathEffect.CreateDash([7, 5], 0)
            };
            if (_drag == DragMode.DrawRoom)
            {
                canvas.DrawRect(
                    PX((float)Math.Min(fx, tx)), PY((float)Math.Min(fy, ty)),
                    SL((float)Math.Abs(tx - fx)), SL((float)Math.Abs(ty - fy)), preview);
            }
            else
            {
                var alongX = Math.Abs(tx - fx) >= Math.Abs(ty - fy);
                using var thick = new SKPaint { Color = pal.WallGlass };
                var t = SL(0.08f);
                if (alongX)
                    canvas.DrawRect(PX((float)Math.Min(fx, tx)), PY((float)fy - t / 2),
                        SL((float)Math.Abs(tx - fx)), t, thick);
                else
                    canvas.DrawRect(PX((float)fx - t / 2), PY((float)Math.Min(fy, ty)),
                        t, SL((float)Math.Abs(ty - fy)), thick);
                canvas.DrawLine(PX((float)fx), PY((float)fy), PX((float)tx), PY((float)ty), preview);
            }
        }

        var bitmap = CreateBitmapFast(surface, pw, ph);
        if (bitmap is not null)
        {
            var old = EditorImage.Source;
            EditorImage.Source = bitmap;
            if (old is IDisposable od && !ReferenceEquals(old, bitmap)) od.Dispose();
        }
    }

    private void DrawBaseImage(SKCanvas canvas, Func<float, float> px, Func<float, float> py, Func<float, float> sl)
    {
        if (_baseBitmap is null || _doc.BaseImageOpacity <= 0.01) return;
        var w = (float)(_baseBitmap.Width * _doc.BaseImageScale);
        var h = (float)(_baseBitmap.Height * _doc.BaseImageScale);
        var x = px((float)_doc.BaseImageOffsetX);
        var y = py((float)_doc.BaseImageOffsetY);
        using var paint = new SKPaint
        {
            Color = new SKColor(255, 255, 255, (byte)(_doc.BaseImageOpacity * 255))
        };
        canvas.DrawBitmap(_baseBitmap, new SKRect(x, y, x + sl(w), y + sl(h)), paint);
    }

    private void DrawGrid(SKCanvas canvas, Func<float, float> px, Func<float, float> py, Func<float, float> sl, CanvasPalette pal)
    {
        var step = 0.5;
        if (step * _scale < 14) step = 1;
        if (step * _scale < 14) step = 2;
        var b = CanvasHost.Bounds;
        var left = PixelToMeters(new Point(0, 0)).X;
        var right = PixelToMeters(new Point(b.Width, 0)).X;
        var top = PixelToMeters(new Point(0, 0)).Y;
        var bottom = PixelToMeters(new Point(0, b.Height)).Y;

        using var minor = new SKPaint { Color = pal.GridMinor, StrokeWidth = 1 };
        using var major = new SKPaint { Color = pal.GridMajor, StrokeWidth = 1 };
        using var axis = new SKPaint { Color = pal.GridAxis, StrokeWidth = 1.4f };

        for (var x = Math.Floor(left / step) * step; x <= right; x += step)
        {
            var paint = x == 0 ? axis : Math.Abs(x % (step * 2)) < 0.001 ? major : minor;
            canvas.DrawLine(px((float)x), 0, px((float)x), (float)(b.Height * _renderScale), paint);
        }
        for (var y = Math.Floor(top / step) * step; y <= bottom; y += step)
        {
            var paint = y == 0 ? axis : Math.Abs(y % (step * 2)) < 0.001 ? major : minor;
            canvas.DrawLine(0, py((float)y), (float)(b.Width * _renderScale), py((float)y), paint);
        }
    }

    private static string KindShortName(string kind) => kind switch
    {
        "Bed" => "床", "Nightstand" => "柜", "Dresser" => "柜", "Sofa" => "沙发",
        "CoffeeTable" => "几", "TvCabinet" => "柜", "Tv" => "电视", "Rug" => "毯",
        "DiningTable" => "桌", "Stool" => "凳", "Chair" => "椅", "KitchenCounter" => "厨",
        "Fridge" => "冰", "Toilet" => "厕", "Vanity" => "洗", "Mirror" => "镜",
        "Shower" => "淋", "WashingMachine" => "洗", "Desk" => "桌", "Monitor" => "屏",
        "Bookshelf" => "架", "Plant" => "植", "FloorLamp" => "灯", "TableLamp" => "灯",
        "PendantLamp" => "灯", "AirConditioner" => "空调", "Shelf" => "架",
        "WallArt" => "画", "Curtain" => "帘", _ => ""
    };

    private static string DeviceGlyph(string icon) => icon switch
    {
        "Light" => "灯", "Ac" => "空", "Curtain" => "帘", "Camera" => "摄",
        "BathHeater" => "浴", _ => "•"
    };
    private static void DrawLabel(SKCanvas canvas, string text, float x, float y, float size, SKColor color)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        using var font = new SKFont(TextFace, size);
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawText(text, x, y + size * 0.35f, SKTextAlign.Center, font, paint);
    }


    private static Bitmap? CreateBitmapFast(SKSurface surface, int pixelWidth, int pixelHeight)
    {
        try
        {
            using var pixmap = surface.PeekPixels();
            if (pixmap is null || pixmap.BytesPerPixel != 4 || pixmap.ColorType != SKColorType.Bgra8888)
                return null;
            var writeable = new WriteableBitmap(
                new PixelSize(pixelWidth, pixelHeight),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);
            using var frame = writeable.Lock();
            if (frame.RowBytes != pixmap.RowBytes)
            {
                writeable.Dispose();
                return null;
            }
            var byteCount = (long)pixmap.RowBytes * pixelHeight;
            var buffer = new byte[byteCount];
            Marshal.Copy(pixmap.GetPixels(), buffer, 0, (int)byteCount);
            Marshal.Copy(buffer, 0, frame.Address, (int)byteCount);
            return writeable;
        }
        catch
        {
            return null;
        }
    }

    private static SKTypeface LoadFace()
    {
        try
        {
            return SKTypeface.FromFamilyName("Microsoft YaHei UI")
                ?? SKTypeface.FromFamilyName("Microsoft YaHei")
                ?? SKTypeface.Default;
        }
        catch
        {
            return SKTypeface.Default;
        }
    }

    // ================= 画布交互 =================


    // ---------- 门：放在最近的墙上 ----------
    /// <summary>找鼠标附近最近的一段墙，返回墙与吸附点（沿墙方向坐标）。</summary>
    private (FloorPlanDocument.WallDto Wall, double At)? FindWallForDoor(Point m)
    {
        FloorPlanDocument.WallDto? best = null;
        double bestDist = 0.45;
        double bestAt = 0;
        foreach (var w in _doc.Walls)
        {
            var lo = Math.Min(w.From, w.To);
            var hi = Math.Max(w.From, w.To);
            double dist, at;
            if (w.AlongX)
            {
                at = Math.Clamp(m.X, lo, hi);
                dist = Math.Abs(m.Y - w.At);
            }
            else
            {
                at = Math.Clamp(m.Y, lo, hi);
                dist = Math.Abs(m.X - w.At);
            }
            if (at <= lo + 0.05 || at >= hi - 0.05) continue;
            if (dist < bestDist) { bestDist = dist; best = w; bestAt = at; }
        }
        return best is null ? null : (best, bestAt);
    }

    private void PlaceDoor(Point m)
    {
        var hit = FindWallForDoor(m);
        if (hit is null)
        {
            UpdateStatus("门要放在墙上：先对准一段墙体再点");
            return;
        }

        var wall = hit.Value.Wall;
        var bestAt = hit.Value.At;
        double lo2 = Math.Min(wall.From, wall.To), hi2 = Math.Max(wall.From, wall.To);
        double width = _doorMain ? 1.0 : 0.82;
        double from = Math.Clamp(bestAt - width / 2, lo2, hi2);
        double to = Math.Clamp(from + width, lo2, hi2);
        from = Math.Max(lo2, to - width);

        foreach (var op in wall.Openings)
        {
            if (to > op.From + 0.02 && from < op.To - 0.02)
            {
                UpdateStatus("这段墙上已经有门/窗了");
                return;
            }
        }

        PushHistory();
        wall.Openings.Add(new FloorPlanDocument.OpeningDto
        {
            From = Math.Round(from, 3),
            To = Math.Round(to, 3),
            Sill = 0,
            Top = _doorMain ? 2.1 : 2.05,
            Kind = "Door"
        });
        wall.Openings = wall.Openings.OrderBy(o => o.From).ToList();
        RenderCanvas();
        UpdateStatus(_doorMain ? "已放置大门" : "已放置室内门");
    }

    private void DrawWall(SKCanvas canvas, FloorPlanDocument.WallDto wall, CanvasPalette pal,
        Func<double, float> px, Func<double, float> py, Func<double, float> sl)
    {
        var a = Math.Min(wall.From, wall.To);
        var b = Math.Max(wall.From, wall.To);
        var glass = string.Equals(wall.Material, "Glass", StringComparison.OrdinalIgnoreCase);
        var fill = glass ? pal.WallGlass : pal.WallSolid;
        var line = glass ? pal.WallGlassLine : pal.WallSolidLine;

        var ops = (wall.Openings ?? new List<FloorPlanDocument.OpeningDto>())
            .OrderBy(o => Math.Min(o.From, o.To))
            .ToList();

        double cursor = a;
        foreach (var op in ops)
        {
            double f = Math.Max(a, Math.Min(op.From, op.To));
            double t = Math.Min(b, Math.Max(op.From, op.To));
            if (t <= cursor) continue;
            if (f > cursor) DrawWallSpan(canvas, wall, cursor, f, fill, line, px, py, sl);
            cursor = Math.Max(cursor, t);
        }
        if (cursor < b) DrawWallSpan(canvas, wall, cursor, b, fill, line, px, py, sl);

        // 门洞：门扇线 + 开启弧
        foreach (var op in ops)
        {
            if (!string.Equals(op.Kind, "Door", StringComparison.OrdinalIgnoreCase)) continue;
            double f = Math.Max(a, Math.Min(op.From, op.To));
            double t = Math.Min(b, Math.Max(op.From, op.To));
            double leaf = t - f;
            if (leaf < 0.15) continue;

            float hx = wall.AlongX ? px(f) : px(wall.At);
            float hy = wall.AlongX ? py(wall.At) : py(f);
            float r = sl(leaf);

            using var paint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1f, 1.2f * (float)_renderScale),
                Color = pal.RoomStroke,
                IsAntialias = true
            };
            using var leafPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(1.2f, 2f * (float)_renderScale),
                Color = pal.DeviceLine,
                IsAntialias = true
            };

            if (wall.AlongX)
            {
                canvas.DrawLine(hx, hy, hx, hy + r, leafPaint);
                var rect = new SKRect(hx - r, hy - r, hx + r, hy + r);
                canvas.DrawArc(rect, 0, 90, false, paint);
            }
            else
            {
                canvas.DrawLine(hx, hy, hx + r, hy, leafPaint);
                var rect = new SKRect(hx - r, hy - r, hx + r, hy + r);
                canvas.DrawArc(rect, 90, -90, false, paint);
            }
        }
    }

    private void DrawWallSpan(SKCanvas canvas, FloorPlanDocument.WallDto wall, double s0, double s1,
        SKColor fill, SKColor line, Func<double, float> px, Func<double, float> py, Func<double, float> sl)
    {
        if (s1 - s0 <= 0.001) return;
        float x, y, w, h;
        if (wall.AlongX)
        {
            x = px(s0);
            y = py(wall.At - wall.Thickness / 2);
            w = sl(s1 - s0);
            h = sl(wall.Thickness);
        }
        else
        {
            x = px(wall.At - wall.Thickness / 2);
            y = py(s0);
            w = sl(wall.Thickness);
            h = sl(s1 - s0);
        }
        w = Math.Max(1.5f, w);
        h = Math.Max(1.5f, h);
        using (var paint = new SKPaint { Color = fill, IsAntialias = true })
            canvas.DrawRect(x, y, w, h, paint);
        using (var stroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1,
            Color = line,
            IsAntialias = true
        })
            canvas.DrawRect(x, y, w, h, stroke);
    }    private void OnCanvasPressed(object? sender, PointerPressedEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);
        var props = e.GetCurrentPoint(CanvasHost).Properties;
        e.Pointer.Capture(CanvasHost);

        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            _drag = DragMode.Pan;
            _lastPixel = p;
            return;
        }

        var m = PixelToMeters(p);
        var sm = new Point(Snap(m.X), Snap(m.Y));

        switch (_tool)
        {
            case "select":
            {
                var hit = HitTest(sm);
                _selection = hit;
                BuildProps();
                if (hit is { } hitVal)
                {
                    _moving = (hitVal.Type, hitVal.Index, sm, SnapshotItem(hitVal));
                    _movePushed = false;
                }
                _drag = DragMode.None;
                RenderCanvas();
                break;
            }
            case "room":
            case "wall":
                _drag = _tool == "room" ? DragMode.DrawRoom : DragMode.DrawWall;
                _drawFrom = _tool == "wall" ? SnapWallPoint(m) : sm;
                _drawTo = _drawFrom;
                RenderCanvas();
                break;
            case "furniture":
                PlaceFurniture(sm);
                break;
            case "device":
                PlaceDevice(sm);
                break;
            case "door":
                PlaceDoor(sm);
                break;
            case "erase":
            {
                var hit = HitTest(sm);
                if (hit is { } hitVal)
                {
                    PushHistory();
                    DeleteItem(hitVal);
                    if (_selection == hitVal) ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除");
                }
                break;
            }
        }
    }

    private void OnCanvasMoved(object? sender, PointerEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);
        if (_tool is "furniture" or "device" or "door")
        {
            _pointerMeters = PixelToMeters(p);
            RenderCanvas();
        }
        switch (_drag)
        {
            case DragMode.Pan:
            {
                var delta = p - _lastPixel;
                _pan = new Point(_pan.X + delta.X, _pan.Y + delta.Y);
                _lastPixel = p;
                RenderCanvas();
                break;
            }
            case DragMode.DrawRoom or DragMode.DrawWall:
            {
                var mp = PixelToMeters(p);
                _drawTo = _drag == DragMode.DrawWall ? SnapWallPoint(mp) : new Point(Snap(mp.X), Snap(mp.Y));
                RenderCanvas();
                break;
            }
            case DragMode.MoveItem when _moving is { } mv:
            {
                var m = PixelToMeters(p);
                var dx = Snap(m.X - mv.Start.X);
                var dy = Snap(m.Y - mv.Start.Y);
                if (dx == 0 && dy == 0) break;
                if (!_movePushed) { PushHistory(); _movePushed = true; }
                ApplyItemDelta(mv.Type, mv.Index, mv.Orig, dx, dy);
                RenderCanvas();
                break;
            }
        }
    }

    private void OnCanvasReleased(object? sender, PointerReleasedEventArgs e)
    {
        switch (_drag)
        {
            case DragMode.DrawRoom:
            {
                var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
                var (tx, ty) = (_drawTo.X, _drawTo.Y);
                var x0 = Math.Min(fx, tx);
                var y0 = Math.Min(fy, ty);
                var x1 = Math.Max(fx, tx);
                var y1 = Math.Max(fy, ty);
                if (x1 - x0 >= 0.8 && y1 - y0 >= 0.8) AddRoom(x0, y0, x1, y1);
                _drag = DragMode.None;
                RenderCanvas();
                break;
            }
            case DragMode.DrawWall:
            {
                var (fx, fy) = (_drawFrom.X, _drawFrom.Y);
                var (tx, ty) = (_drawTo.X, _drawTo.Y);
                var dx = Math.Abs(tx - fx);
                var dy = Math.Abs(ty - fy);
                if (Math.Max(dx, dy) >= 0.4)
                {
                    PushHistory();
                    if (dx >= dy)
                        _doc.Walls.Add(new FloorPlanDocument.WallDto
                        {
                            AlongX = true, At = Snap(fy),
                            From = Snap(Math.Min(fx, tx)), To = Snap(Math.Max(fx, tx))
                        });
                    else
                        _doc.Walls.Add(new FloorPlanDocument.WallDto
                        {
                            AlongX = false, At = Snap(fx),
                            From = Snap(Math.Min(fy, ty)), To = Snap(Math.Max(fy, ty))
                        });
                    var merged = MergeWalls();
                    ClearSelection();
                    UpdateStatus(merged > 0 ? $"墙体已并入相邻墙（合并 {merged} 段）" : "已绘制墙体");
                }
                _drag = DragMode.None;
                RenderCanvas();
                break;
            }
            case DragMode.MoveItem:
                if (_moving is { Type: "wall" }) MergeWalls();
                _moving = null;
                _drag = DragMode.None;
                if (_movePushed) UpdateStatus();
                break;
            default:
                _drag = DragMode.None;
                break;
        }
        UpdateStatus();
    }

    private void OnCanvasWheel(object? sender, PointerWheelEventArgs e)
    {
        var p = e.GetPosition(CanvasHost);
        var before = PixelToMeters(p);
        _scale = Math.Clamp(_scale * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), 15, 400);
        var pixelX = p.X;
        var pixelY = p.Y;
        _pan = new Point(pixelX - before.X * _scale, pixelY - before.Y * _scale);
        RenderCanvas();
        e.Handled = true;
    }

    private void OnCanvasLeave(object? sender, PointerEventArgs e)
    {
        if (_pointerMeters is not null)
        {
            _pointerMeters = null;
            RenderCanvas();
        }
        if (_drag is DragMode.DrawRoom or DragMode.DrawWall)
        {
            _drag = DragMode.None;
            RenderCanvas();
        }
    }

    // ================= 命中与编辑 =================

    private (string Type, int Index)? HitTest(Point m)
    {
        // 命中优先级：设备 > 家具 > 墙 > 房间
        for (var i = _doc.Devices.Count - 1; i >= 0; i--)
        {
            var d = _doc.Devices[i];
            if (Math.Abs(m.X - d.X) <= 0.3 && Math.Abs(m.Y - d.Y) <= 0.3)
                return ("device", i);
        }
        for (var i = _doc.Furniture.Count - 1; i >= 0; i--)
        {
            var f = _doc.Furniture[i];
            if (m.X >= f.X && m.X <= f.X + f.W && m.Y >= f.Y && m.Y <= f.Y + f.D)
                return ("furniture", i);
        }
        for (var i = _doc.Walls.Count - 1; i >= 0; i--)
        {
            var w = _doc.Walls[i];
            var half = Math.Max(0.15, w.Thickness / 2 + 0.05);
            if (w.AlongX)
            {
                if (Math.Abs(m.Y - w.At) <= half && m.X >= Math.Min(w.From, w.To) - 0.05 && m.X <= Math.Max(w.From, w.To) + 0.05)
                    return ("wall", i);
            }
            else
            {
                if (Math.Abs(m.X - w.At) <= half && m.Y >= Math.Min(w.From, w.To) - 0.05 && m.Y <= Math.Max(w.From, w.To) + 0.05)
                    return ("wall", i);
            }
        }
        for (var i = _doc.Rooms.Count - 1; i >= 0; i--)
        {
            if (PointInPolygon(m, _doc.Rooms[i].Polygon))
                return ("room", i);
        }
        return null;
    }

    private static bool PointInPolygon(Point p, IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            if ((pi.Y > p.Y) != (pj.Y > p.Y) &&
                p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                inside = !inside;
        }
        return inside;
    }

    private double[] SnapshotItem((string Type, int Index) sel) => sel.Type switch
    {
        "furniture" => [_doc.Furniture[sel.Index].X, _doc.Furniture[sel.Index].Y],
        "device" => [_doc.Devices[sel.Index].X, _doc.Devices[sel.Index].Y],
        "wall" => [_doc.Walls[sel.Index].At, _doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To],
        "room" => _doc.Rooms[sel.Index].Polygon.SelectMany(p => new[] { p.X, p.Y }).ToArray(),
        _ => []
    };

    private void ApplyItemDelta(string type, int index, double[] orig, double dx, double dy)
    {
        switch (type)
        {
            case "furniture" when index < _doc.Furniture.Count:
                _doc.Furniture[index].X = orig[0] + dx;
                _doc.Furniture[index].Y = orig[1] + dy;
                break;
            case "device" when index < _doc.Devices.Count:
                _doc.Devices[index].X = orig[0] + dx;
                _doc.Devices[index].Y = orig[1] + dy;
                break;
            case "wall" when index < _doc.Walls.Count:
                var w = _doc.Walls[index];
                if (w.AlongX) w.At = orig[0] + dy;
                else w.At = orig[0] + dx;
                w.From = orig[1] + (w.AlongX ? dx : dy);
                w.To = orig[2] + (w.AlongX ? dx : dy);
                break;
            case "room" when index < _doc.Rooms.Count:
            {
                var poly = _doc.Rooms[index].Polygon;
                for (var i = 0; i * 2 + 1 < orig.Length && i < poly.Count; i++)
                {
                    poly[i].X = orig[i * 2] + dx;
                    poly[i].Y = orig[i * 2 + 1] + dy;
                }
                break;
            }
        }
    }

    private void DeleteItem((string Type, int Index) sel)
    {
        switch (sel.Type)
        {
            case "room" when sel.Index < _doc.Rooms.Count: _doc.Rooms.RemoveAt(sel.Index); break;
            case "wall" when sel.Index < _doc.Walls.Count: _doc.Walls.RemoveAt(sel.Index); break;
            case "furniture" when sel.Index < _doc.Furniture.Count: _doc.Furniture.RemoveAt(sel.Index); break;
            case "device" when sel.Index < _doc.Devices.Count: _doc.Devices.RemoveAt(sel.Index); break;
        }
    }

    private void AddRoom(double x0, double y0, double x1, double y1)
    {
        PushHistory();
        var n = _doc.Rooms.Count + 1;
        var room = new FloorPlanDocument.RoomDto
        {
            Id = $"room{n}_{DateTime.Now:HHmmss}",
            Name = $"房间{n}",
            FloorColor = FloorColors[(n - 1) % FloorColors.Length],
            Pattern = "Wood"
        };
        room.Polygon.Add(new FloorPlanDocument.PointDto(x0, y0));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x1, y0));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x1, y1));
        room.Polygon.Add(new FloorPlanDocument.PointDto(x0, y1));
        _doc.Rooms.Add(room);
        _selection = ("room", _doc.Rooms.Count - 1);
        BuildProps();
        UpdateStatus();
    }

    private void PlaceFurniture(Point m)
    {
        var kind = CurrentFurnitureKind;
        var idx = Array.FindIndex(FurnitureItems, i => i.Kind == kind);
        var (label, w, d, h) = idx >= 0 ? FurnitureDefaults[idx] : ("", 0.5, 0.5, 0.5);
        PushHistory();
        var dto = new FloorPlanDocument.FurnitureDto
        {
            Kind = kind.ToString(),
            X = Snap(m.X - w / 2),
            Y = Snap(m.Y - d / 2),
            W = w, D = d, H = h
        };
        _doc.Furniture.Add(dto);
        _selection = ("furniture", _doc.Furniture.Count - 1);
        SelectTool("select");     // 放下就回到选择/移动模式，可直接拖动
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已放置「{label}」· 可直接拖动调整位置");
    }

    private void PlaceDevice(Point m)
    {
        var kind = CurrentDeviceKind;
        var label = DeviceItems.First(i => i.Kind == kind).Label;
        var roomId = "";
        foreach (var room in _doc.Rooms)
        {
            if (PointInPolygon(m, room.Polygon))
            {
                roomId = room.Id;
                break;
            }
        }
        PushHistory();
        var z = kind switch
        {
            DeviceIconKind.Light => 2.4,
            DeviceIconKind.Ac => 2.3,
            DeviceIconKind.Curtain => 1.9,
            DeviceIconKind.Camera => 2.3,
            _ => 2.4
        };
        var n = _doc.Devices.Count(d => d.Icon == kind.ToString()) + 1;
        var dto = new FloorPlanDocument.DeviceDto
        {
            Id = $"{kind}{n}_{DateTime.Now:HHmmss}",
            Name = $"{label}{n}",
            Icon = kind.ToString(),
            X = Snap(m.X),
            Y = Snap(m.Y),
            Z = z,
            RoomId = roomId,
            IsOn = kind == DeviceIconKind.Light
        };
        _doc.Devices.Add(dto);
        _selection = ("device", _doc.Devices.Count - 1);
        SelectTool("select");     // 放下就回到选择/移动模式，可直接拖动
        BuildProps();
        RenderCanvas();
        UpdateStatus($"已放置设备「{dto.Name}」· 可直接拖动调整位置");
    }

    private (float X, float Y, float W, float H) SelectionRect((string Type, int Index) sel) => sel.Type switch
    {
        "room" when sel.Index < _doc.Rooms.Count => RectOf(_doc.Rooms[sel.Index].Polygon),
        "wall" when sel.Index < _doc.Walls.Count =>
            _doc.Walls[sel.Index].AlongX
                ? Rect(
                    (float)Math.Min(_doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To),
                    (float)(_doc.Walls[sel.Index].At - _doc.Walls[sel.Index].Thickness / 2),
                    (float)Math.Abs(_doc.Walls[sel.Index].To - _doc.Walls[sel.Index].From),
                    (float)_doc.Walls[sel.Index].Thickness)
                : Rect(
                    (float)(_doc.Walls[sel.Index].At - _doc.Walls[sel.Index].Thickness / 2),
                    (float)Math.Min(_doc.Walls[sel.Index].From, _doc.Walls[sel.Index].To),
                    (float)_doc.Walls[sel.Index].Thickness,
                    (float)Math.Abs(_doc.Walls[sel.Index].To - _doc.Walls[sel.Index].From)),
        "furniture" when sel.Index < _doc.Furniture.Count =>
            Rect((float)_doc.Furniture[sel.Index].X, (float)_doc.Furniture[sel.Index].Y,
                (float)_doc.Furniture[sel.Index].W, (float)_doc.Furniture[sel.Index].D),
        "device" when sel.Index < _doc.Devices.Count =>
            Rect((float)(_doc.Devices[sel.Index].X - 0.3), (float)(_doc.Devices[sel.Index].Y - 0.3), 0.6f, 0.6f),
        _ => (0, 0, 0, 0)
    };

    private (float, float, float, float) RectOf(IReadOnlyList<FloorPlanDocument.PointDto> poly)
    {
        if (poly.Count == 0) return (0, 0, 0, 0);
        var x0 = poly.Min(p => p.X);
        var y0 = poly.Min(p => p.Y);
        return Rect((float)x0, (float)y0, (float)(poly.Max(p => p.X) - x0), (float)(poly.Max(p => p.Y) - y0));
    }

    private (float, float, float, float) Rect(float x, float y, float w, float h)
    {
        if (w <= 0 || h <= 0) return (0, 0, 0, 0);
        return ((float)((_pan.X + x * _scale) * _renderScale),
                (float)((_pan.Y + y * _scale) * _renderScale),
                (float)(w * _scale * _renderScale),
                (float)(h * _scale * _renderScale));
    }

    private void ClearSelection()
    {
        _selection = null;
        _moving = null;
        BuildProps();
    }

    // ================= 属性面板 =================

    private void MarkPropsDirty()
    {
        if (!_propsDirty && _propsBaseline is not null)
        {
            _undoStack.Add(_propsBaseline);
            if (_undoStack.Count > 60) _undoStack.RemoveAt(0);
            _redoStack.Clear();
        }
        _propsDirty = true;
    }

    private NumericUpDown Num(double value, double min, double max, double step, string format)
    {
        var num = new NumericUpDown
        {
            Value = (decimal)value,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)step,
            FormatString = format,
            Height = 30
        };
        return num;
    }

    private StackPanel Field(string label, Control control)
    {
        var sp = new StackPanel { Spacing = 3 };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = BrushOf("Text3Brush","#99A1B3"),
            FontSize = 11.5
        });
        sp.Children.Add(control);
        return sp;
    }

    private Border DelButton(string text)
    {
        var border = new Border
        {
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.Parse("#3D94383B")),
            BorderBrush = new SolidColorBrush(Color.Parse("#7794383B")),
            BorderThickness = new Thickness(1),
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 4, 0, 0)
        };
        border.Child = new TextBlock
        {
            Text = text,
            VerticalAlignment = VA.Center,
            HorizontalAlignment = HA.Center,
            Foreground = BrushOf("DangerBrush","#FF5A5A")
        };
        return border;
    }

    private void BuildProps()
    {
        _propsBaseline = _doc.ToJson();
        _propsDirty = false;
        PropsStack.Children.Clear();
        PropsPanel.IsVisible = _selection is not null;
        if (_selection is not { } sel) return;

        switch (sel.Type)
        {
            case "room" when sel.Index < _doc.Rooms.Count:
            {
                var room = _doc.Rooms[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "房间属性",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var name = new TextBox { Text = room.Name };
                name.TextChanged += (_, _) => { MarkPropsDirty(); room.Name = name.Text ?? ""; RenderCanvas(); };
                PropsStack.Children.Add(Field("名称", name));

                var pattern = new ComboBox
                {
                    ItemsSource = new[] { "木地板", "瓷砖", "地毯" },
                    SelectedIndex = room.Pattern switch { "Tile" => 1, "Carpet" => 2, _ => 0 },
                    HorizontalAlignment = HA.Stretch
                };
                pattern.SelectionChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    room.Pattern = pattern.SelectedIndex switch { 1 => "Tile", 2 => "Carpet", _ => "Wood" };
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("地面材质", pattern));

                var swatchRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                foreach (var hex in FloorColors)
                {
                    var sw = new Border { Classes = { "Swatch" }, Background = new SolidColorBrush(Color.Parse(hex)) };
                    if (string.Equals(room.FloorColor, hex, StringComparison.OrdinalIgnoreCase))
                        sw.Classes.Add("sel");
                    sw.PointerPressed += (_, _) =>
                    {
                        MarkPropsDirty();
                        room.FloorColor = hex;
                        BuildProps();
                        RenderCanvas();
                    };
                    swatchRow.Children.Add(sw);
                }
                PropsStack.Children.Add(Field("地面颜色", swatchRow));

                var del = DelButton("删除房间");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除房间");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "wall" when sel.Index < _doc.Walls.Count:
            {
                var wall = _doc.Walls[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = wall.AlongX ? "墙体属性（横向）" : "墙体属性（纵向）",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var height = Num(wall.Height, 0.1, 3.0, 0.05, "0.00");
                height.ValueChanged += (_, _) => { MarkPropsDirty(); wall.Height = (double)(height.Value ?? (decimal)wall.Height); };
                PropsStack.Children.Add(Field("高度（米）", height));

                var thick = Num(wall.Thickness, 0.02, 0.4, 0.01, "0.00");
                thick.ValueChanged += (_, _) => { MarkPropsDirty(); wall.Thickness = (double)(thick.Value ?? (decimal)wall.Thickness); RenderCanvas(); };
                PropsStack.Children.Add(Field("厚度（米）", thick));

                var startNum = Num(wall.AlongX ? Math.Min(wall.From, wall.To) : Math.Min(wall.From, wall.To), -30, 40, 0.05, "0.00");
                startNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.From = (double)(startNum.Value ?? (decimal)wall.From); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "起点 X（米）" : "起点 Y（米）", startNum));

                var endNum = Num(wall.AlongX ? Math.Max(wall.From, wall.To) : Math.Max(wall.From, wall.To), -30, 40, 0.05, "0.00");
                endNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.To = (double)(endNum.Value ?? (decimal)wall.To); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "终点 X（米）" : "终点 Y（米）", endNum));

                var atNum = Num(wall.At, -30, 40, 0.05, "0.00");
                atNum.ValueChanged += (_, _) => { MarkPropsDirty(); wall.At = (double)(atNum.Value ?? (decimal)wall.At); RenderCanvas(); };
                PropsStack.Children.Add(Field(wall.AlongX ? "所在 Y 线" : "所在 X 线", atNum));

                var mergeBtn = new Border
                {
                    Height = 32,
                    CornerRadius = new CornerRadius(8),
                    Background = BrushOf("FieldBgBrush", "#00000000"),
                    BorderBrush = BrushOf("LineBrush", "#22FFFFFF"),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new TextBlock
                    {
                        Text = "并入相邻墙体",
                        FontSize = 12.5,
                        HorizontalAlignment = HA.Center,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Foreground = BrushOf("Text2Brush", "#99A1B3")
                    }
                };
                mergeBtn.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    var n = MergeWalls();
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus(n > 0 ? $"已合并 {n} 段墙体" : "没有可合并的相邻墙体");
                };
                PropsStack.Children.Add(mergeBtn);

                var material = new ComboBox
                {
                    ItemsSource = new[] { "玻璃", "实体" },
                    SelectedIndex = string.Equals(wall.Material, "Solid", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                    HorizontalAlignment = HA.Stretch
                };
                material.SelectionChanged += (_, _) =>
                {
                    MarkPropsDirty();
                    wall.Material = material.SelectedIndex == 1 ? "Solid" : "Glass";
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("材质", material));

                var del = DelButton("删除墙体");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除墙体");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "furniture" when sel.Index < _doc.Furniture.Count:
            {
                var f = _doc.Furniture[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = $"家具 · {KindShortName(f.Kind)}",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var w = Num(f.W, 0.05, 10, 0.05, "0.00");
                w.ValueChanged += (_, _) => { MarkPropsDirty(); f.W = (double)(w.Value ?? (decimal)f.W); RenderCanvas(); };
                PropsStack.Children.Add(Field("宽 W（米）", w));
                var d = Num(f.D, 0.05, 10, 0.05, "0.00");
                d.ValueChanged += (_, _) => { MarkPropsDirty(); f.D = (double)(d.Value ?? (decimal)f.D); RenderCanvas(); };
                PropsStack.Children.Add(Field("深 D（米）", d));
                var h = Num(f.H, 0, 4, 0.05, "0.00");
                h.ValueChanged += (_, _) => { MarkPropsDirty(); f.H = (double)(h.Value ?? (decimal)f.H); };
                PropsStack.Children.Add(Field("高 H（米）", h));
                var z = Num(f.Z, 0, 3, 0.05, "0.00");
                z.ValueChanged += (_, _) => { MarkPropsDirty(); f.Z = (double)(z.Value ?? (decimal)f.Z); };
                PropsStack.Children.Add(Field("离地 Z（米）", z));

                var rot = new Border
                {
                    Height = 30,
                    CornerRadius = new CornerRadius(15),
                    Background = BrushOf("FieldBgBrush","#0AFFFFFF"),
                    BorderBrush = BrushOf("LineBrush","#12FFFFFF"),
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Padding = new Thickness(12, 0, 12, 0)
                };
                rot.Child = new TextBlock
                {
                    Text = "旋转 90°",
                    VerticalAlignment = VA.Center,
                    HorizontalAlignment = HA.Center,
                    Foreground = BrushOf("TextBrush","#EEF1F6")
                };
                rot.PointerPressed += (_, _) =>
                {
                    MarkPropsDirty();
                    var cx = f.X + f.W / 2;
                    var cy = f.Y + f.D / 2;
                    (f.W, f.D) = (f.D, f.W);
                    f.X = cx - f.W / 2;
                    f.Y = cy - f.D / 2;
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("旋转", rot));

                var del = DelButton("删除家具");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除家具");
                };
                PropsStack.Children.Add(del);
                break;
            }
            case "device" when sel.Index < _doc.Devices.Count:
            {
                var dv = _doc.Devices[sel.Index];
                PropsStack.Children.Add(new TextBlock
                {
                    Text = "设备点位",
                    Foreground = BrushOf("TextBrush","#EEF1F6"),
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold
                });

                var name = new TextBox { Text = dv.Name };
                name.TextChanged += (_, _) => { MarkPropsDirty(); dv.Name = name.Text ?? ""; };
                PropsStack.Children.Add(Field("名称", name));

                var icon = new ComboBox
                {
                    ItemsSource = DeviceItems.Select(i => i.Label).ToArray(),
                    SelectedIndex = DeviceItems.ToList().FindIndex(i => i.Kind.ToString() == dv.Icon),
                    HorizontalAlignment = HA.Stretch
                };
                icon.SelectionChanged += (_, _) =>
                {
                    if (icon.SelectedIndex < 0) return;
                    MarkPropsDirty();
                    dv.Icon = DeviceItems[icon.SelectedIndex].Kind.ToString();
                    RenderCanvas();
                };
                PropsStack.Children.Add(Field("类型", icon));

                var rooms = _doc.Rooms.Select(r => string.IsNullOrEmpty(r.Name) ? r.Id : $"{r.Name}").ToList();
                var roomIds = _doc.Rooms.Select(r => r.Id).ToList();
                rooms.Insert(0, "未指定");
                roomIds.Insert(0, "");
                var roomBox = new ComboBox
                {
                    ItemsSource = rooms,
                    HorizontalAlignment = HA.Stretch
                };
                var cur = roomIds.IndexOf(dv.RoomId);
                roomBox.SelectedIndex = cur >= 0 ? cur : 0;
                roomBox.SelectionChanged += (_, _) =>
                {
                    if (roomBox.SelectedIndex < 0) return;
                    MarkPropsDirty();
                    dv.RoomId = roomIds[roomBox.SelectedIndex];
                };
                PropsStack.Children.Add(Field("所属房间", roomBox));

                var isOn = new CheckBox { Content = "设备开启（灯光为暖光）", IsChecked = dv.IsOn };
                isOn.Checked += (_, _) => { MarkPropsDirty(); dv.IsOn = true; };
                isOn.Unchecked += (_, _) => { MarkPropsDirty(); dv.IsOn = false; };
                PropsStack.Children.Add(isOn);

                var del = DelButton("删除设备");
                del.PointerPressed += (_, _) =>
                {
                    PushHistory();
                    DeleteItem(sel);
                    ClearSelection();
                    RenderCanvas();
                    UpdateStatus("已删除设备");
                };
                PropsStack.Children.Add(del);
                break;
            }
        }
    }

    // ================= 状态与预览 =================

    private void OnPreviewScene(object? s, PointerPressedEventArgs e)
    {
        if (_onApply is null)
        {
            UpdateStatus("未连接 2.5D 总览窗口");
            return;
        }
        try
        {
            _onApply(_doc.ToScene());
            UpdateStatus("已推送到 2.5D 总览");
        }
        catch (Exception ex)
        {
            UpdateStatus($"推送失败：{ex.Message}");
        }
    }

    private void UpdateStatus(string? custom = null)
    {
        if (custom is not null)
        {
            StatusText.Text = custom;
            return;
        }
        var hint = _tool switch
        {
            "select" => "点选元素后拖动移动，Delete 删除",
            "room" => "按住拖拽画出房间矩形",
            "wall" => "按住拖拽画出墙体，自动选横 / 纵",
            "furniture" => "点击画布放置所选家具",
            "device" => "点击画布放置设备点位",
            "erase" => "点击要删除的元素",
            _ => ""
        };
        StatusText.Text =
            $"[{_doc.Name}] 房间{_doc.Rooms.Count} · 墙体{_doc.Walls.Count} · 家具{_doc.Furniture.Count} · 设备{_doc.Devices.Count} — {hint}";
    }
}
