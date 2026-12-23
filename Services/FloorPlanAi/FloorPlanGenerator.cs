// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MiHomeHub.FloorPlan;
using MiHomeHub.Models;

namespace MiHomeHub.Services.FloorPlanAi;

/// <summary>一次户型图生成的结果：成功时 <see cref="PlanPath"/> 是新方案文件，失败时 <see cref="Error"/> 能直接给用户看。</summary>
public sealed record FloorPlanGenResult(
    bool Ok,
    string? Error,
    FloorPlanDraft? Draft,
    string? PlanName,
    string? PlanPath,
    int Attempts)
{
    public static FloorPlanGenResult Fail(string error, int attempts = 0) =>
        new(false, error, null, null, null, attempts);
}

/// <summary>
/// 户型图 → 户型骨架：把图片交给当前对话模型（需支持视觉），让它调用 generate_floorplan，
/// 端侧校验 + 吸附对齐；不通过就把错误回给模型重试一次（<see cref="MaxAttempts"/> = 2）；
/// 通过后另存为一份新方案，不覆盖任何已有方案，也不改用户全局 AI 配置。
/// <para>
/// 也支持在已有户型上继续对话修改（<see cref="ModifyAsync"/>）：把当前户型参数一起发给模型，
/// 要求它输出修改后的完整参数，同样走端侧校验；结果由调用方决定怎么落到当前方案上。
/// </para>
/// </summary>
public static class FloorPlanGenerator
{
    /// <summary>最多请求两次：第一次生成，校验不过再让模型改一次。</summary>
    public const int MaxAttempts = 2;

    /// <summary>生成用的 max_tokens 下限：工具参数的长 JSON 容易被 4096 截断。</summary>
    private const int MinMaxTokens = 8192;

    /// <summary>给生成请求准备的配置副本：温度 0、max_tokens 提到至少 8192；不改用户的全局配置。</summary>
    public static AiProviderConfig BuildRequestConfig(AiProviderConfig source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        IsCustom = source.IsCustom,
        Preset = source.Preset,
        Protocol = source.Protocol,
        BaseUrl = source.BaseUrl,
        ApiKey = source.ApiKey,
        Model = source.Model,
        Models = source.Models.ToList(),
        Temperature = 0,
        MaxTokens = Math.Max(source.MaxTokens, MinMaxTokens),
        // DeepSeek 的思考模型带图调工具时会把 8192 token 全花在思考上、不给工具调用：
        // 这个场景是确定性很强的结构化输出，直接关掉思考（已实测 5 秒出结果）。
        DisableThinking = IsDeepSeek(source),
    };

