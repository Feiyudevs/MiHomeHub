// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only
// 在与 build.ps1 相同的 MSVC 环境中单独编译，链接 windowsapp d2d1 dxguid user32。
// 隐藏 HWND，只验证真实合成树、裁剪和几何，不改系统显示设置。
#include "Glass.cpp"
#include <cassert>

static void CheckRing(GlassHost* h, int w, int height, int m)
{
    assert(h->shadowRing && !h->material && !h->passthrough);
    auto path = h->root.Clip().as<WUC::CompositionGeometricClip>()
        .Geometry().as<WUC::CompositionPathGeometry>().Path();
    assert(path);
    auto ring = h->shadowRing.Path();
    assert(ring == path);
    auto source = winrt::make<ShadowRingSource>(float(w), float(height), float(m), h->radius);
    auto interop = source.as<ABI::Windows::Graphics::IGeometrySource2DInterop>();
    winrt::com_ptr<ID2D1Geometry> geometry;
    winrt::check_hresult(interop->GetGeometry(geometry.put()));
    auto contains = [&](float x, float y) {
        BOOL result = FALSE;
        winrt::check_hresult(geometry->FillContainsPoint({x, y}, nullptr, &result));
        return !!result;
    };
    assert(!contains(m + w/2.f, m + height/2.f));
    assert(contains(m + 1.f, m + 1.f));
    assert(contains(m - 1.f, m + height/2.f));
    assert(!contains(m + 1.f, m + height/2.f));
    assert(contains(m + w + 1.f, m + height/2.f));
    assert(!contains(m + w - 1.f, m + height/2.f));
    assert(h->root.Size().x == w + m*2 && h->root.Size().y == height + m*2);
    assert(h->shadowBig.Offset().x == m && h->shadowSmall.Offset().y == m);
    assert(h->maskGeo.Size().x == w && h->maskGeo.Size().y == height);
}

int main()
{
    winrt::init_apartment(winrt::apartment_type::single_threaded);
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    auto create = []{
        return CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE |
            WS_EX_TOOLWINDOW | WS_EX_NOREDIRECTIONBITMAP, L"STATIC", L"", WS_POPUP,
            -2000, 0, 1, 1, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    };
    auto glass = create(), shadow = create();
    assert(glass && shadow);
    for (int dpi : {96, 120, 144, 168, 192, 240, 288, 480, 120, 96})
    {
        try
        {
            float scale = dpi / 96.f;
            int m = int(roundf(72 * scale));
            int w = int(317 * scale), height = int(179 * scale);
            void *g = nullptr, *s = nullptr;
            winrt::check_hresult(ZonexGlassAttach(glass, 20*scale, 32*scale, 0, &g));
            winrt::check_hresult(ZonexGlassAttachShadow(shadow, 20*scale, float(m), &s));
            auto a = static_cast<GlassHost*>(g);
            auto b = static_cast<GlassHost*>(s);
            winrt::check_hresult(ZonexGlassSetShadow(s, .30f, 48*scale, 18*scale));
            for (int dx : {0, 1, 57, -3})
            {
                winrt::check_hresult(ZonexGlassResize(g, float(w+dx), float(height)));
                winrt::check_hresult(ZonexGlassResize(s, float(w+dx), float(height)));
                assert(a->material && a->materialBrush && !a->shadowBig);
                assert(a->materialClip.Size().x == w+dx && a->materialClip.Offset().x == 0);
                CheckRing(b, w+dx, height, m);
            }
            assert(b->shadowBigFx.BlurRadius() == 48*scale && b->shadowBigFx.Offset().y == 18*scale);
            assert(b->shadowSmallFx.BlurRadius() == 8*scale && b->shadowSmallFx.Offset().y == 2*scale);
            assert(b->maskGeo.CornerRadius().x == 20*scale);
            for (int visible : {0, 1})
            {
                winrt::check_hresult(ZonexGlassSetContentVisible(s, visible));
                assert(b->shadowBig.IsVisible() == !!visible && b->shadowSmall.IsVisible() == !!visible);
            }
            printf("PASS dpi=%d margin=%d blur=%.1f offset=%.1f\n", dpi, m,
                b->shadowBigFx.BlurRadius(), b->shadowBigFx.Offset().y);
            ZonexGlassDetach(s);
            ZonexGlassDetach(g);
        }
        catch (winrt::hresult_error const& e)
        {
            printf("FAIL dpi=%d hr=0x%08x\n", dpi, unsigned(e.code().value));
            return 1;
        }
    }
    DestroyWindow(shadow);
    DestroyWindow(glass);
}
