// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace MiHomeHub.Models;

/// <summary>
/// 默认场景图标：24 网格上的单线稿，整套只用一套画法 ——
/// 端点一律收圆、转角一律走弧、不留直角和尖角，描边 1.7，视觉盒控制在 3–21。
/// 名称匹配先看「被操作的设备」（灯 / 灯带 / 窗帘 / 空调 / 热水器 / 漏水 / 燃气 / 电脑…），
/// 设备词都不中再看「场景模式」（回家 / 离家 / 观影 / 电竞 / 晚安 / 工作…），都不中才落回星芒；
/// 灯族再按开 / 关 / 灯带细分，避免一屏几十张卡共用同一枚灯泡。
/// 列表卡片、首页快捷场景、桌面分区与编辑弹窗的预览都从这里取几何，画法天然一致。
/// </summary>
internal static class SceneIcons
{
    private const string Light =
        "M 12.0,2.999 C 16.071,2.999 19.285,6.214 19.285,10.285 C 19.285,12.857 17.785,14.571 16.714,16.285" +
        "C 16.285,17.142 15.857,17.999 15.857,18.857 L 8.142,18.857 C 8.142,18.0 7.714,17.142 7.285,16.285" +
        "C 6.214,14.571 4.714,12.857 4.714,10.285 C 4.714,6.214 7.928,2.999 12.0,2.999 M 9.642,21.0 L 14.357,21.0";

    private const string LightOn =
        "M 12.0,6.375 C 14.863,6.375 17.113,8.625 17.113,11.488 C 17.113,13.329 16.090,14.761 15.375,15.988" +
        "C 15.068,16.602 14.863,17.215 14.863,17.829 L 9.136,17.829 C 9.136,17.215 8.931,16.602 8.624,15.988" +
        "C 7.909,14.761 6.886,13.329 6.886,11.488 C 6.886,8.625 9.136,6.375 12.0,6.375 M 10.159,19.875 L 13.840,19.875" +
        "M 2.999,9.443 L 4.840,10.261 M 21.0,9.443 L 19.159,10.261 M 5.659,4.125 L 6.988,5.556 M 18.340,4.125" +
        "L 17.011,5.556";

    private const string LightOff =
        "M 12.0,4.555 C 15.555,4.555 18.444,7.444 18.444,11.0 C 18.444,13.222 17.111,14.777 16.111,16.333" +
        "C 15.777,17.0 15.555,17.888 15.555,18.777 L 8.444,18.777 C 8.444,17.888 8.222,17.0 7.888,16.333" +
        "C 6.888,14.777 5.555,13.222 5.555,11.0 C 5.555,7.444 8.444,4.555 12.000,4.555 M 10.222,21.0 L 13.777,21.0" +
        "M 19.111,2.999 L 4.888,19.444";

    private const string Strip =
        "M 4.369,10.728 L 19.630,10.728 C 20.413,10.728 21.000,11.315 21.0,12.097" +
        "C 21.0,12.880 20.413,13.467 19.630,13.467 L 4.369,13.467 C 3.586,13.467 3.0,12.880 2.999,12.097" +
        "C 2.999,11.315 3.586,10.728 4.369,10.728 M 7.891,7.597 L 7.891,6.032 M 12.0,7.206 L 12.0,5.445 M 16.108,7.597" +
        "L 16.108,6.032 M 8.086,16.402 L 8.086,17.771 M 12.0,16.793 L 12.0,18.554 M 15.913,16.402 L 15.913,17.771";

    private const string Night =
        "M 20.943,15.039 A 9.244,9.244 0.0 1,1 9.333,3.000 A 8.362,8.362 0.0 0,0 20.943,15.039";

    private const string Sun =
        "M 7.595,12.0 A 4.404,4.404 0.0 1,0 16.404,12.0 A 4.404,4.404 0.0 1,0 7.595,12.0 M 12.0,2.999 L 12.0,5.106" +
        "M 12.0,18.893 L 12.0,21.0 M 2.999,12.0 L 5.106,12.0 M 18.893,12.0 L 21.0,12.0 M 5.680,5.680 L 7.117,7.117" +
        "M 16.882,16.882 L 18.319,18.319 M 18.319,5.680 L 16.882,7.117 M 7.117,16.882 L 5.680,18.319";

