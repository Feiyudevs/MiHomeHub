// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>
/// 模型认不认图片：只拦明确是纯文本的那一批，其余交给服务端判。
/// <para>
/// 不维护完整能力表——各家模型上新太快，白名单永远滞后；这里只做「明显不行就别让用户白选一张图」，
/// 认不出来的照常放行，真不支持时接口会回一句明确的错误。
/// </para>
/// </summary>
public static class AiVision
{
    public static bool Supports(string? model)
    {
        var name = (model ?? "").Trim().ToLowerInvariant();
        if (name.Length == 0) return false;

        // 名字里直接写着视觉能力的，先放行
        if (name.Contains("vision") || name.Contains("-vl") || name.Contains("vl-")
            || name.Contains("glm-4v") || name.Contains("glm-4.5v")
            || name.Contains("qwen-vl") || name.Contains("qvq")
            || name.Contains("pixtral") || name.Contains("llava") || name.Contains("internvl")
            || name.Contains("step-1v") || name.Contains("minicpm-v") || name.Contains("kimi-latest"))
            return true;

        if (name.Contains("gpt-4o") || name.Contains("gpt-4.1") || name.Contains("gpt-4-turbo")
            || name.Contains("gpt-5") || name.Contains("chatgpt"))
            return true;

        // 两家全系都收图
        if (name.Contains("claude") || name.Contains("gemini")) return true;

        // 推理型 o 系列从 o3 起带视觉；o3-mini 是纯文本的例外
        if (name.StartsWith("o3-mini")) return false;
        if (name.StartsWith("o3") || name.StartsWith("o4")) return true;

        // 明确只有文本的常见系列
        if (name.StartsWith("moonshot-v1")
            || name.StartsWith("yi-") || name.StartsWith("ernie")
            || name.StartsWith("hunyuan") || name.StartsWith("baichuan"))
            return false;

        // DeepSeek 只有推理型号和 v4-pro 是纯文本，4.x 里的 flash 收图
        if (name.StartsWith("deepseek") && (name.Contains("r1") || name.Contains("reasoner") || name.Contains("v4-pro")))
            return false;

        if (name.Contains("qwen-max") || name.Contains("qwen-plus") || name.Contains("qwen-turbo")
            || name.Contains("qwen-long") || name.Contains("qwen3-max"))
            return false;

        if (name.Contains("glm-4-plus") || name.Contains("glm-4-air") || name.Contains("glm-4-flash")
            || name.Contains("glm-4.5-air") || name.Contains("glm-4.6"))
            return false;

        if (name.Contains("doubao-lite") || name.Contains("doubao-pro")) return false;

        // 不认识的不拦
        return true;
    }
}
