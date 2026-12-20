// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MiHomeHub.Services.Speech;

/// <summary>
/// 火山 · 豆包流式语音识别 2.0 的二进制协议（bigmodel_async）。
/// <para>
/// 帧格式参考 CapsuleVoice 里逐帧验证过的实现，几个坑原样保留：
/// 1. 请求头固定带 <c>X-Api-Sequence: -1</c>；
/// 2. 首包 full client request 用 flags=0、ser=JSON、不压缩，带 sequence 会被当成 payload size；
/// 3. 音频包 flags=1 带正序列号，序列号从 2 起（首包服务端自动占 1）；
/// 4. 尾包 flags=3、序列号为负、payload 为空；
/// 5. 全链路不压缩，服务端会按客户端声明解压，写错就是 EOF。
/// </para>
/// </summary>
internal static class VolcAsrProtocol
{
    public const string UrlAsync = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async";

    private const int TypeFullClient = 0b0001;
    private const int TypeAudio = 0b0010;
    public const int TypeServer = 0b1001;
    public const int TypeError = 0b1111;

    private const int FlagNoSequence = 0b0000;
    private const int FlagPositiveSequence = 0b0001;
    private const int FlagLastWithSequence = 0b0011;

    private const int SerializationNone = 0b0000;
    private const int SerializationJson = 0b0001;
    private const int CompressionNone = 0b0000;
    private const int CompressionGzip = 0b0001;

    /// <summary>首包序列号被服务端自动分配为 1，第一块音频必须从 2 开始。</summary>
    public const int FirstAudioSequence = 2;

    /// <summary>每次会话换个 uid，避免服务端按 uid 判重。</summary>
    public static string FreshUid() => "mihomehub-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// 握手头：资源 id、请求 / 连接 id，鉴权只走 X-Api-Key（Access Token）。
    /// 豆包流式不认 AppID：多传 X-Api-App-Key / X-Api-Access-Key 反而会连不通。
    /// </summary>
    public static void ApplyHeaders(ClientWebSocket ws, SpeechConfig config)
    {
        var requestId = Guid.NewGuid().ToString();
        var options = ws.Options;
        options.SetRequestHeader("X-Api-Resource-Id", config.ResourceId);
        options.SetRequestHeader("X-Api-Request-Id", requestId);
        options.SetRequestHeader("X-Api-Connect-Id", requestId);
        options.SetRequestHeader("X-Api-Sequence", "-1");
        options.SetRequestHeader("X-Api-Key", config.Token);
    }

    /// <summary>会话首包：声明 16k / 16bit / 单声道 PCM，要整句与标点。</summary>
    public static string BuildStartRequest() => new JsonObject
    {
        ["user"] = new JsonObject { ["uid"] = FreshUid() },
        ["audio"] = new JsonObject
        {
            ["format"] = "pcm",
            ["codec"] = "raw",
            ["rate"] = 16000,
            ["bits"] = 16,
            ["channel"] = 1,
        },
        ["request"] = new JsonObject
        {
            ["model_name"] = "bigmodel",
            ["enable_itn"] = true,
            ["enable_punc"] = true,
            ["enable_ddc"] = true,
            ["show_utterances"] = true,
            ["result_type"] = "full",
            ["enable_nonstream"] = false,
        },
    }.ToJsonString();

    /// <summary>错误码翻译成用户看得懂的一句话。</summary>
    public static string FriendlyError(int code, string message) => code switch
    {
        45000001 => "识别参数有误（45000001）",
        45000002 => "没有收到有效音频（45000002）",
        45000081 => "音频包超时（45000081）",
        55000031 => "云识别忙，稍后再试",
        40000003 => "鉴权失败：检查 Access Token 是否正确",
        _ => message.Length > 0 ? $"云识别错误 {code}：{message}" : $"云识别错误 {code}",
    };

    public static byte[] FullClientRequest(string json) =>
        Frame(TypeFullClient, FlagNoSequence, SerializationJson, CompressionNone, null,
            Encoding.UTF8.GetBytes(json));

    public static byte[] AudioPacket(int sequence, ReadOnlySpan<byte> pcm, bool isLast) =>
        isLast
            ? Frame(TypeAudio, FlagLastWithSequence, SerializationNone, CompressionNone, -sequence, pcm)
            : Frame(TypeAudio, FlagPositiveSequence, SerializationNone, CompressionNone, sequence, pcm);

    private static byte[] Frame(
        int type, int flags, int serialization, int compression, int? sequence, ReadOnlySpan<byte> payload)
    {
        var headerSize = sequence is null ? 8 : 12;
        var buffer = new byte[headerSize + payload.Length];
        buffer[0] = 0x11; // version=1, header size=1（4 字节）
        buffer[1] = (byte)((type << 4) | flags);
        buffer[2] = (byte)((serialization << 4) | compression);
        buffer[3] = 0;
        var offset = 4;
        if (sequence is { } seq)
        {
            WriteInt(buffer, offset, seq);
            offset += 4;
        }

        WriteInt(buffer, offset, payload.Length);
        offset += 4;
        payload.CopyTo(buffer.AsSpan(offset));
        return buffer;
    }

    public static ServerFrame? Parse(byte[] data)
    {
        if (data.Length < 4) return null;
        var headerSize = (data[0] & 0x0F) * 4;
        if (headerSize < 4 || headerSize > data.Length) return null;

        var type = (data[1] >> 4) & 0x0F;
        var flags = data[1] & 0x0F;
        var compression = data[2] & 0x0F;
        var serialization = (data[2] >> 4) & 0x0F;

        var offset = headerSize;
        var isLast = (flags & 0x02) != 0;
        if ((flags & 0x01) != 0) offset += 4; // sequence
        if ((flags & 0x04) != 0) offset += 4; // event
        if (offset + 4 > data.Length) return null;

        if (type == TypeError)
        {
            if (offset + 8 > data.Length) return new ServerFrame(type, isLast, 0, "", null);
            var code = ReadInt(data, offset);
            var size = ReadInt(data, offset + 4);
            var start = offset + 8;
            var length = Math.Clamp(size, 0, Math.Max(0, data.Length - start));
            var message = Encoding.UTF8.GetString(data, start, length);
            return new ServerFrame(type, isLast, code, message, null);
        }

        if (type != TypeServer) return new ServerFrame(type, isLast, 0, "", null);

        var payloadSize = ReadInt(data, offset);
        var payloadStart = offset + 4;
        if (payloadSize < 0 || payloadStart + payloadSize > data.Length)
            return new ServerFrame(type, isLast, 0, "", null);

        var payload = data.AsSpan(payloadStart, payloadSize).ToArray();
        if (compression == CompressionGzip)
        {
            try
            {
                using var input = new MemoryStream(payload);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                gzip.CopyTo(output);
                payload = output.ToArray();
            }
            catch
            {
                return new ServerFrame(type, isLast, 0, "", null);
            }
        }

        if (serialization != SerializationJson)
            return new ServerFrame(type, isLast, 0, "", null);

        try
        {
            return new ServerFrame(type, isLast, 0, "", JsonNode.Parse(payload) as JsonObject);
        }
        catch
        {
            return new ServerFrame(type, isLast, 0, "", null);
        }
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static int ReadInt(byte[] buffer, int offset) =>
        (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
}

/// <summary>服务端一帧：错误帧带错误码，结果帧带 JSON。</summary>
internal sealed record ServerFrame(int Type, bool IsLast, int ErrorCode, string ErrorMessage, JsonObject? Json);
