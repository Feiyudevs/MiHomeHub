// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.ObjectModel;
using Avalonia.Controls;
using MiHomeHub.Models;

namespace MiHomeHub.Controls;

/// <summary>
/// 「数据看板」编辑弹窗里的行排序：拖动逻辑在 <see cref="ReorderListDrag{TRow}"/>，
/// 这里只把行类型钉成 <see cref="TrendCardOptionItem"/>，调用方不用写泛型参数。
/// </summary>
public sealed class TrendCardReorderDrag : ReorderListDrag<TrendCardOptionItem>
{
    public TrendCardReorderDrag(ItemsControl items, ObservableCollection<TrendCardOptionItem> rows, Action commit)
        : base(items, rows, commit)
    {
    }
}
