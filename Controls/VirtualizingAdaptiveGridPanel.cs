// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Generators;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MiHomeHub.Services;

namespace MiHomeHub.Controls;

/// <summary>
/// 等高卡片的自适应虚拟化网格。离屏容器先解除数据绑定，再进入按回收 key 区分的有界池；
/// 同一索引仍在视口内时保留原容器，滚动进入的新索引优先使用池中的容器。
/// </summary>
public sealed class VirtualizingAdaptiveGridPanel : VirtualizingPanel
{
    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<VirtualizingAdaptiveGridPanel, double>(nameof(MinItemWidth), 220d);

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<VirtualizingAdaptiveGridPanel, double>(nameof(Spacing), 14d);

    public static readonly StyledProperty<int> MaxRowsProperty =
        AvaloniaProperty.Register<VirtualizingAdaptiveGridPanel, int>(nameof(MaxRows), 0);

    /// <summary>单个子项的最小宽度，决定最多能排几列。</summary>
    public double MinItemWidth
    {
        get => GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    /// <summary>列间距与行间距。</summary>
    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>最多显示几行，0 表示不限。</summary>
    public int MaxRows
    {
        get => GetValue(MaxRowsProperty);
        set => SetValue(MaxRowsProperty, value);
    }

    /// <summary>见 <see cref="KeepAliveProperty"/>。</summary>
    public bool KeepAlive
    {
        get => GetValue(KeepAliveProperty);
        set => SetValue(KeepAliveProperty, value);
    }

    // 首页每个房间各有一个面板：限制离屏留存，同时允许滚动一行时直接复用。
    private const int MinPoolLimit = 2;
    private const int MaxPoolLimit = 160;
    private const double EstimatedRowHeight = 90;
    // 视口上下各预取一屏：拖动时一帧只走几十像素，跨行创建卡片的次数因此降到
    // 「每几帧一次」，绝大多数帧是纯平移（GPU 直接挪，不重绘）。
    private const double BufferFraction = 1.0;
    private static readonly object ItemIsOwnContainer = new();

    /// <summary>
    /// 一次性把全部项建好、滚动时不再回收重绑。
    /// <para>
    /// 首页每间房只有几台到几十台设备，虚拟化省不下多少内存，代价却是滚动时每帧都要
    /// 「解绑两行 + 重新绑两行」——实测 88 台设备滚 150 帧重绑 1386 次，p50 19ms；
    /// 关掉回收后滚动只剩 GPU 平移，p50 回到 12ms。全屋清单那种可能上百条的大列表**不要**开。
    /// </para>
    /// </summary>
    public static readonly StyledProperty<bool> KeepAliveProperty =
        AvaloniaProperty.Register<VirtualizingAdaptiveGridPanel, bool>(nameof(KeepAlive));

    // 滚动取证用的累计计数（--scroll-probe 读取）：新建容器 = 整棵模板从 XAML 建一遍，
    // 复用 = 只是重新挂数据。两者差多少，直接说明拖动时的钱花在哪。
    internal static int StatCreated;
    internal static int StatReused;

    // 一次测量最多新建几张卡：切到「全部房间」时 48 张卡一次性建完要 0.6 秒，
    // 分几帧建，先把视口里的补满，剩下的在下一拍继续。
    private const int MaxNewContainersPerPass = 3;

    // 复用容器时先挂这个类：卡片里的开启态过渡暂停一拍，等新数据绑好并显示后再恢复，
    // 避免池里上一台「开着」的卡片先淡出一遍再变回关闭。
    private const string ReuseTransitionClass = "recycled";

    // 已经排过一拍补建就不再重复排，避免每轮测量都往消息队列里塞一条。
    private bool _deferredRealizeScheduled;
    private Rect _viewport;
    private bool _hasViewport;
    private readonly Dictionary<int, Control> _realized = new();
    private readonly Dictionary<object, Stack<Control>> _recyclePool = new();
    // 每轮测量都要来一遍的临时容器，复用缓冲避免滚动时每帧都新建 List。
    private readonly List<int> _recycleScratch = new();

    // null 是「已生成但不可回收」；ItemIsOwnContainer 才表示无需生成容器的 Control 项。
    private readonly Dictionary<Control, object?> _keys = new();
    private int _pooledCount;
    private int _poolLimit = MinPoolLimit;
    private int _columns;
    private double _itemWidth;
    private double _rowHeight;
    private double _heightMeasureWidth;

    static VirtualizingAdaptiveGridPanel()
    {
        AffectsMeasure<VirtualizingAdaptiveGridPanel>(MinItemWidthProperty, SpacingProperty, MaxRowsProperty, KeepAliveProperty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EffectiveViewportChanged -= OnEffectiveViewportChanged;
        _hasViewport = false;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (_hasViewport && e.EffectiveViewport == _viewport)
            return;

        var previous = _viewport;
        var hadViewport = _hasViewport;
        _hasViewport = true;
        _viewport = e.EffectiveViewport;

        // 拖滚动条时视口每帧都在平移，可见的卡片索引却往往没变（缓冲半屏，跨一行才换一批）。
        // 范围没变时 Measure 结果与上次完全一样，再重排一次只是把整屏卡片白算一遍 ——
        // 拖动时每帧都这样算，就是肉眼看到的「滚不动 / 一卡一卡」。
        if (hadViewport && !VisibleRangeChanged(previous, _viewport))
            return;

        InvalidateMeasure();
    }

    /// <summary>视口平移后可见的项索引范围是否有变化（列数 / 宽度变化一律按变化处理）。</summary>
    private bool VisibleRangeChanged(Rect previous, Rect current)
    {
        if (_columns <= 0 || _rowHeight <= 0)
            return true;

        if (Items is not { Count: > 0 } items)
            return true;

        int count = items.Count;

        // 宽度变了可能改列数，交给 Measure 重新排
        if (Math.Abs(previous.Width - current.Width) > 0.5)
            return true;

        int rows = (int)Math.Ceiling(count / (double)_columns);
        if (MaxRows > 0)
            rows = Math.Min(rows, MaxRows);

        return GetVisibleRange(previous, _columns, rows, count)
            != GetVisibleRange(current, _columns, rows, count);
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        // 拖拽排序只会在同一集合里 Move：容器与数据的对应关系可以原地平移，
        // 不必整组建树重建（重建会让整面宫格闪一下，拖完的手感全丢）。
        if (e.Action == NotifyCollectionChangedAction.Move &&
            e.OldStartingIndex >= 0 && e.NewStartingIndex >= 0)
        {
            RemapForMove(e.OldStartingIndex, e.NewStartingIndex);
            _slideOnArrange = true;
            InvalidateMeasure();
            return;
        }

        // 集合变化后索引与数据的对应关系失效；容器回池保留模板，换房间时直接复用，不再整棵重建。
        RecycleAllForReset();
        InvalidateMeasure();
    }

    /// <summary>集合内 Move：把已实现容器的索引跟着挪一格，容器本身不重建也不重绑。</summary>
    private void RemapForMove(int from, int to)
    {
        if (from == to || _realized.Count == 0) return;

        var next = new Dictionary<int, Control>(_realized.Count);
        foreach (var (index, container) in _realized)
        {
            int moved = index;
            if (index == from) moved = to;
            else if (from < to && index > from && index <= to) moved = index - 1;
            else if (from > to && index >= to && index < from) moved = index + 1;
            next[moved] = container;
        }

        _realized.Clear();
        foreach (var (index, container) in next) _realized[index] = container;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var measureStarted = Environment.TickCount64;
        var createdBefore = StatCreated;
        var reusedBefore = StatReused;
        var gen = ItemContainerGenerator;
        var items = Items;
        if (gen is null || items.Count == 0)
        {
            RecycleAllForReset();
            return default;
        }

        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : Bounds.Width;
        if (width <= 0)
            return default;

        var layout = BuildLayout(width, items.Count);
        int rows = MaxRows > 0 ? Math.Min(layout.Rows, MaxRows) : layout.Rows;
        var range = GetVisibleRange(layout.Columns, rows, items.Count);
        SetPoolLimit(range.End - range.Start);

        // 先回收离屏容器，随后进入视口的项目可在本次测量中直接复用它们。
        RecycleOutside(gen, range);

        bool needsHeight = _rowHeight <= 0 || Math.Abs(layout.ItemWidth - _heightMeasureWidth) > 0.5;
        // KeepAlive 的面板本来就要一次建全（首页房间组、全屋清单），分帧会把首屏拖成慢慢冒出来；
        // 只有会回收的房间/场景列表才按帧摊开。
        var createBudget = KeepAlive ? int.MaxValue : MaxNewContainersPerPass;
        var createdThisPass = 0;
        var deferred = false;
        if (needsHeight && (_rowHeight <= 0 || range.Start < range.End || !_hasViewport))
        {
            // 只测一个代表项；调整窗口宽度时不再生成首项到当前滚动位置的全部容器。
            int probeIndex = range.Start < range.End ? range.Start : 0;
            var probeExisted = _realized.ContainsKey(probeIndex);
            var probe = GetOrCreate(gen, items, probeIndex);
            if (!probeExisted) createdThisPass++;
            probe.Measure(new Size(layout.ItemWidth, double.PositiveInfinity));
            _rowHeight = probe.DesiredSize.Height > 0 ? probe.DesiredSize.Height : EstimatedRowHeight;
            _heightMeasureWidth = layout.ItemWidth;
            range = GetVisibleRange(layout.Columns, rows, items.Count);
            SetPoolLimit(range.End - range.Start);
            RecycleOutside(gen, range);
        }

        double maxHeight = _rowHeight;
        for (int i = range.Start; i < range.End; i++)
        {
            var existed = _realized.ContainsKey(i);
            if (!existed && createdThisPass >= createBudget)
            {
                deferred = true;
                continue;
            }
            var container = GetOrCreate(gen, items, i);
            if (!existed) createdThisPass++;
            container.Measure(new Size(layout.ItemWidth, double.PositiveInfinity));
            maxHeight = Math.Max(maxHeight, container.DesiredSize.Height);
        }

        if (maxHeight > _rowHeight)
        {
            _rowHeight = maxHeight;
            // 新高度可能改变起始索引，按修正后的范围补齐并回收。
            range = GetVisibleRange(layout.Columns, rows, items.Count);
            RecycleOutside(gen, range);
            for (int i = range.Start; i < range.End; i++)
            {
                var existed = _realized.ContainsKey(i);
                if (!existed && createdThisPass >= createBudget)
                {
                    deferred = true;
                    continue;
                }
                var container = GetOrCreate(gen, items, i);
                if (!existed) createdThisPass++;
                container.Measure(new Size(layout.ItemWidth, double.PositiveInfinity));
            }
        }

        _columns = layout.Columns;
        _itemWidth = layout.ItemWidth;

        if (deferred) ScheduleDeferredRealize();

        var measureMs = Environment.TickCount64 - measureStarted;
        if (measureMs >= 120)
            RuntimeDiagnostics.Note(
                $"grid measure {measureMs}ms items={items.Count} range={range.Start}-{range.End} cols={layout.Columns} created={StatCreated - createdBefore} reused={StatReused - reusedBefore} viewport={_viewport.Width:F0}x{_viewport.Height:F0}");

        return new Size(width, GetTotalHeight(rows));
    }

    private (int Start, int End) GetVisibleRange(int columns, int rows, int count) =>
        GetVisibleRange(_viewport, columns, rows, count);

    private (int Start, int End) GetVisibleRange(Rect viewport, int columns, int rows, int count)
    {
        // 全量模式：一次把整组建完，滚动时不再换容器
        if (KeepAlive)
            return (0, count);

        // 初次布局只需测一个代表项来估计总高度；待框架给出有效视口后再填充。
        if (!_hasViewport || viewport.Width <= 0 || viewport.Height <= 0)
            return (0, 0);

        if (columns <= 0)
            return (0, 0);

        double height = _rowHeight > 0 ? _rowHeight : EstimatedRowHeight;
        double spacing = Math.Max(0, Spacing);
        double stride = height + spacing;
        double buffer = viewport.Height * BufferFraction;
        double top = viewport.Top - buffer;
        double bottom = viewport.Bottom + buffer;
        double totalHeight = rows * height + Math.Max(0, rows - 1) * spacing;

        // 不相交的分组不能通过钳制索引被误判为第一行可见。
        if (bottom <= 0 || top >= totalHeight)
            return (0, 0);

        int firstRow = (int)Math.Clamp(Math.Floor(Math.Max(0, top) / stride), 0, rows);
        int endRow = (int)Math.Clamp(Math.Ceiling(Math.Min(totalHeight, bottom) / stride), firstRow, rows);
        return (Math.Min(count, firstRow * columns), Math.Min(count, endRow * columns));
    }

    private double GetTotalHeight(int rows) =>
        rows > 0 ? rows * (_rowHeight > 0 ? _rowHeight : EstimatedRowHeight)
            + (rows - 1) * Math.Max(0, Spacing) : 0;

    /// <summary>下一轮 Arrange 给换位的容器补一段「从旧槽位滑到新槽位」的动画（只由 Move 置位）。</summary>
    private bool _slideOnArrange;

    /// <summary>下一次换位时不要跟着一起滑的容器（拖拽落点由卡片自己的动画接管）。</summary>
    private Control? _skipSlide;

    /// <summary>指定某一格下一次换位不走容器的滑动动画，用完即清。</summary>
    public void SkipSlideOnce(Control? container) => _skipSlide = container;

    /// <summary>上一次 Arrange 给每个容器放的位置，用来算换位动画的起点。</summary>
    private readonly Dictionary<Control, Point> _arrangedAt = new();

    protected override Size ArrangeOverride(Size finalSize)
    {
        double spacing = Math.Max(0, Spacing);
        double stride = _rowHeight + spacing;
        int columns = Math.Max(1, _columns);
        var slide = _slideOnArrange;
        _slideOnArrange = false;
        var skip = _skipSlide;
        _skipSlide = null;

        foreach (var (index, container) in _realized)
        {
            int row = index / columns;
            int col = index % columns;
            var pos = new Point(col * (_itemWidth + spacing), row * stride);
            container.Arrange(new Rect(pos.X, pos.Y, _itemWidth, _rowHeight > 0 ? _rowHeight : container.DesiredSize.Height));

            if (slide && !ReferenceEquals(container, skip) && _arrangedAt.TryGetValue(container, out var old) &&
                (Math.Abs(old.X - pos.X) > 0.5 || Math.Abs(old.Y - pos.Y) > 0.5))
                SlideInto(container, new Vector(old.X - pos.X, old.Y - pos.Y));

            _arrangedAt[container] = pos;
        }
        return finalSize;
    }

    /// <summary>
    /// 换位滑动：先把容器摆回旧位置（相对新槽位的偏移），下一帧归零，靠 Transform 过渡滑过去。
    /// 结束时清掉临时过渡与位移，不给后续布局留残值。
    /// </summary>
    private static void SlideInto(Control container, Vector offset)
    {
        container.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(220),
                Easing = new Avalonia.Animation.Easings.CubicEaseOut()
            }
        };
        container.RenderTransform = new TranslateTransform(offset.X, offset.Y);

        Dispatcher.UIThread.Post(() =>
        {
            container.RenderTransform = new TranslateTransform(0, 0);
            DispatcherTimer.RunOnce(() =>
            {
                container.ClearValue(Visual.RenderTransformProperty);
                container.ClearValue(Animatable.TransitionsProperty);
            }, TimeSpan.FromMilliseconds(260));
        }, DispatcherPriority.Render);
    }

