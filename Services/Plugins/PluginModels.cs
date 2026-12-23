// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Generic;

namespace MiHomeHub.Services.Plugins;

/// <summary>插件市场索引（MiHomeHub-Plugins 仓库根目录 index.json）。</summary>
public sealed class PluginIndex
{
    public int Schema { get; set; }

    public string GeneratedAt { get; set; } = "";

    /// <summary>已下架插件 id：刷新到就禁用并提示卸载。</summary>
    public List<string> Revoked { get; set; } = new();

    public List<PluginIndexEntry> Plugins { get; set; } = new();
}

/// <summary>索引里的一条插件记录。</summary>
public sealed class PluginIndexEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string License { get; set; } = "";
    public string MinHostVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string DidPrefix { get; set; } = "";
    public List<string> Categories { get; set; } = new();
    public bool Confirmation { get; set; }
    public List<PluginAuthField> Auth { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Tag { get; set; } = "";
    public string ReleasedAt { get; set; } = "";
    public string Source { get; set; } = "official";
}

/// <summary>插件包里的 manifest.json。</summary>
public sealed class PluginManifest
{
    public int Schema { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Author { get; set; } = "";
    public string Version { get; set; } = "";
    public string License { get; set; } = "";
    public string MinHostVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string DidPrefix { get; set; } = "";
    public string Assembly { get; set; } = "";
    public string Entry { get; set; } = "";
    public List<string> Categories { get; set; } = new();
    public bool Confirmation { get; set; }
    public List<PluginAuthField> Auth { get; set; } = new();
    public List<string> Permissions { get; set; } = new();
}

/// <summary>声明式凭据表单的一行。</summary>
public sealed class PluginAuthField
{
    public string Key { get; set; } = "";
    public string Type { get; set; } = "text";
    public string Label { get; set; } = "";
    public bool Required { get; set; }
    public string Placeholder { get; set; } = "";
    public string Help { get; set; } = "";
    public List<PluginAuthOption> Options { get; set; } = new();
}

public sealed class PluginAuthOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>本机已安装的一个插件（取该插件下最高的版本目录）。</summary>
public sealed class InstalledPlugin
{
    public required PluginManifest Manifest { get; init; }

    /// <summary>版本目录绝对路径：plugins/&lt;id&gt;/&lt;version&gt;/。</summary>
    public required string Directory { get; init; }

    public string AssemblyPath => System.IO.Path.Combine(Directory, Manifest.Assembly);
}