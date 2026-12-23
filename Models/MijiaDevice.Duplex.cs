// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services.ThirdParty;

namespace MiHomeHub.Models;

/// <summary>
/// 复式 / 三筒洗衣机（美的 0xD9）的桶选择与分桶展示：
/// 先选「大筒 / 小筒 / 干衣筒」，再按选中桶显示它自己的程序与档位。
/// </summary>
public partial class MijiaDevice
{
    [JsonIgnore] public const int DuplexMainBucket = 0xDB;
    [JsonIgnore] public const int DuplexSmallBucket = 0xDA;
    [JsonIgnore] public const int DuplexDryerBucket = 0xDC;

    private readonly Dictionary<int, ApplianceDrumSnapshot> _duplexDrums = new();
    private bool _syncingDuplexBucket;

    /// <summary>这台洗衣机是不是多筒（美的 0xD9）；是才显示桶选择。</summary>
    [JsonIgnore] public bool IsDuplexWasher => _duplexDrums.Count > 0;

    [JsonIgnore]
    public IReadOnlyList<OptionItem> DuplexBucketOptions { get; } = new List<OptionItem>
    {
        new() { Value = DuplexMainBucket, Label = "大筒" },
        new() { Value = DuplexSmallBucket, Label = "小筒" },
        new() { Value = DuplexDryerBucket, Label = "干衣筒" },
    };

    /// <summary>切桶时通知品牌客户端，后续开关 / 启停 / 调参数都发给新选中的桶。</summary>
    [JsonIgnore] public Action<int>? DuplexBucketChanged { get; set; }

    /// <summary>当前选中的桶原始码（大筒 0xDB / 小筒 0xDA / 干衣筒 0xDC）。</summary>
    [JsonIgnore] [ObservableProperty] private int _duplexBucketInput = DuplexMainBucket;

    /// <summary>大筒（0xDB）程序：按 0xD9 协议脚本的枚举码，和单筒 DB 的编号不一样。</summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> DuplexMainProgramOptions { get; } = new List<OptionItem>
    {
        new() { Value = 2, Label = "快洗" },
        new() { Value = 3, Label = "混合洗" },
        new() { Value = 0, Label = "棉织物" },
        new() { Value = 1, Label = "节能" },
        new() { Value = 4, Label = "化纤" },
        new() { Value = 5, Label = "羊毛" },
        new() { Value = 6, Label = "酵素洗" },
        new() { Value = 8, Label = "运动服" },
        new() { Value = 9, Label = "单脱水" },
        new() { Value = 10, Label = "漂洗 + 脱水" },
        new() { Value = 11, Label = "大件" },
        new() { Value = 12, Label = "婴儿服" },
        new() { Value = 13, Label = "内衣" },
        new() { Value = 14, Label = "户外服" },
        new() { Value = 15, Label = "羽绒服" },
        new() { Value = 16, Label = "护色" },
        new() { Value = 17, Label = "智能洗" },
        new() { Value = 18, Label = "速洗" },
        new() { Value = 19, Label = "童装" },
        new() { Value = 21, Label = "空气洗" },
        new() { Value = 22, Label = "单烘干" },
        new() { Value = 23, Label = "30 分快洗" },
        new() { Value = 28, Label = "衬衫" },
        new() { Value = 29, Label = "浸泡" },
        new() { Value = 30, Label = "新水棉" },
        new() { Value = 31, Label = "混合洗（节水）" },
        new() { Value = 35, Label = "特渍洗" },
        new() { Value = 37, Label = "60 分洗烘" },
        new() { Value = 38, Label = "筒自洁" },
        new() { Value = 44, Label = "防过敏" },
        new() { Value = 45, Label = "冷水洗" },
        new() { Value = 46, Label = "柔洗" },
        new() { Value = 47, Label = "除螨洗" },
        new() { Value = 54, Label = "牛仔" },
        new() { Value = 56, Label = "丝绸" },
        new() { Value = 61, Label = "筒烘干" },
        new() { Value = 62, Label = "外套" },
        new() { Value = 63, Label = "浴巾" },
        new() { Value = 65, Label = "除菌洗" },
        new() { Value = 102, Label = "标准" },
        new() { Value = 104, Label = "煮洗" },
        new() { Value = 106, Label = "蒸汽除菌洗" },
        new() { Value = 112, Label = "蒸汽除菌" },
    };

