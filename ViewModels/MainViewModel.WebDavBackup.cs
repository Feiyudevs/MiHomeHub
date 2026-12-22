// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Services;
using MiHomeHub.Services.Profile;
using MiHomeHub.Services.WebDav;

namespace MiHomeHub.ViewModels;

/// <summary>云端备份内容的一项（设置页勾选与还原页勾选共用）。</summary>
public partial class WebDavCategoryOption : ObservableObject
{
    public WebDavCategoryOption(UserDataCategoryInfo info, bool selected)
    {
        Category = info.Category;
        Title = info.Title;
        Hint = info.Hint;
        _isSelected = selected;
    }

    public UserDataCategory Category { get; }

    public string Title { get; }

    public string Hint { get; }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>备份包里的登录账号（只含 uid、昵称与是否当前账号，用于勾选备份 / 还原）。</summary>
public partial class WebDavLoginAccountOption : ObservableObject
{
    public WebDavLoginAccountOption(string uid, string label, bool active, bool selected)
    {
        Uid = uid;
        Label = (label ?? "").Trim();
        IsActive = active;
        _isSelected = selected;
    }

    public string Uid { get; }

    public string Label { get; }

    public bool IsActive { get; }

    public string DisplayLabel => Label.Length > 0 ? $"{Label}（{Uid}）" : Uid;

    public string Hint => IsActive ? "备份时的当前登录账号，还原后直接登录" : "已保存的账号";

    [ObservableProperty] private bool _isSelected;
}

/// <summary>
/// 设置 → 关于 → 数据与备份 → 云端备份（WebDAV）：手动备份、按分类还原远端备份。
/// 所有网络操作都走 <see cref="WebDavBackupService"/>，界面只保留状态与结果。
/// </summary>
public partial class MainViewModel
{
    [ObservableProperty] private bool _isWebDavDialogOpen;
    [ObservableProperty] private bool _isWebDavBackupOpen;
    [ObservableProperty] private bool _isWebDavRestoreOpen;
    [ObservableProperty] private bool _isWebDavBusy;
    [ObservableProperty] private bool _isWebDavRestoreLoading;

    [ObservableProperty] private string _webDavUrl = "";
    [ObservableProperty] private string _webDavUsername = "";
    [ObservableProperty] private string _webDavPassword = "";
    [ObservableProperty] private string _webDavRemoteDir = WebDavBackupStore.DefaultRemoteDir;
    [ObservableProperty] private string _webDavDeviceName = "";
    [ObservableProperty] private string _webDavKeepCountText = "0";

    [ObservableProperty] private string _webDavStatus = "";

    [ObservableProperty] private string _webDavRestoreStatus = "";
    [ObservableProperty] private string _webDavRestoreError = "";
    [ObservableProperty] private WebDavRemoteBackup? _selectedWebDavRemoteBackup;
    [ObservableProperty] private bool _hasSelectedWebDavBackup;
    [ObservableProperty] private bool _webDavRestoreCanCommit;
    [ObservableProperty] private bool _isWebDavRestoreConfirmOpen;
    [ObservableProperty] private string _webDavRestoreSummary = "";
    [ObservableProperty] private bool _showWebDavLoginAccounts;
    [ObservableProperty] private bool _showWebDavNoLoginAccounts;
    [ObservableProperty] private bool _showWebDavRestoreAccounts;
    [ObservableProperty] private bool _isWebDavSettingsExpanded;
    [ObservableProperty] private bool _isWebDavContentExpanded;
    [ObservableProperty] private string _webDavSettingsSummary = "";
    [ObservableProperty] private string _webDavContentSummary = "";

    public ObservableCollection<WebDavCategoryOption> WebDavCategories { get; } = new();

    public ObservableCollection<WebDavRemoteBackup> WebDavRemoteBackups { get; } = new();

    public ObservableCollection<WebDavCategoryOption> WebDavRestoreOptions { get; } = new();

    public ObservableCollection<WebDavLoginAccountOption> WebDavLoginAccounts { get; } = new();