    private const string Home =
        "M 3.227,10.301 C 6.222,7.520 9.004,4.952 11.144,3.240 C 11.572,2.919 12.427,2.919 12.855,3.240" +
        "C 14.995,4.952 17.777,7.520 20.772,10.301 M 5.794,8.803 L 5.794,18.646" +
        "C 5.794,19.930 6.864,20.999 8.148,20.999 L 15.851,20.999 C 17.135,20.999 18.205,19.930 18.205,18.646" +
        "L 18.205,8.803 M 9.646,20.999 L 9.646,15.222 C 9.646,14.794 10.074,14.367 10.502,14.367 L 13.497,14.367" +
        "C 13.925,14.367 14.353,14.794 14.353,15.222 L 14.353,21.0";

    private const string Away =
        "M 15.375,3.449 L 18.525,3.449 C 19.875,3.449 21.0,4.574 21.0,5.924 L 21.0,18.075" +
        "C 21.0,19.425 19.875,20.550 18.525,20.55 L 15.375,20.55 M 2.999,12.0 L 14.475,12.0 M 10.65,8.174" +
        "L 14.475,12.0 L 10.65,15.825";

    private const string CleanIcon =
        "M 6.623,8.376 L 11.298,8.376 C 12.467,8.376 13.402,9.311 13.402,10.480 L 13.402,18.896" +
        "C 13.402,20.064 12.467,21.0 11.298,21.0 L 6.623,21.0 C 5.454,21.0 4.519,20.064 4.519,18.896 L 4.519,10.480" +
        "C 4.519,9.311 5.454,8.376 6.623,8.376 M 7.324,8.376 L 7.324,6.038 C 7.324,5.337 7.792,4.870 8.493,4.870" +
        "L 10.129,4.870 L 13.636,4.870 C 14.103,4.870 14.337,5.103 14.337,5.571 L 14.337,6.974 M 15.974,2.999" +
        "L 18.545,2.999 M 16.909,5.805 L 19.480,5.805";

    private const string Leak =
        "M 12.099,2.999 C 12.099,2.999 17.256,8.553 17.256,12.520 C 17.256,15.495 14.876,17.876 12.099,17.876" +
        "C 9.322,17.876 6.942,15.495 6.942,12.520 C 6.942,8.553 12.099,3.0 12.099,2.999 M 5.752,20.256" +
        "C 7.140,19.264 8.528,19.264 9.917,20.256 C 11.305,21.247 12.694,21.247 14.082,20.256" +
        "C 15.471,19.264 16.859,19.264 18.247,20.256";

    private const string Gas =
        "M 11.999,20.999 C 7.439,20.999 4.560,17.639 4.560,13.800 C 4.560,9.720 7.919,7.560 8.399,3.000" +
        "C 10.799,4.920 12.479,6.840 12.719,9.240 C 14.159,8.280 15.119,6.840 15.599,5.400" +
        "C 17.519,7.800 19.439,10.440 19.439,13.800 C 19.439,17.639 16.559,20.999 11.999,20.999 M 11.999,17.4" +
        "C 10.319,17.4 9.119,15.96 9.119,14.520 C 9.119,12.840 10.319,11.880 11.999,10.680" +
        "C 13.679,11.880 14.879,12.840 14.879,14.520 C 14.879,15.96 13.679,17.400 11.999,17.400";

    private const string Voice =
        "M 4.399,9.6 L 7.599,9.6 L 12.399,5.800 C 12.999,5.400 13.799,5.800 13.799,6.600 L 13.799,17.399" +
        "C 13.799,18.199 12.999,18.599 12.399,18.199 L 7.599,14.399 L 4.399,14.399" +
        "C 3.599,14.399 2.999,13.799 2.999,12.999 L 2.999,11.0 C 2.999,10.2 3.599,9.6 4.399,9.6 M 16.599,9.4" +
        "C 17.599,10.4 18.199,11.199 18.199,11.999 C 18.199,12.799 17.599,13.599 16.599,14.599 M 18.599,7.000" +
        "C 20.199,8.6 20.999,10.2 20.999,11.999 C 20.999,13.799 20.199,15.399 18.599,17.0";

    private const string Pc =
        "M 4.928,4.178 L 19.071,4.178 C 20.142,4.178 21.000,5.035 21.0,6.107 L 21.0,12.750" +
        "C 21.0,13.821 20.142,14.678 19.071,14.678 L 4.928,14.678 C 3.857,14.678 3.000,13.821 3.000,12.750" +
        "L 3.000,6.107 C 3.000,5.035 3.857,4.178 4.928,4.178 M 12.000,14.678 L 12.000,18.107 M 8.357,19.821" +
        "L 15.642,19.821";

