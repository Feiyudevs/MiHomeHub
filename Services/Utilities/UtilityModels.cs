// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;

namespace MiHomeHub.Services.Utilities;

/// <summary>账单类型：电、水、燃气、宽带、话费。一个供应商可以同时覆盖多类（如城燃公众号兼查水气）。</summary>
public enum UtilityKind
{
    Electricity,
    Water,
    Gas,
    Broadband,
    Mobile,
}

/// <summary>
/// 接入认证方式。优先级固定：会话导入 &gt; 扫码 &gt; 验证码 &gt; 密码；<see cref="None"/> 是手动录入 / 本地表计这类无需登录的来源。
/// </summary>
public enum UtilityAuthMode
{
    None,
    SessionImport,
    QrScan,
    SmsCode,
    Password,
}

/// <summary>供应商层级，只用于界面排序与说明，不参与数据模型。</summary>
public enum ProviderTier
{
    BuiltIn,
    ProtocolFamily,
    Community,
    CommercialAggregate,
    Fallback,
}

/// <summary>
/// 能力位：适配器明确说自己有哪些字段。缺的字段就是 null，界面按位隐藏，不假装有数据。
/// </summary>
[Flags]
public enum ProviderCapability
{
    None = 0,
    Balance = 1 << 0,
    Arrears = 1 << 1,
    Bills = 1 << 2,
    PaymentHistory = 1 << 3,
    DailyUsage = 1 << 4,
    MeterReading = 1 << 5,
}

/// <summary>会话状态机：有效 → 临近过期 → 需要重新授权 / 被风控拦截。</summary>
public enum UtilityAuthState
{
    Valid,
    Expiring,
    NeedsReauth,
    Blocked,
}

/// <summary>
/// 快照的时效性。自动抓取成功是 Live；手动录入是 Manual；从本地缓存恢复是 Cached；本次抓取失败但还留着旧数据是 Stale。
/// </summary>
public enum UtilityDataQuality
{
    Unavailable,
    Live,
    Cached,
    Manual,
    Stale,
}

/// <summary>读数量纲（对齐 HA 的 device_class 语义）。</summary>
public enum ReadingKind
{
    Energy,
    Power,
    Water,
    Gas,
    Money,
}

/// <summary>读数的统计语义（对齐 HA 的 state_class）。</summary>
public enum ReadingAggregation
{
    Measurement,
    Total,
    TotalIncreasing,
}

/// <summary>一个用户配置的缴费户号。凭据绝不在这里，只在加密的会话文件里。</summary>
public sealed record UtilityAccount(
    string Id,
    string ProviderId,
    UtilityKind Kind,
    string DisplayName,
    string AccountNo,
    string Region = "",
    bool Enabled = true)
{
    /// <summary>该户号所属的登录账号（手机号 / 95598 账号）；旧数据为空时按平台唯一登录账号推断。</summary>
    public string LoginAccount { get; init; } = "";

    /// <summary>用户自己起的别名；有别名时下拉菜单和明细标题优先显示别名，不再显示户号。</summary>
    public string Alias { get; init; } = "";
}

public sealed record MeterReading(
    string MeterId,
    DateTimeOffset At,
    double Value,
    string Unit,
    ReadingKind Kind,
    ReadingAggregation Aggregation,
    string Source = "auto");

/// <summary>一期账单：应缴、账期、到期日；缴过的带缴费日期与实缴金额。</summary>
public sealed record UtilityBill(
    string Id,
    string AccountId,
    string Period,
    double Amount,
    DateOnly? DueDate,
    bool IsPaid,
    DateOnly? PaidOn,
    double? PaidAmount,
    double? Penalty,
    string? Note);

/// <summary>一笔缴费记录（由账单或供应商流水归一而来）。</summary>
public sealed record UtilityPayment(
    string Id,
    string AccountId,
    DateOnly PaidOn,
    double Amount,
    string? Period,
    string? Method = null);

/// <summary>某一年度的月度账单与缴费流水（按年补拉历史时返回）。</summary>
public sealed record UtilityBillYear(
    IReadOnlyList<UtilityBill> Bills,
    IReadOnlyList<UtilityPayment> Payments);

/// <summary>某一天的用电明细（含当天电费 / 气温），用于设置页逐日列表展示。</summary>
public sealed record UtilityDailyUsage(DateOnly Date, double Kwh, double? Charge = null, double? AvgTemperature = null);