    public ObservableCollection<WebDavLoginAccountOption> WebDavRestoreAccounts { get; } = new();

    public string WebDavSettingsToggleText => IsWebDavSettingsExpanded ? "收起" : "展开";

    public string WebDavContentToggleText => IsWebDavContentExpanded ? "收起" : "展开";

    partial void OnIsWebDavSettingsExpandedChanged(bool value)
        => OnPropertyChanged(nameof(WebDavSettingsToggleText));

    partial void OnIsWebDavContentExpandedChanged(bool value)
        => OnPropertyChanged(nameof(WebDavContentToggleText));

    [RelayCommand]
    private void ToggleWebDavSettings() => IsWebDavSettingsExpanded = !IsWebDavSettingsExpanded;

    [RelayCommand]
    private void ToggleWebDavContent() => IsWebDavContentExpanded = !IsWebDavContentExpanded;

    private WebDavInspectResult? _webDavInspect;
    private string _webDavInspectPath = "";
    private int _webDavInspectSeq;

    /// <summary>设置页打开、弹窗打开时从磁盘读一遍配置与上次备份结果。</summary>
    public void ReloadWebDavState()
    {
        var config = WebDavBackupStore.Load();
        WebDavUrl = config.Url;
        WebDavUsername = config.Username;
        WebDavPassword = config.Password;
        WebDavRemoteDir = config.RemoteDir;
        WebDavDeviceName = config.DeviceName;
        WebDavKeepCountText = config.KeepCount.ToString(CultureInfo.InvariantCulture);

        var selected = config.SelectedCategories();
        WebDavCategories.Clear();
        foreach (var info in UserDataCategoryInfo.All)
        {
            var option = new WebDavCategoryOption(info, selected.Contains(info.Category));
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(WebDavCategoryOption.IsSelected)) return;
                if (info.Category == UserDataCategory.Login) UpdateWebDavLoginAccountVisibility();
                UpdateWebDavContentSummary();
            };
            WebDavCategories.Add(option);
        }