    private const string Power =
        "M 12.000,2.999 L 12.000,10.887 M 6.943,5.831 C 4.719,7.651 3.505,10.078 3.505,12.707" +
        "C 3.505,17.359 7.348,21.0 12.000,21.0 C 16.651,21.0 20.494,17.359 20.494,12.707" +
        "C 20.494,10.078 19.280,7.651 17.056,5.831";

    private const string Remote =
        "M 8.357,3.000 L 15.642,3.000 C 16.714,3.000 17.571,3.857 17.571,4.928 L 17.571,19.071" +
        "C 17.571,20.142 16.714,21.000 15.642,21.0 L 8.357,21.0 C 7.285,21.0 6.428,20.142 6.428,19.071 L 6.428,4.928" +
        "C 6.428,3.857 7.285,3.000 8.357,3.000 M 10.178,7.928 A 1.821,1.821 0.0 1,0 13.821,7.928" +
        "A 1.821,1.821 0.0 1,0 10.178,7.928 M 10.071,13.071 L 13.928,13.071 M 10.071,16.5 L 13.928,16.5";

    private const string Work =
        "M 5.659,5.659 L 18.340,5.659 C 19.261,5.659 19.977,6.375 19.977,7.295 L 19.977,14.250 L 4.022,14.250" +
        "L 4.022,7.295 C 4.022,6.375 4.738,5.659 5.659,5.659 M 3.0,16.909 C 3.0,16.090 3.715,15.477 4.534,15.477" +
        "L 19.465,15.477 C 20.284,15.477 20.999,16.090 20.999,16.909 C 20.999,17.727 20.284,18.340 19.465,18.340" +
        "L 4.534,18.340 C 3.715,18.340 3.0,17.727 3.0,16.909";

    private const string Movie =
        "M 4.840,4.636 L 19.159,4.636 C 20.181,4.636 21.0,5.454 21.0,6.477 L 21.0,17.522" +
        "C 21.0,18.545 20.181,19.363 19.159,19.363 L 4.840,19.363 C 3.818,19.363 2.999,18.545 2.999,17.522" +
        "L 2.999,6.477 C 2.999,5.454 3.818,4.636 4.840,4.636 M 10.159,9.136 C 10.159,8.318 10.977,7.909 11.590,8.318" +
        "L 15.477,11.181 C 16.090,11.590 16.090,12.409 15.477,12.818 L 11.590,15.681" +
        "C 10.977,16.090 10.159,15.681 10.159,14.863 L 10.159,9.136";

    private const string Game =
        "M 6.767,7.500 L 17.232,7.500 C 19.325,7.500 20.999,9.174 20.999,11.267 L 20.999,12.523" +
        "C 20.999,14.825 19.325,16.500 17.023,16.5 L 15.767,16.5 C 14.511,16.5 14.093,15.662 13.674,14.825" +
        "L 10.325,14.825 C 9.906,15.662 9.488,16.5 8.232,16.5 L 6.976,16.5 C 4.883,16.5 3.000,14.825 3.000,12.523" +
        "L 3.000,11.267 C 3.000,9.174 4.674,7.500 6.767,7.500 M 8.023,10.011 L 8.023,13.569 M 6.244,11.790" +
        "L 9.802,11.790 M 13.988,10.430 A 0.941,0.941 0.0 1,0 15.872,10.430 A 0.941,0.941 0.0 1,0 13.988,10.430" +
        "M 15.139,12.523 A 0.941,0.941 0.0 1,0 17.023,12.523 A 0.941,0.941 0.0 1,0 15.139,12.523";

    private const string Celebrate =
        "M 11.999,3.000 C 15.6,3.000 18.200,5.800 18.2,9.400 C 18.2,13.200 15.399,16.200 11.999,16.200" +
        "C 8.599,16.200 5.799,13.200 5.799,9.400 C 5.799,5.800 8.399,2.999 11.999,2.999 M 10.599,16.800" +
        "L 11.999,18.200 L 13.399,16.800 M 11.999,18.200 C 10.999,19.200 12.599,19.800 11.8,21.000";

