// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MiHomeHub.Controls;

/// <summary>
/// 首页房间宫格的长按拖拽排序。
/// 按住卡片约 0.4 秒进入排序：卡片抬起跟随指针，其余卡片原样留在格子里；
/// 指针压到哪张卡，哪张就淡下去、外面罩一圈落点框，松手把卡片滑进那一格。
///
/// 与 <see cref="CardReorderDrag"/> 的区别：那边按下拖过 4px 就换位（桌面小分区用），
/// 这边必须先长按——首页整张卡点一下是弹控制窗，普通拖动不能被误当成排序。
/// </summary>
public sealed class CardLongPressDrag
{
    /// <summary>按住多久进入排序（毫秒）。太短会跟点击抢，太长会让人以为没反应。</summary>
    private const int HoldMillis = 380;

    /// <summary>长按计时中指针挪超过这个距离（DIP）就放弃：那是在拖窗口 / 选区，不是要排序。</summary>
    private const double HoldSlop = 10;

    /// <summary>落点框离卡片边缘收一点，别顶到圆角。</summary>
    private const double FrameInset = 2;

    private readonly ItemsControl _items;
    private readonly Rectangle _frame;
    private readonly Action<int, int> _commit;

    private bool _pressed;
    private bool _dragging;
    private int _from = -1;
    private int _to = -1;
    private Point _start;
    private IPointer? _pointer;
    private IDisposable? _holdTimer;
    private Control? _container;
    private Control? _card;
    private Cursor? _oldCursor;