    /// <summary>小筒（0xDA 波轮）程序。</summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> DuplexSmallProgramOptions { get; } = new List<OptionItem>
    {
        new() { Value = 0, Label = "标准" },
        new() { Value = 1, Label = "快洗" },
        new() { Value = 2, Label = "毛毯" },
        new() { Value = 3, Label = "羊毛" },
        new() { Value = 4, Label = "浸洗" },
        new() { Value = 6, Label = "童装" },
        new() { Value = 7, Label = "强力洗" },
        new() { Value = 8, Label = "羽绒服" },
        new() { Value = 10, Label = "静音" },
        new() { Value = 11, Label = "筒自洁" },
        new() { Value = 12, Label = "风干" },
        new() { Value = 16, Label = "夏凉被" },
        new() { Value = 17, Label = "大件" },
        new() { Value = 18, Label = "家纺" },
        new() { Value = 19, Label = "牛仔" },
        new() { Value = 20, Label = "柔洗" },
        new() { Value = 21, Label = "手洗" },
        new() { Value = 24, Label = "筒烘干" },
        new() { Value = 25, Label = "快净洗" },
        new() { Value = 26, Label = "单脱水" },
        new() { Value = 27, Label = "内衣" },
        new() { Value = 28, Label = "漂洗 + 脱水" },
        new() { Value = 29, Label = "一分钟自洁" },
        new() { Value = 30, Label = "除菌" },
        new() { Value = 31, Label = "15 分钟" },
        new() { Value = 32, Label = "25 分钟" },
        new() { Value = 33, Label = "婴童" },
        new() { Value = 34, Label = "户外" },
        new() { Value = 35, Label = "丝绸" },
        new() { Value = 36, Label = "衬衫" },
        new() { Value = 37, Label = "煮洗" },
        new() { Value = 38, Label = "毛巾" },
    };

    /// <summary>干衣筒（0xDC）程序。</summary>
    [JsonIgnore]
    public IReadOnlyList<OptionItem> DuplexDryerProgramOptions { get; } = new List<OptionItem>
    {
        new() { Value = 16, Label = "标准烘" },
        new() { Value = 17, Label = "快干" },
        new() { Value = 0, Label = "棉织物" },
        new() { Value = 1, Label = "化纤" },
        new() { Value = 2, Label = "混合烘" },
        new() { Value = 3, Label = "牛仔" },
        new() { Value = 4, Label = "床单" },
        new() { Value = 5, Label = "户外" },
        new() { Value = 6, Label = "羽绒服" },
        new() { Value = 7, Label = "毛绒玩具" },
        new() { Value = 8, Label = "羊毛" },
        new() { Value = 9, Label = "除湿" },
        new() { Value = 10, Label = "冷风清新" },
        new() { Value = 11, Label = "热风烘" },
        new() { Value = 12, Label = "运动服" },
        new() { Value = 13, Label = "内衣" },
        new() { Value = 14, Label = "婴儿服" },
        new() { Value = 15, Label = "衬衫" },
        new() { Value = 18, Label = "清新" },
        new() { Value = 19, Label = "低温烘" },
        new() { Value = 20, Label = "节能烘" },
        new() { Value = 23, Label = "智能烘" },
        new() { Value = 24, Label = "蒸汽护理" },
        new() { Value = 25, Label = "大件" },
        new() { Value = 26, Label = "定时烘干" },
        new() { Value = 27, Label = "夜间烘" },
        new() { Value = 28, Label = "支架烘" },
        new() { Value = 29, Label = "西裤" },
        new() { Value = 30, Label = "除湿" },
        new() { Value = 31, Label = "丝绸" },
        new() { Value = 32, Label = "筒自洁" },
        new() { Value = 33, Label = "离子除菌" },
        new() { Value = 34, Label = "AI 智能烘" },
        new() { Value = 35, Label = "小件" },
        new() { Value = 36, Label = "外套" },
        new() { Value = 37, Label = "空气洗" },
        new() { Value = 38, Label = "毛巾" },
        new() { Value = 39, Label = "四件套" },
        new() { Value = 40, Label = "轻烘" },
        new() { Value = 48, Label = "羊毛护理" },
        new() { Value = 49, Label = "晒被子" },
        new() { Value = 50, Label = "校服" },
        new() { Value = 69, Label = "快干衣" },
        new() { Value = 70, Label = "瑜伽服" },
    };