    private const string Warm =
        "M 11.999,20.357 C 11.999,20.357 2.999,14.999 2.999,9.214 C 2.999,5.999 5.571,3.642 8.678,3.642" +
        "C 10.499,3.642 11.571,4.714 11.999,5.785 C 12.428,4.714 13.499,3.642 15.321,3.642" +
        "C 18.428,3.642 21.0,5.999 20.999,9.214 C 20.999,14.999 11.999,20.357 11.999,20.357";

    private const string Curtain =
        "M 2.999,4.151 L 21.0,4.151 M 4.928,5.866 C 4.071,9.937 4.071,15.080 4.928,19.366" +
        "C 5.785,20.008 7.071,20.008 7.928,19.366 C 8.785,15.080 8.785,9.937 7.928,5.866 M 16.071,5.866" +
        "C 15.214,9.937 15.214,15.080 16.071,19.366 C 16.928,20.008 18.214,20.008 19.071,19.366" +
        "C 19.928,15.080 19.928,9.937 19.071,5.866";

    private const string Ac =
        "M 4.340,7.117 L 19.659,7.117 C 20.425,7.117 21.0,7.691 21.0,8.457 L 21.0,11.138" +
        "C 21.0,11.904 20.425,12.478 19.659,12.478 L 4.340,12.478 C 3.574,12.478 3.000,11.904 3.000,11.138" +
        "L 3.000,8.457 C 3.000,7.691 3.574,7.117 4.340,7.117 M 6.638,15.734 C 8.170,17.265 9.893,17.265 11.425,15.734" +
        "M 12.765,15.734 C 14.297,17.265 16.021,17.265 17.553,15.734";

    private const string Air =
        "M 17.345,8.071 A 2.284,2.284 0.0 1,1 18.715,12.182 L 2.999,12.182 M 9.944,5.238" +
        "A 2.284,2.284 0.0 1,1 11.771,9.258 L 3.0,9.258 M 12.685,18.761 A 2.284,2.284 0.0 1,0 14.512,14.741" +
        "L 3.0,14.741";

    private const string Shield =
        "M 12.000,3.000 C 14.454,4.431 17.113,5.250 19.977,5.659 L 19.977,10.568" +
        "C 19.977,15.477 16.704,19.363 12.000,21.0 C 7.295,19.363 4.022,15.477 4.022,10.568 L 4.022,5.659" +
        "C 6.886,5.250 9.545,4.431 12.0,3.000 M 8.522,11.590 C 9.545,12.613 10.159,13.431 10.772,14.045" +
        "C 11.795,12.204 13.431,10.363 15.477,9.136";

    private const string Heater =
        "M 2.999,11.780 L 21.0,11.780 L 21.0,14.195 C 21.0,17.048 19.024,19.243 16.170,19.243 L 7.829,19.243" +
        "C 4.975,19.243 2.999,17.048 2.999,14.195 L 2.999,11.780 M 4.756,11.780 L 4.756,7.390" +
        "C 4.756,5.853 5.853,4.756 7.390,4.756 L 10.463,4.756 C 10.902,4.756 11.341,5.195 11.341,5.634 L 11.341,7.609";

    private const string Bell =
        "M 12.0,3.000 C 15.428,3.000 18.214,5.785 18.214,9.214 L 18.214,13.285" +
        "C 18.214,14.999 18.857,16.071 19.928,16.928 L 4.071,16.928 C 5.142,16.071 5.785,14.999 5.785,13.285" +
        "L 5.785,9.214 C 5.785,5.785 8.571,3.000 12.0,3.000 M 9.857,19.714 C 10.285,20.571 11.035,20.999 12.0,20.999" +
        "C 12.964,20.999 13.714,20.571 14.142,19.714";

    private const string Sparkle =
        "M 11.4,3.199 Q 12.4,10.6 19.8,11.6 Q 12.4,12.6 11.4,20.0 Q 10.4,12.6 3.0,11.6 Q 10.4,10.6 11.4,3.199" +
        "M 18.4,15.799 Q 18.7,18.0 21.0,18.3 Q 18.7,18.599 18.4,20.8 Q 18.1,18.599 15.8,18.3 Q 18.1,18.0 18.4,15.799";

    /// <summary>定时触发用的时钟（与全局 GeoClock 同形）。</summary>
    private const string Timer =
        "M12,12 m-9,0 a9,9 0 1 0 18,0 a9,9 0 1 0 -18,0 M12,7 L12,12 L15,14";

