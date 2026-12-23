// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiHomeHub.Plugin.Sdk;

/// <summary>日志级别；宿主统一接进应用日志。</summary>
public enum PluginLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>
/// 宿主提供给插件的能力。插件只能通过它读写凭据、落盘和打日志，
/// 不允许自己碰应用数据目录或系统凭据存储。
/// </summary>
public interface IPluginHost
{
    /// <summary>插件 id，与 manifest.json 的 <c>id</c> 一致。</summary>
    string PluginId { get; }

    /// <summary>插件版本（semver）。</summary>
    string Version { get; }

    /// <summary>宿主（MiHomeHub）版本（semver）。</summary>
    string HostVersion { get; }

    /// <summary>插件专属可写目录（宿主创建并保证存在）；持久化数据只放这里。</summary>
    string DataDirectory { get; }

    /// <summary>打一行日志；消息里不要带账号、密码、令牌等敏感内容。</summary>
    void Log(PluginLogLevel level, string message);

    /// <summary>读取宿主代管的一项凭据；不存在或为空时返回 null。凭据由宿主加密落盘。</summary>
    string? GetCredential(string key);

    /// <summary>保存一项凭据；value 为 null 或空串表示删除。</summary>
    void SaveCredential(string key, string? value);
}

/// <summary>
/// 插件入口。manifest.json 的 <c>entry</c> 指向实现本接口的公共类型（带公共无参构造函数）。
/// 宿主每个插件只创建一个实例，再通过 <see cref="CreateProvider"/> 取得品牌客户端。
/// </summary>
public interface IBrandPlugin
{
    /// <summary>创建品牌客户端；宿主保证整个进程只调一次。</summary>
    IThirdPartyProvider CreateProvider(IPluginHost host);
}

/// <summary>登录 / 授权结果。</summary>
/// <param name="Ok">是否成功。</param>
/// <param name="DeviceCount">授权后账号下的设备数；与设备无关的授权填 0。</param>
/// <param name="Detail">给用户看的一句话（成功提示或失败原因，不含敏感信息）。</param>
public sealed record PluginAuthResult(bool Ok, int DeviceCount, string Detail);

/// <summary>
/// 可选的登录能力：manifest.json 的 <c>auth</c> 声明了表单字段时，插件实现本接口。
/// 宿主负责渲染表单、把用户输入传进来，授权成功后由插件自行调用 <see cref="IPluginHost.SaveCredential"/> 保存令牌。
/// </summary>
public interface IPluginAuthFlow
{
    /// <summary>
    /// 用用户填写的字段完成一次登录 / 换令牌。fields 的键与 manifest 的 <c>auth[].key</c> 一致；
    /// 未填写的可选字段值为空串。
    /// </summary>
    Task<PluginAuthResult> AuthorizeAsync(IReadOnlyDictionary<string, string> fields, CancellationToken ct);
}