// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Plugins;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 社区插件市场（接入设置 → 插件）：拉取 MiHomeHub-Plugins 仓库的 index.json，
/// 展示可安装插件并完成下载、校验、安装 / 更新 / 卸载与登录。
/// 插件本身由 <see cref="ThirdPartyHub"/> 加载成普通第三方品牌，界面与米家设备共用一套卡片。
/// </summary>
public partial class MainViewModel
{
    /// <summary>插件市场页签索引：接入设置弹窗顶部 0 格力 … 5 水电燃气 / 6 插件。</summary>
    public const int PluginSetupTabIndex = 6;

    private bool _pluginIndexLoaded;

    /// <summary>安装 / 更新 / 卸载操作互斥，避免同时动 plugins 目录。</summary>
    private bool _pluginOperationBusy;

    public ObservableCollection<PluginMarketItem> PluginMarketItems { get; } = new();

    [ObservableProperty] private bool _pluginIndexLoading;

    [ObservableProperty] private string _pluginMarketStatus = "打开本页自动获取插件清单";

    [ObservableProperty] private bool _hasPluginMarketItems;

    [RelayCommand]
    private async Task RefreshPluginMarketAsync() => await LoadPluginMarketAsync(force: true);

    /// <summary>拉取插件清单并刷新列表；<paramref name="force"/> 为 false 时已加载过就直接用当前列表。</summary>
    private async Task LoadPluginMarketAsync(bool force)
    {
        if (!DeveloperEntriesVisible || PluginIndexLoading) return;
        if (!force && _pluginIndexLoaded && PluginMarketItems.Count > 0) return;

        PluginIndexLoading = true;
        PluginMarketStatus = "正在获取插件清单…";
        try
        {
            var result = await PluginRepository.FetchIndexAsync(force, CancellationToken.None);
            if (!DeveloperEntriesVisible) return;
            await Dispatcher.UIThread.InvokeAsync(() => ApplyPluginMarket(result));
        }
        catch (Exception ex)
        {
            PluginMarketStatus = $"获取插件清单失败：{ex.Message}";
        }
        finally
        {
            PluginIndexLoading = false;
        }
    }

    private void ApplyPluginMarket(PluginIndexResult result)
    {
        if (!DeveloperEntriesVisible) return;
        var index = result.Index;
        if (index is null)
        {
            PluginMarketItems.Clear();
            HasPluginMarketItems = false;
            _pluginIndexLoaded = false;
            PluginMarketStatus = string.IsNullOrWhiteSpace(result.Error) ? "无法获取插件清单" : result.Error;
            return;
        }

        PluginMarketItems.Clear();
        foreach (var entry in index.Plugins.OrderBy(p => p.Name, StringComparer.CurrentCulture))
            PluginMarketItems.Add(BuildPluginMarketItem(entry, index));
        HasPluginMarketItems = PluginMarketItems.Count > 0;
        _pluginIndexLoaded = true;
        PluginMarketStatus = PluginMarketItems.Count == 0
            ? (string.IsNullOrWhiteSpace(result.Error) ? "仓库里还没有插件" : result.Error)
            : string.IsNullOrWhiteSpace(result.Error) ? $"共 {PluginMarketItems.Count} 个插件" : result.Error;
    }

    /// <summary>只按内存里的当前索引重建列表（安装 / 卸载后同步状态用，不再联网）。</summary>
    private void RefreshPluginItemsFromCache()
    {
        if (PluginRepository.CurrentIndex is not { } index) return;
        var status = PluginMarketStatus;
        PluginMarketItems.Clear();
        foreach (var entry in index.Plugins.OrderBy(p => p.Name, StringComparer.CurrentCulture))
            PluginMarketItems.Add(BuildPluginMarketItem(entry, index));
        HasPluginMarketItems = PluginMarketItems.Count > 0;
        PluginMarketStatus = status;
    }

