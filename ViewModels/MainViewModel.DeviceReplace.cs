// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiHomeHub.Models;
using MiHomeHub.Services;
using MiHomeHub.Services.Scenes;
using MiHomeHub.Services.Windows;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 「换设备」：设备坏了买新的，把各条自动化里对旧设备的引用一次性换成新设备。
///
/// 只改米家云端的场景 / 自动化定义，不碰本机的快捷键、桌面卡片、定时器。
/// 旧设备已经删掉也能换——候选从场景报文里捞，名字和型号都还在报文里。
/// 新旧设备都走应用里现成的「选择设备」弹窗（TargetPickerWindow），不另造一套下拉。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    // ===== 弹窗状态 =====

    [ObservableProperty] private bool _isDeviceReplaceOpen;

    [ObservableProperty] private bool _replaceBusy;

    /// <summary>已经扫过一次、有预览清单（0 条时也置 true，用来区分「没扫」和「扫了但没有」）。</summary>
    [ObservableProperty] private bool _replaceScanned;

    partial void OnReplaceScannedChanged(bool value) => RaiseReplaceState();

    [ObservableProperty] private string _replaceError = "";
    public bool HasReplaceError => !string.IsNullOrEmpty(ReplaceError);
    partial void OnReplaceErrorChanged(string value) => OnPropertyChanged(nameof(HasReplaceError));

    [ObservableProperty] private string _replaceCompatText = "";
    public bool HasReplaceCompatText => !string.IsNullOrEmpty(ReplaceCompatText);
    partial void OnReplaceCompatTextChanged(string value) => OnPropertyChanged(nameof(HasReplaceCompatText));

    [ObservableProperty] private string _replaceSummary = "";

    [ObservableProperty] private string _replaceProgressText = "";
    public bool IsReplaceRunning => ReplaceBusy;
    partial void OnReplaceBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsReplaceRunning));
        OnPropertyChanged(nameof(CanRunReplace));
        OnPropertyChanged(nameof(ReplaceApplyText));
    }

    /// <summary>正在写回（区别于「正在检查」：两者都算忙，但按钮文案不同）。</summary>
    private bool _replaceApplying;

    [ObservableProperty] private string _replaceResultText = "";
    public bool HasReplaceResult => !string.IsNullOrEmpty(ReplaceResultText);
    partial void OnReplaceResultTextChanged(string value) => OnPropertyChanged(nameof(HasReplaceResult));

    [ObservableProperty] private bool _canUndoReplace;

    [ObservableProperty] private bool _replaceUndoArmed;

    public string ReplaceUndoText => ReplaceUndoArmed ? "确认撤销" : "撤销上次替换";

    partial void OnCanUndoReplaceChanged(bool value) => OnPropertyChanged(nameof(ReplaceUndoText));
    partial void OnReplaceUndoArmedChanged(bool value) => OnPropertyChanged(nameof(ReplaceUndoText));

    // ===== 选择 =====

    /// <summary>旧设备 did（可能是已经被删掉、只在场景报文里存在的设备）。</summary>
    [ObservableProperty] private string? _replaceOldSelected;
    [ObservableProperty] private string? _replaceNewSelected;

    /// <summary>两行设备按钮上显示的设备名。</summary>
    [ObservableProperty] private string _replaceOldLabel = "选择旧设备";
    [ObservableProperty] private string _replaceNewLabel = "选择新设备";

    [ObservableProperty] private string _replaceOldHint = "";

    /// <summary>当前这轮替换涉及的场景所在家庭：候选设备只列同一个家，跨家保存会被云端拒绝。</summary>
    private string _replaceHomeId = "";

    /// <summary>did → 所在家庭。智能页直接进来时没有「当前设备」，靠它把新旧设备限定在同一个家。</summary>
    private Dictionary<string, string> _replaceHomeByDid = new(StringComparer.Ordinal);

    /// <summary>初始化选项期间不要触发「换了个选择就重置预览」。</summary>
    private bool _replaceInitialising;

    // ===== 预览 =====

    public ObservableCollection<SceneReplaceResult> ReplacePlans { get; } = new();

    /// <summary>本机引用：快捷键 / 桌面 / 定时 / 偏好 / 灯组提示，和场景分开列出。</summary>
    public ObservableCollection<LocalReplaceItem> ReplaceLocalPlans { get; } = new();

    public bool HasReplaceLocalPlans => ReplaceLocalPlans.Count > 0;

    [ObservableProperty] private string _replaceLocalSummary = "";
    public bool HasReplaceLocalSummary => !string.IsNullOrEmpty(ReplaceLocalSummary);
    partial void OnReplaceLocalSummaryChanged(string value) => OnPropertyChanged(nameof(HasReplaceLocalSummary));

    /// <summary>读不到 / 改不了的位置，单独摊开说明。</summary>
    [ObservableProperty] private string _replaceNotes = "";
    public bool HasReplaceNotes => !string.IsNullOrEmpty(ReplaceNotes);
    partial void OnReplaceNotesChanged(string value) => OnPropertyChanged(nameof(HasReplaceNotes));

    public bool HasReplacePlans => ReplacePlans.Count > 0;
    public bool ShowReplaceEmpty => ReplaceScanned && !HasReplacePlans && !HasReplaceLocalPlans && !ReplaceBusy;

    /// <summary>还没检查时按钮是「查看受影响场景」，只要新旧设备都选了就能点。</summary>
    public bool CanRunReplace =>
        !ReplaceBusy
        && !string.IsNullOrEmpty(ReplaceOldSelected)
        && !string.IsNullOrEmpty(ReplaceNewSelected)
        && (!ReplaceScanned || ReplacePlans.Any(p => p.ShouldApply) || ReplaceLocalPlans.Any(p => p.ShouldApply));

    public string ReplaceApplyText
    {
        get
        {
            var scenes = ReplacePlans.Count(p => p.ShouldApply);
            var local = ReplaceLocalPlans.Count(p => p.ShouldApply);
            if (_replaceApplying) return "正在替换…";
            if (ReplaceBusy) return "正在检查…";
            if (!ReplaceScanned) return "查看受影响的位置";
            if (scenes == 0 && local == 0) return "没有可替换的";
            if (scenes == 0) return $"替换本机 {local} 项";
            if (local == 0) return $"替换 {scenes} 条";
            return $"替换 {scenes} 条 · 本机 {local} 项";
        }
    }

    /// <summary>每次自动检查发一个序号：设备又换了就丢掉上一次的结果，避免旧结果盖住新选择。</summary>
    private int _replaceScanVersion;

    private DeviceReplaceMapping? _replaceMapping;

    // ===== 打开 / 关闭 =====

    [RelayCommand]
    private void OpenDeviceReplace(MijiaDevice? device)
    {
        if (_client == null) return;

        var current = device ?? DrawerDevice;
        _replaceHomeId = current?.HomeId ?? "";
        _replaceHomeByDid = BuildReplaceHomeMap();

        _replaceInitialising = true;
        try
        {
            // 旧设备默认当前设备；没有当前设备时取引用最多的那台
            var refs = DeviceReplaceRunner.CollectReferences(
                _scenes.Where(s => _replaceHomeId.Length == 0 || string.Equals(s.HomeId, _replaceHomeId, StringComparison.Ordinal)));

            var oldDid = current != null
                ? current.Did
                : refs.FirstOrDefault()?.Did ?? "";
            if (current == null && oldDid.Length > 0 && _replaceHomeByDid.TryGetValue(oldDid, out var home))
                _replaceHomeId = home;

            ReplaceOldSelected = oldDid;
            ReplaceOldLabel = DescribeDevice(oldDid, current?.Name);

            // 只默认挑同型号：不同型号的替换风险高，必须用户自己选
            ReplaceNewSelected = FirstSameModelCandidate(oldDid);
            ReplaceNewLabel = DescribeDevice(ReplaceNewSelected, null);
        }
        finally
        {
            _replaceInitialising = false;
        }

        ResetReplacePreview();
        ReplaceOldHint = DescribeOldHint();
        ReplaceResultText = "";
        ReplaceUndoArmed = false;
        CanUndoReplace = DeviceReplaceRunner.LatestBackupPath() != null;
        ReplaceError = ReplaceOldCandidates().Count == 0 ? "还没有场景、快捷键、桌面或定时引用设备" : "";
        IsDeviceReplaceOpen = true;

        // 默认已经选好两台（当前设备 + 同型号第一台），直接出受影响清单
        AutoScanReplace();
    }

    [RelayCommand]
    private void CloseDeviceReplace()
    {
        IsDeviceReplaceOpen = false;
        ReplaceBusy = false;
        ReplacePlans.Clear();
        ReplaceLocalPlans.Clear();
        ReplaceLocalSummary = "";
        ReplaceNotes = "";
        ReplaceScanned = false;
        ReplaceSummary = "";
        ReplaceError = "";
    }

    partial void OnReplaceOldSelectedChanged(string? value)
    {
        if (_replaceInitialising) return;
        if (value != null && _replaceHomeByDid.TryGetValue(value, out var home))
            _replaceHomeId = home;
        ReplaceOldLabel = DescribeDevice(value, null);

        // 新设备不能是旧设备：换一台，保持同家同型优先
        _replaceInitialising = true;
        try
        {
            ReplaceNewSelected = FirstSameModelCandidate(ReplaceOldSelected ?? "");
            ReplaceNewLabel = DescribeDevice(ReplaceNewSelected, null);
        }
        finally { _replaceInitialising = false; }

        ReplaceOldHint = DescribeOldHint();
        ResetReplacePreview();
        AutoScanReplace();
    }

    partial void OnReplaceNewSelectedChanged(string? value)
    {
        ReplaceNewLabel = DescribeDevice(value, null);
        if (_replaceInitialising) return;
        ResetReplacePreview();
        AutoScanReplace();
    }

    /// <summary>
    /// 新旧设备都选好就自己跑一次检查，用户不用再点一下「查看受影响场景」。
    /// 换了设备重新跑，上一次没回来的结果按序号丢掉。
    /// </summary>
    private void AutoScanReplace()
    {
        if (_replaceInitialising || _client == null || _replaceApplying) return;

        var oldDid = ReplaceOldSelected ?? "";
        var newDid = ReplaceNewSelected ?? "";
        if (string.IsNullOrEmpty(oldDid) || string.IsNullOrEmpty(newDid)) return;
        if (MijiaScene.SameDid(oldDid, newDid)) return;

        _ = RunReplaceScanAsync(++_replaceScanVersion);
    }

    // ===== 选择设备（交给现成的 TargetPickerWindow） =====

    /// <summary>
    /// 旧设备候选：场景里引用过、还在账号里的整机，加上已经被删掉、只剩报文的整机。
    /// 灯组和拆分出来的子通道不参与替换——它们不是「一台设备」。
    /// </summary>
    public IReadOnlyList<MijiaDevice> ReplaceOldCandidates()
    {
        var refs = DeviceReplaceRunner.CollectReferences(
            _scenes.Where(s => _replaceHomeId.Length == 0 || string.Equals(s.HomeId, _replaceHomeId, StringComparison.Ordinal)));

        var list = new List<MijiaDevice>(refs.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in refs)
        {
            if (IsGroupDid(reference.Did) || IsChannelDid(reference.Did)) continue;

            var real = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, reference.Did));
            if (real != null)
            {
                if (real.IsGroup || real.IsChannelCard) continue;
                if (seen.Add(real.Did)) list.Add(real);
                continue;
            }
            // 已删掉的设备：造一张只用于挑选的卡片，名字 / 型号从报文里带
            if (!seen.Add(reference.Did)) continue;
            list.Add(new MijiaDevice
            {
                Did = reference.Did,
                Name = string.IsNullOrWhiteSpace(reference.Name) ? "已删除的设备" : reference.Name,
                Model = reference.Model,
                RoomName = "已不在账号",
                HomeId = _replaceHomeByDid.TryGetValue(reference.Did, out var home) ? home : _replaceHomeId
            });
        }

        // 场景里没引用、但本机快捷键 / 桌面 / 定时用到的设备也要能选，否则换完本机引用还在指旧 did
        foreach (var did in DeviceReplaceLocal.ReferencedDids())
        {
            if (seen.Contains(did) || IsGroupDid(did) || IsChannelDid(did)) continue;
            var real = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did));
            if (real == null || real.IsGroup || real.IsChannelCard) continue;
            if (_replaceHomeId.Length > 0 && !string.Equals(real.HomeId, _replaceHomeId, StringComparison.Ordinal)) continue;
            if (seen.Add(real.Did)) list.Add(real);
        }
        return list;
    }

    /// <summary>新设备候选：同一个家里的整机，同型号排前面；灯组、拆分出来的子键都不出现。</summary>
    public IReadOnlyList<MijiaDevice> NewCandidates()
    {
        var oldDid = ReplaceOldSelected ?? "";
        var oldModel = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid))?.Model
                       ?? ReplaceOldCandidates().FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid))?.Model
                       ?? "";

        return _allDevices
            .Where(d => !string.IsNullOrWhiteSpace(d.Did))
            .Where(d => !d.IsGroup && !d.IsChannelCard)
            .Where(d => !IsGroupDid(d.Did) && !IsChannelDid(d.Did))
            .Where(d => _replaceHomeId.Length == 0 || string.Equals(d.HomeId, _replaceHomeId, StringComparison.Ordinal))
            .Where(d => !MijiaScene.SameDid(d.Did, oldDid))
            .OrderByDescending(d => !string.IsNullOrEmpty(oldModel)
                                    && string.Equals(d.Model, oldModel, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.IsOnline)
            .ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>默认只选同型号的新设备；没有就留空，让用户自己挑——跨型号不能替他做主。</summary>
    private string? FirstSameModelCandidate(string oldDid)
    {
        var oldModel = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid))?.Model
                       ?? ReplaceOldCandidates().FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid))?.Model
                       ?? "";
        if (string.IsNullOrEmpty(oldModel)) return null;
        return NewCandidates()
            .FirstOrDefault(d => string.Equals(d.Model, oldModel, StringComparison.OrdinalIgnoreCase))?.Did;
    }

    /// <summary>灯组 did（group.xxx）——不是设备，不参与替换。</summary>
    private static bool IsGroupDid(string? did)
        => !string.IsNullOrEmpty(did) && did.StartsWith("group.", StringComparison.OrdinalIgnoreCase);

    /// <summary>拆分出来的子通道 did（1135.s3）——是同一台设备的某一路键，不单算一台设备。</summary>
    private static bool IsChannelDid(string? did)
        => !string.IsNullOrEmpty(did) && did.Contains(".s", StringComparison.Ordinal);

    /// <summary>「选择设备」弹窗选完回填旧设备。</summary>
    public void SelectReplaceOld(string did) => ReplaceOldSelected = did;

    /// <summary>「选择设备」弹窗选完回填新设备。</summary>
    public void SelectReplaceNew(string did) => ReplaceNewSelected = did;

    private string DescribeDevice(string? did, string? fallbackName)
    {
        if (string.IsNullOrWhiteSpace(did)) return "选择设备";

        var name = fallbackName;
        if (string.IsNullOrWhiteSpace(name))
            name = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, did))?.Name;
        if (string.IsNullOrWhiteSpace(name))
            name = DeviceReplaceRunner.CollectReferences(_scenes)
                .FirstOrDefault(r => MijiaScene.SameDid(r.Did, did))?.Name;
        return string.IsNullOrWhiteSpace(name) ? $"设备 {ShortDid(did)}" : name;
    }

    private string DescribeOldHint()
    {
        var did = ReplaceOldSelected ?? "";
        if (string.IsNullOrEmpty(did)) return "";
        var referenced = DeviceReplaceRunner.CollectReferences(_scenes)
            .FirstOrDefault(r => MijiaScene.SameDid(r.Did, did))?.SceneCount ?? 0;
        var inAccount = _allDevices.Any(d => MijiaScene.SameDid(d.Did, did));
        var parts = new List<string>();
        if (referenced > 0) parts.Add($"{referenced} 条场景引用");
        if (DeviceReplaceLocal.ReferencedDids().Contains(did)) parts.Add("本机有引用");
        if (!inAccount) parts.Add("已不在账号里");
        return string.Join(" · ", parts);
    }

    private Dictionary<string, string> BuildReplaceHomeMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        void Put(string? did, string home)
        {
            if (!string.IsNullOrWhiteSpace(did)) map.TryAdd(did, home);
        }

        foreach (var scene in _scenes)
        {
            if (string.IsNullOrEmpty(scene.HomeId)) continue;
            foreach (var action in scene.Actions)
            {
                Put(action.Payload?.Did, scene.HomeId);
                foreach (var did in action.FilterDids) Put(did, scene.HomeId);
            }
            foreach (var trigger in scene.Triggers) Put(trigger.Extra?.Did, scene.HomeId);
            if (scene.Condition?.Conditions is { } conditions)
                foreach (var condition in conditions) Put(condition.Extra?.Did, scene.HomeId);
        }
        return map;
    }

    private void ResetReplacePreview()
    {
        ReplacePlans.Clear();
        ReplaceLocalPlans.Clear();
        ReplaceLocalSummary = "";
        ReplaceNotes = "";
        ReplaceScanned = false;
        ReplaceSummary = "";
        ReplaceProgressText = "";
        ReplaceError = "";
        _replaceMapping = null;
        ReplaceCompatText = DescribeCompat(ReplaceOldSelected ?? "", ReplaceNewSelected ?? "");
        RaiseReplaceState();
    }

    private string DescribeCompat(string oldDid, string newDid)
    {
        if (string.IsNullOrEmpty(oldDid) || string.IsNullOrEmpty(newDid)) return "";
        var oldDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid));
        var newDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, newDid));
        var oldModel = oldDevice?.Model ?? "";
        var newModel = newDevice?.Model ?? "";
        if (!string.IsNullOrEmpty(oldModel) && string.Equals(oldModel, newModel, StringComparison.OrdinalIgnoreCase))
            return "同型号 · 编号一致，可直接替换";
        return "型号不同 · 按属性名对齐，对不上的项会在下面单独列出";
    }

    private void RaiseReplaceState()
    {
        OnPropertyChanged(nameof(HasReplacePlans));
        OnPropertyChanged(nameof(HasReplaceLocalPlans));
        OnPropertyChanged(nameof(ShowReplaceEmpty));
        OnPropertyChanged(nameof(CanRunReplace));
        OnPropertyChanged(nameof(ReplaceApplyText));
    }

    private static string ShortDid(string did)
    {
        if (did.Length <= 6) return did;
        return "…" + did[^6..];
    }

    // ===== 预览 =====

    [RelayCommand]
    private async Task ScanDeviceReplaceAsync()
    {
        if (_client == null || ReplaceBusy) return;

        var oldDid = ReplaceOldSelected ?? "";
        var newDid = ReplaceNewSelected ?? "";
        if (string.IsNullOrEmpty(oldDid) || string.IsNullOrEmpty(newDid))
        {
            ReplaceError = "先选好旧设备和新设备";
            return;
        }
        if (MijiaScene.SameDid(oldDid, newDid))
        {
            ReplaceError = "新旧设备是同一台";
            return;
        }

        await RunReplaceScanAsync(++_replaceScanVersion);
    }

    private async Task RunReplaceScanAsync(int version)
    {
        if (_client == null) return;

        var oldDid = ReplaceOldSelected ?? "";
        var newDid = ReplaceNewSelected ?? "";

        ReplaceBusy = true;
        ReplaceError = "";
        ReplaceProgressText = "正在检查受影响的场景…";
        try
        {
            var mapping = await BuildReplaceMappingAsync(oldDid, newDid);
            if (version != _replaceScanVersion) return;   // 选择又变了，这份结果作废
            _replaceMapping = mapping;

            var results = new List<SceneReplaceResult>();
            foreach (var scene in _scenes)
            {
                if (_replaceHomeId.Length > 0 && !string.Equals(scene.HomeId, _replaceHomeId, StringComparison.Ordinal))
                    continue;
                if (scene.Raw == null) continue;

                var result = DeviceReplaceEngine.Analyze(scene, mapping);
                if (result.TotalHits == 0) continue;

                result.PropertyChanged += OnReplacePlanChanged;
                results.Add(result);
            }

            ReplacePlans.Clear();
            foreach (var r in results.OrderByDescending(r => r.Scene.IsAutomation)
                                     .ThenByDescending(r => r.TotalHits))
                ReplacePlans.Add(r);

            // 本机引用：快捷键、桌面、定时、偏好、灯组；能改的默认勾上，灯组这类只提示
            var localDevices = _allDevices
                .Where(d => _replaceHomeId.Length == 0 || string.Equals(d.HomeId, _replaceHomeId, StringComparison.Ordinal))
                .ToList();
            var findings = DeviceReplaceLocal.Collect(oldDid, mapping.OldName, localDevices, mapping);

            ReplaceLocalPlans.Clear();
            foreach (var item in findings.Items)
            {
                item.IsSelected = item.CanApply;
                item.PropertyChanged += OnLocalReplaceItemChanged;
                ReplaceLocalPlans.Add(item);
            }
            ReplaceLocalSummary = ReplaceLocalPlans.Count == 0
                ? ""
                : $"{ReplaceLocalPlans.Count(p => p.CanApply)} 项本机引用可一起换"
                  + (ReplaceLocalPlans.Any(p => !p.CanApply) ? $"，{ReplaceLocalPlans.Count(p => !p.CanApply)} 项需要手工处理" : "");
            ReplaceNotes = string.Join("\n", findings.Notes);

            ReplaceScanned = true;
            RaiseReplaceState();

            var applyCount = ReplacePlans.Count(p => p.ShouldApply);
            var blocked = ReplacePlans.Count(p => p.HasBlockers);
            var localCount = ReplaceLocalPlans.Count(p => p.ShouldApply);
            if (ReplacePlans.Count == 0 && ReplaceLocalPlans.Count == 0)
                ReplaceSummary = "";
            else
            {
                var parts = new List<string>();
                if (ReplacePlans.Count > 0)
                    parts.Add(blocked == 0
                        ? $"{applyCount} 条场景引用会被替换"
                        : $"{applyCount} 条场景可替换，{blocked} 条有项目对不上（默认不勾选）");
                if (localCount > 0) parts.Add($"本机 {localCount} 项");
                ReplaceSummary = string.Join(" · ", parts);
            }
        }
        catch (Exception ex)
        {
            if (version == _replaceScanVersion) ReplaceError = $"检查失败：{ex.Message}";
        }
        finally
        {
            if (version == _replaceScanVersion)
            {
                ReplaceBusy = false;
                ReplaceProgressText = "";
                RaiseReplaceState();
            }
        }
    }

    private void OnReplacePlanChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SceneReplaceResult.IsSelected)) return;
        RaiseReplaceState();
    }

    private void OnLocalReplaceItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalReplaceItem.IsSelected)) return;
        RaiseReplaceState();
    }

    [RelayCommand]
    private void ToggleReplaceSelection()
    {
        var anyUnselected = ReplacePlans.Any(p => p.CanApply && !p.IsSelected)
                            || ReplaceLocalPlans.Any(p => p.CanApply && !p.IsSelected);
        foreach (var plan in ReplacePlans)
            if (plan.CanApply) plan.IsSelected = anyUnselected;
        foreach (var item in ReplaceLocalPlans)
            if (item.CanApply) item.IsSelected = anyUnselected;
        RaiseReplaceState();
    }

    /// <summary>
    /// 撤销时构造反向映射（新 → 旧）。旧设备可能已经从账号里删掉，拿不到实体就按备份里的
    /// 名字 / 型号造一张，规格站还能查就查——这样定时里的属性编号也能原路退回。
    /// </summary>
    private async Task<DeviceReplaceMapping> BuildUndoMappingAsync(DeviceReplaceBackup backup)
    {
        var forward = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, backup.NewDid))
                      ?? new MijiaDevice { Did = backup.NewDid, Name = backup.NewName, Model = backup.NewModel };
        var back = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, backup.OldDid))
                   ?? new MijiaDevice { Did = backup.OldDid, Name = backup.OldName, Model = backup.OldModel };

        DeviceSpec? forwardSpec = null;
        DeviceSpec? backSpec = null;
        try { forwardSpec = await DeviceSpecService.GetAsync(_client!, forward); } catch { /* 规格查不到就退化成只按型号还原 */ }
        try { backSpec = await DeviceSpecService.GetAsync(_client!, back); } catch { /* 同上：拿不到规格不影响撤销 */ }

        return new DeviceReplaceMapping
        {
            OldDid = backup.NewDid,
            NewDid = backup.OldDid,
            OldModel = backup.NewModel,
            NewModel = backup.OldModel,
            OldName = backup.NewName,
            NewName = backup.OldName,
            OldSpec = forwardSpec,
            NewSpec = backSpec
        };
    }

    /// <summary>
    /// 构造映射：新旧设备的规格都尽量拿到。旧设备还在账号里就直接用；
    /// 已经删掉时按报文里的型号去公开规格站试一次，拿不到就只允许同型号直接替换。
    /// </summary>
    private async Task<DeviceReplaceMapping> BuildReplaceMappingAsync(string oldDid, string newDid)
    {
        var oldDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, oldDid));
        var newDevice = _allDevices.FirstOrDefault(d => MijiaScene.SameDid(d.Did, newDid))
                        ?? throw new Exception("新设备不在当前设备列表里，刷新后再试");

        var oldRef = DeviceReplaceRunner.CollectReferences(_scenes)
            .FirstOrDefault(r => MijiaScene.SameDid(r.Did, oldDid));

        var oldModel = oldDevice?.Model ?? oldRef?.Model ?? "";
        var oldName = oldDevice?.Name ?? oldRef?.Name ?? "";

        DeviceSpec? oldSpec = null;
        DeviceSpec? newSpec = null;
        try { newSpec = await DeviceSpecService.GetAsync(_client!, newDevice); } catch { /* 规格站没查到时只按型号匹配属性 */ }

        if (oldDevice != null)
        {
            try { oldSpec = await DeviceSpecService.GetAsync(_client!, oldDevice); } catch { /* 同上：旧设备规格拿不到就不做属性映射 */ }
        }
        else if (!string.IsNullOrEmpty(oldModel))
        {
            var probe = new MijiaDevice { Did = oldDid, Name = oldName, Model = oldModel };
            try { oldSpec = await DeviceSpecService.GetAsync(_client!, probe); } catch { /* 旧设备已删除，规格站没有就只能同型号替换 */ }
        }

        return new DeviceReplaceMapping
        {
            OldDid = oldDid,
            NewDid = newDid,
            OldModel = oldModel,
            NewModel = newDevice.Model,
            OldName = oldName,
            NewName = newDevice.Name,
            NewUid = newDevice.Uid > 0 ? newDevice.Uid.ToString() : "",
            OldSpec = oldSpec,
            NewSpec = newSpec
        };
    }

    // ===== 执行 =====

    [RelayCommand]
    private async Task RunDeviceReplaceAsync()
    {
        if (_client == null || ReplaceBusy) return;

        if (!ReplaceScanned)
        {
            await ScanDeviceReplaceAsync();
            return;
        }

        var mapping = _replaceMapping;
        var selected = ReplacePlans.Where(p => p.ShouldApply).ToList();
        var selectedLocal = ReplaceLocalPlans.Where(p => p.ShouldApply).ToList();
        if (mapping == null || (selected.Count == 0 && selectedLocal.Count == 0))
        {
            ReplaceError = "没有勾选可替换的内容";
            return;
        }

        _replaceApplying = true;
        ReplaceBusy = true;
        RaiseReplaceState();
        ReplaceError = "";
        ReplaceResultText = "";
        var progress = new Progress<(int Done, int Total, string Name)>(p =>
        {
            ReplaceProgressText = p.Done >= p.Total
                ? ""
                : $"正在替换 {p.Done + 1}/{p.Total} · {p.Name}";
        });

        try
        {
            var runner = new DeviceReplaceRunner(_client);
            var report = selected.Count > 0
                ? await runner.ApplyAsync(mapping, selected, progress)
                : new DeviceReplaceReport();

            // 只换本机引用时也要留一份记录，撤销才有入口
            if (string.IsNullOrEmpty(report.BackupPath) && selectedLocal.Count > 0)
                report.BackupPath = DeviceReplaceRunner.CreateLocalBackup(mapping);

            var lines = new List<string>();

            if (report.HasFailures)
            {
                // 有失败就整批回滚，避免「换了一半」：用户要么全换，要么保持原样
                var rolledBack = 0;
                if (report.Applied > 0 && !string.IsNullOrEmpty(report.BackupPath))
                {
                    var rollback = await runner.UndoAsync(report.BackupPath, report.AppliedSceneIds);
                    rolledBack = rollback.Applied;
                    if (rollback.HasFailures)
                        lines.Add($"自动回滚有 {rollback.Failures.Count} 条失败：{rollback.Failures[0]}");
                }

                lines.Add(rolledBack > 0
                    ? $"有 {report.Failures.Count} 条没写成，已自动回滚 {rolledBack} 条，场景保持原样"
                    : $"有 {report.Failures.Count} 条没写成，场景没有改动");
                lines.AddRange(report.Failures.Take(3).Select(f => "· " + f));
                if (report.Failures.Count > 3) lines.Add($"· 另有 {report.Failures.Count - 3} 条失败");
                lines.AddRange(report.Notes.Select(n => "· " + n));
                lines.Add("本机快捷键 / 桌面 / 定时这次没有动");
                ReplaceResultText = string.Join("\n", lines);
                ReplaceProgressText = "";
                // 已经回滚到原样，备份留在磁盘上供排查，但不再提供「撤销上次替换」
                CanUndoReplace = false;
                ReplaceUndoArmed = false;
                Log($"替换设备失败并回滚：{mapping.OldName} → {mapping.NewName}，{report.Failures.Count} 条失败，回滚 {rolledBack} 条");
                await LoadScenesAsync();
                if (DrawerDevice != null) UpdateDrawerScenes();
                ReplacePlans.Clear();
                ReplaceLocalPlans.Clear();
                ReplaceScanned = false;
                ReplaceSummary = "";
                return;
            }

            // 云端全部成功，再动本机引用
            var hotkeyIds = selectedLocal.Where(i => i.Kind == "hotkey").Select(i => i.TargetId).ToList();
            var desktopIds = selectedLocal.Where(i => i.Kind == "desktop").Select(i => i.TargetId).ToList();
            var timerIds = selectedLocal.Where(i => i.Kind == "timer").Select(i => i.TargetId).ToList();
            var prefs = selectedLocal.Any(i => i.Kind == "pref");

            var hotkeys = 0;
            var desktop = 0;
            var timers = 0;
            // 先记下要改哪些本机项，再动手：中途出错也能按备份反向还原
            if (!string.IsNullOrEmpty(report.BackupPath))
                DeviceReplaceRunner.MarkLocalApplied(report.BackupPath, hotkeyIds, desktopIds, timerIds, prefs);

            try
            {
                hotkeys = ReplaceHotkeys(mapping.OldDid, mapping.NewDid, mapping.NewName, hotkeyIds);
                desktop = desktopIds.Count > 0 ? DesktopHost.ReplaceDevice(mapping.OldDid, mapping.NewDid, desktopIds) : 0;
                if (timerIds.Count > 0)
                {
                    var timerRunner = EnsureTimerRunner();
                    timers = timerRunner.ReplaceDevice(mapping, timerIds);
                }
                if (prefs) AppSettingsStore.ReplaceDevice(mapping.OldDid, mapping.NewDid, mapping.IsIdentity);
            }
            catch (Exception ex)
            {
                lines.Add($"本机引用没换完：{ex.Message}；云端已换好，可以再跑一次只换本机，或撤销本次");
                Log($"替换设备：云端成功，本机引用失败 {ex.GetType().Name} {ex.Message}");
            }

            lines.Add($"云端场景已替换 {report.Applied} 条");
            lines.AddRange(report.Notes.Select(n => "· " + n));
            if (hotkeys + desktop + timers > 0 || prefs)
            {
                var localParts = new List<string>();
                if (hotkeys > 0) localParts.Add($"快捷键 {hotkeys} 步");
                if (desktop > 0) localParts.Add($"桌面 {desktop} 处");
                if (timers > 0) localParts.Add($"定时 {timers} 条");
                if (prefs) localParts.Add("设备偏好");
                lines.Add("本机已一起换：" + string.Join("、", localParts));
            }
            if (desktopIds.Count > 0 && desktop == 0)
                lines.Add("桌面组件当前没在显示，配置没有改；打开桌面组件后再跑一次");
            if (ReplaceLocalPlans.Any(i => i.Kind == "group"))
                lines.Add("灯组没有自动改组，请到米家 App 把这台设备从组里换掉");
            if (selectedLocal.Count == 0 && ReplaceLocalPlans.Any(i => i.CanApply))
                lines.Add("本机引用这次没勾选，需要的话再跑一次只换本机");

            ReplaceResultText = string.Join("\n", lines);
            ReplaceProgressText = "";
            CanUndoReplace = !string.IsNullOrEmpty(report.BackupPath);
            ReplaceUndoArmed = false;

            Log($"替换设备：{mapping.OldName} → {mapping.NewName}，场景 {report.Applied} 条"
                + (hotkeys + desktop + timers > 0 ? $"，本机 {hotkeys + desktop + timers} 处" : ""));

            await LoadScenesAsync();
            if (DrawerDevice != null) UpdateDrawerScenes();

            ReplacePlans.Clear();
            ReplaceLocalPlans.Clear();
            ReplaceScanned = false;
            ReplaceSummary = "";
            ReplaceLocalSummary = "";
        }
        catch (Exception ex)
        {
            ReplaceError = $"替换失败：{ex.Message}";
        }
        finally
        {
            _replaceApplying = false;
            ReplaceBusy = false;
            RaiseReplaceState();
        }
    }

    /// <summary>
    /// 把勾选的快捷键里指向旧设备的步骤换到新设备。改完立刻重装一遍全局注册，
    /// 不用等下次启动；只动选中的那几条绑定。
    /// </summary>
    private int ReplaceHotkeys(string oldDid, string newDid, string newName, IReadOnlyCollection<string> onlyIds)
    {
        if (onlyIds.Count == 0) return 0;

        var changed = 0;
        foreach (var binding in _hotkeyBindings)
        {
            if (!onlyIds.Contains(binding.Id)) continue;
            foreach (var step in binding.Steps)
            {
                if (step.Type != HotkeyTargetType.Device) continue;
                if (!string.Equals(step.Id, oldDid, StringComparison.Ordinal)) continue;
                step.Id = newDid;
                step.Name = newName;
                changed++;
            }
        }

        if (changed == 0) return 0;
        HotkeyStore.Save(HotkeysEnabled, _hotkeyBindings.Where(b => b.VirtualKey > 0));
        GlobalHotkeyService.SetBindings(HotkeysEnabled, _hotkeyBindings);
        RebuildHotkeyItems();
        return changed;
    }

    [RelayCommand]
    private async Task UndoDeviceReplaceAsync()
    {
        if (_client == null || ReplaceBusy) return;

        var path = DeviceReplaceRunner.LatestBackupPath();
        if (string.IsNullOrEmpty(path))
        {
            CanUndoReplace = false;
            ReplaceError = "没有可撤销的替换记录";
            return;
        }

        if (!ReplaceUndoArmed)
        {
            ReplaceUndoArmed = true;
            return;
        }

        ReplaceBusy = true;
        ReplaceError = "";
        try
        {
            var backup = DeviceReplaceRunner.LoadBackup(path);
            var runner = new DeviceReplaceRunner(_client);
            var report = await runner.UndoAsync(path);

            var lines = new List<string>();
            if (report.HasFailures)
                lines.Add($"云端已还原 {report.Applied} 条，{report.Failures.Count} 条失败：{report.Failures[0]}");
            else if (report.Applied > 0)
                lines.Add($"云端已还原 {report.Applied} 条场景");
            else
                lines.Add("云端场景没有需要还原的");
            if (report.HasConflicts)
            {
                lines.Add($"{report.Conflicts.Count} 条场景替换后又被改过，没有覆盖：");
                lines.AddRange(report.Conflicts.Take(3).Select(c => "· " + c));
            }

            if (backup is { LocalApplied: true })
            {
                ReplaceHotkeys(backup.NewDid, backup.OldDid, backup.OldName, backup.LocalHotkeyIds);
                if (backup.LocalDesktopIds.Count > 0)
                    DesktopHost.ReplaceDevice(backup.NewDid, backup.OldDid, backup.LocalDesktopIds);
                if (backup.LocalTimerIds.Count > 0)
                {
                    try
                    {
                        var reverse = await BuildUndoMappingAsync(backup);
                        EnsureTimerRunner().ReplaceDevice(reverse, backup.LocalTimerIds);
                    }
                    catch (Exception ex)
                    {
                        lines.Add($"本机定时没能还原：{ex.Message}");
                    }
                }
                if (backup.LocalPrefsApplied)
                    AppSettingsStore.ReplaceDevice(backup.NewDid, backup.OldDid, backup.SameModel);
                lines.Add("本机快捷键 / 桌面 / 定时 / 偏好已按备份还原");
            }

            ReplaceResultText = string.Join("\n", lines);
            ReplaceUndoArmed = false;
            CanUndoReplace = false;
            Log($"替换设备已撤销：还原 {report.Applied} 条");
            await LoadScenesAsync();
            if (DrawerDevice != null) UpdateDrawerScenes();
        }
        catch (Exception ex)
        {
            ReplaceError = $"撤销失败：{ex.Message}";
        }
        finally
        {
            ReplaceBusy = false;
            RaiseReplaceState();
        }
    }
}
