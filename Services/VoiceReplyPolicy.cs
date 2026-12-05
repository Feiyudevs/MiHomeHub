// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services;

/// <summary>
/// 小爱下发文本时的「回话方式」。
/// <para>
/// 静默执行只让音箱照做、不出声：开灯、切歌正合适；但问「现在几点」「天气怎么样」时
/// 就只剩屏上一行字，没人回答。所以按文本把控制类和问答类分开——
/// 控制类继续静默，问答类放开出声；不想让程序猜的人也可以整档写死。
/// </para>
/// </summary>
public enum VoiceReplyMode
{
    /// <summary>控制类静默、问答类出声（默认）。</summary>
    Auto,

    /// <summary>一律静默：照做但不回话。</summary>
    Silent,

    /// <summary>一律出声：连开灯这类控制也会回一句应答。</summary>
    Speak
}

/// <summary>
/// 判定一条文本该不该静默下发。界限只有两层：先认控制动作（照做别多嘴），
/// 再认问答（时间、天气、知识类，或者整句在提问），都不是就按控制类处理，保持原来的安静。
/// 只做「宁可静默」的保守判断：认不出来时不出声，不会忽然在客厅里念一段。
/// </summary>
public static class VoiceReplyPolicy
{
    /// <summary>控制动作词：出现任意一个就按「照做但不回话」下发。</summary>
    private static readonly string[] ControlHints =
    {
        "打开", "关闭", "关掉", "关上", "开灯", "关灯", "开一下", "关一下",
        "调到", "调成", "调低", "调高", "调大", "调小", "设成", "设置成",
        "播放", "暂停", "继续", "停止", "下一首", "上一首", "切歌", "快进", "快退",
        "音量", "静音", "亮度", "色温", "风速", "扫风", "模式", "定时", "倒计时",
        "取消", "启动", "开机", "关机", "扫地", "清扫", "回充", "煮饭", "烧水",
        "加湿", "除湿", "制冷", "制热", "送风", "窗帘", "警报", "布防", "撤防"
    };

    /// <summary>问答词：时间、天气、资讯、知识、内容服务这类要「嘴上说一句」的请求。</summary>
    private static readonly string[] AskHints =
    {
        "几点", "几号", "几月", "星期几", "周几", "什么时候", "什么时间", "现在时间", "日期", "星期",
        "多少", "多久", "多远", "多大", "多重", "多高",
        "天气", "气温", "空气质量", "雾霾", "下雨", "下雪", "限行", "限号",
        "新闻", "股票", "股市", "汇率", "金价", "油价",
        "讲个", "说个", "唱首", "唱个", "念首", "读一下", "翻译", "算一下", "算算",
        "查一下", "查查", "搜一下", "介绍", "解释", "什么意思", "是什么", "什么是",
        "为什么", "怎么办", "怎么样", "咋样", "怎么", "如何", "谁", "哪里", "哪儿",
        "哪个", "哪种", "哪家", "笑话", "故事", "成语", "单词", "英语", "绕口令"
    };

    /// <summary>
    /// 这条文本要不要静默下发：<paramref name="mode"/> 写死时直接照办，
    /// <see cref="VoiceReplyMode.Auto"/> 才按文本判断。
    /// </summary>
    public static bool ShouldSilence(string text, VoiceReplyMode mode)
    {
        if (mode == VoiceReplyMode.Silent) return true;
        if (mode == VoiceReplyMode.Speak) return false;
        if (string.IsNullOrWhiteSpace(text)) return true;

        // 先认控制动作：带这些词就是要设备动起来，照做别多嘴
        if (HasAny(text, ControlHints)) return true;

        // 再认问答：问时间、天气、资讯，或者整句就是个问句
        return !(HasAny(text, AskHints) || EndsAsQuestion(text));
    }

    /// <summary>落盘的 key（auto / silent / speak）转枚举；认不出的按自动。</summary>
    public static VoiceReplyMode Parse(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "silent" => VoiceReplyMode.Silent,
        "speak" => VoiceReplyMode.Speak,
        _ => VoiceReplyMode.Auto
    };

    /// <summary>枚举转回落盘的 key。</summary>
    public static string ToKey(VoiceReplyMode mode) => mode switch
    {
        VoiceReplyMode.Silent => "silent",
        VoiceReplyMode.Speak => "speak",
        _ => "auto"
    };

    private static bool HasAny(string text, string[] hints)
    {
        foreach (var hint in hints)
            if (text.Contains(hint, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>整句是不是在提问：句尾的「吗 / 呢 / ？」比词表更可靠。</summary>
    private static bool EndsAsQuestion(string text)
    {
        var s = text.TrimEnd(' ', '\t', '\r', '\n', '。', '.', '!', '！', '~', '～');
        return s.Length > 0 && s[^1] is '吗' or '呢' or '？' or '?';
    }
}