    private static PluginMarketItem BuildPluginMarketItem(PluginIndexEntry entry, PluginIndex index)
    {
        var installed = PluginRepository.FindInstalled(entry.Id);
        var installedVersion = installed?.Manifest.Version ?? "";
        var revoked = index.Revoked.Any(r => string.Equals(r, entry.Id, StringComparison.OrdinalIgnoreCase));
        var hasUpdate = installed is null || PluginRepository.HasUpdate(installedVersion, entry.Version);
        var hostOk = PluginRepository.CompareVersions(PluginRuntime.HostVersion, entry.MinHostVersion) >= 0;

        var item = new PluginMarketItem
        {
            Entry = entry,
            MetaText = string.Join(" · ", new[]
            {
                $"作者 {entry.Author}",
                $"版本 {entry.Version}",
                entry.Categories.Count > 0 ? string.Join(" / ", entry.Categories.Select(CategoryLabel)) : "",
            }.Where(s => !string.IsNullOrWhiteSpace(s))),
            PermissionsText = entry.Permissions.Count > 0
                ? $"权限：{string.Join("、", entry.Permissions)}"
                : "权限：无网络与存储",
            IsInstalled = installed is not null,
            IsRevoked = revoked,
            CanInstall = !revoked && hostOk && hasUpdate,
            CanUninstall = installed is not null,
            ActionText = installed is null ? "安装" : $"更新到 {entry.Version}",
            InstallStateText = installed is null
                ? "未安装"
                : hasUpdate ? $"已安装 {installedVersion} · 可更新到 {entry.Version}" : $"已安装 {installedVersion}",
        };

        if (revoked)
        {
            item.HasError = true;
            item.ErrorText = "该插件已下架";
        }
        else if (!hostOk)
        {
            item.HasError = true;
            item.ErrorText = $"需要 MiHomeHub {entry.MinHostVersion} 或更高版本";
        }
        else if (PluginRuntime.ErrorOf(entry.Id) is { Length: > 0 } loadError)
        {
            item.HasError = true;
            item.ErrorText = $"加载失败：{loadError}";
        }

        // 登录表单：已安装用本机 manifest（版本可能比索引新），未安装不展示
        var auth = installed?.Manifest.Auth ?? entry.Auth;
        if (installed is not null && !revoked && auth.Count > 0)
        {
            item.ShowAuth = true;
            foreach (var field in auth)
            {
                var isSelect = string.Equals(field.Type, "select", StringComparison.OrdinalIgnoreCase)
                               && field.Options.Count > 0;
                item.AuthFields.Add(new PluginAuthFieldItem
                {
                    Key = field.Key,
                    Label = field.Label,
                    Placeholder = field.Placeholder,
                    IsSelect = isSelect,
                    IsSecret = string.Equals(field.Type, "password", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(field.Type, "token", StringComparison.OrdinalIgnoreCase),
                    Options = isSelect
                        ? field.Options.Select(o => (IPickOption)new OptionItem { Label = o.Label, Value = o.Value }).ToList()
                        : Array.Empty<IPickOption>(),
                    SelectedValue = isSelect ? field.Options[0].Value : "",
                });
            }
        }
        return item;
    }

    /// <summary>下载、校验并安装（或更新）插件；完成后重载插件并刷新设备。</summary>
    public async Task InstallOrUpdatePluginAsync(PluginMarketItem item)
    {
        if (!item.CanInstall || item.IsBusy || _pluginOperationBusy) return;
        _pluginOperationBusy = true;
        item.IsBusy = true;
        item.HasError = false;
        item.ErrorText = "";
        item.StatusText = "";
        var entry = item.Entry;
        try
        {
            // 先卸载旧插件释放 dll 占用，再下载安装新版本
            ThirdPartyHub.Instance.UnloadPlugins();
            var progress = new Progress<string>(text => item.StatusText = text);
            await PluginRepository.InstallAsync(entry, progress, CancellationToken.None);
            ThirdPartyHub.Instance.ReloadPlugins();
            Log($"已安装插件：{entry.Name} {entry.Version}");
            PluginMarketStatus = item.IsInstalled
                ? $"已更新 {entry.Name} 到 {entry.Version}"
                : $"已安装 {entry.Name} {entry.Version}";
            await RefreshAfterPluginChangeAsync();
        }
        catch (Exception ex)
        {
            item.HasError = true;
            item.ErrorText = $"安装失败：{ex.Message}";
            item.StatusText = "";
            // 安装失败恢复原来已装的插件
            try { ThirdPartyHub.Instance.ReloadPlugins(); }
            catch { /* 恢复失败下次启动会自动重载 */ }
        }
        finally
        {
            item.IsBusy = false;
            _pluginOperationBusy = false;
        }
    }

    /// <summary>卸载插件：释放程序集、删程序目录与插件数据，并重新投影设备。</summary>
    public async Task UninstallPluginAsync(PluginMarketItem item)
    {
        if (!item.CanUninstall || item.IsBusy || _pluginOperationBusy) return;
        _pluginOperationBusy = true;
        item.IsBusy = true;
        try
        {
            ThirdPartyHub.Instance.UnloadPlugins();
            PluginRepository.Uninstall(item.Id);
            ThirdPartyHub.Instance.ReloadPlugins();
            Log($"已卸载插件：{item.Name}");
            PluginMarketStatus = $"已卸载 {item.Name}";
            await RefreshAfterPluginChangeAsync();
        }
        catch (Exception ex)
        {
            item.HasError = true;
            item.ErrorText = $"卸载失败：{ex.Message}";
        }
        finally
        {
            item.IsBusy = false;
            _pluginOperationBusy = false;
        }
    }

    /// <summary>按插件 manifest 的登录表单调用插件的登录流程，成功后立即重扫设备。</summary>
    public async Task AuthorizePluginAsync(PluginMarketItem item)
    {
        if (!item.ShowAuth || item.Authorizing || _pluginOperationBusy) return;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in item.AuthFields)
            fields[field.Key] = field.IsSelect ? field.SelectedValue : field.Value;
        item.Authorizing = true;
        item.HasError = false;
        item.ErrorText = "";
        item.StatusText = "正在登录…";
        try
        {
            var (ok, count, detail) = await PluginRuntime.AuthorizeAsync(item.Id, fields, CancellationToken.None);
            item.StatusText = ok
                ? (string.IsNullOrWhiteSpace(detail) ? $"已登录，同步到 {count} 台设备" : detail)
                : $"登录失败：{detail}";
            if (ok)
            {
                Log($"插件登录成功：{item.Name}");
                if (DeveloperEntriesVisible && ThirdPartyEnabled)
                    _ = ScanThirdPartyInternalAsync(force: true, fromSettings: false);
            }
        }
        catch (Exception ex)
        {
            item.StatusText = $"登录失败：{ex.Message}";
        }
        finally
        {
            item.Authorizing = false;
        }
    }