        WebDavLoginAccounts.Clear();
        foreach (var record in AccountStore.Load())
        {
            if (string.IsNullOrWhiteSpace(record.Uid)) continue;
            var on = !config.LoginAccountSelection.TryGetValue(record.Uid, out var saved) || saved;
            WebDavLoginAccounts.Add(new WebDavLoginAccountOption(
                record.Uid, record.NickName, record.Uid == AccountStore.ActiveUid, on));
        }
        UpdateWebDavLoginAccountVisibility();
        UpdateWebDavSettingsSummary();
        UpdateWebDavContentSummary();
    }

    private void UpdateWebDavLoginAccountVisibility()
    {
        var loginSelected = WebDavCategories.Any(o => o.Category == UserDataCategory.Login && o.IsSelected);
        ShowWebDavLoginAccounts = loginSelected;
        ShowWebDavNoLoginAccounts = loginSelected && WebDavLoginAccounts.Count == 0;
    }

    private void UpdateWebDavSettingsSummary()
    {
        var url = (WebDavUrl ?? "").Trim();
        var device = (WebDavDeviceName ?? "").Trim();
        WebDavSettingsSummary = url.Length == 0
            ? "尚未配置 WebDAV 服务器"
            : device.Length > 0 ? $"{url} · 设备：{device}" : url;
    }

    private void UpdateWebDavContentSummary()
    {
        var titles = WebDavCategories.Where(o => o.IsSelected).Select(o => o.Title).ToList();
        WebDavContentSummary = titles.Count == 0
            ? "未选择备份内容"
            : $"已选 {titles.Count} 项：{string.Join("、", titles)}";
    }

    private bool TryReadWebDavInputs(bool requireUrl, bool requireLoginAccounts,
        out WebDavBackupConfig config, out string error)
    {
        config = WebDavBackupStore.Load();
        error = "";

        var keepText = (WebDavKeepCountText ?? "").Trim();
        if (keepText.Length == 0)
        {
            config.KeepCount = 0;
        }
        else if (!int.TryParse(keepText, NumberStyles.None, CultureInfo.InvariantCulture, out var keep) || keep < 0)
        {
            error = "保留备份数量需为非负整数，留空表示不限制";
            return false;
        }
        else
        {
            config.KeepCount = keep;
        }

        config.Url = (WebDavUrl ?? "").Trim();
        config.Username = (WebDavUsername ?? "").Trim();
        config.Password = WebDavPassword ?? "";
        config.RemoteDir = (WebDavRemoteDir ?? "").Trim();
        config.DeviceName = (WebDavDeviceName ?? "").Trim();

        var categories = WebDavCategories.Where(o => o.IsSelected).Select(o => o.Category).ToList();
        if (categories.Count == 0)
        {
            error = "至少选择一个备份内容";
            return false;
        }

        if (WebDavLoginAccounts.Count > 0)
        {
            var loginSelection = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var option in WebDavLoginAccounts) loginSelection[option.Uid] = option.IsSelected;
            config.LoginAccountSelection = loginSelection;
        }
        // 只有真正备份登录信息时才要求本机有已登录账号；保存配置、测试连接、从云端还原
        // 都不依赖本机登录状态（退出登录后仍要能从云端还原账号回来）。
        if (requireLoginAccounts && categories.Contains(UserDataCategory.Login))
        {
            if (WebDavLoginAccounts.Count == 0)
            {
                error = "当前未登录，没有可备份的登录账号；可取消勾选「登录信息」后再备份，或登录后再试";
                return false;
            }
            if (!WebDavLoginAccounts.Any(o => o.IsSelected))
            {
                error = "至少选择一个要备份的登录账号";
                return false;
            }
        }

        config.SetSelectedCategories(categories);

        var validate = WebDavBackupService.ValidateConfig(config, requireUrl);
        if (validate.Length > 0)
        {
            error = validate;
            return false;
        }
        return true;
    }

    [RelayCommand]
    private void OpenWebDavBackup()
    {
        ReloadWebDavState();
        WebDavStatus = "";
        IsWebDavSettingsExpanded = string.IsNullOrWhiteSpace(WebDavUrl);
        IsWebDavContentExpanded = true;
        IsWebDavRestoreOpen = false;
        IsWebDavBackupOpen = true;
        IsWebDavDialogOpen = true;
    }

    [RelayCommand]
    private void CloseWebDavBackup()
    {
        if (IsWebDavBusy) return;
        IsWebDavBackupOpen = false;
        IsWebDavDialogOpen = false;
        WebDavStatus = "";
    }

    [RelayCommand]
    private void SaveWebDavConfig()
    {
        if (!TryReadWebDavInputs(false, false, out var config, out var error))
        {
            WebDavStatus = error;
            return;
        }

        try
        {
            WebDavBackupStore.Save(config);
            UpdateWebDavSettingsSummary();
            UpdateWebDavContentSummary();
            WebDavStatus = "配置已保存";
            Log("云端备份配置已保存");
        }
        catch (Exception ex)
        {
            WebDavStatus = "保存失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task TestWebDavConnectionAsync()
    {
        if (IsWebDavBusy) return;
        if (!TryReadWebDavInputs(true, false, out var config, out var error))
        {
            WebDavStatus = error;
            return;
        }

        try
        {
            WebDavBackupStore.Save(config);
            IsWebDavBusy = true;
            WebDavStatus = "正在测试连接…";
            await WebDavBackupService.TestConnectionAsync(config);
            WebDavStatus = "连接成功";
            Log("WebDAV 连接测试成功");
        }
        catch (Exception ex)
        {
            WebDavStatus = "连接失败：" + ex.Message;
            Log("WebDAV 连接测试失败：" + ex.Message);
        }
        finally
        {
            IsWebDavBusy = false;
        }
    }

    [RelayCommand]
    private async Task BackupWebDavAsync()
    {
        if (IsWebDavBusy) return;
        if (!TryReadWebDavInputs(true, true, out var config, out var error))
        {
            WebDavStatus = error;
            return;
        }

        try
        {
            WebDavBackupStore.Save(config);
            IsWebDavBusy = true;
            WebDavStatus = "正在备份…";
            var result = await WebDavBackupService.BackupAsync(config);
            WebDavStatus = result.Message;
            Log(result.Message);
        }
        catch (Exception ex)
        {
            WebDavStatus = "备份失败：" + ex.Message;
            Log("云端备份失败：" + ex.Message);
        }
        finally
        {
            IsWebDavBusy = false;
        }
    }

    [RelayCommand]
    private void OpenWebDavRestore()
    {
        if (IsWebDavBusy) return;
        if (!TryReadWebDavInputs(true, false, out var config, out var error))
        {
            WebDavStatus = error;
            return;
        }

        try
        {
            WebDavBackupStore.Save(config);
        }
        catch (Exception ex)
        {
            WebDavStatus = "保存失败：" + ex.Message;
            return;
        }

        IsWebDavBackupOpen = false;
        IsWebDavRestoreOpen = true;
        IsWebDavDialogOpen = true;
        ResetWebDavRestoreState();
        _ = RefreshWebDavBackupsAsync();
    }

    [RelayCommand]
    private void CloseWebDavRestore()
    {
        if (IsWebDavBusy) return;
        IsWebDavRestoreOpen = false;
        IsWebDavDialogOpen = false;
        ResetWebDavRestoreState();
    }

    private void ResetWebDavRestoreState()
    {
        _webDavInspectSeq++;
        WebDavBackupService.DeleteLocalCache(_webDavInspectPath);
        _webDavInspectPath = "";
        _webDavInspect = null;

        SelectedWebDavRemoteBackup = null;
        WebDavRemoteBackups.Clear();
        WebDavRestoreOptions.Clear();
        WebDavRestoreAccounts.Clear();
        WebDavRestoreError = "";
        WebDavRestoreStatus = "选择一份备份查看可还原的分类";
        WebDavRestoreSummary = "";
        HasSelectedWebDavBackup = false;
        WebDavRestoreCanCommit = false;
        ShowWebDavRestoreAccounts = false;
        IsWebDavRestoreConfirmOpen = false;
    }

    [RelayCommand]
    private async Task RefreshWebDavBackupsAsync()
    {
        if (IsWebDavBusy) return;

        // 保留当前选中的文件缓存，重新读取列表后再由选中项变化触发解析
        _webDavInspectSeq++;
        WebDavBackupService.DeleteLocalCache(_webDavInspectPath);
        _webDavInspectPath = "";
        _webDavInspect = null;
        SelectedWebDavRemoteBackup = null;
        WebDavRestoreOptions.Clear();
        WebDavRestoreAccounts.Clear();
        WebDavRestoreError = "";
        HasSelectedWebDavBackup = false;
        WebDavRestoreCanCommit = false;
        ShowWebDavRestoreAccounts = false;
        IsWebDavRestoreConfirmOpen = false;
        WebDavRemoteBackups.Clear();

        try
        {
            IsWebDavBusy = true;
            IsWebDavRestoreLoading = true;
            WebDavRestoreStatus = "正在读取云端备份…";
            var list = await WebDavBackupService.ListRemoteBackupsAsync(WebDavBackupStore.Load());
            foreach (var item in list) WebDavRemoteBackups.Add(item);
            WebDavRestoreStatus = list.Count == 0 ? "远端目录没有备份文件" : "选择一份备份查看可还原的分类";
        }
        catch (Exception ex)
        {
            WebDavRestoreError = "读取失败：" + ex.Message;
            WebDavRestoreStatus = "";
        }
        finally
        {
            IsWebDavRestoreLoading = false;
            IsWebDavBusy = false;
        }
    }

    partial void OnSelectedWebDavRemoteBackupChanged(WebDavRemoteBackup? value)
    {
        _webDavInspectSeq++;
        WebDavBackupService.DeleteLocalCache(_webDavInspectPath);
        _webDavInspectPath = "";
        _webDavInspect = null;
        WebDavRestoreOptions.Clear();
        WebDavRestoreAccounts.Clear();
        WebDavRestoreError = "";
        WebDavRestoreSummary = "";
        ShowWebDavRestoreAccounts = false;
        IsWebDavRestoreConfirmOpen = false;
        HasSelectedWebDavBackup = value is not null;
        WebDavRestoreCanCommit = false;

        if (value is null) return;
        _ = InspectWebDavBackupAsync(value);
    }

    private async Task InspectWebDavBackupAsync(WebDavRemoteBackup backup)
    {
        var seq = ++_webDavInspectSeq;
        try
        {
            IsWebDavRestoreLoading = true;
            WebDavRestoreStatus = "正在解析备份内容…";
            var result = await WebDavBackupService.InspectRemoteAsync(WebDavBackupStore.Load(), backup.Name);
            if (seq != _webDavInspectSeq)
            {
                WebDavBackupService.DeleteLocalCache(result.LocalPath);
                return;
            }

            _webDavInspect = result;
            _webDavInspectPath = result.LocalPath;
            PopulateWebDavRestoreOptions(result);
            WebDavRestoreStatus = "选择要还原的分类";
        }
        catch (Exception ex)
        {
            if (seq != _webDavInspectSeq) return;
            WebDavRestoreError = "解析失败：" + ex.Message;
            WebDavRestoreStatus = "";
            WebDavRestoreOptions.Clear();
            WebDavRestoreCanCommit = false;
        }
        finally
        {
            if (seq == _webDavInspectSeq) IsWebDavRestoreLoading = false;
        }
    }

    private void PopulateWebDavRestoreOptions(WebDavInspectResult result)
    {
        WebDavRestoreOptions.Clear();
        var available = new HashSet<UserDataCategory>(result.Package.Categories);
        foreach (var info in UserDataCategoryInfo.All)
        {
            if (!available.Contains(info.Category)) continue;
            // WebDAV 设置含账号密码、登录信息是本机凭证，还原默认不勾选，避免误覆盖
            var option = new WebDavCategoryOption(info,
                info.Category != UserDataCategory.WebDav && info.Category != UserDataCategory.Login);
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(WebDavCategoryOption.IsSelected)) return;
                UpdateWebDavRestoreAccountVisibility();
                UpdateWebDavRestoreCanCommit();
            };
            WebDavRestoreOptions.Add(option);
        }

        WebDavRestoreAccounts.Clear();
        foreach (var account in result.Package.Manifest.Accounts)
        {
            if (string.IsNullOrWhiteSpace(account.Uid)) continue;
            var option = new WebDavLoginAccountOption(account.Uid, account.Label, account.Active, selected: true);
            option.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(WebDavLoginAccountOption.IsSelected))
                    UpdateWebDavRestoreCanCommit();
            };
            WebDavRestoreAccounts.Add(option);
        }
        UpdateWebDavRestoreAccountVisibility();
        UpdateWebDavRestoreCanCommit();
    }

    private void UpdateWebDavRestoreAccountVisibility()
    {
        var loginSelected = WebDavRestoreOptions.Any(o => o.Category == UserDataCategory.Login && o.IsSelected);
        ShowWebDavRestoreAccounts = loginSelected && WebDavRestoreAccounts.Count > 0;
    }

    private void UpdateWebDavRestoreCanCommit()
    {
        var loginSelected = WebDavRestoreOptions.Any(o => o.Category == UserDataCategory.Login && o.IsSelected);
        var accountsOk = !loginSelected || WebDavRestoreAccounts.Count == 0 ||
                         WebDavRestoreAccounts.Any(o => o.IsSelected);
        WebDavRestoreCanCommit = _webDavInspect is not null &&
                                  !IsWebDavBusy &&
                                  WebDavRestoreOptions.Any(o => o.IsSelected) &&
                                  accountsOk;
    }

    [RelayCommand]
    private void AskWebDavRestore()
    {
        if (_webDavInspect is null || IsWebDavBusy) return;
        var titles = WebDavRestoreOptions.Where(o => o.IsSelected).Select(o => o.Title).ToList();
        if (titles.Count == 0) return;

        var loginSelected = WebDavRestoreOptions.Any(o => o.Category == UserDataCategory.Login && o.IsSelected);
        var accountNames = loginSelected && WebDavRestoreAccounts.Count > 0
            ? WebDavRestoreAccounts.Where(o => o.IsSelected).Select(o => o.DisplayLabel).ToList()
            : new List<string>();
        var accountLine = accountNames.Count > 0 ? "\n登录账号：" + string.Join("、", accountNames) : "";
        WebDavRestoreSummary = "将还原以下内容：" + string.Join("、", titles) + accountLine +
                               "\n\n将覆盖本机对应配置，还原前会自动备份本机当前配置。\n还原完成后需重启应用生效。";
        IsWebDavRestoreConfirmOpen = true;
    }

    [RelayCommand]
    private void CloseWebDavRestoreConfirm() => IsWebDavRestoreConfirmOpen = false;

    /// <summary>还原确认后真正写盘；返回 true 时界面应立即重启应用。</summary>
    public async Task<bool> CommitWebDavRestoreAsync()
    {
        if (_webDavInspect is null || IsWebDavBusy) return false;
        var categories = WebDavRestoreOptions.Where(o => o.IsSelected).Select(o => o.Category).ToList();
        if (categories.Count == 0) return false;

        IsWebDavRestoreConfirmOpen = false;
        try
        {
            IsWebDavBusy = true;
            var inspect = _webDavInspect;
            var loginSelected = WebDavRestoreOptions.Any(o => o.Category == UserDataCategory.Login && o.IsSelected);
            IReadOnlyCollection<string>? loginUids = loginSelected && WebDavRestoreAccounts.Count > 0
                ? WebDavRestoreAccounts.Where(o => o.IsSelected).Select(o => o.Uid).ToList()
                : null;
            var result = await Task.Run(() => WebDavBackupService.Restore(inspect, categories, loginUids));
            Log(result.IconCount > 0
                ? $"已从云端还原 {result.FileCount} 个数据文件、{result.IconCount} 个自定义图标，重启后生效"
                : $"已从云端还原 {result.FileCount} 个数据文件，重启后生效");

            WebDavBackupService.DeleteLocalCache(_webDavInspectPath);
            _webDavInspectPath = "";
            _webDavInspect = null;
            IsWebDavRestoreOpen = false;
            IsWebDavBackupOpen = false;
            IsWebDavDialogOpen = false;
            return true;
        }
        catch (Exception ex)
        {
            WebDavRestoreError = "还原失败：" + ex.Message;
            Log("从云端还原失败：" + ex.Message);
            return false;
        }
        finally
        {
            IsWebDavBusy = false;
            UpdateWebDavRestoreCanCommit();
        }
    }

    public async Task DeleteWebDavBackupAsync(WebDavRemoteBackup backup)
    {
        if (IsWebDavBusy) return;
        try
        {
            IsWebDavBusy = true;
            WebDavRestoreError = "";
            await WebDavBackupService.DeleteRemoteAsync(WebDavBackupStore.Load(), backup.Name);
            Log("已删除云端备份：" + backup.Name);
            if (ReferenceEquals(SelectedWebDavRemoteBackup, backup))
                SelectedWebDavRemoteBackup = null;
            WebDavRemoteBackups.Remove(backup);
            if (WebDavRemoteBackups.Count == 0)
                WebDavRestoreStatus = "远端目录没有备份文件";
        }
        catch (Exception ex)
        {
            WebDavRestoreError = "删除失败：" + ex.Message;
            Log("删除云端备份失败：" + ex.Message);
        }
        finally
        {
            IsWebDavBusy = false;
            UpdateWebDavRestoreCanCommit();
        }
    }
}
