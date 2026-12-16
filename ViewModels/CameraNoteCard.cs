// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>
/// 实时画面那块提示卡的内容。诊断结果、声音静默、操作结果都翻成这一份，
/// 界面只有一套排版：语气换配色，明细换中间那一段。
/// </summary>
public sealed record CameraNoteCard(
    CameraNoteTone Tone,
    string Title,
    string Body = "",
    CameraNoteDetail Detail = CameraNoteDetail.None,
    string AddressA = "",
    string AddressB = "",
    string Tag = "",
    string Note = "",
    string Action = "",
    string File = "",
    bool CanAutoFix = false,
    bool CanOpenCameraSettings = false,
    bool CanTrustRouter = false)
{
    /// <summary>文件块主行只放文件名，完整路径放第二行。</summary>
    public string FileName => string.IsNullOrEmpty(File) ? "" : System.IO.Path.GetFileName(File);

    internal static CameraNoteCard From(CameraNetDiagnostics.CameraDiagnosis d) => new(
        d.Tone, d.Title, d.Body, d.Detail, d.AddressA, d.AddressB, d.Tag, d.Note, d.Action, d.File,
        d.CanAutoFix, d.CanOpenCameraSettings, d.CanTrustRouter);
}
