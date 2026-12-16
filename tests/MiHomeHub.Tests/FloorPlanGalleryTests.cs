// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Linq;
using MiHomeHub.FloorPlan;
using Xunit;

namespace MiHomeHub.Tests;

/// <summary>
/// 家具体验馆：所有展品必须统一正面朝 +Z（平面图下方、展签一侧），
/// 不能因为品类默认朝向或宽深比把某几件转到侧面或背面。
/// </summary>
public class FloorPlanGalleryTests
{
    [Fact]
    public void Gallery_items_all_face_same_direction()
    {
        var scene = FloorPlanSamples.CreateGallery();
        Assert.NotEmpty(scene.Furniture);

        foreach (var f in scene.Furniture)
        {
            var orient = FurnitureOrientation.Of(f.Kind, f.W, f.D, f.Flipped);
            var total = ((orient.Angle + f.Angle) % 360 + 360) % 360;
            Assert.True(total == 0, $"{f.Kind} 朝向是 {total}°，没有朝 +Z");
        }
    }
}