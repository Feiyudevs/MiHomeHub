// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MiHomeHub.Models;

namespace MiHomeHub.Services;

/// <summary>
/// 灯控诊断探针：--light-probe [名称关键字] [目标色温K]
/// 只读地打印型号、规格里的亮度/色温/预设模式、当前读数；给了目标色温才真写一次，并原样打印云端拒绝原因。
/// 用来排查「色温滑杆一拖就回弹」：是量程越界、预设模式锁死，还是 siid/piid 不对。
/// </summary>
internal static class LightProbe
{
    public static async Task RunAsync(string[] args)
    {
        var index = Array.FindIndex(args, a => a.Equals("--light-probe", StringComparison.OrdinalIgnoreCase));
        var rest = index >= 0
            ? args.Skip(index + 1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray()
            : Array.Empty<string>();
        var keyword = rest.Length > 0 ? rest[0] : "";
        int? target = rest.Length > 1 && int.TryParse(rest[1], out var k) ? k : null;
        double? rangeMin = rest.Length > 2 && double.TryParse(rest[2], out var r1) ? r1 : null;
        double? rangeMax = rest.Length > 3 && double.TryParse(rest[3], out var r2) ? r2 : null;

        var dir = Path.Combine(AppPaths.Dir, "light-probe");
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        void W(string s)
        {
            sb.AppendLine(s);
            Console.WriteLine(s);
        }

        W($"MiHomeHub 灯控探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  关键字「{keyword}」 目标色温 {target?.ToString() ?? "(只读)"}");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken))
        {
            W("!! 没有登录态");
            File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString());
            return;
        }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        {
            W($"!! 续期失败：{auth.LastRefreshError ?? "未知"}");
            File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString());
            return;
        }

        var client = new MijiaClient(auth);
        var devices = await client.GetAllDevicesAsync();
        var lights = devices
            .Where(d => d.IsLight && (string.IsNullOrWhiteSpace(keyword) || d.Name.Contains(keyword, StringComparison.Ordinal)))
            .ToList();
        if (lights.Count == 0)
        {
            W("!! 没找到匹配的灯；当前账号里的灯：");
            foreach (var d in devices.Where(x => x.IsLight))
            {
                W($"   {d.Name}  did={d.Did}  model={d.Model}");
            }
            File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString());
            return;
        }

        foreach (var device in lights)
        {
            W("");
            W($"===== {device.Name} =====");
            device.ApplyLegacyDefaults();
            W($"did={device.Did}  TargetDid={device.TargetDid}  group={device.IsGroup}  online={device.IsOnline}");
            W($"model={device.Model}  specType={device.SpecType}");

            var spec = await DeviceSpecService.GetAsync(client, device);
            if (spec == null)
            {
                W("!! 规格没取到");
                continue;
            }

            device.ApplySpec(spec);
            var schema = device.LightSchema;
            if (schema == null)
            {
                W("!! 规格里没有可用的亮度/色温属性");
                continue;
            }

            W($"LightSchema: bright={schema.HasBrightness}({schema.BrightSiid}-{schema.BrightPiid} {schema.BrightMin}~{schema.BrightMax} step {schema.BrightStep})");
            W($"             ct={schema.HasColorTemp}({schema.CtSiid}-{schema.CtPiid} {schema.CtMin}~{schema.CtMax} step {schema.CtStep})");
            W($"             mode={schema.ModeSiid}-{schema.ModePiid} resetMode={schema.ResetModeValue}");
            W($"生效量程（含自定义）: {device.ColorTempMin}~{device.ColorTempMax}  当前本地值={device.ColorTemp}K");

            foreach (var p in spec.Properties.Where(p => p.Name is "color-temperature" or "mode").OrderBy(p => p.Siid).ThenBy(p => p.Piid))
            {
                W($"规格 {p.Siid}-{p.Piid} {p.Name} 「{p.Desc}」 service={p.ServiceName}/{p.ServiceDesc} " +
                  $"range={p.Min}~{p.Max} step={p.Step} writable={p.Writable} options={p.Options.Count}");
                foreach (var o in p.Options)
                {
                    W($"      {o.Value} = {o.Label}");
                }
            }

            var state = await client.GetLightStateAsync(device.TargetDid, schema);
            W($"当前读数: on={device.IsOn} brightness={state?.Brightness?.ToString() ?? "null"} ct={state?.ColorTemp?.ToString() ?? "null"} mode={state?.Mode?.ToString() ?? "null"}");

            if (target is { } kelvin)
            {
                try
                {
                    await client.SetLightColorTempAsync(device.TargetDid, kelvin, schema,
                        rangeMin ?? device.ColorTempMin, rangeMax ?? device.ColorTempMax);
                    W($"写入 {kelvin}K（范围 {rangeMin ?? device.ColorTempMin}~{rangeMax ?? device.ColorTempMax}）：成功");
                    var after = await client.GetLightStateAsync(device.TargetDid, schema);
                    W($"写入后读数: ct={after?.ColorTemp?.ToString() ?? "null"} mode={after?.Mode?.ToString() ?? "null"}");
                }
                catch (Exception ex)
                {
                    W($"写入 {kelvin}K 失败：{ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString());
        W("");
        W($"已写入 {Path.Combine(dir, "summary.txt")}");
    }
}
