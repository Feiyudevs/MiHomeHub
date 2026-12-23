// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using MiHomeHub.Services;

namespace MiHomeHub.Models;

/// <summary>本机定时任务的触发方式。</summary>
public enum HomeTimerMode
{
    /// <summary>时刻：每天 / 工作日 / 周末 / 每周某天 / 仅一次。</summary>
    Clock,

    /// <summary>倒计时：保存后过 N 秒执行一次。</summary>
    Countdown,

    /// <summary>循环：每隔 N 秒执行一次。</summary>
    Interval,

    /// <summary>联动：设备属性满足条件时执行（如门磁打开 → 开空调），按边沿触发。</summary>
    Condition
}

/// <summary>
/// 本机联动的触发条件：某台设备的某个属性满足条件就执行动作。
/// 只存 (did, siid, piid) 与判断口径，属性名只用于界面回显。
/// </summary>
public sealed class HomeTimerTrigger
{
    public const string OpOn = "on";
    public const string OpOff = "off";
    public const string OpGt = "gt";
    public const string OpLt = "lt";
    public const string OpEq = "eq";

    [JsonPropertyName("did")] public string Did { get; set; } = "";
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("siid")] public int Siid { get; set; }
    [JsonPropertyName("piid")] public int Piid { get; set; }
    [JsonPropertyName("propName")] public string PropName { get; set; } = "";
    [JsonPropertyName("unit")] public string Unit { get; set; } = "";

    /// <summary>属性值类型：bool / number / text。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "bool";

    [JsonPropertyName("op")] public string Op { get; set; } = OpOn;
    [JsonPropertyName("numValue")] public double NumValue { get; set; }
    [JsonPropertyName("textValue")] public string TextValue { get; set; } = "";

    [JsonIgnore] public bool IsUsable => !string.IsNullOrEmpty(Did) && Siid > 0 && Piid > 0;

    /// <summary>条件的人话（「变为开」「高于 26℃」）。</summary>
    [JsonIgnore]
    public string ConditionText
    {
        get
        {
            switch (Kind)
            {
                case "bool":
                    return Op == OpOff ? "变为关" : "变为开";
                case "text":
                    return string.IsNullOrWhiteSpace(TextValue) ? "有变化" : $"等于「{TextValue}」";
                default:
                    var num = FormatNum(NumValue);
                    var withUnit = string.IsNullOrEmpty(Unit) ? num : num + Unit;
                    return Op switch
                    {
                        OpGt => $"高于 {withUnit}",
                        OpLt => $"低于 {withUnit}",
                        _ => $"等于 {withUnit}"
                    };
            }
        }
    }

    /// <summary>卡片上的一句话触发条件。</summary>
    [JsonIgnore]
    public string SummaryText
    {
        get
        {
            var device = string.IsNullOrWhiteSpace(DeviceName) ? "设备" : DeviceName;
            var prop = string.IsNullOrWhiteSpace(PropName) ? "" : PropName;
            // 开关类：设备名 + 变为开 / 变为关
            if (Kind == "bool") return $"{device} {(prop.Length > 0 ? prop : "")}{ConditionText}".Replace("  ", " ");
            return prop.Length > 0 ? $"{device} {prop} {ConditionText}" : $"{device} {ConditionText}";
        }
    }

    private static string FormatNum(double v) =>
        Math.Abs(v - Math.Round(v)) < 0.0001
            ? ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture)
            : v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>判断读到的属性值是否满足条件；<paramref name="raw"/> 为 null 表示这拍没读到。</summary>
    public bool Matches(object? raw)
    {
        if (raw == null) return false;
        switch (Kind)
        {
            case "bool":
                if (!TryBool(raw, out var b)) return false;
                return Op == OpOff ? !b : b;
            case "text":
                var text = raw as string ?? raw.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(TextValue)) return true;
                return string.Equals(text.Trim(), TextValue.Trim(), StringComparison.OrdinalIgnoreCase);
            default:
                if (!TryNumber(raw, out var num)) return false;
                const double eps = 0.05;
                return Op switch
                {
                    OpGt => num > NumValue + eps,
                    OpLt => num < NumValue - eps,
                    _ => Math.Abs(num - NumValue) <= eps
                };
        }
    }

    private static bool TryBool(object raw, out bool value)
    {
        value = false;
        switch (raw)
        {
            case bool b: value = b; return true;
            case string s:
                if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) { value = true; return true; }
                if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) { value = false; return true; }
                return false;
            case System.Text.Json.JsonElement el:
                if (el.ValueKind == System.Text.Json.JsonValueKind.True) { value = true; return true; }
                if (el.ValueKind == System.Text.Json.JsonValueKind.False) { value = false; return true; }
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetDouble(out var d)) { value = d != 0; return true; }
                return false;
            default:
                if (TryNumber(raw, out var n)) { value = n != 0; return true; }
                return false;
        }
    }

    private static bool TryNumber(object raw, out double value)
    {
        value = 0;
        switch (raw)
        {
            case double d: value = d; return true;
            case float f: value = f; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case decimal m: value = (double)m; return true;
            case bool b: value = b ? 1 : 0; return true;
            case string s:
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            case System.Text.Json.JsonElement el:
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number) return el.TryGetDouble(out value);
                if (el.ValueKind == System.Text.Json.JsonValueKind.True) { value = 1; return true; }
                if (el.ValueKind == System.Text.Json.JsonValueKind.False) { value = 0; return true; }
                if (el.ValueKind == System.Text.Json.JsonValueKind.String)
                    return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
                return false;
            default:
                return false;
        }
    }
}

