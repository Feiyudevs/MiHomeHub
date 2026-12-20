// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 一份声明式接入配置：描述同构接口的请求路径与字段映射。
/// 同一套系统集成商服务的多个城市共用一份 profile，城市差异落到参数里，加城市不用写代码。
/// </summary>
public sealed class UtilityProfile
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ProtocolFamily { get; set; } = "generic-json";
    public string Version { get; set; } = "1.0";

    /// <summary>electricity / water / gas / broadband / mobile。</summary>
    public List<string> Kinds { get; set; } = new();

    /// <summary>覆盖地区："*" 表示全国，或省 / 市编码、名称前缀。</summary>
    public List<string> Regions { get; set; } = new() { "*" };

    /// <summary>none / sessionImport / qrScan / smsCode / password。</summary>
    public List<string> AuthModes { get; set; } = new() { "sessionImport" };

    /// <summary>balance / arrears / bills / paymentHistory / dailyUsage / meterReading。</summary>
    public List<string> Capabilities { get; set; } = new();

    /// <summary>builtIn / protocolFamily / community / commercialAggregate / fallback。</summary>
    public string Tier { get; set; } = "protocolFamily";

    /// <summary>会话有效期（小时）；&lt;= 0 表示不过期（手动 / 本地表计）。</summary>
    public double SessionHours { get; set; } = 24;

    public string BaseUrl { get; set; } = "";

    /// <summary>会话里必须提供的字段名，例如 token / cookie / codeId。</summary>
    public List<string> RequiredCredentials { get; set; } = new() { "token" };

    /// <summary>查余额 / 欠费 / 最近缴费的接口路径，支持 {accountNo}、{region} 占位。</summary>
    public string BalancePath { get; set; } = "";

    /// <summary>查账单列表的接口路径；与 <see cref="BalancePath"/> 至少配一个。</summary>
    public string BillsPath { get; set; } = "";

    public ProfileMap Map { get; set; } = new();

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static UtilityProfile Parse(string json)
    {
        UtilityProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize<UtilityProfile>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new UtilitySchemaException("profile 不是有效 JSON：" + ex.Message, ex);
        }

        if (profile is null) throw new UtilitySchemaException("profile 内容为空");
        if (string.IsNullOrWhiteSpace(profile.Id)) throw new UtilitySchemaException("profile 缺少 id");
        if (string.IsNullOrWhiteSpace(profile.BalancePath) && string.IsNullOrWhiteSpace(profile.BillsPath))
            throw new UtilitySchemaException("profile 至少要配置 balancePath 或 billsPath");
        profile.Map ??= new ProfileMap();
        return profile;
    }

    /// <summary>从目录批量读取 profile；单个文件写坏了只跳过它，不拖累其它城市。</summary>
    public static IReadOnlyList<UtilityProfile> LoadDirectory(string directory)
    {
        var list = new List<UtilityProfile>();
        if (!Directory.Exists(directory)) return list;

        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                list.Add(Parse(File.ReadAllText(file)));
            }
            catch
            {
                // 单个 profile 损坏就跳过：其余城市的适配器照常加载
            }
        }
        return list;
    }

    public ProviderDescriptor ToDescriptor()
    {
        var kinds = Kinds
            .Select(k => Enum.TryParse<UtilityKind>(k, ignoreCase: true, out var parsed) ? parsed : (UtilityKind?)null)
            .Where(k => k is not null)
            .Select(k => k!.Value)
            .Distinct()
            .ToList();
        if (kinds.Count == 0) kinds.Add(UtilityKind.Electricity);

        var authModes = AuthModes
            .Select(a => Enum.TryParse<UtilityAuthMode>(a, ignoreCase: true, out var parsed) ? parsed : (UtilityAuthMode?)null)
            .Where(a => a is not null)
            .Select(a => a!.Value)
            .Distinct()
            .ToList();
        if (authModes.Count == 0) authModes.Add(UtilityAuthMode.SessionImport);

        var capabilities = ProviderCapability.None;
        foreach (var capability in Capabilities)
        {
            capabilities |= capability.Trim().ToLowerInvariant() switch
            {
                "balance" => ProviderCapability.Balance,
                "arrears" => ProviderCapability.Arrears,
                "bills" => ProviderCapability.Bills,
                "paymenthistory" or "payment_history" => ProviderCapability.PaymentHistory,
                "dailyusage" or "daily_usage" => ProviderCapability.DailyUsage,
                "meterreading" or "meter_reading" => ProviderCapability.MeterReading,
                _ => ProviderCapability.None,
            };
        }

        var tier = Enum.TryParse<ProviderTier>(Tier, ignoreCase: true, out var parsedTier)
            ? parsedTier
            : ProviderTier.ProtocolFamily;

        var regions = Regions.Count > 0 ? Regions.ToList() : new List<string> { "*" };
        return new ProviderDescriptor(
            Id, DisplayName.Length > 0 ? DisplayName : Id, ProtocolFamily, kinds, regions,
            authModes, capabilities, tier, Version.Length > 0 ? Version : "1.0");
    }

    public bool Covers(UtilityKind kind, string? region)
    {
        if (!Kinds.Any(k => Enum.TryParse<UtilityKind>(k, ignoreCase: true, out var parsed) && parsed == kind))
            return false;
        if (string.IsNullOrWhiteSpace(region)) return true;
        var trimmed = region.Trim();
        return Regions.Any(r => r == "*" || trimmed.StartsWith(r, StringComparison.OrdinalIgnoreCase)
                                     || r.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>快照级字段的映射路径（相对响应根节点）。留空表示该字段不映射或由账单列表推导。</summary>
public sealed class ProfileMap
{
    public string Balance { get; set; } = "";
    public string Arrears { get; set; } = "";
    public string CurrentBillAmount { get; set; } = "";
    public string DueDate { get; set; } = "";
    public string LastPaymentDate { get; set; } = "";
    public string LastPaymentAmount { get; set; } = "";
    public string Note { get; set; } = "";

    public ProfileBillsMap Bills { get; set; } = new();
}

/// <summary>账单列表的定位与逐条字段映射（字段路径相对单条账单对象）。</summary>
public sealed class ProfileBillsMap
{
    public string Path { get; set; } = "data.bills";
    public string Id { get; set; } = "";
    public string Period { get; set; } = "month";
    public string Amount { get; set; } = "fee";
    public string DueDate { get; set; } = "endDate";
    public string IsPaid { get; set; } = "";
    public string PaidOn { get; set; } = "";
    public string PaidAmount { get; set; } = "";
    public string Penalty { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>
/// 声明式适配器的传输层：只负责带上会话凭据按路径取回 JSON。
/// 测试传入假实现即可回放固定响应，不碰网络。
/// 返回的 <see cref="JsonElement"/> 必须是脱离原文档生命周期的独立副本（如 Clone 后的）。
/// </summary>
public interface IUtilityJsonTransport
{
    Task<JsonElement> GetAsync(UtilityProfile profile, UtilityAccount account, ProviderSession session,
        string path, CancellationToken ct = default);
}

/// <summary>真实 HTTP 传输：token → Bearer，cookie → Cookie，其余 <c>header.xxx</c> 原样作为请求头。</summary>
public sealed class HttpUtilityJsonTransport : IUtilityJsonTransport
{
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _http;

    public HttpUtilityJsonTransport(HttpClient? http = null)
    {
        _http = http ?? Shared;
    }

    public async Task<JsonElement> GetAsync(UtilityProfile profile, UtilityAccount account, ProviderSession session,
        string path, CancellationToken ct = default)
    {
        var url = BuildUrl(profile, account, path);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in session.Credentials)
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (string.Equals(key, "token", StringComparison.OrdinalIgnoreCase))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + value);
            else if (string.Equals(key, "cookie", StringComparison.OrdinalIgnoreCase))
                request.Headers.TryAddWithoutValidation("Cookie", value);
            else if (key.StartsWith("header.", StringComparison.OrdinalIgnoreCase))
                request.Headers.TryAddWithoutValidation(key["header.".Length..], value);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new UtilityTransientException("网络请求失败：" + ex.Message, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is 401 or 403) throw new UtilityAuthException($"登录态已失效（HTTP {status}）");
            if (status == 429 || status >= 500) throw new UtilityTransientException($"服务暂时不可用（HTTP {status}）");
            if (!response.IsSuccessStatusCode) throw new UtilitySchemaException($"接口返回异常（HTTP {status}）");

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                return document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new UtilitySchemaException("接口返回的不是有效 JSON", ex);
            }
        }
    }

    private static string BuildUrl(UtilityProfile profile, UtilityAccount account, string path)
    {
        var expanded = path
            .Replace("{accountNo}", Uri.EscapeDataString(account.AccountNo), StringComparison.Ordinal)
            .Replace("{region}", Uri.EscapeDataString(account.Region), StringComparison.Ordinal);

        if (expanded.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || expanded.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return expanded;

        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
            throw new UtilitySchemaException($"profile {profile.Id} 未配置 baseUrl");

        return profile.BaseUrl.TrimEnd('/') + "/" + expanded.TrimStart('/');
    }
}

/// <summary>
/// 声明式适配器：按 <see cref="UtilityProfile"/> 取数并映射成 <see cref="ProviderSnapshot"/>。
/// 同构接口只写 JSON，不写 C#；需要特殊加密或二次计算的场景才另写代码适配器。
/// </summary>
public sealed class ProfileUtilityProvider : IUtilityProvider
{
    private readonly UtilityProfile _profile;
    private readonly IUtilityJsonTransport _transport;
    private readonly Func<DateTimeOffset> _clock;

    public ProviderDescriptor Descriptor { get; }

    public ProfileUtilityProvider(UtilityProfile profile, IUtilityJsonTransport transport,
        Func<DateTimeOffset>? clock = null)
    {
        _profile = profile;
        _transport = transport;
        _clock = clock ?? (() => DateTimeOffset.Now);
        Descriptor = profile.ToDescriptor();
    }

    public Task<ProviderSession> ConnectAsync(string accountId, AuthInput input,
        CancellationToken ct = default)
    {
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in input.Fields)
        {
            if (!string.IsNullOrWhiteSpace(value)) credentials[key] = value.Trim();
        }

        foreach (var required in _profile.RequiredCredentials)
        {
            if (string.IsNullOrWhiteSpace(required)) continue;
            if (!credentials.TryGetValue(required, out var value) || value.Length == 0)
                throw new UtilityAuthException($"缺少会话参数：{required}");
        }

        var now = _clock();
        var expiresAt = _profile.SessionHours > 0 ? now.AddHours(_profile.SessionHours) : (DateTimeOffset?)null;
        return Task.FromResult(new ProviderSession(
            accountId, _profile.Id, UtilityAuthState.Valid, credentials, now, expiresAt));
    }

    public async Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session,
        FetchScope scope, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_profile.BalancePath) && string.IsNullOrWhiteSpace(_profile.BillsPath))
            throw new UtilitySchemaException("profile 未配置任何请求路径");

        JsonElement? balanceRoot = null;
        if (!string.IsNullOrWhiteSpace(_profile.BalancePath))
            balanceRoot = await _transport.GetAsync(_profile, account, session, _profile.BalancePath, ct);

        JsonElement? billsRoot = null;
        if (scope.IncludeBills && !string.IsNullOrWhiteSpace(_profile.BillsPath))
            billsRoot = await _transport.GetAsync(_profile, account, session, _profile.BillsPath, ct);

        var map = _profile.Map;
        double? balance = null, arrears = null, currentBillAmount = null, lastPaymentAmount = null;
        DateOnly? dueDate = null, lastPaymentDate = null;
        string? note = null;
        string? currentBillPeriod = null;

        if (balanceRoot is { } root)
        {
            balance = JsonAccess.Number(JsonAccess.Get(root, map.Balance));
            arrears = JsonAccess.Number(JsonAccess.Get(root, map.Arrears));
            currentBillAmount = JsonAccess.Number(JsonAccess.Get(root, map.CurrentBillAmount));
            dueDate = JsonAccess.Date(JsonAccess.Get(root, map.DueDate));
            lastPaymentDate = JsonAccess.Date(JsonAccess.Get(root, map.LastPaymentDate));
            lastPaymentAmount = JsonAccess.Number(JsonAccess.Get(root, map.LastPaymentAmount));
            note = JsonAccess.Text(JsonAccess.Get(root, map.Note));

            // 声明了余额映射却拿不到值：多半是接口改了字段名，按适配器异常上报而不是假装余额为空
            if (!string.IsNullOrWhiteSpace(map.Balance) && balance is null)
                throw new UtilitySchemaException($"返回中找不到余额字段：{map.Balance}");
        }

        var bills = new List<UtilityBill>();
        if (billsRoot is { } listRoot && map.Bills is { } billMap && scope.IncludeBills)
        {
            var index = 0;
            foreach (var item in JsonAccess.Items(listRoot, billMap.Path))
            {
                var amount = JsonAccess.Number(JsonAccess.Get(item, billMap.Amount));
                if (amount is null)
                {
                    index++;
                    continue;
                }

                var period = JsonAccess.Text(JsonAccess.Get(item, billMap.Period)) ?? "";
                var paidOn = JsonAccess.Date(JsonAccess.Get(item, billMap.PaidOn));
                var paidAmount = JsonAccess.Number(JsonAccess.Get(item, billMap.PaidAmount));
                var isPaid = JsonAccess.Boolean(JsonAccess.Get(item, billMap.IsPaid)) ?? paidOn is not null;
                var id = JsonAccess.Text(JsonAccess.Get(item, billMap.Id));
                if (string.IsNullOrWhiteSpace(id)) id = $"{account.Id}:{period}:{index}";

                bills.Add(new UtilityBill(
                    id!, account.Id, period, amount.Value,
                    JsonAccess.Date(JsonAccess.Get(item, billMap.DueDate)),
                    isPaid, paidOn, paidAmount,
                    JsonAccess.Number(JsonAccess.Get(item, billMap.Penalty)),
                    JsonAccess.Text(JsonAccess.Get(item, billMap.Note))));
                index++;
            }
        }

        // 列表能推导的字段补上快照级空缺：最近缴费、本期应缴与到期日
        var payments = new List<UtilityPayment>();
        foreach (var bill in bills)
        {
            if (!bill.IsPaid || bill.PaidOn is not { } paidOn) continue;
            payments.Add(new UtilityPayment(bill.Id + ":pay", account.Id, paidOn,
                bill.PaidAmount ?? bill.Amount, bill.Period));
        }

        if (lastPaymentDate is null && payments.Count > 0)
        {
            var latest = payments.OrderByDescending(p => p.PaidOn).First();
            lastPaymentDate = latest.PaidOn;
            lastPaymentAmount ??= latest.Amount;
        }

        if (currentBillAmount is null || dueDate is null)
        {
            var latestBill = bills
                .OrderByDescending(b => b.Period, StringComparer.Ordinal)
                .ThenByDescending(b => b.DueDate)
                .FirstOrDefault();
            if (latestBill is not null)
            {
                currentBillAmount ??= latestBill.Amount;
                dueDate ??= latestBill.DueDate;
                currentBillPeriod ??= latestBill.Period;
            }
        }

        return new ProviderSnapshot(
            account.Id, _profile.Id, _clock(),
            balance, arrears, currentBillAmount, dueDate, lastPaymentDate, lastPaymentAmount,
            Array.Empty<MeterReading>(), bills, payments, note,
            CurrentBillPeriod: currentBillPeriod);
    }
}
