// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace MiHomeHub.Services.CameraMedia;

/// <summary>
/// 摄像头麦克风的定点处理，解出来的 16k 单声道 PCM 先过这里再交给播放器和录音。
///
/// 家庭屏这类远场麦克风的原始音频有两个通病：一是低频轰鸣（100 Hz 上下能比人声强十几 dB，
/// 还带直流偏置），听起来发闷、像隔着被子；二是电平忽大忽小，安静时底噪被顶满、
/// 有人说话又冲到削顶，听起来「炸」。这里按固定顺序处理：
/// 去直流 → 170 Hz 四阶高通 → 6.8 kHz 二阶低通 → 慢速自动增益 → 峰值限幅。
/// 语音主要能量在 300 Hz–4 kHz，高通剪掉的只是轰鸣和桌面震动，不影响听清人说话。
/// </summary>
public sealed class CameraAudioProcessor
{
    private const double SampleRate = CameraAudioSource.SampleRate;

    /// <summary>自动增益的目标电平（dBFS）与门限：低于门限（没人声）就冻结增益，别把底噪放大。</summary>
    private const double TargetDb = -20.0;
    private const double GateDb = -50.0;
    private const double MaxGainDb = 8.0;
    private const double MinGainDb = -6.0;

    /// <summary>噪声门：远场麦克风的底噪是持续嘶声（家庭屏实测 -34 dBFS），
    /// 没人说话时按这个门限压下去，别让它一直「嘶」。</summary>
    private const double NoiseGateDb = -31.0;
    private const double NoiseGateAttenDb = -20.0;
    private const int NoiseGateHoldFrames = 13;   // 20ms × 13 ≈ 260ms，别把话尾掐掉

    /// <summary>限幅器天花板：-1 dBFS，留一点余量，绝不送到削顶。</summary>
    private const double LimiterLevel = 0.891;

    /// <summary>压缩器：超过 -18 dBFS 的部分按 3:1 收，专治大嗓门 / 拍桌子那种「炸」。</summary>
    private const double CompThresholdDb = -18.0;
    private const double CompRatio = 3.0;

    private readonly Biquad _hp1 = new();
    private readonly Biquad _hp2 = new();
    private readonly Biquad _notch = new();
    private readonly Biquad _mud = new();
    private readonly Biquad _lp = new();

    // 去直流：一阶高通（约 18 Hz），顺手把设备自带的偏置抹掉
    private double _dcPrevIn;
    private double _dcPrevOut;

    // 自动增益：按 20ms 一帧算 RMS，逐样本平滑
    private double _gainDb;
    private double _gainLin = 1.0;
    private double _gainTargetLin = 1.0;
    private double _frameSumSq;
    private int _frameSamples;
    private readonly int _frameTotal;

    // 限幅包络 / 压缩器包络与增益
    private double _env;
    private double _compEnv;
    private double _compGain = 1.0;

    // 噪声门
    private double _gateGain = 1.0;
    private double _gateTarget = 1.0;
    private int _gateHold;

    public CameraAudioProcessor()
    {
        // 170 Hz 四阶高通（两级二阶）、6.8 kHz 二阶低通，Q 取 0.707 的巴特沃斯
        _hp1.SetHighPass(170, SampleRate, 0.707);
        _hp2.SetHighPass(170, SampleRate, 0.707);
        _lp.SetLowPass(6800, SampleRate, 0.707);
        // 家庭屏这类设备常带一个 100 Hz（工频二次谐波）的持续嗡声，
        // 陷波只掐这一条窄带，人声基频不受影响
        _notch.SetNotch(100, SampleRate, 8);
        // 远场麦克风普遍中低段堆着能量，300 Hz 附近轻轻削 2.5 dB，闷感会散掉不少
        _mud.SetPeaking(300, SampleRate, 1.2, -2.5);
        _frameTotal = (int)(SampleRate * 0.02);
    }