/// <summary>
/// 定时任务里的一条动作，与自动化「添加动作」同一套类型：
/// 设备（到点把某台设备的某个属性写成某个值）、延时（等一段时间再执行后面的动作）、
/// 执行场景（运行一条米家手动场景）。直接存最终值，本机定时不需要联网建场景。
/// </summary>
public sealed class HomeTimerAction
{
    public const string TypeDevice = "device";
    public const string TypeDelay = "delay";
    public const string TypeScene = "scene";

    /// <summary>动作类型：device / delay / scene（老数据没有这个字段，按设备动作处理）。</summary>
    [JsonPropertyName("type")] public string Type { get; set; } = TypeDevice;

    [JsonIgnore] public bool IsDelay => string.Equals(Type, TypeDelay, StringComparison.Ordinal);
    [JsonIgnore] public bool IsScene => string.Equals(Type, TypeScene, StringComparison.Ordinal);
    [JsonIgnore] public bool IsDevice => !IsDelay && !IsScene;

    /// <summary>延时时长（秒），仅延时动作使用。</summary>
    [JsonPropertyName("delaySeconds")] public int DelaySeconds { get; set; } = 60;

    /// <summary>要执行的手动场景：id 用于执行，名称只用于界面回显。</summary>
    [JsonPropertyName("sceneId")] public string SceneId { get; set; } = "";
    [JsonPropertyName("sceneName")] public string SceneName { get; set; } = "";

    [JsonPropertyName("did")] public string Did { get; set; } = "";
    [JsonPropertyName("deviceName")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("siid")] public int Siid { get; set; }
    [JsonPropertyName("piid")] public int Piid { get; set; }

    /// <summary>属性展示名（如「亮度」）与单位，只用于界面回显。</summary>
    [JsonPropertyName("propName")] public string PropName { get; set; } = "";
    [JsonPropertyName("unit")] public string Unit { get; set; } = "";

    /// <summary>
    /// 多开开关这一路的键名（「左键」「开关 2」）：几路在规格里都叫「开关」，
    /// 不带键名时定时列表只写「打开 / 关闭」，分不清动的是哪一键。非开关通道为空。
    /// </summary>
    [JsonPropertyName("keyName")] public string KeyName { get; set; } = "";

    /// <summary>值类型：bool / number / option / text。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "bool";

    [JsonPropertyName("boolValue")] public bool BoolValue { get; set; }
    [JsonPropertyName("numValue")] public double NumValue { get; set; }
    [JsonPropertyName("textValue")] public string TextValue { get; set; } = "";
    [JsonPropertyName("optionValue")] public long OptionValue { get; set; }

