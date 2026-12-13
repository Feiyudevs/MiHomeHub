// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;

namespace MiHomeHub.Views;

/// <summary>
/// 多键开关某一路的编辑窗：改名、选房间、换图标，三项都只写 app.json。
/// 名字和房间会同步到父卡按键行、按键墙和拆出去的独立卡片；回车保存、Esc 取消。
/// 图标先落在草稿 key 上，点「保存」才搬到正式 key，取消不会动原图。
/// </summary>
public partial class ChannelRenameWindow : Window
{
    private const string DraftScope = "channel-draft";

    private Action<string, string>? _apply;
    private string? _iconKey;
    private string? _draftKey;

    public ChannelRenameWindow()
    {
        InitializeComponent();
        Dialog.CloseCommand = new RelayCommand(Cancel);
        Closed += (_, _) => CleanupDraft();
        Opened += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>填入当前名字、房间、图标和全屋房间候选，并接住确认回调。</summary>
    public void Bind(string initialName, string initialRoom,
        IReadOnlyList<OptionItem> rooms, string? iconKey,
        Action<string, string> apply)
    {
        _apply = apply;
        NameBox.Text = initialName;
        RoomPicker.Options = rooms;
        RoomPicker.SelectedValue = initialRoom;

        _iconKey = iconKey;
        CleanupDraft();
        if (!string.IsNullOrWhiteSpace(iconKey))
        {
            _draftKey = Guid.NewGuid().ToString("N");
            CustomIconStore.Copy(CustomIconStore.ChannelScope, iconKey, DraftScope, _draftKey);
        }
        IconPickButton.IsEnabled = !string.IsNullOrWhiteSpace(iconKey);
        RefreshIconPreview();
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Commit();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Cancel();

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Commit();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Cancel();
            e.Handled = true;
        }
    }

    private async void OnPickIconClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_draftKey)) return;

        var name = (NameBox.Text ?? "").Trim();
        var title = string.IsNullOrWhiteSpace(name) ? "按键图标" : $"按键图标 · {name}";
        var picker = new IconPickerWindow(new CustomIconTarget(
            DraftScope, _draftKey, title,
            Description: "按键图标只存本机，保存按键设置后生效"));

        try
        {
            await picker.ShowDialog(this);
        }
        finally
        {
            RefreshIconPreview();
        }
    }

    private void OnResetIconClick(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_draftKey))
            CustomIconStore.Clear(DraftScope, _draftKey);
        RefreshIconPreview();
    }

    /// <summary>把草稿里的图标回显到小预览；没有就是默认灯泡。</summary>
    private void RefreshIconPreview()
    {
        var icon = string.IsNullOrEmpty(_draftKey)
            ? null
            : CustomIconStore.Get(DraftScope, _draftKey);
        IconPreview.Source = icon?.Image;
        IconPreview.IsVisible = icon is not null;
        DefaultIcon.IsVisible = icon is null;
        IconResetButton.IsVisible = icon is not null;
    }

    private void Commit()
    {
        if (!string.IsNullOrEmpty(_iconKey) && !string.IsNullOrEmpty(_draftKey))
        {
            if (CustomIconStore.Get(DraftScope, _draftKey) is null)
                CustomIconStore.Clear(CustomIconStore.ChannelScope, _iconKey);
            else
                CustomIconStore.Copy(DraftScope, _draftKey, CustomIconStore.ChannelScope, _iconKey);
        }

        CleanupDraft();
        _apply?.Invoke((NameBox.Text ?? "").Trim(), RoomPicker.SelectedValue as string ?? "");
        Close();
    }

    private void Cancel()
    {
        CleanupDraft();
        Close();
    }

    private void CleanupDraft()
    {
        if (string.IsNullOrEmpty(_draftKey)) return;
        CustomIconStore.Clear(DraftScope, _draftKey);
        _draftKey = null;
    }
}