    public CardLongPressDrag(ItemsControl items, Rectangle frame, Action<int, int> commit)
    {
        _items = items;
        _frame = frame;
        _commit = commit;

        items.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        items.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        items.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
        items.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Tunnel);
    }

    /// <summary>房间模板拆掉时把挂上的处理器一并摘掉，别让旧宫格被拖住。</summary>
    public void Detach()
    {
        Reset();
        _items.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _items.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _items.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _items.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        // 上一次要是被别处打断过（窗口失焦、捕获被抢），残态在这次按下时清掉
        if (_dragging) Reset();

        if (!e.GetCurrentPoint(_items).Properties.IsLeftButtonPressed) return;
        if (Grid() is not { } grid || grid.Children.Count < 2) return;
        if (!Hit(grid, e.GetPosition(Overlay), out var index, out _)) return;

        var container = grid.Children[index] as Control;
        if (container is null) return;

        // 电源键、「更多」这类卡内按钮按下去是它们自己的活，别把长按排序叠上去
        var card = FindCard(container);
        if (e.Source is Visual source &&
            source.FindAncestorOfType<Button>() is { } hitButton &&
            !ReferenceEquals(hitButton, card))
            return;

        _pressed = true;
        _from = index;
        _to = index;
        _start = e.GetPosition(_items);
        _pointer = e.Pointer;
        _container = container;
        _card = card;

        _holdTimer = DispatcherTimer.RunOnce(() =>
        {
            _holdTimer = null;
            if (_pressed) BeginDrag();
        }, TimeSpan.FromMilliseconds(HoldMillis));
    }

    /// <summary>长按到点：把卡片拎起来，从现在起指针移动不再算点击。</summary>
    private void BeginDrag()
    {
        if (_card is not { } card || _container is not { } container) return;

        // 按住的这几百毫秒里列表可能刚被刷新重建过：容器已经换人，这次就别拖了
        if (Grid() is not { } grid)
        {
            Reset();
            return;
        }
        var index = grid.Children.IndexOf(container);
        if (index < 0)
        {
            Reset();
            return;
        }
        _from = index;
        _to = index;

        _dragging = true;

        // 先弹一下再跟手：缩放交给卡片自带的 Transform 过渡，位移一上来就关过渡避免果冻
        card.RenderTransformOrigin = RelativePoint.Center;
        card.RenderTransform = new ScaleTransform(1.045, 1.045);
        container.Classes.Add("drag-lift");
        container.ZIndex = 1000;

        _oldCursor = card.Cursor;
        card.Cursor = new Cursor(StandardCursorType.SizeAll);
        _pointer?.Capture(_items);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed && !_dragging)
        {
            var p0 = e.GetPosition(_items);
            if (Math.Abs(p0.X - _start.X) > HoldSlop || Math.Abs(p0.Y - _start.Y) > HoldSlop)
            {
                // 还没长按就滑走了：这一次是普通按压 / 拖动，不进排序
                CancelHold();
            }
            return;
        }

        if (!_dragging) return;
        if (!e.GetCurrentPoint(_items).Properties.IsLeftButtonPressed)
        {
            Finish(commit: true);
            return;
        }

        var delta = e.GetPosition(_items) - _start;
        if (_card is { } card)
        {
            card.Transitions = null;
            card.RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(1.045, 1.045),
                    new TranslateTransform(delta.X, delta.Y)
                }
            };
        }

        UpdateDrop(e.GetPosition(Overlay));
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging)
        {
            CancelHold();
            _pressed = false;
            return;
        }

        // 拎起之后这一下就不再算点击：否则松手会弹出控制窗
        e.Handled = true;
        Finish(commit: true);
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragging) return;
        // 我们自己接管捕获时，卡片按钮会收到一次「捕获丢失」；那不是打断
        if (ReferenceEquals(e.Pointer.Captured, _items)) return;
        // 拖动中捕获被抢（切窗、弹窗）：不提交，卡片滑回原位
        Finish(commit: false);
    }

    /// <summary>
    /// 松手：先把卡片停到「当前视觉位置」，提交换位后布局已经把它挪到新格子里，
    /// 再让它从旧位置滑过去——看起来就是卡片自己飞进了那一格。
    /// </summary>
    private void Finish(bool commit)
    {
        var from = _from;
        var to = _to;
        var card = _card;
        var container = _container;
        var overlayPos = card?.TranslatePoint(new Point(0, 0), Overlay) ?? default;
        var insert = commit && card is not null && from >= 0 && to >= 0 && to != from;

        // 先停拖动状态（指针还回去、落点收起来），落位动画单独走
        ReleasePointer();
        SetTarget(to, false);
        HideFrame();

        if (card is null)
        {
            ClearDragState();
            return;
        }

        card.ClearValue(InputElement.CursorProperty);
        if (_oldCursor is not null) card.Cursor = _oldCursor;

        if (!insert)
        {
            // 没换位：原地滑回去（不提交，只收尾）
            Settle(card, container, TimeSpan.FromMilliseconds(180));
            ClearDragState();
            return;
        }

        // 被拖的这一格不跟别的容器一起滑：它由下面这段自己飞过去
        if (Grid() is VirtualizingAdaptiveGridPanel panel) panel.SkipSlideOnce(container);

        _commit(from, to);
        _items.UpdateLayout();

        var target = card.TranslatePoint(new Point(0, 0), Overlay) ?? default;
        var offset = overlayPos - target;

        card.RenderTransform = new TransformGroup
        {
            Children =
            {
                new ScaleTransform(1.045, 1.045),
                new TranslateTransform(offset.X, offset.Y)
            }
        };
        card.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(210),
                Easing = new CubicEaseOut()
            }
        };

        Dispatcher.UIThread.Post(() =>
        {
            card.RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) }
            };
            Settle(card, container, TimeSpan.FromMilliseconds(240));
        }, DispatcherPriority.Render);

        ClearDragState();
    }

    /// <summary>
    /// 落位收尾：动画走完再摘掉卡片上的临时过渡、抬起态与高层级，
    /// 期间保持抬起的阴影和 z 序，卡片飞过去时不会被邻卡盖住。
    /// </summary>
    private static void Settle(Control card, Control? container, TimeSpan delay)
    {
        card.Transitions = new Transitions
        {
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut()
            }
        };

        Dispatcher.UIThread.Post(() =>
        {
            card.RenderTransform = new TransformGroup
            {
                Children = { new ScaleTransform(1, 1), new TranslateTransform(0, 0) }
            };
        }, DispatcherPriority.Render);

        DispatcherTimer.RunOnce(() =>
        {
            card.ClearValue(Visual.RenderTransformProperty);
            card.ClearValue(Animatable.TransitionsProperty);
            if (container is not null)
            {
                container.Classes.Remove("drag-lift");
                container.ZIndex = 0;
            }
        }, delay);
    }

    /// <summary>落点：指针压到哪张卡就把那一格圈出来；同一张不重复圈。</summary>
    private void UpdateDrop(Point p)
    {
        if (Grid() is not { } grid || !Hit(grid, p, out var index, out var cell))
        {
            _to = -1;
            HideFrame();
            return;
        }

        if (index != _to)
        {
            SetTarget(_to, false);
            _to = index;
            // 还压在自己原来的格子上：不点亮，免得把被拖的卡自己也压暗
            if (index != _from) SetTarget(_to, true);
        }

        _frame.IsVisible = index != _from;
        if (!_frame.IsVisible) return;

        // 落点框贴着卡片本体（容器里还带 8 的外距），不是整个格子
        var rect = Container(index) is { } container && TryRect(FindCard(container), out var cardRect)
            ? cardRect
            : cell;

        _frame.Width = Math.Max(20, rect.Width - FrameInset * 2);
        _frame.Height = Math.Max(20, rect.Height - FrameInset * 2);
        Canvas.SetLeft(_frame, rect.X + FrameInset);
        Canvas.SetTop(_frame, rect.Y + FrameInset);
    }

    private void SetTarget(int index, bool on)
    {
        if (index < 0 || Container(index) is not { } container) return;
        if (on) container.Classes.Add("drop-target");
        else container.Classes.Remove("drop-target");
    }

    private void HideFrame() => _frame.IsVisible = false;

    private void CancelHold()
    {
        _pressed = false;
        _holdTimer?.Dispose();
        _holdTimer = null;
    }

    /// <summary>把指针捕获还回去；先落 _dragging，捕获丢失的同步回调就不会被当成打断。</summary>
    private void ReleasePointer()
    {
        var pointer = _pointer;
        _pointer = null;
        _dragging = false;
        pointer?.Capture(null);
    }

    private void ClearDragState()
    {
        _pressed = false;
        _dragging = false;
        _from = -1;
        _to = -1;
        _card = null;
        _container = null;
        _oldCursor = null;
    }

    /// <summary>彻底复位：拖动残态、落点框、指针捕获与卡片上的临时变换一起清掉。</summary>
    private void Reset()
    {
        CancelHold();
        ReleasePointer();
        SetTarget(_to, false);
        HideFrame();

        if (_card is { } card)
        {
            card.ClearValue(Visual.RenderTransformProperty);
            card.ClearValue(Animatable.TransitionsProperty);
            card.ClearValue(InputElement.CursorProperty);
            if (_oldCursor is not null) card.Cursor = _oldCursor;
        }

        if (_container is { } container)
        {
            container.Classes.Remove("drag-lift");
            container.ZIndex = 0;
        }

        ClearDragState();
    }

    /// <summary>宫格面板：首页每个房间是虚拟化那款，别处也可能用普通自适应宫格。</summary>
    private Panel? Grid() =>
        _items.GetVisualDescendants()
            .OfType<Panel>()
            .FirstOrDefault(p => p is AdaptiveGridPanel or VirtualizingAdaptiveGridPanel);

    private Control? Container(int index)
    {
        if (Grid() is not { } grid || index < 0 || index >= grid.Children.Count) return null;
        return grid.Children[index] as Control;
    }

    /// <summary>容器里的那张设备卡：优先认 DevCard 的按钮，退而求其次认容器本身。</summary>
    private static Control FindCard(Control container) =>
        container.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("DevCard")) ?? container;

    /// <summary>落点框所在的浮层（房间模板里的 Canvas），坐标一律换成相对它来算。</summary>
    private Visual Overlay => _frame.Parent as Visual ?? _items;

    /// <summary>指针落在哪一格：只认命中矩形，按不到卡就不起拖。</summary>
    private bool Hit(Panel grid, Point p, out int index, out Rect rect)
    {
        index = -1;
        rect = default;

        for (var i = 0; i < grid.Children.Count; i++)
        {
            if (!TryRect(grid.Children[i], out var r) || !r.Contains(p)) continue;
            index = i;
            rect = r;
            return true;
        }
        return false;
    }

    private bool TryRect(Visual v, out Rect rect)
    {
        rect = default;
        if (v.TranslatePoint(new Point(0, 0), Overlay) is not Point pos) return false;
        rect = new Rect(pos, v.Bounds.Size);
        return true;
    }
}