    /// <summary>枚举值的展示名（规格里的中文选项），重新解析规格也还能显示人话。</summary>
    [JsonPropertyName("optionLabel")] public string OptionLabel { get; set; } = "";

    /// <summary>下发到设备的值：bool / 整数 / 小数 / 文本。</summary>
    public object ToValue() => Kind switch
    {
        "bool" => BoolValue,
        "option" => OptionValue,
        "text" => TextValue,
        _ => Math.Abs(NumValue - Math.Round(NumValue)) < 0.0001
            ? (object)(long)Math.Round(NumValue)
            : (object)Math.Round(NumValue, 2)
    };

    /// <summary>动作行标题：设备名 / 延时 / 场景名。</summary>
    public string DisplayTitle => IsDelay
        ? "延时"
        : IsScene
            ? (string.IsNullOrWhiteSpace(SceneName) ? "执行场景" : SceneName)
            : DeviceName;

    /// <summary>这条动作做什么（「关闭」「亮度 50%」「等待 30 秒」「执行该场景」）。</summary>
    public string ActionText
    {
        get
        {
            if (IsDelay) return $"等待 {HomeTimerSchedule.FormatAmount(Math.Max(1, DelaySeconds))}";
            if (IsScene) return "执行该场景";

            switch (Kind)
            {
                case "bool":
                    var word = BoolValue ? "打开" : "关闭";
                    if (!string.IsNullOrEmpty(KeyName)) return $"{KeyName} {word}";
                    var stem = DeviceActionKeys.BoolStem(PropName);
                    return stem.Length == 0 ? word : $"{stem} {word}";
                case "toggle":
                    // 到点按设备实时状态取反：当前开就关、当前关就开
                    const string toggleWord = "自动切换";
                    if (!string.IsNullOrEmpty(KeyName)) return $"{KeyName} {toggleWord}";
                    var toggleStem = DeviceActionKeys.BoolStem(PropName);
                    return toggleStem.Length == 0 ? toggleWord : $"{toggleStem} {toggleWord}";
                case "option":
                    return string.IsNullOrWhiteSpace(OptionLabel) ? "切换模式" : OptionLabel;
                case "text":
                    return string.IsNullOrWhiteSpace(TextValue) ? "写入文字" : $"写入「{TextValue}」";
                default:
                    var v = NumValue.ToString("0.##", CultureInfo.InvariantCulture);
                    var num = string.IsNullOrEmpty(Unit) ? v : v + Unit;
                    return string.IsNullOrWhiteSpace(PropName) ? num : $"{PropName} {num}";
            }
        }
    }

    /// <summary>卡片上的动作摘要：设备名 + 做了什么；开关类设备名后面不再重复属性名。</summary>
    public string SummaryText => IsDelay
        ? $"延时 {HomeTimerSchedule.FormatAmount(Math.Max(1, DelaySeconds))}"
        : IsScene
            ? $"执行「{(string.IsNullOrWhiteSpace(SceneName) ? "场景" : SceneName)}」"
            : Kind == "bool" && string.IsNullOrEmpty(KeyName)
                ? $"{DeviceName}{ActionText}"
                : $"{DeviceName} {ActionText}";

    /// <summary>落盘自检：这条动作是否还有效（设备动作要 did 与属性号，延时要有秒数，场景要有 id）。</summary>
    public bool IsUsable() => IsDelay
        ? DelaySeconds >= 1
        : IsScene
            ? !string.IsNullOrWhiteSpace(SceneId)
            : !string.IsNullOrEmpty(Did) && Siid > 0 && Piid > 0;
}