    [JsonIgnore]
    public IReadOnlyList<OptionItem> DryerIntensityOptions { get; } = new List<OptionItem>
    {
        new() { Value = 1, Label = "低" },
        new() { Value = 2, Label = "中" },
        new() { Value = 3, Label = "高" },
    };

    private IReadOnlyList<OptionItem> DuplexProgramOptionsFor(int bucket) => bucket switch
    {
        DuplexSmallBucket => DuplexSmallProgramOptions,
        DuplexDryerBucket => DuplexDryerProgramOptions,
        _ => DuplexMainProgramOptions,
    };

    private IReadOnlyList<OptionItem> DuplexProgramPickerOptions()
    {
        var list = DuplexProgramOptionsFor(DuplexBucketInput);
        if (WasherProgramInput < 0 || list.Any(o => o.Value is int v && v == WasherProgramInput))
            return list;
        // 设备报了个当前列表里没收录的程序号：补一项「N 号程序」，避免下拉显示成「选择」把真实值藏起来
        var extra = new List<OptionItem>(list) { new() { Value = WasherProgramInput, Label = $"{WasherProgramInput} 号程序" } };
        return extra;
    }

    partial void OnDuplexBucketInputChanged(int value)
    {
        if (_syncingDuplexBucket) return;
        if (!_duplexDrums.ContainsKey(value)) return;
        ApplyDuplexBucketView(value);
        DuplexBucketChanged?.Invoke(value);
    }

    /// <summary>把三个桶的最新状态交给设备：首次装载时选中桶跟快照走，之后保留用户当前选择。</summary>
    public void ApplyDuplexDrums(IReadOnlyList<ApplianceDrumSnapshot> drums, int selectedBucket)
    {
        var firstLoad = _duplexDrums.Count == 0;
        _duplexDrums.Clear();
        foreach (var drum in drums) _duplexDrums[drum.Bucket] = drum;
        if (_duplexDrums.Count == 0) return;

        var target = !firstLoad && _duplexDrums.ContainsKey(DuplexBucketInput)
            ? DuplexBucketInput
            : _duplexDrums.ContainsKey(selectedBucket) ? selectedBucket : drums[0].Bucket;
        _syncingDuplexBucket = true;
        try
        {
            if (DuplexBucketInput != target) DuplexBucketInput = target;
        }
        finally
        {
            _syncingDuplexBucket = false;
        }
        if (firstLoad)
        {
            OnPropertyChanged(nameof(IsDuplexWasher));
            OnPropertyChanged(nameof(WasherSettingsHint));
            OnPropertyChanged(nameof(WasherSettingsTitle));
        }
        ApplyDuplexBucketView(target);
    }

    /// <summary>正在把选中桶的状态贴到面板（期间属性变化不算用户操作）。</summary>
    [JsonIgnore] public bool IsApplyingDuplexView => _syncingWasherParams;

    /// <summary>把选中桶的开关 / 状态 / 程序 / 档位贴到面板上（不触发下发）。</summary>
    private void ApplyDuplexBucketView(int bucket)
    {
        if (!_duplexDrums.TryGetValue(bucket, out var drum)) return;
        _syncingWasherParams = true;
        try
        {
            _washerParamsDirty = false;
            if (IsOn != drum.Power) IsOn = drum.Power;
            if (drum.Program >= 0) WasherProgramInput = drum.Program;
            if (drum.Param1 >= 0) WasherParam1Input = drum.Param1;
            if (drum.Param2 >= 0) WasherParam2Input = drum.Param2;
            if (drum.WaterLevel >= 0) WasherWaterLevelInput = drum.WaterLevel;
            _washerParamsLoaded = drum.Program >= 0;
        }
        finally
        {
            _syncingWasherParams = false;
        }
        ApplyApplianceState(drum.Running, drum.Status, drum.RemainingMinutes);
        if (drum.Running && drum.Progress > 0) ApplianceProgress = Math.Clamp((drum.Progress - 1) / 7.0, 0, 1);
        OnPropertyChanged(nameof(WasherProgramPickerOptions));
        OnPropertyChanged(nameof(WasherParam1PickerOptions));
        OnPropertyChanged(nameof(WasherParam1Label));
        OnPropertyChanged(nameof(WasherParam2Label));
        OnPropertyChanged(nameof(IsWasherParam2Visible));
        OnPropertyChanged(nameof(IsWasherWaterLevelVisible));
        OnPropertyChanged(nameof(WasherSettingsTitle));
        OnPropertyChanged(nameof(WasherSettingsHint));
    }
}