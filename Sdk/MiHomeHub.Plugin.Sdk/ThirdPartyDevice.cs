// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Plugin.Sdk;

/// <summary>
/// 第三方品牌的一台设备（发现阶段的静态信息）。
/// <para>
/// <see cref="Id"/> 是品牌内唯一标识（如 MAC / 云端设备 id），
/// <see cref="Did"/> 拼上前缀后与米家 did 同形（如 <c>gree:502cc6xxxxxx</c>），宿主直接投影成设备卡。
/// </para>
/// </summary>
public sealed class ThirdPartyDevice
{
    /// <summary>品牌 id（小写），必须与 manifest.json 的 <c>id</c> 一致。</summary>
    public required string Brand { get; init; }

    /// <summary>品牌内唯一标识（不带前缀）。</summary>
    public required string Id { get; init; }

    /// <summary>设备自报名称，可能为空。</summary>
    public string Name { get; set; } = "";

    /// <summary>型号（协议里的类型码 / 设备自报型号），可能为空。</summary>
    public string Model { get; set; } = "";

    /// <summary>
    /// 品类大类（小写，如 ac / washer / dryer / oven / vacuum / refrigerator / lamp / sensor 等），
    /// 用来决定宿主投影成哪类卡片和面板。
    /// </summary>
    public string Category { get; set; } = "ac";

    /// <summary>识别出的具体中文品类名（如「燃气热水器」）；认不出留空。</summary>
    public string TypeName { get; set; } = "";

    /// <summary>当前局域网地址；IP 会变，每次扫描都刷新。</summary>
    public string Ip { get; set; } = "";

    public int Port { get; set; }

    /// <summary>固件 / 协议版本串。</summary>
    public string Firmware { get; set; } = "";

    /// <summary>加密代次说明（如 v1 / v2）；未知留空。</summary>
    public string Cipher { get; set; } = "";

    /// <summary>能否真正控制；缺授权（如没有云端 token）时为 false，只进清单不出卡片。</summary>
    public bool Controllable { get; set; } = true;

    /// <summary>不可控时给用户看的一句原因（如「需美居 token」）。</summary>
    public string Note { get; set; } = "";

    /// <summary>云端档案里的真实市售型号；没有留空。</summary>
    public string MarketModel { get; set; } = "";

    /// <summary>云端给这台设备起的名字；没有留空。</summary>
    public string CloudName { get; set; } = "";

    /// <summary>云端档案里的房间名；没有留空。</summary>
    public string RoomName { get; set; } = "";

    /// <summary>这台设备在已登录的云端账号名下（用于自动认领，免手动确认）。</summary>
    public bool CloudOwned { get; set; }

    /// <summary>设备图片地址；没有留空。</summary>
    public string IconUrl { get; set; } = "";

    /// <summary>伪米家 did，形如 <c>gree:502cc6xxxxxx</c>。</summary>
    public string Did => $"{Brand}:{Id}";
}