/// <summary>
/// 一条本机定时任务。只在本软件运行时由进程内调度器触发，不写入米家云端。
/// </summary>
public sealed class HomeTimer
{
    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("mode")] public HomeTimerMode Mode { get; set; } = HomeTimerMode.Clock;

    /// <summary>时刻模式的「时:分」（HH:mm）。</summary>
    [JsonPropertyName("time")] public string TimeOfDay { get; set; } = "22:00";

    /// <summary>重复规则：-1 仅一次 / 0 每天 / 8 工作日 / 9 周末 / 1–7 周一至周日 / 10 自定义周几。</summary>
    [JsonPropertyName("repeat")] public int Repeat { get; set; } = HomeTimerSchedule.RepeatDaily;

    /// <summary>自定义重复的星期（1=周一 … 7=周日）；仅 <see cref="Repeat"/> 为 10 时生效。</summary>
    [JsonPropertyName("weekdays")] public List<int> Weekdays { get; set; } = new();

    [JsonPropertyName("countdown")] public int CountdownSeconds { get; set; } = 600;
    [JsonPropertyName("interval")] public int IntervalSeconds { get; set; } = 3600;

    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    /// <summary>下次执行时刻（UTC unix 秒）；0 表示没有排期。</summary>
    [JsonPropertyName("nextRun")] public long NextRunUnix { get; set; }

    /// <summary>上次执行时刻；0 表示还没执行过。</summary>
    [JsonPropertyName("lastRun")] public long LastRunUnix { get; set; }

    /// <summary>一次性任务执行完的时刻；0 表示还没结束。</summary>
    [JsonPropertyName("completed")] public long CompletedUnix { get; set; }

    /// <summary>到点时软件没在运行，事后标记为错过（不会补执行）。</summary>
    [JsonPropertyName("missed")] public bool Missed { get; set; }

    [JsonPropertyName("actions")] public List<HomeTimerAction> Actions { get; set; } = new();

    /// <summary>联动模式（<see cref="HomeTimerMode.Condition"/>）的触发条件；其它模式为 null。</summary>
    [JsonPropertyName("trigger")] public HomeTimerTrigger? Trigger { get; set; }

    /// <summary>用户没起名时按规则自动生成的标题。</summary>
    [JsonIgnore] public string DisplayName =>
        string.IsNullOrWhiteSpace(Name) ? HomeTimerSchedule.AutoName(this) : Name.Trim();

    [JsonIgnore] public bool IsRepeating => HomeTimerSchedule.IsRepeating(this);

    /// <summary>卡片上的一句话动作摘要（最多列三项）。</summary>
    [JsonIgnore]
    public string ActionSummary
    {
        get
        {
            if (Actions.Count == 0) return "没有动作";
            var head = string.Join("、", Actions.Take(3).Select(a => a.SummaryText));
            return Actions.Count > 3 ? $"{head} 等 {Actions.Count} 项" : head;
        }
    }
}

/// <summary>定时任务的排期计算与文案（本机时区）。</summary>
public static class HomeTimerSchedule
{
    public const int RepeatOnce = -1;
    public const int RepeatDaily = 0;
    public const int RepeatWorkdays = 8;
    public const int RepeatWeekend = 9;

    /// <summary>自定义周几：具体日期看 <see cref="HomeTimer.Weekdays"/>。</summary>
    public const int RepeatCustom = 10;

    public static bool IsRepeating(HomeTimer timer) =>
        timer.Mode == HomeTimerMode.Interval ||
        (timer.Mode == HomeTimerMode.Clock && timer.Repeat != RepeatOnce);

    /// <summary>某个重复规则下，day 这一天是否执行。</summary>
    public static bool MatchesRepeat(int repeat, DayOfWeek day) => MatchesRepeat(repeat, null, day);

    /// <summary>带自定义周几集合的匹配：周日的 DayOfWeek=0，这里统一按 1–7 存。</summary>
    public static bool MatchesRepeat(int repeat, IReadOnlyList<int>? weekdays, DayOfWeek day) => repeat switch
    {
        RepeatOnce => true,
        RepeatDaily => true,
        RepeatWorkdays => day is >= DayOfWeek.Monday and <= DayOfWeek.Friday,
        RepeatWeekend => day is DayOfWeek.Saturday or DayOfWeek.Sunday,
        RepeatCustom => weekdays != null && weekdays.Contains(IsoWeekday(day)),
        >= 1 and <= 7 => (int)day == repeat % 7,
        _ => true
    };

    /// <summary>把 DayOfWeek 转成 1=周一 … 7=周日。</summary>
    public static int IsoWeekday(DayOfWeek day) => day == DayOfWeek.Sunday ? 7 : (int)day;