    // 先把会被「场景名里的模式词」抢走的设备词提到最前：离家 / 回家 这类词常出现在
    // 「有人离家-客厅空调关」这种名字里，设备优先才不会把空调场景画成门。
    // 灯族内部再按 灯带 → 关灯 → 开灯 → 泛指灯 细分。
    private static readonly (Func<string, bool> Match, string Data, Color Accent)[] Rules =
    {
        (n => ContainsAny(n, "漏水", "水浸", "渗水", "溢水", "水位"), Leak, ColorLeak),
        (n => ContainsAny(n, "燃气", "煤气", "天然气", "一氧化碳"), Gas, ColorGas),
        (n => ContainsAny(n, "热水器", "热水", "洗澡", "沐浴"), Heater, ColorHeater),
        (n => ContainsAny(n, "空调", "冷气", "制冷", "制热", "暖风", "降温", "升温"), Ac, ColorAc),
        (n => ContainsAny(n, "空气", "净化", "新风", "除醛", "除尘", "pm2.5", "换气", "通风", "风扇"), Air, ColorAir),
        (n => ContainsAny(n, "布防", "安防", "防盗", "警戒", "门锁", "上锁", "撤防"), Shield, ColorShield),
        (n => ContainsAny(n, "电器", "电源", "插排", "插座", "总闸"), Power, ColorPower),
        (n => ContainsAny(n, "灯带", "灯条", "灯串", "灯管", "线条灯", "氛围灯", "窗帘灯"), Strip, ColorStrip),
        (n => IsLightOff(n), LightOff, ColorLightOff),
        (n => IsLightOn(n), LightOn, ColorLight),
        (n => ContainsAny(n, "灯", "照明", "灯光", "射灯", "筒灯", "吊灯", "台灯", "吸顶灯", "追光"), Light, ColorLight),
        (n => ContainsAny(n, "窗帘", "纱帘", "布帘", "卷帘", "百叶", "开合帘"), Curtain, ColorCurtain),
        (n => ContainsAny(n, "电脑", "开机", "关机", "主机", "台式机"), Pc, ColorPc),
        (n => ContainsAny(n, "提醒", "通知", "报警", "告警", "低电量", "电量低"), Bell, ColorBell),
        (n => ContainsAny(n, "中控", "按键", "无线开关", "单击", "双击", "遥控", "旋钮"), Remote, ColorRemote),
        (n => ContainsAny(n, "清洁", "清扫", "扫地", "吸尘", "打扫", "拖地"), CleanIcon, ColorClean),
        (n => ContainsAny(n, "观影", "影院", "电影", "看片", "追剧"), Movie, ColorMovie),
        (n => ContainsAny(n, "电竞", "游戏", "开黑"), Game, ColorGame),
        (n => ContainsAny(n, "晚安", "睡眠", "睡觉", "入睡", "助眠", "休息"), Night, ColorNight),
        (n => ContainsAny(n, "起床", "早安", "早晨", "早起", "天亮"), Sun, ColorSun),
        (n => ContainsAny(n, "回家", "到家", "返家"), Home, ColorHome),
        (n => ContainsAny(n, "离家", "外出", "出门", "上班", "下班", "通勤"), Away, ColorAway),
        (n => ContainsAny(n, "工作", "办公", "会议", "工作室", "加班"), Work, ColorWork),
        (n => ContainsAny(n, "温馨", "浪漫", "烛光"), Warm, ColorWarm),
        (n => ContainsAny(n, "欢迎", "来客", "客到", "派对", "聚会", "生日", "庆祝"), Celebrate, ColorCelebrate),
        (n => ContainsAny(n, "播报", "语音", "音箱", "小爱", "音乐", "听歌", "音响"), Voice, ColorVoice),
    };

    private static readonly Geometry Fallback = Geometry.Parse(Sparkle);

    /// <summary>一枚场景图标的完整规格：线稿几何 + 配套颜色（自动化图标链的彩色底块用）。</summary>
    public readonly record struct SceneIconSpec(Geometry Glyph, Color Accent);

    /// <summary>自动化卡片图标链里定时触发的时钟图标（米家同款青绿色）。</summary>
    public static readonly Geometry TimerGlyph = Geometry.Parse(Timer);
    public static readonly SceneIconSpec TimerSpec = new(Geometry.Parse(Timer), Color.Parse("#2DB7A3"));

