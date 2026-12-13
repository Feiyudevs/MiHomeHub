// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MiHomeHub.Services.CameraMedia;

namespace MiHomeHub.ViewModels;

/// <summary>云回看列表里的一条事件。</summary>
public partial class CloudEventItem : ObservableObject
{
    public CloudEventItem(CameraCloudEvent ev) => Event = ev;

    public CameraCloudEvent Event { get; }

    public string TimeText => Event.TimeText;
    public string TypeText => Event.TypeText;
    public string DurationText => Event.DurationText;
    public bool IsAlarm => Event.IsAlarm;

    [ObservableProperty] private Bitmap? _thumbnail;

    [ObservableProperty] private bool _isSelected;

    public bool HasThumbnail => Thumbnail != null;

    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));
}