    /// <summary>清洗自定义周几：只留 1–7，去重并升序。</summary>
    public static List<int> CleanWeekdays(IEnumerable<int>? weekdays) =>
        (weekdays ?? Enumerable.Empty<int>())
            .Where(d => d is >= 1 and <= 7)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

    /// <summary>自定义周几的一句话：工作日 / 周末 / 周一、周三 / 周一 等 3 天。</summary>
    public static string DescribeWeekdays(IReadOnlyList<int>? weekdays)
    {
        var days = CleanWeekdays(weekdays);
        if (days.Count == 0) return "未选日期";
        if (days.Count == 7) return "每天";
        if (days.Count == 5 && days.SequenceEqual(new[] { 1, 2, 3, 4, 5 })) return "工作日";
        if (days.Count == 2 && days.SequenceEqual(new[] { 6, 7 })) return "周末";
        if (days.Count <= 3) return string.Join("、", days.Select(WeekName));
        return $"{WeekName(days[0])} 等 {days.Count} 天";
    }

    /// <summary>时刻模式的下一次执行：从今天开始往后找 8 天，找不到返回 null。</summary>
    public static DateTimeOffset? NextClockOccurrence(string timeOfDay, int repeat, DateTimeOffset now)
        => NextClockOccurrence(timeOfDay, repeat, null, now);

    /// <summary>带任务实例的排期：自定义周几会一起带上。</summary>
    public static DateTimeOffset? NextClockOccurrence(string timeOfDay, HomeTimer timer, DateTimeOffset now)
        => NextClockOccurrence(timeOfDay, timer.Repeat, timer.Weekdays, now);

