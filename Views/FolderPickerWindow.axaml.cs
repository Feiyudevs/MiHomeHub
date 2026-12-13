// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;
using MiHomeHub.Services.Setup;
using MiHomeHub.ViewModels;

namespace MiHomeHub.Views;

/// <summary>
/// 安装位置选择窗：常用位置 + 盘符 + 子文件夹逐层进入，也可以直接粘贴路径回车。
/// 不走系统的文件夹对话框——IFileOpenDialog 会把机器上的第三方 Shell 扩展加载进安装器进程，
/// 个别 Win11 机器上点「更改」就整窗无响应；安装器全程只用自己画的选择窗。
/// </summary>
public partial class FolderPickerWindow : Window
{
    private const int EnumerateTimeoutMs = 10_000;

    private readonly string? _initialPath;
    private string _current = string.Empty;
    private int _navToken;

    public FolderPickerWindow() : this(null)
    {
    }

    public FolderPickerWindow(string? initialPath)
    {
        _initialPath = initialPath;
        InitializeComponent();
        WindowIconHelper.Apply(this);
        Dialog.CloseCommand = new RelayCommand(Cancel);
        Opened += OnOpened;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        await LoadQuickPlacesAsync();
        await NavigateAsync(ResolveStart(_initialPath));
    }

    // ────────────────────────────── 左栏：常用位置与盘符 ──────────────────────────────

    private async Task LoadQuickPlacesAsync()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var quick = new List<FolderEntry>();
        AddQuick(quick, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddQuick(quick, "下载", Path.Combine(profile, "Downloads"));
        AddQuick(quick, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        QuickItems.ItemsSource = quick;

        try
        {
            DriveItems.ItemsSource = await Task.Run(EnumerateDrives);
        }
        catch
        {
            DriveItems.ItemsSource = Array.Empty<FolderEntry>();
        }
    }

    private static void AddQuick(List<FolderEntry> list, string name, string path)
    {
        try
        {
            if (Directory.Exists(path)) list.Add(new FolderEntry(name, path));
        }
        catch
        {
            // 某些重定向目录读一下就可能抛，跳过
        }
    }

    /// <summary>盘符在后台线程取：空光驱/睡着的移动盘读 IsReady 会等上几秒。</summary>
    private static List<FolderEntry> EnumerateDrives()
    {
        var list = new List<FolderEntry>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network)) continue;

                var letter = drive.Name.TrimEnd('\\');
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel.Trim();
                list.Add(new FolderEntry($"{label} ({letter})", drive.RootDirectory.FullName, isDrive: true));
            }
            catch
            {
                // 未就绪的盘读属性会抛，跳过
            }
        }

        return list;
    }

    // ────────────────────────────── 导航 ──────────────────────────────

    /// <summary>起始目录：优先安装位置本身，不存在就退到它的父级；再不行用用户目录。</summary>
    private static string ResolveStart(string? initialPath)
    {
        var candidates = new List<string?>();
        if (!string.IsNullOrWhiteSpace(initialPath)) candidates.Add(initialPath);
        candidates.Add(SetupPaths.DefaultRoot);
        candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                var full = SetupFiles.Normalize(candidate);
                if (Directory.Exists(full)) return full;

                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) return parent;
            }
            catch
            {
                // 换下一个候选
            }
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private async Task NavigateAsync(string path)
    {
        string full;
        try
        {
            full = SetupFiles.Normalize(path);
        }
        catch
        {
            SetStatus("这个路径不可用");
            return;
        }

        if (!Directory.Exists(full))
        {
            SetStatus("文件夹不存在：" + full);
            return;
        }

        // 连续点几层时只认最后一次结果，慢盘上回来的旧目录不会把界面顶回去
        var token = ++_navToken;
        _current = full;
        TxtPath.Text = full;
        BtnUp.IsEnabled = Path.GetDirectoryName(full) is not null;
        SetStatus("正在读取…");

        List<FolderEntry>? entries = null;
        string? error = null;
        try
        {
            entries = await Task.Run(() => EnumerateFolders(full))
                .WaitAsync(TimeSpan.FromMilliseconds(EnumerateTimeoutMs));
        }
        catch (TimeoutException)
        {
            error = "这个文件夹响应太慢，换一个位置试试";
        }
        catch (Exception ex)
        {
            error = "无法读取：" + Friendly(ex);
        }

        if (token != _navToken) return;

        if (entries is null)
        {
            FolderItems.ItemsSource = Array.Empty<FolderEntry>();
            TxtEmpty.IsVisible = false;
            SetStatus(error);
            return;
        }

        FolderItems.ItemsSource = entries;
        TxtEmpty.IsVisible = entries.Count == 0;
        SetStatus(entries.Count == 0 ? string.Empty : $"{entries.Count} 个文件夹");
    }

    /// <summary>只列一层文件夹。隐藏/系统/链接占位都不列：链接进了也装不了（安装事务拒绝这类路径）。</summary>
    private static List<FolderEntry> EnumerateFolders(string path)
    {
        var list = new List<FolderEntry>();
        var dirs = new DirectoryInfo(path).GetDirectories();
        foreach (var dir in dirs)
        {
            try
            {
                var attrs = dir.Attributes;
                if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                    continue;
            }
            catch
            {
                continue;
            }

            list.Add(new FolderEntry(dir.Name, dir.FullName));
        }

        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return list;
    }

    private static string Friendly(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "没有访问权限",
        DirectoryNotFoundException => "文件夹已被移动或删除",
        _ => ex.Message,
    };

    // ────────────────────────────── 交互 ──────────────────────────────

    private void OnQuickClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FolderEntry entry)
            _ = NavigateAsync(entry.Path);
    }

    private void OnFolderClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FolderEntry entry)
            _ = NavigateAsync(entry.Path);
    }

    private void OnUpClick(object? sender, RoutedEventArgs e)
    {
        var parent = Path.GetDirectoryName(_current);
        if (!string.IsNullOrEmpty(parent)) _ = NavigateAsync(parent);
    }

    private void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = NavigateAsync(TxtPath.Text ?? string.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(_current);

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Cancel();

    private void Cancel() => Close(null);

    private void SetStatus(string? text) => TxtStatus.Text = text ?? string.Empty;
}