    private static bool IsDeepSeek(AiProviderConfig source) =>
        string.Equals(source.Preset, AiPresets.DeepSeek, StringComparison.OrdinalIgnoreCase)
        || (source.BaseUrl ?? "").Contains("deepseek", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 识别一张户型图并落盘成新方案。全程不抛异常（取消也走返回值的「已取消」）。
    /// 注意：<paramref name="image"/> 由调用方在 UI 线程用 <see cref="AiImageCodec"/> 读好再传进来。
    /// 传了 <paramref name="store"/> 时把进度同步落盘：校验通过先记下模型参数，方案写成再记下方案路径，
    /// 中途退出后下次启动可凭任务文件恢复结果；失败 / 取消会顺手清掉任务。
    /// 传了 <paramref name="onDelta"/> 时改用流式请求，模型边输出的文字会实时回调过来。
    /// </summary>
    public static async Task<FloorPlanGenResult> GenerateAsync(
        AiImage image,
        Action<string>? progress = null,
        CancellationToken ct = default,
        FloorPlanJobStore? store = null,
        Action<string>? onDelta = null,
        bool createPlanFile = true)
    {
        FloorPlanGenResult Fail(string error, int attempts = 0)
        {
            store?.Clear();
            return FloorPlanGenResult.Fail(error, attempts);
        }

        var config = AiConfigStore.Current;
        if (config is null || !config.IsConfigured)
            return Fail("还没配置 AI 服务：请先到「设置 → AI 小爱管家」配置服务商和模型");
        if (!AiVision.Supports(config.Model))
            return Fail($"当前模型「{config.Model}」不支持图片识别，请换一个支持视觉的模型（如 deepseek-flash、qwen3-vl-plus）");

        var requestConfig = BuildRequestConfig(config);
        var turns = new List<AiTurn>
        {
            AiTurn.System(FloorPlanToolSpec.SystemPrompt),
            AiTurn.User("请识别这张户型图，调用 generate_floorplan 输出户型骨架。", new[] { image }),
        };

        var loop = await RunLoopAsync(requestConfig, turns, "正在识别户型图…", progress, ct, onDelta).ConfigureAwait(false);
        if (!loop.Ok || loop.Draft is null || string.IsNullOrWhiteSpace(loop.ArgsJson))
            return Fail(loop.Error, loop.Attempts);

        // 先把模型结果记进任务文件，再写方案：两步之间退出也能靠草稿补存回来
        var job = store?.Load();
        if (job is not null)
        {
            job.Status = FloorPlanJobStatus.Validated;
            job.ArgsJson = loop.ArgsJson;
            job.Attempts = loop.Attempts;
            store!.Save(job);
        }

        if (!createPlanFile)
        {
            // 调用方自己建好了方案文件（如小爱管家先新建一套空方案再写结果），这里不再另存一份
            var draftName = (loop.Draft.Name ?? "").Trim();
            if (draftName.Length == 0) draftName = "AI 户型";
            progress?.Invoke("校验通过，正在写入新方案…");
            return new FloorPlanGenResult(true, null, loop.Draft, draftName, null, loop.Attempts);
        }

        progress?.Invoke("校验通过，正在保存方案…");
        var (name, path) = SaveNewPlan(loop.Draft);
        if (job is not null)
        {
            job.Status = FloorPlanJobStatus.Done;
            job.PlanName = name;
            job.PlanPath = path;
            store!.Save(job);
        }
        progress?.Invoke($"已生成方案：{name}");
        return new FloorPlanGenResult(true, null, loop.Draft, name, path, loop.Attempts);
    }

    /// <summary>
    /// 在当前户型的基础上按用户的话修改墙、门窗和房间名。不落盘，返回通过校验的新草稿，
    /// 由调用方写回当前文档并保留撤销记录。全程不抛异常。
    /// </summary>
    public static async Task<FloorPlanGenResult> ModifyAsync(
        FloorPlanDocument current,
        string instruction,
        Action<string>? progress = null,
        CancellationToken ct = default,
        Action<string>? onDelta = null)
    {
        FloorPlanGenResult Fail(string error, int attempts = 0) => FloorPlanGenResult.Fail(error, attempts);

        var config = AiConfigStore.Current;
        if (config is null || !config.IsConfigured)
            return Fail("还没配置 AI 服务：请先到「设置 → AI 小爱管家」配置服务商和模型");

        var requestConfig = BuildRequestConfig(config);
        var planJson = BuildPlanJson(current);
        var turns = new List<AiTurn>
        {
            AiTurn.System(FloorPlanToolSpec.ModifySystemPrompt),
            AiTurn.User($"当前户型参数：\n{planJson}\n\n修改要求：{instruction}\n\n请调用 generate_floorplan 输出修改后的完整户型参数。"),
        };

        var loop = await RunLoopAsync(requestConfig, turns, "正在理解修改要求…", progress, ct, onDelta).ConfigureAwait(false);
        if (!loop.Ok || loop.Draft is null) return Fail(loop.Error, loop.Attempts);

        progress?.Invoke("修改完成，正在应用…");
        return new FloorPlanGenResult(true, null, loop.Draft, current.Name, null, loop.Attempts);
    }

    /// <summary>把当前户型文档转成给模型看的参数 JSON（与 generate_floorplan 入参同一套结构）。</summary>
    public static string BuildPlanJson(FloorPlanDocument doc)
    {
        var root = new JsonObject
        {
            ["name"] = doc.Name,
            ["width"] = Math.Round(doc.Width, 3),
            ["depth"] = Math.Round(doc.Depth, 3),
            ["wall_height"] = Math.Round(doc.WallHeight, 3),
        };

        var walls = new JsonArray();
        foreach (var w in doc.Walls)
        {
            var openings = new JsonArray();
            foreach (var o in w.Openings)
            {
                var jo = new JsonObject
                {
                    ["from"] = Math.Round(o.From, 3),
                    ["to"] = Math.Round(o.To, 3),
                    ["sill"] = Math.Round(o.Sill, 3),
                    ["top"] = Math.Round(o.Top, 3),
                    ["kind"] = o.Kind,
                    ["category"] = o.ResolveCategory(),
                };
                if (string.Equals(o.Kind, "Window", StringComparison.OrdinalIgnoreCase))
                {
                    jo["window_style"] = o.ResolveWindowStyle();
                }
                else
                {
                    jo["hinge_at_end"] = o.HingeAtEnd;
                    jo["side"] = o.Side >= 0 ? 1 : -1;
                }
                openings.Add(jo);
            }
            walls.Add(new JsonObject
            {
                ["along_x"] = w.AlongX,
                ["at"] = Math.Round(w.At, 3),
                ["from"] = Math.Round(w.From, 3),
                ["to"] = Math.Round(w.To, 3),
                ["thickness"] = Math.Round(w.Thickness, 3),
                ["material"] = "Solid",
                ["openings"] = openings,
            });
        }
        root["walls"] = walls;

        var rooms = new JsonArray();
        foreach (var r in doc.Rooms)
        {
            var (lx, ly) = LabelPoint(r, doc);
            rooms.Add(new JsonObject
            {
                ["name"] = (r.Name ?? "").Trim(),
                ["label_x"] = Math.Round(lx, 3),
                ["label_y"] = Math.Round(ly, 3),
            });
        }
        root["rooms"] = rooms;
        return root.ToJsonString();
    }

    /// <summary>
    /// 找出上次没被取走的任务：方案文件已在就直接用；只有校验通过的草稿就补存成方案；
    /// 还没拿到模型结果（请求中途退出）返回 null，由调用方决定要不要重新生成。
    /// </summary>
    public static FloorPlanGenResult? RecoverCompleted(FloorPlanJobStore store, string? plansDir = null)
    {
        var job = store.Load();
        if (job is null) return null;
        if (!string.IsNullOrWhiteSpace(job.PlanPath) && File.Exists(job.PlanPath))
        {
            var name = string.IsNullOrWhiteSpace(job.PlanName)
                ? Path.GetFileNameWithoutExtension(job.PlanPath)
                : job.PlanName!;
            return new FloorPlanGenResult(true, null, null, name, job.PlanPath, job.Attempts);
        }
        if (string.IsNullOrWhiteSpace(job.ArgsJson)) return null;

        var check = FloorPlanValidator.Validate(job.ArgsJson);
        if (!check.Ok || check.Draft is null)
        {
            store.Clear();
            return null;
        }
        var (planName, planPath) = SaveNewPlan(check.Draft, plansDir);
        job.Status = FloorPlanJobStatus.Done;
        job.PlanName = planName;
        job.PlanPath = planPath;
        store.Save(job);
        return new FloorPlanGenResult(true, null, check.Draft, planName, planPath, job.Attempts);
    }

    /// <summary>任务里还留着上次选的户型图时，可以按这张图重新发起生成。</summary>
    public static bool CanResume(FloorPlanAiJob? job) =>
        job is not null && !string.IsNullOrWhiteSpace(job.ImagePath) && File.Exists(job.ImagePath);

    private sealed record LoopResult(
        bool Ok,
        string? ArgsJson,
        FloorPlanDraft? Draft,
        string Error,
        int Attempts);

    /// <summary>
    /// 带工具调用的请求循环：调模型 → 取 generate_floorplan 参数 → 端侧校验；
    /// 校验没过（或模型没调用工具）就把原因回给模型再试一次。
    /// </summary>
    private static async Task<LoopResult> RunLoopAsync(
        AiProviderConfig config,
        List<AiTurn> turns,
        string firstStep,
        Action<string>? progress,
        CancellationToken ct,
        Action<string>? onDelta)
    {
        var tools = new[] { FloorPlanToolSpec.Spec };
        var lastError = "";
        var lastMissingTool = false;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested) return new LoopResult(false, null, null, "已取消", attempt - 1);
            progress?.Invoke(attempt == 1 ? firstStep : "校验没通过，正在让模型修正…");

            var reply = onDelta is null
                ? await AiClient.ChatWithToolsAsync(config, turns, tools, ct).ConfigureAwait(false)
                : await AiClient.ChatWithToolsStreamAsync(config, turns, tools, onDelta, ct).ConfigureAwait(false);
            if (!reply.Ok)
            {
                var error = reply.Error ?? "调用失败";
                return new LoopResult(false, null, null, error == "已取消" ? "已取消" : $"模型调用失败：{error}", attempt);
            }

            var call = PickCall(reply);
            var argsJson = call?.ArgumentsJson ?? ExtractJsonObject(reply.Text);
            if (string.IsNullOrWhiteSpace(argsJson))
            {
                lastMissingTool = true;
                lastError = call is not null
                    ? $"它调用了 {FloorPlanToolSpec.ToolName}，但参数是空的"
                    : DescribeNoToolCall(reply);
                if (attempt >= MaxAttempts) break;
                turns.Add(AiTurn.Assistant(string.IsNullOrWhiteSpace(reply.Text) ? "（没有调用 generate_floorplan）" : reply.Text!));
                turns.Add(AiTurn.User("请调用 generate_floorplan 工具输出完整参数，不要只输出文字解释。"));
                continue;
            }

            progress?.Invoke("正在校验户型…");
            var check = FloorPlanValidator.Validate(argsJson);
            if (check.Ok && check.Draft is not null)
                return new LoopResult(true, argsJson, check.Draft, "", attempt);

            lastMissingTool = false;
            lastError = check.Error;
            if (attempt >= MaxAttempts) break;

            // 校验错误回给模型，让它修正后重新调用；一次返回多个工具调用时每个都要有结果，否则接口会报错
            if (call is not null && reply.Calls is { Count: > 0 })
            {
                turns.Add(AiTurn.Assistant(reply.Text ?? "", reply.Calls));
                foreach (var c in reply.Calls)
                {
                    var same = ReferenceEquals(c, call);
                    turns.Add(AiTurn.Tool(c.Id, c.Name,
                        same ? $"校验失败：{check.Error}。请修正后重新调用 generate_floorplan。" : "已忽略，只处理 generate_floorplan。"));
                }
            }
            else
            {
                turns.Add(AiTurn.Assistant(string.IsNullOrWhiteSpace(reply.Text) ? "（没有给出户型参数）" : reply.Text!));
                turns.Add(AiTurn.User($"校验失败：{check.Error}。请调用 generate_floorplan 修正后重新输出完整参数。"));
            }
        }