    /// <summary>时刻模式的下一次执行（自定义周几版）：从今天开始往后找 8 天，找不到返回 null。</summary>
    public static DateTimeOffset? NextClockOccurrence(string timeOfDay, int repeat,
        IReadOnlyList<int>? weekdays, DateTimeOffset now)
    {
        if (!TimeSpan.TryParseExact(timeOfDay, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            time = new TimeSpan(8, 0, 0);

        for (var offset = 0; offset <= 8; offset++)
        {
            var day = now.Date.AddDays(offset);
            if (!MatchesRepeat(repeat, weekdays, day.DayOfWeek)) continue;
            var candidate = new DateTimeOffset(day.Add(time), now.Offset);
            // 留 1 秒余量：刚点保存、时间正好落在当前这一秒时，算下一次而不是立刻补执行
            if (candidate > now.AddSeconds(1)) return candidate;
        }
        return null;
    }

    /// <summary>从「现在」算下一次执行（保存 / 重新启用时用）。</summary>
    public static long ComputeFromNow(HomeTimer timer, DateTimeOffset now)
    {
        switch (timer.Mode)
        {
            // 联动没有排期：由状态轮询边沿触发
            case HomeTimerMode.Condition:
                return 0;
            case HomeTimerMode.Countdown:
                return now.AddSeconds(Math.Max(1, timer.CountdownSeconds)).ToUnixTimeSeconds();
            case HomeTimerMode.Interval:
                return now.AddSeconds(Math.Max(1, timer.IntervalSeconds)).ToUnixTimeSeconds();
            default:
                return NextClockOccurrence(timer.TimeOfDay, timer, now)?.ToUnixTimeSeconds() ?? 0;
        }
    }

    /// <summary>
    /// 一次执行完之后排下一次：循环按原节拍往后推（错过多次只补排到未来），
    /// 时刻模式重新算下一个符合重复规则的时刻。
    /// </summary>
    public static long NextAfterRun(HomeTimer timer, DateTimeOffset now)
    {
        if (timer.Mode == HomeTimerMode.Interval)
        {
            var step = Math.Max(1, timer.IntervalSeconds);
            var nowUnix = now.ToUnixTimeSeconds();
            var next = timer.NextRunUnix > 0 ? timer.NextRunUnix : nowUnix;
            if (next <= nowUnix)
            {
                // 直接算需要跨过几个间隔，休眠很久也不会因为循环次数上限排错
                var steps = (nowUnix - next) / step + 1;
                next += steps * step;
            }
            return next;
        }

        if (timer.Mode == HomeTimerMode.Clock && timer.Repeat != RepeatOnce)
            return NextClockOccurrence(timer.TimeOfDay, timer, now)?.ToUnixTimeSeconds() ?? 0;

        return 0;
    }

    /// <summary>
    /// 启动装载时的自检：
    /// 循环与按天重复的任务把排期推到未来；一次性任务错过的标为「已错过」，不补执行。
    /// </summary>
    public static void Normalize(HomeTimer timer, DateTimeOffset now)
    {
        // 自定义周几：清掉脏值；一天都没选就退回每天，避免这条任务永远排不上
        if (timer.Repeat == RepeatCustom)
        {
            timer.Weekdays = CleanWeekdays(timer.Weekdays);
            if (timer.Weekdays.Count == 0) timer.Repeat = RepeatDaily;
        }

        var nowUnix = now.ToUnixTimeSeconds();

        // 联动：无排期，保持启用由状态轮询判断条件
        if (timer.Mode == HomeTimerMode.Condition)
        {
            timer.NextRunUnix = 0;
            return;
        }

        if (!timer.Enabled)
        {
            timer.NextRunUnix = 0;
            return;
        }

        if (timer.NextRunUnix <= 0)
        {
            timer.NextRunUnix = ComputeFromNow(timer, now);
            return;
        }

        if (timer.NextRunUnix > nowUnix) return;

        if (timer.Mode == HomeTimerMode.Interval)
        {
            timer.NextRunUnix = NextAfterRun(timer, now);
            return;
        }

        if (timer.Mode == HomeTimerMode.Clock && timer.Repeat != RepeatOnce)
        {
            timer.NextRunUnix = NextClockOccurrence(timer.TimeOfDay, timer, now)?.ToUnixTimeSeconds() ?? 0;
            if (timer.NextRunUnix == 0) timer.Enabled = false;
            return;
        }

        // 一次性（仅一次的定时 / 倒计时）：软件当时不在，过了就过了
        timer.Enabled = false;
        timer.Missed = true;
        timer.NextRunUnix = 0;
    }

    /// <summary>「每天 22:00」「每 2 小时」「倒计时 30 分钟」这类排期说明。</summary>
    public static string DescribeSchedule(HomeTimer timer)
    {
        switch (timer.Mode)
        {
            case HomeTimerMode.Condition:
                return $"当 {timer.Trigger?.SummaryText ?? "条件满足"}";
            case HomeTimerMode.Countdown:
                return $"倒计时 {FormatAmount(timer.CountdownSeconds)}";
            case HomeTimerMode.Interval:
                return $"每 {FormatAmount(timer.IntervalSeconds)}";
            default:
                var time = NormalizeTimeText(timer.TimeOfDay);
                return timer.Repeat switch
                {
                    RepeatOnce => $"一次 · {time}",
                    RepeatDaily => $"每天 {time}",
                    RepeatWorkdays => $"工作日 {time}",
                    RepeatWeekend => $"周末 {time}",
                    RepeatCustom => $"{DescribeWeekdays(timer.Weekdays)} {time}",
                    >= 1 and <= 7 => $"每{WeekName(timer.Repeat)} {time}",
                    _ => time
                };
        }
    }

    /// <summary>卡片右侧的短状态：2 小时后 / 已暂停 / 已执行 / 已错过（完整时间放悬停提示）。</summary>
    public static string DescribeStatus(HomeTimer timer, DateTimeOffset now)
    {
        if (timer.Mode == HomeTimerMode.Condition)
            return timer.Enabled ? "监听中" : "已暂停";

        if (!timer.Enabled)
        {
            if (timer.CompletedUnix > 0) return "已执行";
            return timer.Missed ? "已错过" : "已暂停";
        }

        if (timer.NextRunUnix <= 0) return "未排期";

        var remain = timer.NextRunUnix - now.ToUnixTimeSeconds();
        return remain <= 0 ? "执行中" : FormatRemaining(remain);
    }

    /// <summary>悬停提示 / 日志用的完整说明：排期、下一次具体时刻、设备动作。</summary>
    public static string DescribeDetail(HomeTimer timer, DateTimeOffset now)
    {
        var head = $"{DescribeSchedule(timer)} · {timer.ActionSummary}";
        if (timer.Mode == HomeTimerMode.Condition)
        {
            var local = "\n条件满足时在本机直接执行（需保持本软件运行）";
            if (!timer.Enabled) return $"{head}\n已暂停{local}";
            return timer.LastRunUnix > 0
                ? $"{head}\n上次触发 {DateTimeOffset.FromUnixTimeSeconds(timer.LastRunUnix).ToLocalTime():M月d日 HH:mm}{local}"
                : $"{head}\n等待条件满足{local}";
        }
        if (!timer.Enabled)
        {
            var state = timer.CompletedUnix > 0 ? "已执行" : timer.Missed ? "已错过（当时软件未运行）" : "已暂停";
            return $"{head}\n{state}";
        }

        if (timer.NextRunUnix <= 0) return $"{head}\n未排期";

        var next = DateTimeOffset.FromUnixTimeSeconds(timer.NextRunUnix).ToLocalTime();
        return $"{head}\n下次 {next:yyyy年M月d日 HH:mm}（{FormatRemaining(timer.NextRunUnix - now.ToUnixTimeSeconds())}）";
    }

    /// <summary>自动标题：没起名时列表里也能一眼看出这条是几点 / 隔多久。</summary>
    public static string AutoName(HomeTimer timer)
    {
        switch (timer.Mode)
        {
            case HomeTimerMode.Condition:
                return timer.Trigger?.SummaryText ?? "联动";
            case HomeTimerMode.Countdown:
                return $"倒计时 {FormatAmount(timer.CountdownSeconds)}";
            case HomeTimerMode.Interval:
                return $"每 {FormatAmount(timer.IntervalSeconds)}";
            default:
                var time = NormalizeTimeText(timer.TimeOfDay);
                return timer.Repeat switch
                {
                    RepeatOnce => $"定时 {time}",
                    RepeatDaily => $"每天 {time}",
                    RepeatWorkdays => $"工作日 {time}",
                    RepeatWeekend => $"周末 {time}",
                    RepeatCustom => $"{DescribeWeekdays(timer.Weekdays)} {time}",
                    >= 1 and <= 7 => $"每{WeekName(timer.Repeat)} {time}",
                    _ => $"定时 {time}"
                };
        }
    }

    /// <summary>45 秒 / 30 分钟 / 2 小时 / 1 小时 30 分。</summary>
    public static string FormatAmount(int seconds)
    {
        if (seconds <= 0) return "0 秒";
        if (seconds < 60) return $"{seconds} 秒";
        var minutes = seconds / 60;
        var rest = seconds % 60;
        if (minutes < 60)
            return rest == 0 ? $"{minutes} 分钟" : $"{minutes} 分 {rest} 秒";
        var hours = minutes / 60;
        minutes %= 60;
        return minutes == 0 ? $"{hours} 小时" : $"{hours} 小时 {minutes} 分";
    }

    /// <summary>剩余时间：35 秒后 / 12 分钟后 / 2 小时 10 分后 / 1 天 3 小时后。</summary>
    public static string FormatRemaining(long seconds)
    {
        if (seconds <= 0) return "即将执行";
        if (seconds < 60) return $"{seconds} 秒后";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes} 分钟后";
        var hours = minutes / 60;
        minutes %= 60;
        if (hours < 24) return minutes == 0 ? $"{hours} 小时后" : $"{hours} 小时 {minutes} 分后";
        var days = hours / 24;
        hours %= 24;
        return hours == 0 ? $"{days} 天后" : $"{days} 天 {hours} 小时后";
    }

    public static string WeekName(int repeat) => repeat switch
    {
        1 => "周一",
        2 => "周二",
        3 => "周三",
        4 => "周四",
        5 => "周五",
        6 => "周六",
        7 => "周日",
        _ => ""
    };

    private static string NormalizeTimeText(string timeOfDay) =>
        TimeSpan.TryParseExact(timeOfDay, @"hh\:mm", CultureInfo.InvariantCulture, out var time)
            ? time.ToString(@"hh\:mm")
            : "08:00";
}
