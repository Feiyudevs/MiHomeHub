// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using MiHomeHub.Models;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 净水器一机多芯：三条属性描述都是「滤芯剩余寿命」，靠服务名换成能认出来的滤芯名。
/// </summary>
public class ConsumableFilterLabelTests
{
    private const string Desc = "滤芯剩余寿命";

    [Theory]
    [InlineData("复合滤芯 PPC", "复合滤芯 PPC")]
    [InlineData("RO400G反渗透滤芯", "RO400G反渗透滤芯")]
    [InlineData("PP 棉滤芯", "PP 棉滤芯")]
    [InlineData("RO400G", "RO400G 反渗透滤芯")]
    [InlineData("RO 400 Filter Service", "RO400G 反渗透滤芯")]
    [InlineData("RO 800 Filter Service", "RO800G 反渗透滤芯")]
    [InlineData("RO Filter Service", "RO 反渗透滤芯")]
    [InlineData("PPC Filter", "PPC 复合滤芯")]
    [InlineData("PP Filter Service", "PP 棉滤芯")]
    public void 服务名能给出更细的滤芯名(string serviceLabel, string expected)
        => Assert.Equal(expected, MijiaDevice.FilterLabel(Desc, serviceLabel));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("滤芯")]
    [InlineData("滤芯服务")]
    [InlineData("过滤器")]
    [InlineData("Filter")]
    [InlineData("Filter Service")]
    public void 泛称服务名不覆盖属性描述(string serviceLabel)
        => Assert.Equal(Desc, MijiaDevice.FilterLabel(Desc, serviceLabel));
}
