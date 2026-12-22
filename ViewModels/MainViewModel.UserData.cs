// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services.Profile;

namespace MiHomeHub.ViewModels;

/// <summary>导入弹窗里的一行：类别名 + 是否勾选。备份里没有的类别置灰、默认不勾。</summary>
public partial class UserDataImportOption : ObservableObject
{
    public UserDataImportOption(UserDataCategoryInfo info)
    {
        Category = info.Category;
        Title = info.Title;
        Hint = info.Hint;
        // WebDAV 设置含账号密码、登录信息是本机凭证，导入时默认不勾选，避免误覆盖
        _isSelected = info.Category != UserDataCategory.WebDav && info.Category != UserDataCategory.Login;
        _isAvailable = true;
    }

    public UserDataCategory Category { get; }

    public string Title { get; }

    public string Hint { get; }

    [ObservableProperty] private bool _isSelected;

    [ObservableProperty] private bool _isAvailable;
}

/// <summary>
/// 设置 → 关于 → 数据与备份：把命名、排序、桌面布局、自定义图标等导出成 zip，换电脑再导入。
/// 导出与导入都只操作文件；导入完成后由界面立刻重启应用，静态 Store 才会读到新值。
/// </summary>
public partial class MainViewModel
{
    /// <summary>导入确认弹窗是否打开。</summary>
    [ObservableProperty] private bool _isUserDataImportOpen;

    /// <summary>弹窗顶部的来源说明：系统 · 电脑名 · 导出时间。</summary>
    [ObservableProperty] private string _userDataImportSummary = "";

    /// <summary>导入失败原因，显示在弹窗里。</summary>
    [ObservableProperty] private string _userDataImportError = "";

    /// <summary>备份包里的类别，供弹窗勾选。</summary>
    public ObservableCollection<UserDataImportOption> UserDataImportOptions { get; } = new();

    /// <summary>已确认可导入的备份路径；空串表示当前弹窗没有可用的包。</summary>
    private string _userDataImportPath = "";

    /// <summary>导出：界面挑好保存位置后调用。</summary>
    public void ExportUserData(string path)
    {
        try
        {
            UserDataPackage.Export(path);
            Log($"已导出用户数据：{path}");
            RevealInExplorer(path);
        }
        catch (Exception ex)
        {
            Log("导出备份失败：" + ex.Message);
        }
    }

    /// <summary>导入第一步：读备份包并列出类别，此时不动本机数据。</summary>
    public void PrepareUserDataImport(string path)
    {
        _userDataImportPath = "";
        UserDataImportError = "";
        UserDataImportOptions.Clear();

        try
        {
            var package = UserDataPackage.Inspect(path);
            _userDataImportPath = package.Path;

            var available = new HashSet<UserDataCategory>(package.Categories);
            foreach (var info in UserDataCategoryInfo.All)
            {
                UserDataImportOptions.Add(new UserDataImportOption(info)
                {
                    IsAvailable = available.Contains(info.Category),
                });
            }

            var manifest = package.Manifest;
            var parts = new List<string>();
            if (manifest.Platform.Length > 0) parts.Add(manifest.Platform);
            if (manifest.Machine.Length > 0) parts.Add(manifest.Machine);
            if (manifest.ExportedAt.Length > 0) parts.Add(manifest.ExportedAt);
            UserDataImportSummary = parts.Count > 0 ? "来自 " + string.Join(" · ", parts) : "";
        }
        catch (Exception ex)
        {
            UserDataImportError = "读取备份失败：" + ex.Message;
            UserDataImportSummary = "";
        }

        IsUserDataImportOpen = true;
    }

    [RelayCommand]
    private void CloseUserDataImport()
    {
        IsUserDataImportOpen = false;
        UserDataImportOptions.Clear();
        _userDataImportPath = "";
    }

    /// <summary>
    /// 导入第二步：按勾选类别合并写盘。返回 true 时界面应立即重启应用——
    /// 各个 Store 还在内存里缓存着旧值，继续跑会把导入结果写回去。
    /// </summary>
    public bool CommitUserDataImport()
    {
        if (_userDataImportPath.Length == 0)
        {
            UserDataImportError = "没有可导入的备份";
            return false;
        }

        var selected = UserDataImportOptions
            .Where(o => o.IsSelected && o.IsAvailable)
            .Select(o => o.Category)
            .ToList();
        if (selected.Count == 0)
        {
            UserDataImportError = "至少勾选一个类别";
            return false;
        }

        try
        {
            var result = UserDataPackage.Import(_userDataImportPath, selected);
            IsUserDataImportOpen = false;
            UserDataImportOptions.Clear();
            _userDataImportPath = "";
            Log(result.IconCount > 0
                ? $"已导入 {result.FileCount} 个数据文件、{result.IconCount} 个自定义图标，重启后生效"
                : $"已导入 {result.FileCount} 个数据文件，重启后生效");
            return true;
        }
        catch (Exception ex)
        {
            UserDataImportError = "导入失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>导出完成后把文件在资源管理器 / 访达里选中，给一个看得见的反馈。</summary>
    private static void RevealInExplorer(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                var start = new ProcessStartInfo("open") { UseShellExecute = false };
                start.ArgumentList.Add("-R");
                start.ArgumentList.Add(path);
                Process.Start(start);
            }
        }
        catch
        {
            // 打开失败不影响导出本身
        }
    }
}