    /// <summary>就地处理一段 16k / 16bit / 单声道小端 PCM。</summary>
    public void Process(byte[] pcm)
    {
        var count = pcm.Length / 2;
        if (count <= 0) return;

        for (var i = 0; i < count; i++)
        {
            var offset = i * 2;
            var sample = (short)(pcm[offset] | (pcm[offset + 1] << 8));
            double x = sample / 32768.0;   // 全程按 ±1 归一化处理，限幅阈值才对得上

            // 1) 去直流
            var hp = x - _dcPrevIn + 0.9975 * _dcPrevOut;
            _dcPrevIn = x;
            _dcPrevOut = hp;

            // 2) 陷波 → 高通 → 去闷 → 低通
            var y = _lp.Process(_mud.Process(_hp2.Process(_hp1.Process(_notch.Process(hp)))));

            // 3) 自动增益：每 20ms 算一次目标，逐样本慢速靠近（30ms 时间常数），不会有台阶声
            _frameSumSq += x * x;
            _frameSamples++;

            // 4) 压缩：按瞬时包络算增益，超过阈值就收，回放时人声更稳、不顶耳
            _gainLin += (_gainTargetLin - _gainLin) * 0.002;
            var v = y * _gainLin;
            var a = Math.Abs(v);
            _compEnv = a > _compEnv ? _compEnv + (a - _compEnv) * 0.45 : _compEnv * 0.9996;
            var envDb = _compEnv <= 1e-9 ? -180.0 : 20 * Math.Log10(_compEnv);
            var over = envDb - CompThresholdDb;
            var compTarget = over > 0 ? Math.Pow(10, -(over * (1 - 1 / CompRatio)) / 20) : 1.0;
            // 压得快、放得慢，避免一抽一抽
            _compGain += (compTarget - _compGain) * (compTarget < _compGain ? 0.25 : 0.0015);
            v *= _compGain;

            // 5) 噪声门：门限按 20ms 帧判，关门留 260ms 余量，逐样本缓慢过渡（不「咔」）
            _gateGain += (_gateTarget - _gateGain) * 0.0015;
            v *= _gateGain;

            // 6) 限幅：必须逐样本瞬时判定，否则一个尖峰就能顶穿（之前就漏在这）
            var a2 = Math.Abs(v);
            _env = a2 > _env ? a2 : _env * 0.9993;   // 瞬时起、约 90ms 落
            if (a2 > LimiterLevel && a2 > 0) v *= LimiterLevel / a2;

            var outSample = (int)Math.Round(v * 32768.0);
            if (outSample > 32767) outSample = 32767;
            else if (outSample < -32768) outSample = -32768;
            pcm[offset] = (byte)(outSample & 0xFF);
            pcm[offset + 1] = (byte)((outSample >> 8) & 0xFF);

            if (_frameSamples < _frameTotal) continue;

            _frameSamples = 0;
            var rms = Math.Sqrt(_frameSumSq / _frameTotal);
            _frameSumSq = 0;
            var rmsDb = rms <= 1e-9 ? -120.0 : 20 * Math.Log10(rms);

            // 噪声门开关（帧级判定 + 保持）
            if (rmsDb > NoiseGateDb) _gateHold = NoiseGateHoldFrames;
            else if (_gateHold > 0) _gateHold--;
            _gateTarget = _gateHold > 0 || rmsDb > NoiseGateDb
                ? 1.0
                : Math.Pow(10, NoiseGateAttenDb / 20);

            if (rmsDb < GateDb) continue;   // 太安静了：目标增益原地不动，别把底噪抬起来
            var want = TargetDb - rmsDb;
            if (want > MaxGainDb) want = MaxGainDb;
            if (want < MinGainDb) want = MinGainDb;
            _gainDb += (want - _gainDb) * 0.12;
            _gainTargetLin = Math.Pow(10, _gainDb / 20);
        }
    }

    /// <summary>换一路流前重置状态，别把上一条流的滤波器和增益带过来。</summary>
    public void Reset()
    {
        _hp1.Reset();
        _hp2.Reset();
        _notch.Reset();
        _mud.Reset();
        _lp.Reset();
        _dcPrevIn = 0;
        _dcPrevOut = 0;
        _frameSumSq = 0;
        _frameSamples = 0;
        _gainDb = 0;
        _gainLin = 1.0;
        _gainTargetLin = 1.0;
        _env = 0;
        _compEnv = 0;
        _compGain = 1.0;
        _gateGain = 1.0;
        _gateTarget = 1.0;
        _gateHold = 0;
    }

    /// <summary>单个二阶节（RBJ 双线性变换）。</summary>
    private sealed class Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2;
        private double _x1, _x2, _y1, _y2;

        public void SetHighPass(double f0, double fs, double q)
        {
            var w0 = 2 * Math.PI * f0 / fs;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * q);
            var a0 = 1 + alpha;
            _b0 = (1 + cos) / 2 / a0;
            _b1 = -(1 + cos) / a0;
            _b2 = (1 + cos) / 2 / a0;
            _a1 = -2 * cos / a0;
            _a2 = (1 - alpha) / a0;
        }

        public void SetNotch(double f0, double fs, double q)
        {
            var w0 = 2 * Math.PI * f0 / fs;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * q);
            var a0 = 1 + alpha;
            _b0 = 1 / a0;
            _b1 = -2 * cos / a0;
            _b2 = 1 / a0;
            _a1 = -2 * cos / a0;
            _a2 = (1 - alpha) / a0;
        }

        public void SetLowPass(double f0, double fs, double q)
        {
            var w0 = 2 * Math.PI * f0 / fs;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * q);
            var a0 = 1 + alpha;
            _b0 = (1 - cos) / 2 / a0;
            _b1 = (1 - cos) / a0;
            _b2 = (1 - cos) / 2 / a0;
            _a1 = -2 * cos / a0;
            _a2 = (1 - alpha) / a0;
        }

        /// <summary>峰值滤波：gainDb 为负就是“在这一段做减法”。</summary>
        public void SetPeaking(double f0, double fs, double q, double gainDb)
        {
            var a = Math.Pow(10, gainDb / 40);
            var w0 = 2 * Math.PI * f0 / fs;
            var cos = Math.Cos(w0);
            var alpha = Math.Sin(w0) / (2 * q);
            var a0 = 1 + alpha / a;
            _b0 = (1 + alpha * a) / a0;
            _b1 = -2 * cos / a0;
            _b2 = (1 - alpha * a) / a0;
            _a1 = -2 * cos / a0;
            _a2 = (1 - alpha / a) / a0;
        }

        public double Process(double x)
        {
            var y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
            _x2 = _x1;
            _x1 = x;
            _y2 = _y1;
            _y1 = y;
            return y;
        }

        public void Reset()
        {
            _x1 = _x2 = _y1 = _y2 = 0;
        }
    }
}