        if (lastMissingTool)
        {
            return new LoopResult(false, null, null,
                $"模型没有按要求调用 {FloorPlanToolSpec.ToolName} 工具：{lastError}。" +
                $"当前模型「{config.Model}」可能不支持工具调用或看图，请换一个支持视觉与工具调用的模型（如 deepseek-flash、qwen3-vl-plus）再试。",
                MaxAttempts);
        }

        return new LoopResult(false, null, null,
            lastError.Length > 0 ? $"户型校验没通过：{lastError}" : "生成失败",
            MaxAttempts);
    }

    /// <summary>模型没调用工具时尽量把「为什么」说清楚：只说了文字 / 只吐了思考 / 空回复。</summary>
    private static string DescribeNoToolCall(AiModelReply reply)
    {
        var text = (reply.Text ?? "").Trim();
        if (text.Length > 0)
            return $"它只回复了文字「{Excerpt(text, 120)}」，没有给出工具调用";
        if (!string.IsNullOrWhiteSpace(reply.Reasoning))
            return "它只返回了思考过程，没有给出工具调用";
        return "它返回了空内容（可能被服务端截断、限流或拒绝）";
    }

    private static string Excerpt(string text, int max)
    {
        var oneLine = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }

    private static (double X, double Y) LabelPoint(FloorPlanDocument.RoomDto room, FloorPlanDocument doc)
    {
        if (room.LabelX is { } x && room.LabelY is { } y) return (x, y);
        if (room.Polygon is { Count: > 0 } poly)
        {
            var sx = 0.0;
            var sy = 0.0;
            foreach (var p in poly) { sx += p.X; sy += p.Y; }
            return (sx / poly.Count, sy / poly.Count);
        }
        return (doc.Width / 2, doc.Depth / 2);
    }

    private static AiToolCall? PickCall(AiModelReply reply) =>
        reply.Calls.LastOrDefault(c => string.Equals(c.Name, FloorPlanToolSpec.ToolName, StringComparison.OrdinalIgnoreCase));

    /// <summary>模型没走工具调用、直接把 JSON 写在正文里时的兜底：抠出第一个 { 到最后一个 }。</summary>
    private static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        var start = s.IndexOf('{');
        var end = s.LastIndexOf('}');
        return start >= 0 && end > start ? s[start..(end + 1)] : null;
    }

    /// <summary>把草稿存成方案目录里的新文件；重名自动加序号，先写临时文件再改名（不写半成品）。</summary>
    private static (string Name, string Path) SaveNewPlan(FloorPlanDraft draft, string? plansDir = null)
    {
        var dir = plansDir ?? FloorPlanDocument.PlansDir;
        string PathOf(string planName) =>
            Path.Combine(dir, FloorPlanDocument.SanitizeFileName(planName) + ".json");

        var baseName = (draft.Name ?? "").Trim();
        if (baseName.Length == 0) baseName = "AI 户型";
        if (baseName.Length > 24) baseName = baseName[..24];
        baseName = FloorPlanDocument.SanitizeFileName(baseName);

        var name = baseName;
        for (var i = 2; File.Exists(PathOf(name)); i++)
            name = $"{baseName} {i}";

        var doc = draft.ToDocument();
        doc.Name = name;
        var path = PathOf(name);
        Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, doc.ToJson());
        File.Move(tmp, path, overwrite: true);
        return (name, path);
    }
}