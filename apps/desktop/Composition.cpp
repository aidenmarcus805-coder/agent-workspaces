// SPDX-License-Identifier: MPL-2.0
#include <windows.h>
#include <DispatcherQueue.h>
#include <windows.ui.composition.interop.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.Composition.Desktop.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Numerics.h>
#include <memory>

using namespace winrt;
using namespace winrt::Windows::UI::Composition;
using namespace winrt::Windows::Foundation::Numerics;
using namespace winrt::Windows::System;

// One dispatcher on the WinForms STA. Only small selection marks use a visual
// tree. The live monitor images stay on DWM's existing thumbnail path.
struct Scene {
    Desktop::DesktopWindowTarget target{nullptr};
    SpriteVisual mark{nullptr};
    CompositionColorBrush ink{nullptr};
    int x = 0, y = 0;
    bool shown = false;
};

extern "C" __declspec(dllexport) Scene* AttachMark(HWND window) noexcept {
    try {
        static DispatcherQueueController owner{nullptr};
        if (!DispatcherQueue::GetForCurrentThread()) {
            DispatcherQueueOptions options{sizeof(options), DQTYPE_THREAD_CURRENT, DQTAT_COM_STA};
            check_hresult(CreateDispatcherQueueController(options,
                reinterpret_cast<ABI::Windows::System::IDispatcherQueueController**>(put_abi(owner))));
        }
        static Compositor compositor;
        auto desktop = compositor.as<ABI::Windows::UI::Composition::Desktop::ICompositorDesktopInterop>();
        auto scene = std::make_unique<Scene>();
        check_hresult(desktop->CreateDesktopWindowTarget(window, TRUE,
            reinterpret_cast<ABI::Windows::UI::Composition::Desktop::IDesktopWindowTarget**>(put_abi(scene->target))));
        auto root = compositor.CreateContainerVisual();
        root.RelativeSizeAdjustment({1, 1});
        scene->ink = compositor.CreateColorBrush();
        scene->mark = compositor.CreateSpriteVisual();
        scene->mark.Brush(scene->ink);
        root.Children().InsertAtTop(scene->mark);
        scene->target.Root(root);
        return scene.release();
    } catch (...) { return nullptr; }
}

extern "C" __declspec(dllexport) int PlaceMark(Scene* scene, int x, int y, int w, int h,
    UINT32 color, int duration) noexcept {
    try {
        auto& mark = scene->mark;
        if (w <= 0 || h <= 0) {
            mark.IsVisible(false);
            scene->shown = false;
            return 1;
        }
        scene->ink.Color({BYTE(color >> 24), BYTE(color >> 16), BYTE(color >> 8), BYTE(color)});
        mark.Size({float(w),float(h)});
        if (!scene->shown || scene->x != x || scene->y != y) {
            float3 destination{float(x),float(y),0};
            if (scene->shown && duration > 0) {
                auto compositor = mark.Compositor();
                auto spring = compositor.CreateSpringVector3Animation();
                spring.DampingRatio(1.0f);
                spring.Period(std::chrono::milliseconds(duration));
                spring.FinalValue(destination);
                mark.StartAnimation(L"Offset",spring);
            } else {
                mark.StopAnimation(L"Offset");
                mark.Offset(destination);
            }
            scene->x = x;
            scene->y = y;
        }
        mark.IsVisible(true);
        scene->shown = true;
        return 1;
    } catch (...) { return 0; }
}

extern "C" __declspec(dllexport) void DetachMark(Scene* scene) noexcept {
    try { scene->target.Close(); } catch (...) {}
    delete scene;
}
