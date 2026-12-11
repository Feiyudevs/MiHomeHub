// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Runtime.InteropServices;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// macOS 的麦克风输入：和 <see cref="MacAudioOutput"/> 一样直接走系统 AudioToolbox
/// 的 AudioQueue，不装任何东西。固定拿 16kHz / 16bit / 单声道 PCM，
/// 再交给 <see cref="CameraTalkSession"/> 降采样成 8k A-law 发给摄像头。
/// </summary>
internal sealed class MacAudioInput : IDisposable
{
    private const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    private const uint FormatLinearPcm = 0x6C70636D; // 'lpcm'
    private const uint LinearPcmSignedInteger = 1 << 2;
    private const uint LinearPcmPacked = 1 << 3;

    /// <summary>每块 128ms（16kHz 单声道 16bit = 32KB/s），和输出那边一致。</summary>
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
    private delegate void InputCallback(IntPtr userData, IntPtr queue, IntPtr buffer,
        IntPtr startTime, uint packetDescCount, IntPtr packetDescs);

    [DllImport(AudioToolbox)]
    private static extern int AudioQueueNewInput(ref AudioStreamBasicDescription format,
        InputCallback callback, IntPtr userData, IntPtr runLoop, IntPtr runLoopMode, uint flags,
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

    private readonly InputCallback _callback; // 系统会一直回调，委托必须活着
    private IntPtr _queue = IntPtr.Zero;
    private bool _disposed;

    /// <summary>16k / 16bit / 单声道小端 PCM；第二个参数是本块有效字节数。</summary>
    public event Action<byte[], int>? Pcm;

    public MacAudioInput()
    {
        _callback = OnInput;
    }

    public bool Available => _queue != IntPtr.Zero;

    public bool Start(out string error)
    {
        error = "";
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

            var ret = AudioQueueNewInput(ref format, _callback, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0,
                out _queue);
            if (ret != 0 || _queue == IntPtr.Zero)
            {
                _queue = IntPtr.Zero;
                error = $"系统不接受麦克风（{ret}），检查「系统设置 → 隐私与安全性 → 麦克风」";
                return false;
            }

            for (var i = 0; i < BufferCount; i++)
            {
                if (AudioQueueAllocateBuffer(_queue, BufferBytes, out var buffer) != 0 || buffer == IntPtr.Zero)
                {
                    Dispose();
                    error = "麦克风缓冲分配失败";
                    return false;
                }
                var info = Marshal.PtrToStructure<AudioQueueBuffer>(buffer);
                info.AudioDataByteSize = info.AudioDataBytesCapacity;
                Marshal.StructureToPtr(info, buffer, false);
                AudioQueueEnqueueBuffer(_queue, buffer, 0, IntPtr.Zero);
            }

            ret = AudioQueueStart(_queue, IntPtr.Zero);
            if (ret != 0)
            {
                Dispose();
                error = $"麦克风没启动（{ret}），可能被系统或其它程序占用";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Dispose();
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    private void OnInput(IntPtr userData, IntPtr queue, IntPtr bufferPtr, IntPtr startTime,
        uint packetDescCount, IntPtr packetDescs)
    {
        if (_disposed || bufferPtr == IntPtr.Zero) return;

        try
        {
            var buffer = Marshal.PtrToStructure<AudioQueueBuffer>(bufferPtr);
            var count = (int)Math.Min(buffer.AudioDataByteSize, buffer.AudioDataBytesCapacity);
            if (count > 0 && buffer.AudioData != IntPtr.Zero)
            {
                var pcm = new byte[count];
                Marshal.Copy(buffer.AudioData, pcm, 0, count);
                Pcm?.Invoke(pcm, count);
            }
        }
        finally
        {
            // 这块缓冲必须挂回队列，否则录几块之后麦克风就停了
            if (!_disposed && _queue != IntPtr.Zero)
            {
                var buffer = Marshal.PtrToStructure<AudioQueueBuffer>(bufferPtr);
                buffer.AudioDataByteSize = buffer.AudioDataBytesCapacity;
                Marshal.StructureToPtr(buffer, bufferPtr, false);
                AudioQueueEnqueueBuffer(_queue, bufferPtr, 0, IntPtr.Zero);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_queue != IntPtr.Zero)
        {
            try { AudioQueueStop(_queue, true); } catch { /* 队列没起来或已停：停止失败忽略 */ }
            try { AudioQueueDispose(_queue, true); } catch { /* 原生队列重复释放会抛，忽略 */ }
            _queue = IntPtr.Zero;
        }
    }
}