    private static readonly SceneIconSpec FallbackSpec = new(Fallback, Color.Parse("#8B5CF6"));

    private static readonly Color ColorLeak = Color.Parse("#38BDF8");
    private static readonly Color ColorGas = Color.Parse("#F97316");
    private static readonly Color ColorHeater = Color.Parse("#FB923C");
    private static readonly Color ColorAc = Color.Parse("#22B8E6");
    private static readonly Color ColorAir = Color.Parse("#2DD4BF");
    private static readonly Color ColorShield = Color.Parse("#34D399");
    private static readonly Color ColorPower = Color.Parse("#F59E0B");
    private static readonly Color ColorStrip = Color.Parse("#FBBF24");
    private static readonly Color ColorLight = Color.Parse("#F5A623");
    private static readonly Color ColorLightOff = Color.Parse("#94A3B8");
    private static readonly Color ColorCurtain = Color.Parse("#60A5FA");
    private static readonly Color ColorPc = Color.Parse("#6366F1");
    private static readonly Color ColorBell = Color.Parse("#F06060");
    private static readonly Color ColorRemote = Color.Parse("#8B93A7");
    private static readonly Color ColorClean = Color.Parse("#2DD4BF");
    private static readonly Color ColorMovie = Color.Parse("#A78BFA");
    private static readonly Color ColorGame = Color.Parse("#C084FC");
    private static readonly Color ColorNight = Color.Parse("#818CF8");
    private static readonly Color ColorSun = Color.Parse("#F5B93A");
    private static readonly Color ColorHome = Color.Parse("#34D399");
    private static readonly Color ColorAway = Color.Parse("#60A5FA");
    private static readonly Color ColorWork = Color.Parse("#818CF8");
    private static readonly Color ColorWarm = Color.Parse("#FB7185");
    private static readonly Color ColorCelebrate = Color.Parse("#F472B6");
    private static readonly Color ColorVoice = Color.Parse("#A78BFA");

    /// <summary>同一份名称在一次会话里会被反复取（列表、首页、桌面各画一次），解析结果按名字缓存。</summary>
    private static readonly Dictionary<string, SceneIconSpec> Cache = new(StringComparer.Ordinal);

    public static Geometry For(string name) => SpecFor(name).Glyph;

    public static SceneIconSpec SpecFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return FallbackSpec;

        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var cached)) return cached;
        }

        var spec = FallbackSpec;
        foreach (var (match, data, accent) in Rules)
        {
            if (!match(name)) continue;
            spec = new SceneIconSpec(Geometry.Parse(data), accent);
            break;
        }

        lock (Cache) Cache[name] = spec;
        return spec;
    }

    /// <summary>「开关工作室开灯」里的「开关」是按钮、「玄关筒灯」里的「关」是地名，先摘掉再判开 / 关。</summary>
    private static string Clean(string name) =>
        name.Replace("开关", string.Empty, StringComparison.Ordinal)
            .Replace("玄关", string.Empty, StringComparison.Ordinal);

    private static bool IsLightOff(string name)
    {
        string n = Clean(name);
        if (ContainsAny(n, "全关")) return true;
        int off = ActionNearLight(n, "关熄灭");
        int on = ActionNearLight(n, "开亮启");
        return off <= 4 && on > 4;
    }

    private static bool IsLightOn(string name)
    {
        string n = Clean(name);
        if (ContainsAny(n, "全开")) return true;
        int off = ActionNearLight(n, "关熄灭");
        int on = ActionNearLight(n, "开亮启");
        return on <= 4 && off > 4;
    }

    /// <summary>只看「灯」字前后各 4 个字符，返回最近的开关动作距离；没有动作返回 <see cref="int.MaxValue"/>。</summary>
    private static int ActionNearLight(string n, string acts)
    {
        int best = int.MaxValue;
        for (int i = 0; i < n.Length; i++)
        {
            if (n[i] != '灯') continue;
            for (int d = 1; d <= 4 && d < best; d++)
            {
                if (i - d >= 0 && acts.IndexOf(n[i - d]) >= 0) { best = d; break; }
                if (i + d < n.Length && acts.IndexOf(n[i + d]) >= 0) { best = d; break; }
            }
        }
        return best;
    }

    private static bool ContainsAny(string name, params string[] keys)
    {
        foreach (var key in keys)
            if (name.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