/// <summary>年度阶梯电价的一档：档位名、起止电量（度）与单价（元/度）；最高档没有上限。</summary>
public sealed record ElectricityTierRate(
    string Name,
    double? FromKwh = null,
    double? ToKwh = null,
    double? PricePerKwh = null);

/// <summary>
/// 电价与阶梯计费信息：只放供应商明确返回的字段，缺的保持 null，界面按有值的项展示。
/// <see cref="Tier"/> 当前阶梯档位，<see cref="UnitPrice"/> 当前阶梯单价（元/度），
/// <see cref="TierRemainingKwh"/> 本档剩余电量，<see cref="AveragePrice"/> 按账单金额 / 电量折算的综合电价，
/// <see cref="Tiers"/> 官方返回的各档电量区间与单价（如南网年度阶梯接口）。
/// </summary>
public sealed record ElectricityTariff(
    int? Tier = null,
    double? UnitPrice = null,
    double? TierRemainingKwh = null,
    double? AveragePrice = null,
    IReadOnlyList<ElectricityTierRate>? Tiers = null);

/// <summary>
/// 所有通道的统一出口：不论数据来自抓包、商用接口、手动录入还是本地表计，都只产出这一种快照。
/// 字段缺就是 null，调用方结合 <see cref="ProviderDescriptor.Capabilities"/> 判断。
/// </summary>
public sealed record ProviderSnapshot(
    string AccountId,
    string ProviderId,
    DateTimeOffset FetchedAt,
    double? Balance,
    double? Arrears,
    double? CurrentBillAmount,
    DateOnly? DueDate,
    DateOnly? LastPaymentDate,
    double? LastPaymentAmount,
    IReadOnlyList<MeterReading> Readings,
    IReadOnlyList<UtilityBill> Bills,
    IReadOnlyList<UtilityPayment> Payments,
    string? Note = null,
    IReadOnlyList<UtilityDailyUsage>? DailyUsages = null,
    string? CurrentBillPeriod = null,
    ElectricityTariff? Tariff = null,
    double? YearUsageKwh = null);

public sealed record FetchScope(bool IncludeReadings = true, bool IncludeBills = true);

/// <summary>授权输入：按认证方式带上验证码 / 扫码票据 / 抓包会话参数。</summary>
public sealed record AuthInput(UtilityAuthMode Mode, IReadOnlyDictionary<string, string> Fields)
{
    public static AuthInput Empty { get; } =
        new(UtilityAuthMode.None, new Dictionary<string, string>(StringComparer.Ordinal));

    public static AuthInput Session(IReadOnlyDictionary<string, string> fields) =>
        new(UtilityAuthMode.SessionImport, fields);
}

/// <summary>授权产出的会话：凭据只在这里流转，落盘前由 SessionStore 加密。</summary>
public sealed record ProviderSession(
    string AccountId,
    string ProviderId,
    UtilityAuthState State,
    IReadOnlyDictionary<string, string> Credentials,
    DateTimeOffset ObtainedAt,
    DateTimeOffset? ExpiresAt,
    string? Message = null);

/// <summary>适配器自述：界面用它排序、显示覆盖范围与能查到的字段。</summary>
public sealed record ProviderDescriptor(
    string Id,
    string DisplayName,
    string ProtocolFamily,
    IReadOnlyList<UtilityKind> Kinds,
    IReadOnlyList<string> Regions,
    IReadOnlyList<UtilityAuthMode> AuthModes,
    ProviderCapability Capabilities,
    ProviderTier Tier,
    string Version);

/// <summary>适配器基类异常：三种子类对应三种不同的 UI 处理（重新授权 / 重试 / 适配器异常）。</summary>
public class UtilityProviderException : Exception
{
    public UtilityProviderException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>登录态过期或被拒绝：会话标记 NeedsReauth，界面弹「重新授权」。</summary>
public sealed class UtilityAuthException : UtilityProviderException
{
    public UtilityAuthException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>网络、限流、服务端 5xx：保持会话，退避重试。</summary>
public sealed class UtilityTransientException : UtilityProviderException
{
    public UtilityTransientException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>接口变了 / 返回结构对不上：适配器异常，保留上次快照，不把会话废掉。</summary>
public sealed class UtilitySchemaException : UtilityProviderException
{
    public UtilitySchemaException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
