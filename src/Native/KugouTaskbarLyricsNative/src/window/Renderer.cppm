module;

#include <d3d11.h>
#include <d2d1.h>
#include <dwrite.h>
#include <dcomp.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <Windows.h>
#ifdef _DEBUG
#include <fstream>
#include <mutex>
#include <string>
#endif

export module window.Renderer;
import window.Lyrics;

#ifdef _DEBUG
static std::mutex g_logMutex;

static auto getRendererLogStream() -> std::ofstream & {
    static std::ofstream ofs(L"./dll.log", std::ios::app);
    return ofs;
}

static void logDll(const std::string &msg) {
    std::lock_guard<std::mutex> lock(g_logMutex);
    auto &ofs = getRendererLogStream();
    if (ofs.is_open()) {
        ofs << "[DLL-Renderer] " << msg << '\n';
        ofs.flush();
    }
}

#define LOG_DLL(msg) logDll(msg)
#else
#define LOG_DLL(msg) ((void)0)
#endif

export class Renderer {
private:
    Microsoft::WRL::ComPtr<ID3D11Device> d3dDevice{};
    Microsoft::WRL::ComPtr<ID2D1Factory> d2dFactory{};
    Microsoft::WRL::ComPtr<ID2D1RenderTarget> d2dRenderTarget{};
    Microsoft::WRL::ComPtr<IDWriteFactory> dwriteFactory{};
    Microsoft::WRL::ComPtr<IDXGIFactory2> dxgiFactory{};
    Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDevice{};
    Microsoft::WRL::ComPtr<IDXGISwapChain1> dxgiSwapChain{};
    Microsoft::WRL::ComPtr<IDXGISurface1> dxgiSurface{};
    Microsoft::WRL::ComPtr<IDCompositionDevice> dcompDevice{};
    Microsoft::WRL::ComPtr<IDCompositionTarget> dcompTarget{};
    Microsoft::WRL::ComPtr<IDCompositionVisual> dcompVisual{};
    // Declared after D2D/DWrite factories & render target so cached brushes/layouts release first.
    Lyrics lyrics{};

    auto initializeDirectX() -> void {
        LOG_DLL("Initializing DirectX...");

        auto hr = D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr,
            0,
            D3D11_SDK_VERSION,
            &this->d3dDevice,
            nullptr,
            nullptr
        );
        if (FAILED(hr)) {
            LOG_DLL("Failed to create D3D11 device");
        }
        else {
            LOG_DLL("D3D11 device created");
        }

        hr = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, IID_PPV_ARGS(&this->d2dFactory));
        if (FAILED(hr)) LOG_DLL("Failed to create D2D factory");
        else LOG_DLL("D2D factory created");

        hr = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(this->dwriteFactory), &this->dwriteFactory);
        if (FAILED(hr)) LOG_DLL("Failed to create DWrite factory");
        else LOG_DLL("DWrite factory created");
    }

    auto initializeSwapChain() -> void {
        LOG_DLL("Initializing SwapChain...");

        constexpr auto desc = DXGI_SWAP_CHAIN_DESC1{
            .Width = 1,
            .Height = 1,
            .Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            .SampleDesc{.Count = 1},
            .BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
            .BufferCount = 2,
            .SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            .AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
        };

        CreateDXGIFactory(IID_PPV_ARGS(&this->dxgiFactory));
        this->d3dDevice.As(&this->dxgiDevice);
        auto hr = this->dxgiFactory->CreateSwapChainForComposition(
            this->dxgiDevice.Get(), &desc, nullptr, &this->dxgiSwapChain
        );
        if (FAILED(hr)) LOG_DLL("Failed to create swap chain");
        else LOG_DLL("Swap chain created successfully");
    }

    auto initializeComposition(const HWND hwnd) -> void {
        LOG_DLL("Initializing DComposition...");

        auto hr = DCompositionCreateDevice(this->dxgiDevice.Get(), IID_PPV_ARGS(&this->dcompDevice));
        if (FAILED(hr)) { LOG_DLL("Failed to create DComp device"); return; }

        this->dcompDevice->CreateTargetForHwnd(hwnd, false, &this->dcompTarget);
        this->dcompDevice->CreateVisual(&this->dcompVisual);
        this->dcompVisual->SetContent(this->dxgiSwapChain.Get());
        this->dcompTarget->SetRoot(this->dcompVisual.Get());
        LOG_DLL("DComposition initialized");
    }

public:
    auto onCreate(const HWND hwnd) -> void {
        LOG_DLL("Renderer::onCreate called");
        this->initializeDirectX();
        this->initializeSwapChain();
        this->initializeComposition(hwnd);
        LOG_DLL("Renderer::onCreate finished");
    }

    auto onSize(const UINT width, const UINT height, const UINT dpi) -> void {
        LOG_DLL("Renderer::onSize - resizing buffers");
        // Release all render-target-bound brushes before resetting swap-chain buffers.
        this->lyrics.resetDeviceResources();
        this->dxgiSurface.Reset();
        this->d2dRenderTarget.Reset();
        if (!this->dxgiSwapChain || !this->d2dFactory || width == 0 || height == 0) {
            return;
        }
        if (FAILED(this->dxgiSwapChain->ResizeBuffers(0, width, height, DXGI_FORMAT_UNKNOWN, 0)) ||
            FAILED(this->dxgiSwapChain->GetBuffer(0, IID_PPV_ARGS(&this->dxgiSurface))) ||
            !this->dxgiSurface) {
            LOG_DLL("Renderer::onSize - failed to acquire swap chain surface");
            return;
        }
        this->d2dFactory->CreateDxgiSurfaceRenderTarget(
            this->dxgiSurface.Get(),
            D2D1::RenderTargetProperties(
                D2D1_RENDER_TARGET_TYPE_DEFAULT,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
                static_cast<FLOAT>(dpi),
                static_cast<FLOAT>(dpi)
            ),
            &this->d2dRenderTarget
        );
        LOG_DLL("Renderer::onSize finished");
    }

    auto onPaint() -> void {
        if (!this->d2dRenderTarget || !this->dwriteFactory) {
            LOG_DLL("Renderer::onPaint - missing render target or dwrite factory");
            return;
        }

        LOG_DLL("Renderer::onPaint - begin drawing");

        this->d2dRenderTarget->BeginDraw();
        this->d2dRenderTarget->Clear(D2D1::ColorF(0.0f, 0.0f, 0.0f, 0.0f));
        this->lyrics.onDraw(this->d2dRenderTarget.Get(), this->dwriteFactory.Get());
        const auto endDrawHr = this->d2dRenderTarget->EndDraw();
        if (endDrawHr == D2DERR_RECREATE_TARGET) {
            this->lyrics.resetDeviceResources();
        }

        this->dxgiSwapChain->Present(1, 0);
        this->dcompDevice->Commit();
        LOG_DLL("Renderer::onPaint - draw completed");
    }
};
