// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using Avalonia.Controls;

namespace MiHomeHub.Views;

/// <summary>
/// 贴桌面卡片窗的公共契约：设备分区窗与数据卡窗都实现这一份，
/// <see cref="Services.DesktopHost"/> 的注册表、显隐、多屏落位与外观广播因此不必区分窗型。
/// </summary>
public interface IDesktopWindow
{
    nint Handle { get; }

    /// <summary>磨砂底板窗口句柄（没有宿主时为零）；投影沉底锚点把底板也算进卡片带。</summary>
    nint HostHandle { get; }

    bool IsExiled { get; }

    /// <summary>底下的 Avalonia 窗，宿主统一订阅 Closed。</summary>
    Window Window { get; }

    double Width { get; set; }

    double Height { get; set; }

    double RenderScaling { get; }

    string CurrentScreenSignature();

    void ReapplyPlacement();

    void ReapplyAppearance();

    void ApplyChrome();

    /// <summary>把玻璃宿主与投影重新钉回全部卡片之下：其它卡片新上桌或改序后由宿主统一调用。</summary>
    void RepinGlass();

    /// <summary>正在拖动 / 缩放 / 展开高度动画：这期间桌面层巡检不能重排卡片 Z 序。</summary>
    bool IsManipulating { get; }

    void BringToFrontTemporarily();

    void BeginRename();

    /// <summary>
    /// 立刻从屏上消失但**不销毁**：摘掉磨砂宿主的全部内容，再把卡窗 cloak 掉。
    /// 收起全部窗口时先做这一步（<see cref="Services.DesktopHost.HideAll"/>），
    /// 销毁交给随后几拍 —— 销毁一扇窗要 10~15ms，十几扇连起来就是两三百毫秒的界面冻结，
    /// 而用户此刻正盯着桌面，那一下就是人人都会反馈的「收起要卡一下」。
    /// </summary>
    void HideNow();

    void Close();
}
