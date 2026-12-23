// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Services.Utilities;

/// <summary>
/// 一家供应商的适配器（或一条兜底通道）。实现只要做三件事：
/// 自述覆盖范围、把用户输入换成会话、把会话换成统一快照。登录态失效抛
/// <see cref="UtilityAuthException"/>，网络问题抛 <see cref="UtilityTransientException"/>，
/// 返回结构变化抛 <see cref="UtilitySchemaException"/>——其余都交给调度层。
/// </summary>
public interface IUtilityProvider
{
    ProviderDescriptor Descriptor { get; }

    /// <summary>建立或恢复会话。手动 / 演示这类无需登录的来源可以直接返回一个长期有效的空会话。</summary>
    Task<ProviderSession> ConnectAsync(string accountId, AuthInput input, CancellationToken ct = default);

    /// <summary>用给定会话抓一次账单快照。实现必须是只读的，不产生缴费等写操作。</summary>
    Task<ProviderSnapshot> FetchAsync(UtilityAccount account, ProviderSession session, FetchScope scope,
        CancellationToken ct = default);
}

/// <summary>
/// 需要「先发验证码、再登录」的适配器额外实现这个接口：界面填手机号后点「获取验证码」，
/// 再调 <see cref="IUtilityProvider.ConnectAsync"/> 用验证码完成登录。
/// </summary>
public interface IUtilitySmsLogin
{
    Task SendLoginCodeAsync(string phone, CancellationToken ct = default);
}

/// <summary>
/// 支持按月补拉逐日用电历史的适配器实现这个接口：
/// 月历翻到本地还没缓存的月份时按需补拉，不用每次刷新把所有月份都请求一遍。
/// </summary>
public interface IUtilityDailyHistoryProvider
{
    Task<IReadOnlyList<UtilityDailyUsage>> FetchDailyMonthAsync(UtilityAccount account, ProviderSession session,
        DateOnly month, CancellationToken ct = default);
}

/// <summary>
/// 支持按年补拉月度账单历史的适配器实现这个接口：
/// 账单翻月跨到本地还没有数据的年份时按需补拉，不用每次刷新把所有年份都请求一遍。
/// </summary>
public interface IUtilityBillHistoryProvider
{
    Task<UtilityBillYear> FetchBillYearAsync(UtilityAccount account, ProviderSession session,
        int year, CancellationToken ct = default);
}
