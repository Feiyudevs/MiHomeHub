// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

namespace MiHomeHub.Services.CameraMedia;

/// <summary>实时画面提示卡的语气：决定整张卡的配色，不影响排版。</summary>
public enum CameraNoteTone
{
    /// <summary>取流被卡住：淡琥珀底。</summary>
    Block,

    /// <summary>状态说明，不影响继续用：中性底。</summary>
    Notice,

    /// <summary>保存成功这类结果：绿底。</summary>
    Done,
}

/// <summary>提示卡中间那一段明细怎么排；None 就只留标题和说明。</summary>
public enum CameraNoteDetail
{
    None,

    /// <summary>摄像机地址 ≠ 这台电脑地址，左右并排。</summary>
    AddressPair,

    /// <summary>一行地址加一个状态标（无应答 / MAC）。</summary>
    AddressTag,

    /// <summary>要放行的文件：名字 + 路径 + 复制。</summary>
    File,
}