    private Control GetOrCreate(ItemContainerGenerator gen, IReadOnlyList<object?> items, int index)
    {
        if (_realized.TryGetValue(index, out var existing))
            return existing;

        var item = items[index];
        Control container;
        if (gen.NeedsContainer(item, index, out var recycleKey))
        {
            if (recycleKey is not null && _recyclePool.TryGetValue(recycleKey, out var pool)
                && pool.Count > 0)
            {
                container = pool.Pop();
                StatReused++;
                _pooledCount--;
                if (pool.Count == 0)
                    _recyclePool.Remove(recycleKey);
                // 池里的卡片还带着上一台设备的状态（尤其 .on 的开启渐变）。先挂「暂不复用过渡」的类、
                // 绑好新数据再显示，避免「先亮一下再灭」；下一拍渲染后恢复正常过渡。
                container.Classes.Add(ReuseTransitionClass);
                gen.PrepareItemContainer(container, item, index);
                container.SetCurrentValue(Visual.IsVisibleProperty, true);
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        // 若这一拍里又被回收/复用给别的设备，交给新的那次复用收尾。
                        if (ReferenceEquals(container.DataContext, item))
                            container.Classes.Remove(ReuseTransitionClass);
                    },
                    DispatcherPriority.Background);
            }
            else
            {
                container = gen.CreateContainer(item, index, recycleKey);
                StatCreated++;
                gen.PrepareItemContainer(container, item, index);
                AddInternalChild(container);
                _keys[container] = recycleKey;
            }
            _realized[index] = container;
            gen.ItemContainerPrepared(container, item, index);
        }
        else
        {
            container = (Control)item!;
            if (!_keys.ContainsKey(container))
            {
                gen.PrepareItemContainer(container, item, index);
                AddInternalChild(container);
                _keys[container] = ItemIsOwnContainer;
                _realized[index] = container;
                gen.ItemContainerPrepared(container, item, index);
            }
            container.SetCurrentValue(Visual.IsVisibleProperty, true);
            _realized[index] = container;
        }
        return container;
    }

    private void RecycleOutside(ItemContainerGenerator gen, (int Start, int End) range)
    {
        // 全量模式不回收：滚动时容器留在树上，走 GPU 平移而不是每帧解绑重绑
        if (KeepAlive)
            return;

        _recycleScratch.Clear();
        _recycleScratch.AddRange(_realized.Keys);
        foreach (int index in _recycleScratch)
        {
            // 回收不改写 _realized 的键集合以外的东西；这里按快照遍历，避免边遍历边删。
            if (index < range.Start || index >= range.End)
                Recycle(gen, index);
        }
    }

    private void Recycle(ItemContainerGenerator gen, int index)
    {
        if (!_realized.Remove(index, out var container))
            return;

        var key = _keys[container];
        if (ReferenceEquals(key, ItemIsOwnContainer))
        {
            // Control 项保持已准备状态，不能 Clear 或作为其他项目的容器复用。
            container.SetCurrentValue(Visual.IsVisibleProperty, false);
            return;
        }

        // null recycle key 只表示不能入池，并不免除 ClearItemContainer。
        gen.ClearItemContainer(container);
        if (key is not null && _pooledCount < _poolLimit)
        {
            container.SetCurrentValue(Visual.IsVisibleProperty, false);
            if (!_recyclePool.TryGetValue(key, out var pool))
                _recyclePool[key] = pool = new Stack<Control>();
            pool.Push(container);
            _pooledCount++;
        }
        else
        {
            RemoveInternalChild(container);
            _keys.Remove(container);
        }
    }

    private void SetPoolLimit(int visibleCount)
    {
        // 池上限只升不降：换到小房间时保留大房间建过的卡，切回「全部」直接复用；
        // 上限仍由 Items.Count 和可见数封顶，最大 160 张。
        var desired = Math.Clamp(Math.Max(visibleCount * 2, Items.Count), MinPoolLimit, MaxPoolLimit);
        if (desired > _poolLimit) _poolLimit = desired;
    }

    /// <summary>
    /// 集合换代（切房间 / 筛选 / 搜索）时把容器退回收池，而不是整棵拆掉：
    /// 卡片模板、字体和图标缓存都留在池里，换一组数据只需重新绑 DataContext。
    /// </summary>
    private void RecycleAllForReset()
    {
        var gen = ItemContainerGenerator;
        if (gen is null)
        {
            ClearAll();
            return;
        }

        var oldCount = _realized.Count;
        // 先按旧容器数抬高上限，避免换到空/小列表时把刚建好的大池裁掉。
        _poolLimit = Math.Clamp(Math.Max(_poolLimit, Math.Max(Items.Count, oldCount)), MinPoolLimit, MaxPoolLimit);

        var realized = new List<KeyValuePair<int, Control>>(_realized);
        _realized.Clear();
        _arrangedAt.Clear();
        _skipSlide = null;

        foreach (var (_, container) in realized)
        {
            if (ReferenceEquals(_keys[container], ItemIsOwnContainer))
            {
                container.SetCurrentValue(Visual.IsVisibleProperty, false);
                continue;
            }

            gen.ClearItemContainer(container);
            var key = _keys[container];
            if (key is not null && _pooledCount < _poolLimit)
            {
                container.SetCurrentValue(Visual.IsVisibleProperty, false);
                if (!_recyclePool.TryGetValue(key, out var pool))
                    _recyclePool[key] = pool = new Stack<Control>();
                pool.Push(container);
                _pooledCount++;
            }
            else
            {
                RemoveInternalChild(container);
                _keys.Remove(container);
            }
        }
    }

    /// <summary>这一拍只补了一部分容器：排到下一拍继续，别把整页卡顿堆在同一帧。</summary>
    private void ScheduleDeferredRealize()
    {
        if (_deferredRealizeScheduled) return;
        _deferredRealizeScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _deferredRealizeScheduled = false;
            InvalidateMeasure();
        }, DispatcherPriority.Background);
    }

    private void ClearAll()
    {
        var gen = ItemContainerGenerator;
        var realized = new List<Control>(_realized.Values);
        _realized.Clear();
        foreach (var container in realized)
            if (!ReferenceEquals(_keys[container], ItemIsOwnContainer))
                gen?.ClearItemContainer(container);

        // 池中容器已经 Clear；Control 项不调用 ClearItemContainer。
        foreach (var container in new List<Control>(Children))
            RemoveInternalChild(container);
        _recyclePool.Clear();
        _keys.Clear();
        _arrangedAt.Clear();
        _skipSlide = null;
        _pooledCount = 0;
        _rowHeight = 0;
        _heightMeasureWidth = 0;
    }

    private readonly record struct LayoutInfo(int Columns, int Rows, double ItemWidth);

    private LayoutInfo BuildLayout(double availableWidth, int count)
    {
        double spacing = Math.Max(0, Spacing);
        double minItemWidth = Math.Max(1, MinItemWidth);
        int columns = Math.Max(1, (int)Math.Floor((availableWidth + spacing) / (minItemWidth + spacing)));
        double itemWidth = Math.Max(1, (availableWidth - spacing * (columns - 1)) / columns);
        int rows = (int)Math.Ceiling(count / (double)columns);
        return new LayoutInfo(columns, rows, itemWidth);
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap) => null;

    protected override Control? ScrollIntoView(int index)
    {
        if (_columns > 0 && _rowHeight > 0)
        {
            int row = index / _columns;
            var sv = this.FindAncestorOfType<ScrollViewer>();
            if (sv is not null)
                sv.Offset = new Vector(sv.Offset.X, row * (_rowHeight + Math.Max(0, Spacing)));
        }
        return ContainerFromIndex(index);
    }

    protected override Control? ContainerFromIndex(int index) =>
        _realized.TryGetValue(index, out var container) ? container : null;

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, realized) in _realized)
            if (ReferenceEquals(realized, container))
                return index;
        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers() => _realized.Values;
}
