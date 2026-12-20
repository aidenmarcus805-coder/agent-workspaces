// SPDX-License-Identifier: MPL-2.0
#include <windows.h>
#include <d2d1.h>
#include <dwrite.h>
#include <wrl/client.h>
#include <cwchar>
#include <array>
using Microsoft::WRL::ComPtr;

// Only the WinForms UI thread uses these resources. BindDC is limited to the
// control being painted, so a label never allocates a monitor-sized target.
static ComPtr<ID2D1Factory> factory;
static ComPtr<IDWriteFactory> fonts;
static ComPtr<ID2D1DCRenderTarget> target;
static ComPtr<ID2D1SolidColorBrush> brush;

static bool begin(HDC dc, int x, int y, int width, int height, UINT32 argb) {
    if (!factory && FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf()))) return false;
    if (!target) {
        auto props = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96);
        if (FAILED(factory->CreateDCRenderTarget(&props, &target))) return false;
        target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    }
    RECT rect{x,y,x+width,y+height};
    if (FAILED(target->BindDC(dc, &rect))) return false;
    auto color = D2D1::ColorF(argb & 0xffffff, (argb >> 24) / 255.f);
    if (!brush && FAILED(target->CreateSolidColorBrush(color, &brush))) return false;
    brush->SetColor(color);
    target->BeginDraw();
    return true;
}

static bool finish() {
    if (SUCCEEDED(target->EndDraw())) return true;
    brush.Reset();
    target.Reset();
    return false;
}

extern "C" __declspec(dllexport) int PaintLabelWithFace(HDC dc, int x, int y, int width, int height,
    UINT32 color, const wchar_t* text, float size, int weight, int alignment, int face) {
    if (!fonts && FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(fonts.GetAddressOf())))) return false;
    struct Style {
        float size;
        int weight, alignment, face;
        ComPtr<IDWriteTextFormat> format;
    };
    static std::array<Style, 12> cache{};
    static size_t next = 0;
    IDWriteTextFormat* format = nullptr;
    for (const auto& style : cache) {
        if (style.size == size && style.weight == weight && style.alignment == alignment && style.face == face) {
            format = style.format.Get();
            break;
        }
    }
    if (!format) {
        ComPtr<IDWriteTextFormat> fresh;
        if (FAILED(fonts->CreateTextFormat(face == 1 ? L"Segoe Fluent Icons" : face == 2 ? L"Segoe MDL2 Assets" : L"Segoe UI", nullptr, static_cast<DWRITE_FONT_WEIGHT>(weight),
            DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, size, L"", &fresh))) return false;
        format = fresh.Get();
        format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        format->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        format->SetTextAlignment(alignment == 1 ? DWRITE_TEXT_ALIGNMENT_CENTER :
            alignment == 2 ? DWRITE_TEXT_ALIGNMENT_TRAILING : DWRITE_TEXT_ALIGNMENT_LEADING);
        DWRITE_TRIMMING trim{DWRITE_TRIMMING_GRANULARITY_CHARACTER,0,0};
        ComPtr<IDWriteInlineObject> ellipsis;
        if (SUCCEEDED(fonts->CreateEllipsisTrimmingSign(format, &ellipsis)))
            format->SetTrimming(&trim, ellipsis.Get());
        cache[next++ % cache.size()] = {size,weight,alignment,face,fresh};
    }
    if (!begin(dc,x,y,width,height,color)) return false;
    target->DrawText(text, static_cast<UINT32>(wcslen(text)), format,
        D2D1::RectF(0,0,float(width),float(height)), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
    return finish();
}

extern "C" __declspec(dllexport) int PaintRound(HDC dc, int x, int y, int width, int height,
    UINT32 color, float radius) {
    if (!begin(dc,x,y,width,height,color)) return false;
    target->FillRoundedRectangle(D2D1::RoundedRect(D2D1::RectF(0,0,float(width),float(height)),radius,radius),brush.Get());
    return finish();
}
