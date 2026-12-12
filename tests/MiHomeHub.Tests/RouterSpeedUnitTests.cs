// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using System.Text.Json;
using MiHomeHub.Models;
using MiHomeHub.Services;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 路由器实时网速：规格 unit 是封闭枚举、写不进速率单位，固件按 KB/s 上报。
/// 卡片固定按 KB/s 原值显示，不折算成 MB/s，也不留空单位。
/// </summary>
public class RouterSpeedUnitTests
{
    private static DeviceSpec RouterSpec()
    {
        const string json = """
        [
          {
            "iid": 2,
            "type": "urn:miot-spec-v2:service:router:00007864:xiaomi-ra80:1",
            "description": "Router",
            "properties": [
              {
                "iid": 1,
                "type": "urn:miot-spec-v2:property:download-speed:0000009E:xiaomi-ra80:1",
                "description": "Download Speed",
                "format": "float",
                "access": ["read", "notify"],
                "value-range": [0, 100, 0.1],
                "comment": "下载速度"
              },
              {
                "iid": 2,
                "type": "urn:miot-spec-v2:property:upload-speed:0000009F:xiaomi-ra80:1",
                "description": "Upload Speed",
                "format": "float",
                "access": ["read", "notify"],
                "value-range": [0, 100, 0.1],
                "comment": "上传速度"
              }
            ]
          }
        ]
        """;
        using var doc = JsonDocument.Parse(json);
        return DeviceSpecService.Parse(doc.RootElement);
    }

    [Theory]
    [InlineData(5241, "5241 KB/s")]
    [InlineData(4469, "4469 KB/s")]
    [InlineData(1024, "1024 KB/s")]
    [InlineData(300, "300 KB/s")]
    [InlineData(0.5, "0.5 KB/s")]
    public void DownloadSpeed_ShowsRawKilobytes(double raw, string expected)
    {
        var prop = RouterSpec().Properties.Single(p => p.Name == "download-speed");
        Assert.Equal(expected, CardMetricsCatalog.FormatValue(prop, raw));
    }

    [Fact]
    public void UploadSpeed_UsesSameUnit()
    {
        var prop = RouterSpec().Properties.Single(p => p.Name == "upload-speed");
        Assert.Equal("4469 KB/s", CardMetricsCatalog.FormatValue(prop, 4469));
    }

    [Fact]
    public void SpecUnit_FallsBackToKilobytesPerSecond()
    {
        var prop = RouterSpec().Properties.Single(p => p.Name == "download-speed");
        Assert.Equal("KB/s", prop.Unit);
    }
}
