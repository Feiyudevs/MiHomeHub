// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraPrivacyTests
{
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"cameraViewScope":0,"cameraWallLinkMode":3}""", true)]
    [InlineData("""{"cameraViewScope":1}""", false)]
    [InlineData("""{"cameraViewScope":2}""", false)]
    [InlineData("""{"cameraWallLinkMode":1}""", false)]
    [InlineData("""{"cameraViewScope":null}""", false)]
    public void OnlyAnExplicitLanRestrictionSurvivesMigration(string json, bool expected)
    {
        using var settings = JsonDocument.Parse(json);
        Assert.Equal(expected, AppSettingsStore.CameraPrivacy.ReadLanOnly(settings.RootElement));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void SavedScopeIsCompatibleWithOldSettingsAndBackups(bool lanOnly, int expected)
    {
        var scope = AppSettingsStore.CameraPrivacy.ToStoredValue(lanOnly);
        Assert.Equal(expected, scope);
        var settings = JsonSerializer.SerializeToElement(new { cameraViewScope = scope });
        Assert.Equal(lanOnly, AppSettingsStore.CameraPrivacy.ReadLanOnly(settings));
    }
}
