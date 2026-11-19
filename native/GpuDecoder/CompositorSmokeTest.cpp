// Local, optional Windows D3D11 compositor smoke test.
// Exercises two independent libavcodec D3D11VA decoders, HLSL layer passes,
// keyed-mutex output and repeatable three-slot presentation. No CI.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <cstdio>
#include <cwchar>
using Microsoft::WRL::ComPtr;

struct Float4 { float x, y, z, w; };
struct alignas(16) LayerConstants {
    Float4 transform, colour, colour2, mask, transition, maskControl;
    Float4 advancedColour, spatialEffects, additional, operation;
    Float4 polygon[8], effects[4];
};
static_assert(sizeof(LayerConstants)==352, "HLSL parameter layout must be stable");
extern "C" {
__declspec(dllimport) unsigned int __cdecl cv_composite_abi() noexcept;
__declspec(dllimport) int __cdecl cv_composite_open(
    const wchar_t* const*, int, int, int, void**) noexcept;
__declspec(dllimport) int __cdecl cv_composite_render(
    void*, const double*, const LayerConstants*, int, int*) noexcept;
__declspec(dllimport) void* __cdecl cv_composite_shared_handle(
    void*, int) noexcept;
__declspec(dllimport) const wchar_t* __cdecl cv_composite_error(
    void*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_surface_count(void*) noexcept;
__declspec(dllimport) void __cdecl cv_composite_close(void*) noexcept;
}
int wmain(int argc, wchar_t** argv) {
    if(argc<2 || argc>3) {
        std::fputs("Usage: CrypticVideo.GpuCompositeSmoke.exe sourceA.mp4 [sourceB.mp4]\n",stderr);
        return 2;
    }
    if(cv_composite_abi()!=5) {
        std::fputs("Phase 4 native compositor ABI mismatch.\n",stderr);
        return 3;
    }
    const wchar_t* paths[]={argv[1],argc==3?argv[2]:argv[1]};
    void* compositor=nullptr;
    if(cv_composite_open(paths,2,960,540,&compositor)!=0) {
        std::fwprintf(stderr,L"Cannot create GPU HLSL compositor: %ls\n",
            cv_composite_error(nullptr));
        return 4;
    }
    int result=0;
    if(cv_composite_surface_count(compositor)!=3) {
        std::fputs("GPU compositor output pool is not 3.\n",stderr);
        result=5;
    } else {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        D3D_FEATURE_LEVEL feature{};
        if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,
            nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,
            D3D11_SDK_VERSION,&device,&feature,&context))) {
            result=6;
        } else {
            void* previous[3]{};
            for(int slot=0;slot<3;slot++) {
                LayerConstants params[2]{};
                for(int i=0;i<2;i++) {
                    params[i].transform={0,0,1,0};
                    params[i].colour={i==0?1.0f:.65f,0,1,1};
                    params[i].colour2={1,i==0?0.0f:2.0f,0,0};
                    params[i].mask={.5f,.5f,.65f,.65f};
                    params[i].transition={i==0?0.0f:1.0f,1,1,.015f};
                    params[i].maskControl={.02f,0,0,0};
                }
                // Two different layers: normal base, screen top with
                // animated translation and opacity in one native frame.
                params[1].transform.x=.05f*slot;
                params[1].colour2.z=slot==0?0.0f:1.0f;
                double times[2]{.04+slot*.12,.04+slot*.12};
                int active=0;
                if(cv_composite_render(compositor,times,params,slot,&active)!=0 ||
                    active!=2) {
                    std::fwprintf(stderr,L"HLSL composite failed: %ls\n",
                        cv_composite_error(compositor));
                    result=7;
                    break;
                }
                auto handle=cv_composite_shared_handle(compositor,slot);
                if(!handle || (slot>0 &&handle==previous[slot-1])) {
                    std::fputs("Shared GPU output missing or aliased.\n",stderr);
                    result=8;
                    break;
                }
                previous[slot]=handle;
                ComPtr<ID3D11Texture2D> image;
                if(FAILED(device->OpenSharedResource(handle,
                    __uuidof(ID3D11Texture2D),
                    reinterpret_cast<void**>(image.GetAddressOf())))) {
                    std::fputs("Cannot open HLSL output in consumer D3D11 device.\n",stderr);
                    result=9;
                    break;
                }
                D3D11_TEXTURE2D_DESC d{};
                image->GetDesc(&d);
                if(d.Width!=960 ||d.Height!=540 ||
                   d.Format!=DXGI_FORMAT_B8G8R8A8_UNORM) {
                    std::fputs("Wrong GPU output texture dimensions/format.\n",stderr);
                    result=10;
                    break;
                }
                ComPtr<IDXGIKeyedMutex> keyed;
                if(FAILED(image.As(&keyed)) ||
                    keyed->AcquireSync(1,1000)!=S_OK ||
                    FAILED(keyed->ReleaseSync(0))) {
                    std::fputs("HLSL output keyed-mutex 1->0 handshake failed.\n",stderr);
                    result=11;
                    break;
                }
                std::printf("HLSL frame %d: %d layers, shared BGRA8, GPU keyed present\n",
                    slot,active);
            }
        }
    }
    cv_composite_close(compositor);
    if(result==0) std::puts("Native HLSL compositor smoke test PASSED");
    return result;
}
