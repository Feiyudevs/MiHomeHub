// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// macOS 的音频输出：直接走系统 AudioToolbox 的 AudioQueue（系统自带，不用装任何东西）。
/// 收进来的是 16kHz / 16bit / 单声道 PCM，和 Windows 那条 NAudio 路的数据完全一样。
///
/// 三个缓冲轮流回灌：回调里把积压的 PCM 填进缓冲再挂回队列，积压超过 1 秒就清空，
/// 保证声音始终贴着画面，不会越播越迟。没有数据时补静音，避免欠载时出现爆音。
/// </summary>
internal sealed class MacAudioOutput : IDisposable
{
    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    /// <summary>kAudioFormatLinearPCM（'lpcm'）。</summary>
    private const uint FormatLinearPcm = 0x6C70636D;

    private const uint LinearPcmSignedInteger = 1 << 2;   // kLinearPCMFormatFlagIsSignedInteger
    private const uint LinearPcmPacked = 1 << 3;          // kLinearPCMFormatFlagIsPacked

    /// <summary>kAudioQueueParam_Volume。</summary>
    private const uint ParamVolume = 1;

    /// <summary>每个缓冲 128ms（16kHz 单声道 16bit = 32KB/s）。</summary>
    private const int BufferBytes = 4096;
    private const int BufferCount = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public IntPtr AudioData;
        public uint AudioDataByteSize;
        public IntPtr UserData;
        public uint PacketDescriptionCapacity;
        public IntPtr PacketDescriptions;
        public uint PacketDescriptionCount;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OutputCallback(IntPtr userData, IntPtr queue, IntPtr buffer);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueNewOutput(ref AudioStreamBasicDescription format,
        OutputCallback callback, IntPtr userData, IntPtr runLoop, IntPtr runLoopMode, uint flags,
        out IntPtr queue);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueAllocateBuffer(IntPtr queue, uint byteSize, out IntPtr buffer);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, uint packetDescCount,
        IntPtr packetDescs);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueStart(IntPtr queue, IntPtr startTime);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueStop(IntPtr queue, [MarshalAs(UnmanagedType.I1)] bool immediate);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueDispose(IntPtr queue, [MarshalAs(UnmanagedType.I1)] bool immediate);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueSetParameter(IntPtr queue, uint parameterId, float value);

    private readonly object _lock = new();
    private readonly Queue<byte[]> _chunks = new();
    private readonly OutputCallback _callback;   // 系统会一直回调，委托必须活着
    private readonly byte[] _silence = new byte[BufferBytes];

    private IntPtr _queue = IntPtr.Zero;
    private byte[]? _partial;
    private int _partialOffset;
    private int _queuedBytes;
    private int _playedBytes;
    private bool _muted;
    private bool _disposed;

    public MacAudioOutput()
    {
        _callback = OnOutput;
        try
        {
            var format = new AudioStreamBasicDescription
            {
                SampleRate = CameraAudioSource.SampleRate,
                FormatId = FormatLinearPcm,
                FormatFlags = LinearPcmSignedInteger | LinearPcmPacked,
                BytesPerPacket = 2,
                FramesPerPacket = 1,
                BytesPerFrame = 2,
                ChannelsPerFrame = 1,
                BitsPerChannel = 16,
            };

            var ret = AudioQueueNewOutput(ref format, _callback, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0,
                out _queue);
            if (ret != 0 || _queue == IntPtr.Zero)
            {
                _queue = IntPtr.Zero;
                return;
            }

            for (var i = 0; i < BufferCount; i++)
            {
                if (AudioQueueAllocateBuffer(_queue, BufferBytes, out var buffer) != 0 || buffer == IntPtr.Zero)
                {
                    Dispose();
                    return;
                }
                FillAndEnqueue(buffer);
            }

            if (AudioQueueStart(_queue, IntPtr.Zero) != 0)
            {
                Dispose();
                return;
            }
        }
        catch
        {
            // 系统音频不可用：静默降级，画面照常
            Dispose();
        }
    }

    public bool Available => _queue != IntPtr.Zero;

    /// <summary>已经交给系统的音频字节数（自检用，确认输出真的在跑）。</summary>
    public int PlayedBytes => _playedBytes;

    public bool Muted
    {
        get => _muted;
        set
        {
            if (_muted == value) return;
            _muted = value;
            if (_queue == IntPtr.Zero) return;
            try { AudioQueueSetParameter(_queue, ParamVolume, value ? 0f : 1f); }
            catch { }
        }
    }

    public void Add(byte[] pcm)
    {
        if (_queue == IntPtr.Zero || pcm.Length == 0 || _disposed) return;

        lock (_lock)
        {
            // 积压太多说明这条链慢了半拍，先丢掉旧的把延迟压回去
            if (_queuedBytes > CameraAudioSource.SampleRate * 2) ClearLocked();
            _chunks.Enqueue(pcm);
            _queuedBytes += pcm.Length;
        }
    }

    private void ClearLocked()
    {
        _chunks.Clear();
        _partial = null;
        _partialOffset = 0;
        _queuedBytes = 0;
    }

    // ── 回调：系统放完一块，回来要下一块 ──────────────────────
    private void OnOutput(IntPtr userData, IntPtr queue, IntPtr bufferPtr)
    {
        if (_disposed || queue == IntPtr.Zero || bufferPtr == IntPtr.Zero) return;
        FillAndEnqueue(bufferPtr);
    }

    /// <summary>把积压的 PCM 填进这块缓冲（不够就补静音），再挂回队列。</summary>
    private void FillAndEnqueue(IntPtr bufferPtr)
    {
        var buffer = Marshal.PtrToStructure<AudioQueueBuffer>(bufferPtr);
        var capacity = (int)Math.Min(buffer.AudioDataBytesCapacity, (uint)BufferBytes);
        if (capacity <= 0 || buffer.AudioData == IntPtr.Zero) return;

        var written = Fill(buffer.AudioData, capacity);
        Marshal.WriteInt32(bufferPtr, Marshal.OffsetOf<AudioQueueBuffer>(nameof(AudioQueueBuffer.AudioDataByteSize)).ToInt32(), written);
        AudioQueueEnqueueBuffer(_queue, bufferPtr, 0, IntPtr.Zero);
        _playedBytes += written;
    }

    private int Fill(IntPtr dst, int capacity)
    {
        var written = 0;
        lock (_lock)
        {
            // 上次没填完的半块
            while (written < capacity && _partial != null && _partialOffset < _partial.Length)
            {
                var n = Math.Min(_partial.Length - _partialOffset, capacity - written);
                Marshal.Copy(_partial, _partialOffset, dst + written, n);
                _partialOffset += n;
                written += n;
                if (_partialOffset >= _partial.Length) { _partial = null; _partialOffset = 0; }
            }

            while (written < capacity && _chunks.Count > 0)
            {
                var chunk = _chunks.Peek();
                var n = Math.Min(chunk.Length, capacity - written);
                Marshal.Copy(chunk, 0, dst + written, n);
                written += n;
                _queuedBytes -= n;

                if (n >= chunk.Length) _chunks.Dequeue();
                else
                {
                    _chunks.Dequeue();
                    _partial = chunk;
                    _partialOffset = n;
                }
            }

            if (written < capacity)
            {
                Marshal.Copy(_silence, 0, dst + written, capacity - written);
                written = capacity;
            }
        }
        return written;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearLocked();
        }

        if (_queue != IntPtr.Zero)
        {
            try { AudioQueueStop(_queue, true); } catch { }
            try { AudioQueueDispose(_queue, true); } catch { }
            _queue = IntPtr.Zero;
        }
    }
}