    /// <summary>插件安装 / 卸载 / 更新后：重建市场行、重新投影设备并触发一次扫描。</summary>
    private async Task RefreshAfterPluginChangeAsync()
    {
        var homeId = SelectedHome?.Id;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RefreshPluginItemsFromCache();
            if (_client is null || string.IsNullOrEmpty(homeId) || !DeveloperEntriesVisible) return;
            _thirdPartyKnownCount = ApplyThirdPartyProjection(homeId).Count;
            ThirdPartyPendingCount = ThirdPartyHub.Instance.PendingCount();
            RefreshThirdPartyRows();
        });
        if (DeveloperEntriesVisible && ThirdPartyEnabled)
            _ = ScanThirdPartyInternalAsync(force: true, fromSettings: false);
    }

    private static string CategoryLabel(string category) => category switch
    {
        "ac" => "空调",
        "washer" => "洗衣机",
        "dryer" => "干衣机",
        "oven" => "蒸烤箱",
        "vacuum" => "扫地机",
        "mopping-machine" => "洗地机",
        "refrigerator" => "冰箱",
        "lamp" => "灯",
        "water-heater" => "热水器",
        "dishwasher" => "洗碗机",
        "air-purifier" => "净化器",
        "humidifier" => "加湿器",
        "dehumidifier" => "除湿机",
        "feeder" => "喂食器",
        "curtain" => "窗帘",
        "sensor" => "传感器",
        "switch" => "开关",
        _ => category,
    };
}