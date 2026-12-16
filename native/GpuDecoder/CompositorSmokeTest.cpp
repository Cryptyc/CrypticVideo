// Local, optional Windows D3D11 compositor smoke test.
// Exercises persistent D3D11VA decoders, transparent PNG graphics, native
// adjustment/polygon/stack shader passes, keyed-mutex output and bounded
// three-slot presentation. No CI.
// CMakeLists.txt also defines these; guard to avoid C4005 redefinitions.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <wincodec.h>
#include <algorithm>
#include <cstdlib>
#include <cstdint>
#include <string>
#include <cstdio>
#include <cwchar>
#include <vector>
using Microsoft::WRL::ComPtr;

struct Float4 { float x, y, z, w; };
struct alignas(16) LayerConstants {
    Float4 transform, colour, colour2, mask, transition, maskControl;
    Float4 advancedColour, spatialEffects, additional, operation;
    Float4 polygon[8], effects[4];
    Float4 maskBank[3640];
    struct OrderedEffect { Float4 value,first,second,flags; } ordered[32];
    Float4 flowTiming,flowControl,flowSamples0,flowSamples1,flowAltSamples0,flowAltSamples1;
    int32_t flowPrefixSlots[8];
    struct FlowPrefixValue { Float4 value,second; } flowPrefixValues[144];
};
static_assert(sizeof(LayerConstants)==65376, "HLSL parameter layout must be stable");
struct FrameMetrics {
    double gpuMs, decodeMs;
    uint64_t usageBytes, budgetBytes;
};
static_assert(sizeof(FrameMetrics)==32, "Telemetry ABI must be stable");
struct PoolStats {
    uint64_t hits, misses, returns, evictions, idle, estimatedBytes;
};
static_assert(sizeof(PoolStats)==48,"Decoder pool telemetry ABI mismatch");
struct MaskCacheStats {
    uint64_t hits,misses,geometryBytes,headerBytes,rasterBytes,directDraws;
};
struct PrefixCacheStats {
    uint64_t framesWithReuse,stagesReused,checkpointsWritten,residentBytes,evictions;
    uint64_t effectHits,effectWrites,effectResidentBytes,effectEvictions;
};
static_assert(sizeof(PrefixCacheStats)==72,"Incremental cache telemetry ABI mismatch");
struct ScrubCacheStats {
    uint64_t prefixHits,finalHits,writes,evictions,residentBytes;
};
static_assert(sizeof(ScrubCacheStats)==40,"Scrub cache telemetry ABI mismatch");
extern "C" {
__declspec(dllimport) void __cdecl cv_composite_set_scrub_cache(void*,int) noexcept;
__declspec(dllimport) void __cdecl cv_composite_disable_optional_caches(void*,int) noexcept;
__declspec(dllimport) int __cdecl cv_composite_scrub_cache_stats(void*,ScrubCacheStats*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_replace_still(void*,int,const wchar_t*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_prefix_cache_stats(void*,PrefixCacheStats*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_mask_cache_stats(void*,MaskCacheStats*) noexcept;
__declspec(dllimport) void __cdecl cv_composite_enable_decoder_pool() noexcept;
__declspec(dllimport) void __cdecl cv_composite_trim_decoder_pool(int) noexcept;
__declspec(dllimport) int __cdecl cv_composite_decoder_pool_stats(PoolStats*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_trim_paused(void*,uint64_t*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_metrics(void*,FrameMetrics*) noexcept;
__declspec(dllimport) unsigned int __cdecl cv_composite_abi() noexcept;
__declspec(dllimport) int __cdecl cv_composite_discard(void*,int) noexcept;
__declspec(dllimport) int __cdecl cv_composite_capture(
    void*,int,unsigned char*,int) noexcept;
__declspec(dllimport) int __cdecl cv_composite_open(
    const wchar_t* const*, int, int, int, void**) noexcept;
__declspec(dllimport) int __cdecl cv_composite_render(
    void*, const double*, const LayerConstants*, int, int*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_render_dense(
    void*,const double*,const LayerConstants*,int,const uint16_t*,int,int,int,int*) noexcept;
__declspec(dllimport) void* __cdecl cv_composite_shared_handle(
    void*, int) noexcept;
__declspec(dllimport) const wchar_t* __cdecl cv_composite_error(
    void*) noexcept;
__declspec(dllimport) int __cdecl cv_composite_surface_count(void*) noexcept;
__declspec(dllimport) void __cdecl cv_composite_close(void*) noexcept;
}
// A known four-quadrant image makes the diagnostic test sensitive to
// BGRA channel order, vertical flipping, row pitch and shader sampling.
// Generate the pattern locally with WIC so the test has no external assets.
static bool WriteParityPattern(const std::wstring& path,bool alternate=false) {
    const HRESULT init=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
    if(FAILED(init) &&init!=RPC_E_CHANGED_MODE)return false;
    const auto run=[&]()->bool {
        ComPtr<IWICImagingFactory> factory;
        if(FAILED(CoCreateInstance(CLSID_WICImagingFactory,nullptr,
            CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&factory))))return false;
        ComPtr<IWICStream> stream;
        if(FAILED(factory->CreateStream(&stream)) ||
            FAILED(stream->InitializeFromFilename(path.c_str(),GENERIC_WRITE)))
            return false;
        ComPtr<IWICBitmapEncoder> encoder;
        if(FAILED(factory->CreateEncoder(GUID_ContainerFormatPng,
            nullptr,&encoder)) ||
            FAILED(encoder->Initialize(stream.Get(),WICBitmapEncoderNoCache)))
            return false;
        ComPtr<IWICBitmapFrameEncode> frame;
        ComPtr<IPropertyBag2> options;
        if(FAILED(encoder->CreateNewFrame(&frame,&options)) ||
            FAILED(frame->Initialize(options.Get())) ||
            FAILED(frame->SetSize(960,540)))return false;
        WICPixelFormatGUID format=GUID_WICPixelFormat32bppBGRA;
        if(FAILED(frame->SetPixelFormat(&format)) ||
            !IsEqualGUID(format,GUID_WICPixelFormat32bppBGRA))return false;
        std::vector<uint8_t> pixels(960u*540u*4u);
        for(int y=0;y<540;y++) {
            for(int x=0;x<960;x++) {
                const size_t pos=(static_cast<size_t>(y)*960+x)*4;
                const bool right=x>=480,bottom=y>=270;
                pixels[pos+0]=bottom&&!right?255:0; // BLUE in bottom left
                pixels[pos+1]=right?255:0;           // GREEN on right
                pixels[pos+2]=(!right&&!bottom)||(right&&bottom)?255:0; // RED top left/yellow bottom right
                if(alternate)for(int c=0;c<3;++c)pixels[pos+c]=255-pixels[pos+c];
                pixels[pos+3]=255;
            }
        }
        return SUCCEEDED(frame->WritePixels(540,960*4,
            static_cast<UINT>(pixels.size()),pixels.data())) &&
            SUCCEEDED(frame->Commit()) &&
            SUCCEEDED(encoder->Commit());
    };
    const bool success=run();
    if(SUCCEEDED(init))CoUninitialize();
    return success;
}

static bool PatternPixelsMatch(const std::vector<unsigned char>& pixels) {
    if(pixels.size()!=960u*540u*4u)return false;
    const auto check=[&](int x,int y,int b,int g,int r)->bool {
        const size_t p=(static_cast<size_t>(y)*960+x)*4;
        return std::abs(static_cast<int>(pixels[p+0])-b)<=4 &&
            std::abs(static_cast<int>(pixels[p+1])-g)<=4 &&
            std::abs(static_cast<int>(pixels[p+2])-r)<=4 &&
            pixels[p+3]==255;
    };
    // Quarter centres are far from WIC scaler/filter edge interpolation.
    return check(240,135,0,0,255) && check(720,135,0,255,0) &&
        check(240,405,255,0,0) && check(720,405,0,255,255) &&
        check(120,210,0,0,255) && check(840,465,0,255,255);
}

// Compare the same evaluated scene against an independently trimmed graph.
// All source pixels come from a known local PNG. The middle ordered effect
// does not depend on the base image, whereas the top adjustment does.
static bool TestIncrementalGraph(const wchar_t* png,const wchar_t* replacement,bool required) {
    const wchar_t* paths[]={png,png,L""};
    struct Handles {
        void* warm{},*cold{};
        ~Handles() {
            if(warm)cv_composite_close(warm);
            if(cold)cv_composite_close(cold);
        }
    } h;
    if(cv_composite_open(paths,3,960,540,&h.warm)!=0 ||
        cv_composite_open(paths,3,960,540,&h.cold)!=0)return false;
    cv_composite_disable_optional_caches(h.cold,1);
    std::vector<LayerConstants> p(3);
    for(auto& layer:p) {
        layer.transform={0,0,1,0};
        layer.colour={1,0,1,1};
        layer.colour2={1,0,0,0};
        layer.mask={.5f,.5f,1,1};
        layer.transition={0,1,1,.015f};
        layer.maskControl={.02f,0,0,0};
    }
    p[1].colour.x=.55f;
    p[1].advancedColour.w=1;
    p[1].ordered[0].value={1,1,0,0}; // grayscale ordered stack
    p[2].operation.x=1; // adjustment depends on the accumulated image
    p[2].colour={.4f,.2f,1,1};
    double times[]{0,0,0};
    std::vector<unsigned char> warm(960u*540u*4u),cold(warm.size()),initial;
    const auto capture=[&](void* handle,std::vector<unsigned char>& pixels,int expected) {
        int active=-1;
        return cv_composite_render(handle,times,p.data(),0,&active)==0 &&
            active==expected &&
            cv_composite_capture(handle,0,pixels.data(),static_cast<int>(pixels.size()))==0;
    };
    uint64_t evictions{};
    const auto compare=[&](int expected) {
        return capture(h.warm,warm,expected) &&
            cv_composite_trim_paused(h.cold,&evictions)==0 &&
            capture(h.cold,cold,expected) && warm==cold;
    };
    PrefixCacheStats first{},upper{},lower{},inactive{},trimmed{};
    if(!compare(3) || cv_composite_prefix_cache_stats(h.warm,&first)!=0)return false;
    initial=warm;
    // Edit the top adjustment: both lower stages should be reusable.
    p[2].colour.y=.55f;
    if(!compare(3) || warm==initial ||
        cv_composite_prefix_cache_stats(h.warm,&upper)!=0)return false;
    // Admission is optional under unknown/pressured DXGI budgets. If
    // checkpoints were admitted, they must actually skip the stages.
    if(required && (!first.residentBytes || !first.effectResidentBytes || !first.effectWrites))return false;
    if((required || first.residentBytes) && upper.stagesReused-first.stagesReused!=2)return false;
    initial=warm;
    // A base edit must invalidate every dependent composition prefix,
    // but the unchanged middle source's independent stack may survive.
    p[0].transform.x=.15f;
    if(!compare(3) || warm==initial ||
        cv_composite_prefix_cache_stats(h.warm,&lower)!=0 ||
        lower.stagesReused!=upper.stagesReused)return false;
    if((required || (upper.effectResidentBytes && upper.effectWrites)) &&
        lower.effectHits<=upper.effectHits)return false;
    // A transform or ordinary mask edit changes composition but not the
    // ordered stack raster. A real stack change must miss independently.
    PrefixCacheStats transformed{},masked{},stackChanged{};
    p[1].transform.x=.12f;
    if(!compare(3) || cv_composite_prefix_cache_stats(h.warm,&transformed)!=0)return false;
    if((required || lower.effectResidentBytes) && transformed.effectHits<=lower.effectHits)return false;
    p[1].operation.z=1;
    p[1].maskBank[0]={1,0,0,1};
    p[1].maskBank[4]={.5f,.5f,.5f,.5f};
    if(!compare(3) || cv_composite_prefix_cache_stats(h.warm,&masked)!=0)return false;
    if((required || transformed.effectResidentBytes) && masked.effectHits<=transformed.effectHits)return false;
    p[1].ordered[0].value.y=.6f;
    if(!compare(3) || cv_composite_prefix_cache_stats(h.warm,&stackChanged)!=0 ||
        stackChanged.effectHits!=masked.effectHits)return false;
    p[1].operation.z=0;
    // Changing active membership must invalidate dependent prefixes.
    times[1]=-1;
    if(!compare(2) ||
        cv_composite_prefix_cache_stats(h.warm,&inactive)!=0 ||
        inactive.effectResidentBytes!=0)return false;
    times[1]=0;
    p[1].ordered[0].value={2,1,0,0}; // sepia replaces grayscale
    if(!compare(3))return false;
    // Replace the middle raster, keeping the lower checkpoint and native
    // output surfaces. The independent effect must consume the new pixels.
    initial=warm;
    const auto output=cv_composite_shared_handle(h.warm,0);
    PrefixCacheStats beforeRebind{},afterRebind{};
    if(cv_composite_prefix_cache_stats(h.warm,&beforeRebind)!=0 ||
        cv_composite_replace_still(h.warm,1,replacement)!=0 ||
        cv_composite_replace_still(h.cold,1,replacement)!=0 ||
        cv_composite_shared_handle(h.warm,0)!=output ||
        !compare(3) || warm==initial ||
        cv_composite_prefix_cache_stats(h.warm,&afterRebind)!=0 ||
        afterRebind.effectHits!=beforeRebind.effectHits)return false;
    if((required || beforeRebind.residentBytes) && afterRebind.stagesReused-beforeRebind.stagesReused!=1)
        return false;
    // Same source time is not required for a static PNG when its complete
    // evaluated descriptor has not changed.
    times[0]=times[1]=1;
    if(!compare(3))return false;
    if(cv_composite_trim_paused(h.warm,&evictions)!=0 ||
        cv_composite_prefix_cache_stats(h.warm,&trimmed)!=0 ||
        trimmed.residentBytes!=0 || trimmed.effectResidentBytes!=0 ||
        !compare(3))return false;
    // Scrub mode retains multiple fenced frame/prefix keys. A/B/A must
    // match a trimmed reference; a changed upper adjustment on B should
    // recover B's older intermediate rather than its obsolete final frame.
    cv_composite_set_scrub_cache(h.warm,1);
    cv_composite_set_scrub_cache(h.cold,1);
    p[0].transform.x=0;
    times[0]=times[1]=0;
    p[2].colour.y=.2f;
    ScrubCacheStats a{},b{},revisit{},prefix{},rebound{},disabled{};
    if(!compare(3) || cv_composite_scrub_cache_stats(h.warm,&a)!=0)return false;
    p[0].transform.x=.25f;
    times[0]=times[1]=2;
    if(!compare(3) || cv_composite_scrub_cache_stats(h.warm,&b)!=0)return false;
    p[0].transform.x=0;
    times[0]=times[1]=0;
    if(!compare(3) || cv_composite_scrub_cache_stats(h.warm,&revisit)!=0)return false;
    if(required && (b.writes<4 || !b.residentBytes))return false;
    if((required || (b.writes>=4 && b.residentBytes)) && revisit.finalHits<=b.finalHits)return false;
    p[0].transform.x=.25f;
    times[0]=times[1]=2;
    p[2].colour.y=.7f;
    if(!compare(3) || cv_composite_scrub_cache_stats(h.warm,&prefix)!=0)return false;
    if((required || (b.writes>=4 && revisit.residentBytes)) && prefix.prefixHits<=revisit.prefixHits)return false;
    // Replace a historical dependency, retaining the other graph. The
    // immediately previous full key must no longer return old pixels.
    initial=warm;
    if(cv_composite_replace_still(h.warm,1,png)!=0 ||
        cv_composite_replace_still(h.cold,1,png)!=0 ||
        !compare(3) || warm==initial ||
        cv_composite_scrub_cache_stats(h.warm,&rebound)!=0 ||
        rebound.finalHits!=prefix.finalHits)return false;
    if(cv_composite_trim_paused(h.warm,&evictions)!=0 ||
        cv_composite_scrub_cache_stats(h.warm,&disabled)!=0 ||
        disabled.residentBytes!=0 || !compare(3))return false;
    // Explicit denial simulates optional admission being unavailable,
    // not actual driver memory pressure. Required rendering must survive.
    cv_composite_disable_optional_caches(h.warm,1);
    PrefixCacheStats denied{};
    if(!compare(3) || cv_composite_prefix_cache_stats(h.warm,&denied)!=0 ||
        denied.residentBytes || denied.effectResidentBytes ||
        cv_composite_scrub_cache_stats(h.warm,&disabled)!=0 || disabled.residentBytes)
        return false;
    cv_composite_disable_optional_caches(h.warm,0);
    cv_composite_set_scrub_cache(h.warm,0);
    if(cv_composite_scrub_cache_stats(h.warm,&disabled)!=0 || disabled.residentBytes!=0)
        return false;
    if(b.writes<4)
        std::puts("GPU scrub history: parity passed; four history entries were not admitted.");
    else std::puts("GPU scrub history: final/prefix revisit, source rebind and trim parity passed.");
    if(!first.residentBytes || !first.effectResidentBytes)
        std::puts("Incremental graph: pixel parity passed; one or more optional caches not admitted by GPU budget.");
    else std::puts("Incremental graph: prefix reuse, independent stack reuse, invalidation and cold/warm parity passed.");
    return true;
}

// A same-path external edit is not a live rebind. The asynchronous
// identity watcher must retire the graph, without relying on a cache miss
// or a decoder reopening to notice it.
static bool TestIdentityChange(const wchar_t* png,const wchar_t* replacement,bool required) {
    const auto path=std::wstring(replacement)+L".identity.png";
    struct Cleanup {
        std::wstring path;
        void* handle{};
        ~Cleanup(){if(handle)cv_composite_close(handle);DeleteFileW(path.c_str());}
    } h{path};
    if(!CopyFileW(png,path.c_str(),FALSE))return false;
    const wchar_t* paths[]={path.c_str()};
    if(cv_composite_open(paths,1,960,540,&h.handle)!=0)return false;
    cv_composite_set_scrub_cache(h.handle,1);
    LayerConstants p{};
    p.transform={0,0,1,0};p.colour={1,0,1,1};p.colour2={1,0,0,0};
    p.transition={0,1,1,0};
    double time=0;
    int active=0;
    const auto frame=[&]() {
        const int result=cv_composite_render(h.handle,&time,&p,0,&active);
        if(result==0 && cv_composite_discard(h.handle,0)!=0)return -2;
        return result;
    };
    ScrubCacheStats before{};
    if(frame()!=0 || frame()!=0 ||
        cv_composite_scrub_cache_stats(h.handle,&before)!=0 ||
        (required && !before.finalHits))return false;
    if(!CopyFileW(replacement,path.c_str(),FALSE))return false;
    // Wait outside the native render worker for an asynchronous probe.
    // This checks observed invalidation, not an instantaneous filesystem
    // notification guarantee.
    for(int attempt=0;attempt<60;++attempt) {
        Sleep(50);
        const int result=frame();
        if(result==-1) {
            const auto* error=cv_composite_error(h.handle);
            return error && std::wcsstr(error,L"source changed")!=nullptr;
        }
        if(result!=0)return false;
    }
    return false;
}

// Separate from the shader smoke cases: a deliberately invalid readback
// elsewhere poisons the pool epoch, so test with a fresh single-layer graph.
static bool TestDecoderPool(const wchar_t* path) {
    cv_composite_enable_decoder_pool();
    cv_composite_trim_decoder_pool(1);
    struct Cleanup {
        void* cold{}, *warm{}, *parallel{}, *otherSize{};
        ~Cleanup() {
            cv_composite_trim_decoder_pool(1);
            for(auto h:{cold,warm,parallel,otherSize})
                if(h) cv_composite_close(h);
            cv_composite_trim_decoder_pool(1);
        }
    } handles;
    const wchar_t* paths[]={path};
    LayerConstants params{};
    params.transform={0,0,1,0};
    params.colour={1,0,1,1};
    params.colour2={1,0,0,0};
    params.mask={.5f,.5f,1,1};
    params.transition={0,1,1,.015f};
    params.maskControl={.02f,0,0,0};
    const auto capture=[&](void* h,double time,std::vector<uint8_t>& pixels) {
        int active=0;
        return cv_composite_render(h,&time,&params,0,&active)==0 &&
            active==1 && cv_composite_capture(h,0,pixels.data(),
                static_cast<int>(pixels.size()))==0;
    };
    std::vector<uint8_t> expected(960*540*4), rewound(expected.size());
    if(cv_composite_open(paths,1,960,540,&handles.cold)!=0 ||
        !capture(handles.cold,.04,expected) ||
        !capture(handles.cold,.04,rewound) || expected!=rewound) return false;
    double later=.28;
    int active=0;
    if(cv_composite_render(handles.cold,&later,&params,0,&active)!=0 ||
        cv_composite_discard(handles.cold,0)!=0 ||
        !capture(handles.cold,.04,rewound) || expected!=rewound) return false;
    cv_composite_close(handles.cold);
    handles.cold=nullptr;
    PoolStats before{};
    if(cv_composite_decoder_pool_stats(&before)!=0) return false;
    if(before.idle==0) {
        std::puts("Decoder pool reuse SKIPPED: identity, DXGI budget or cost policy disallows retention.");
        if(cv_composite_open(paths,1,960,540,&handles.cold)!=0 ||
            !capture(handles.cold,.04,rewound) || expected!=rewound) return false;
        auto shared=cv_composite_shared_handle(handles.cold,0);
        uint64_t evictions=0;
        return cv_composite_trim_paused(handles.cold,&evictions)==0 &&
            evictions>=2 && cv_composite_shared_handle(handles.cold,0)==shared &&
            capture(handles.cold,.04,rewound) && expected==rewound;
    }
    if(before.idle!=1 || before.estimatedBytes>1024ull*1024*1024)
        return false;
    // Dimensions are a hard compatibility boundary.
    if(cv_composite_open(paths,1,640,360,&handles.otherSize)!=0) return false;
    PoolStats mismatch{};
    if(cv_composite_decoder_pool_stats(&mismatch)!=0 ||
        mismatch.hits!=before.hits || mismatch.idle!=1) return false;
    if(cv_composite_open(paths,1,960,540,&handles.warm)!=0 ||
        !capture(handles.warm,.04,rewound) || expected!=rewound) return false;
    PoolStats reused{};
    if(cv_composite_decoder_pool_stats(&reused)!=0 ||
        reused.hits!=before.hits+1 || reused.idle!=0) return false;
    // Same-file second owner must create an independent session, not
    // remove a lease that is currently active in the warm compositor.
    if(cv_composite_open(paths,1,960,540,&handles.parallel)!=0) return false;
    PoolStats exclusive{};
    if(cv_composite_decoder_pool_stats(&exclusive)!=0 ||
        exclusive.hits!=reused.hits || exclusive.misses<=reused.misses)
        return false;
    cv_composite_close(handles.parallel);
    handles.parallel=nullptr;
    // Invalidate while warm and mismatched-size owners are still active.
    // Neither may return an old-epoch decoder after the explicit reset.
    cv_composite_trim_decoder_pool(1);
    cv_composite_close(handles.warm);
    handles.warm=nullptr;
    cv_composite_close(handles.otherSize);
    handles.otherSize=nullptr;
    PoolStats cleared{};
    if(cv_composite_decoder_pool_stats(&cleared)!=0 || cleared.idle!=0 ||
        cleared.estimatedBytes!=0) return false;
    if(cv_composite_open(paths,1,960,540,&handles.cold)!=0 ||
        !capture(handles.cold,.04,rewound) || expected!=rewound) return false;
    auto shared=cv_composite_shared_handle(handles.cold,0);
    uint64_t evictions=0;
    if(cv_composite_trim_paused(handles.cold,&evictions)!=0 || evictions<2 ||
        cv_composite_shared_handle(handles.cold,0)!=shared ||
        !capture(handles.cold,.04,rewound) || expected!=rewound) return false;
    std::puts("Cross-compositor decoder pool: exclusive reuse, rewind parity, dimension isolation, reset and idle trim PASSED.");
    return true;
}

int wmain(int argc, wchar_t** argv) {
    if(argc<2 || argc>5) {
        std::fputs("Usage: CrypticVideo.GpuCompositeSmoke.exe sourceA.mp4 [optional-title.png-or-video.mp4] [optional-exact-30fps-fixture.mp4] [optional-vfr-fixture.mp4]\n",stderr);
        return 2;
    }
    // Default to required cache validation. Explicit optional mode is
    // useful for low-memory machines, never a qualification of reuse.
    wchar_t mode[32]{};
    GetEnvironmentVariableW(L"CV_GPU_CACHE_TEST_MODE",mode,32);
    const bool required=_wcsicmp(mode,L"optional")!=0;
    std::puts(required?"GPU cache qualification: REQUIRED":"GPU cache qualification: OPTIONAL (parity only if denied)");
    if(cv_composite_abi()!=31) {
        std::fputs("Phase 7 fidelity capture compositor ABI mismatch.\n",stderr);
        return 3;
    }
    const wchar_t* paths[]={argv[1],argc>=3?argv[2]:argv[1]};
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
                FrameMetrics metrics{};
                if(cv_composite_metrics(compositor,&metrics)!=0 ||
                    !(metrics.gpuMs==-1 || (metrics.gpuMs>=0 && metrics.gpuMs<5000)) ||
                    !(metrics.decodeMs>=0) ||
                    (!metrics.budgetBytes && metrics.usageBytes)) {
                    std::fputs("Invalid native frame telemetry.\n",stderr);
                    result=7;
                    break;
                }
                std::printf("GPU timestamp %.3f ms (-1 unavailable), preparation %.3f ms, local budget %llu/%llu bytes\n",
                    metrics.gpuMs,metrics.decodeMs,
                    static_cast<unsigned long long>(metrics.usageBytes),
                    static_cast<unsigned long long>(metrics.budgetBytes));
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
            if(result==0) {
                // Exercise stale edit epochs without Avalonia consuming the
                // shared texture: both renders must reuse slot 0 after a
                // native 1->0 discard rather than starving the ring.
                LayerConstants uniforms[2]{};
                for(auto& p:uniforms) {
                    p.transform={0,0,1,0};
                    p.colour={1,0,1,1};
                    p.colour2={1,0,0,0};
                    p.mask={.5f,.5f,1,1};
                    p.transition={0,1,1,0};
                }
                for(int epoch=0;epoch<2;epoch++) {
                    double times[2]{.7+epoch*.1,.7+epoch*.1};
                    int active=0;
                    if(cv_composite_render(compositor,times,uniforms,0,&active)!=0 ||
                       cv_composite_discard(compositor,0)!=0) {
                        std::fwprintf(stderr,L"Stale HLSL output discard failed: %ls\n",
                            cv_composite_error(compositor));
                        result=20;
                        break;
                    }
                }
            }
        }
    }
    if(result==0) {
        // Diagnostic-only readback returns the output keyed mutex to 0;
        // verify a second render can reuse that same slot afterwards.
        LayerConstants params[2]{};
        for(auto& p:params) {
            p.transform={0,0,1,0};
            p.colour={1,0,1,1};
            p.colour2={1,0,0,0};
            p.mask={.5f,.5f,1,1};
            p.transition={0,1,1,0};
        }
        double times[2]{.3,.3};
        int active=0;
        std::vector<unsigned char> pixels(960u*540u*4u);
        if(cv_composite_render(compositor,times,params,0,&active)!=0 ||
            cv_composite_capture(compositor,0,pixels.data(),
                static_cast<int>(pixels.size()))!=0) {
            std::fwprintf(stderr,L"GPU parity readback failed: %ls\n",
                cv_composite_error(compositor));
            result=21;
        } else if(cv_composite_render(compositor,times,params,0,&active)!=0 ||
            cv_composite_discard(compositor,0)!=0) {
            std::fwprintf(stderr,L"GPU slot not reusable after parity capture: %ls\n",
                cv_composite_error(compositor));
            result=22;
        }
    }
    cv_composite_close(compositor);

    if(result==0 && argc>=5) {
        const wchar_t* path[]={argv[4]};void* vfr=nullptr;
        bool pass=cv_composite_open(path,1,320,180,&vfr)==0;
        if(pass) {
            LayerConstants p{};p.transform={0,0,1,0};p.colour={1,0,1,1};
            p.colour2={1,0,0,0};p.transition={0,1,1,0};
            std::vector<unsigned char> a(320u*180u*4u),b(a.size()),c(a.size());
            auto capture=[&](double t,std::vector<unsigned char>& pixels) {
                int active=0;
                return cv_composite_render(vfr,&t,&p,0,&active)==0 && active==1 &&
                    cv_composite_capture(vfr,0,pixels.data(),static_cast<int>(pixels.size()))==0;
            };
            // Fixture retains source frames 0,1,3,4,...,34 at 30 fps.
            p.additional.w=3;p.flowTiming={15,1,.5f,0};
            pass=capture(1/30.0,a);
            uint64_t coldEvictions=0;
            pass=pass && cv_composite_trim_paused(vfr,&coldEvictions)==0;
            p.additional.w=4;p.flowTiming={30,1,0,0};
            pass=pass && capture(2/30.0,b) && a==b && capture(11/30.0,c) &&
                capture(2/30.0,b) && a==b;
            pass=pass && capture(34/30.0,a) && capture(34.5/30.0,b) && a==b;
            uint64_t evictions=0;
            pass=pass && cv_composite_trim_paused(vfr,&evictions)==0 &&
                capture(34.5/30.0,c) && b==c;
        }
        if(vfr)cv_composite_close(vfr);
        if(!pass){std::fputs("VFR optical flow bracket/EOF regression failed.\n",stderr);result=52;}
        else std::puts("VFR optical flow bracket, random seek and EOF hold PASSED.");
    }
    if(result==0 && argc>=4) {
        const wchar_t* exactPaths[]={argv[3]};
        void* exact=nullptr;
        if(cv_composite_open(exactPaths,1,960,540,&exact)!=0)result=51;
        else {
            LayerConstants p{};
            p.transform={0,0,1,0};p.colour={1,0,1,1};p.colour2={1,0,0,0};
            p.transition={0,1,1,0};p.advancedColour.w=1;p.additional.w=1;
            p.ordered[0].value={28,.8f,1.f/30.f,0};
            const auto capture=[&](int frame,std::vector<unsigned char>& pixels) {
                double time=frame/30.0;
                p.ordered[0].value.w=static_cast<float>(std::min(frame,4));
                int active=0;
                return cv_composite_render(exact,&time,&p,0,&active)==0 && active==1 &&
                    cv_composite_capture(exact,0,pixels.data(),static_cast<int>(pixels.size()))==0;
            };
            std::vector<unsigned char> warm(960u*540u*4u),cold(warm.size()),temporary(warm.size());
            bool pass=true;
            for(int frame=0;frame<=12 && pass;frame++)pass=capture(frame,warm);
            uint64_t evictions=0;
            pass=pass && cv_composite_trim_paused(exact,&evictions)==0 && capture(12,cold) && warm==cold &&
                capture(5,temporary) && capture(12,cold) && warm==cold;
            // Temporal requests deliberately bypass the new scrub history.
            cv_composite_set_scrub_cache(exact,1);
            ScrubCacheStats temporalStats{};
            pass=pass && capture(6,temporary) &&
                cv_composite_scrub_cache_stats(exact,&temporalStats)==0 &&
                temporalStats.residentBytes==0;
            // Existing strict-clock video can cache nonconsecutive frames,
            // without requiring the decoder to remain at the cached PTS.
            p.ordered[0].value={};
            p.advancedColour.w=0;
            const auto exactCapture=[&](int frame,std::vector<unsigned char>& pixels) {
                double time=frame/30.0;
                int active=0;
                return cv_composite_render(exact,&time,&p,0,&active)==0 && active==1 &&
                    cv_composite_capture(exact,0,pixels.data(),static_cast<int>(pixels.size()))==0;
            };
            ScrubCacheStats videoBefore{},videoAfter{};
            pass=pass && exactCapture(2,warm) && exactCapture(8,temporary) &&
                cv_composite_scrub_cache_stats(exact,&videoBefore)==0 &&
                exactCapture(2,cold) && warm==cold &&
                cv_composite_scrub_cache_stats(exact,&videoAfter)==0;
            if(required || (videoBefore.writes>=2 && videoBefore.residentBytes))
                pass=pass && videoBefore.writes>=2 && videoBefore.residentBytes && videoAfter.finalHits>videoBefore.finalHits;
            // A miss after a cached seek must still be decoded at its own
            // exact source PTS, not the decoder's previous cursor.
            pass=pass && exactCapture(5,warm) &&
                cv_composite_trim_paused(exact,&evictions)==0 &&
                exactCapture(5,cold) && warm==cold;
            // Ordinary footage uses the same viewer selection rule in a
            // canonical seek, not the strict export admission path.
            p.additional.w=0;
            pass=pass && cv_composite_trim_paused(exact,&evictions)==0 &&
                exactCapture(4,warm) && exactCapture(9,temporary) &&
                cv_composite_scrub_cache_stats(exact,&videoBefore)==0 &&
                exactCapture(4,cold) && warm==cold &&
                cv_composite_scrub_cache_stats(exact,&videoAfter)==0;
            if(required || videoBefore.residentBytes)
                pass=pass && videoAfter.finalHits>videoBefore.finalHits;
            cv_composite_disable_optional_caches(exact,1);
            pass=pass && cv_composite_trim_paused(exact,&evictions)==0 &&
                exactCapture(4,cold) && warm==cold &&
                cv_composite_scrub_cache_stats(exact,&videoAfter)==0 &&
                videoAfter.residentBytes==0;
            cv_composite_disable_optional_caches(exact,0);
            p.additional.w=3;
            const auto flowCapture=[&](int frame,float phase,std::vector<unsigned char>& pixels) {
                p.flowTiming={30,1,phase,0};
                return exactCapture(frame,pixels);
            };
            // Actual decoder -> private frame pair -> flow -> compositor.
            pass=pass && flowCapture(4,.5f,warm) && flowCapture(4,.25f,temporary) &&
                flowCapture(4,.5f,cold) && warm==cold &&
                flowCapture(9,.5f,temporary) && flowCapture(4,.5f,cold) && warm==cold &&
                cv_composite_trim_paused(exact,&evictions)==0 &&
                flowCapture(4,.5f,cold) && warm==cold;
            pass=pass && flowCapture(4,0,warm);
            p.additional.w=2;p.flowTiming={};
            pass=pass && exactCapture(4,cold) && warm==cold;
            p.additional.w=4;p.flowTiming={30,1,0,0};
            pass=pass && exactCapture(4,cold) && warm==cold;
            p.additional.w=5;p.flowTiming={30,1,1,.5f};
            pass=pass && exactCapture(9,warm) && exactCapture(5,temporary) &&
                exactCapture(9,cold) && warm==cold &&
                cv_composite_trim_paused(exact,&evictions)==0 &&
                exactCapture(9,cold) && warm==cold;
            // Prefix and downstream stack are distinct: animate exposure
            // before the shutter, then apply saturation exactly once.
            p.advancedColour.w=1;p.additional.w=5;
            p.flowTiming={30,1,.5f,.5f};p.flowControl={.5f,0,3,0};
            p.flowSamples0={-1.f/30,-7.f/240,-6.f/240,-5.f/240};
            p.flowSamples1={-4.f/240,-3.f/240,-2.f/240,-1.f/240};
            p.ordered[0].value={3,.3f,0,0};p.ordered[1].value={5,.8f,0,0};
            p.flowPrefixSlots[0]=1;
            for(int j=0;j<18;j++)p.flowPrefixValues[j*8].value={3,.1f+.02f*(j%9),0,0};
            pass=pass && exactCapture(9,warm) && exactCapture(5,temporary) && exactCapture(9,cold) && warm==cold &&
                cv_composite_trim_paused(exact,&evictions)==0 && exactCapture(9,cold) && warm==cold;
            for(int j=0;j<18;j++)p.flowPrefixValues[j*8].value={3,.6f,0,0};
            pass=pass && exactCapture(9,temporary) && temporary!=warm;
            p=LayerConstants{};p.transform={0,0,1,0};p.colour={1,0,1,1};
            p.colour2={1,0,0,0};p.transition={0,1,1,0};p.additional.w=2;
            if(pass)std::puts("GPU optical flow decoder pair, phase, seek, trim, shutter, animated prefix and endpoint parity PASSED.");
            cv_composite_close(exact);
            if(pass) {
                // A fixed lower strict-clock source remains reusable when
                // an upper temporal effect reconstructs a new history.
                const wchar_t* paths[]={argv[3],argv[3]};
                void* layered=nullptr;
                pass=cv_composite_open(paths,2,960,540,&layered)==0;
                if(pass) {
                    std::vector<LayerConstants> layers(2,p);
                    for(auto& layer:layers)layer.additional.w=1;
                    layers[1].advancedColour.w=1;
                    layers[1].colour.x=.5f;
                    layers[1].ordered[0].value={28,.8f,1.f/30.f,4};
                    double time[]={2/30.0,6/30.0};
                    const auto render=[&](std::vector<unsigned char>& pixels) {
                        int active=0;
                        return cv_composite_render(layered,time,layers.data(),0,&active)==0 &&
                            active==2 && cv_composite_capture(layered,0,pixels.data(),
                                static_cast<int>(pixels.size()))==0;
                    };
                    PrefixCacheStats before{},after{};
                    pass=render(temporary) && cv_composite_prefix_cache_stats(layered,&before)==0;
                    time[1]=8/30.0;
                    pass=pass && render(warm) &&
                        cv_composite_prefix_cache_stats(layered,&after)==0;
                    if(required || before.residentBytes)
                        pass=pass && before.residentBytes && after.stagesReused>before.stagesReused;
                    pass=pass && cv_composite_trim_paused(layered,&evictions)==0 &&
                        render(cold) && warm==cold;
                }
                if(layered)cv_composite_close(layered);
            }
            if(!pass){std::fputs("Temporal GPU cache/cold/random seek parity failed.\n",stderr);result=51;}
            else std::puts("Temporal GPU exact cache, trim and backward seek parity PASSED.");
        }
    }

    if(result==0) {
        // Independently construct a known image. Check exact corners in BGRA
        // order after GPU readback, twice on the same output slot. Invalid
        // buffer calls must not consume key 1 or deadlock a subsequent capture.
        wchar_t folder[MAX_PATH]{};
        wchar_t stub[MAX_PATH]{};
        if(GetTempPathW(MAX_PATH,folder)==0 ||
            GetTempFileNameW(folder,L"cvp",0,stub)==0) {
            std::fputs("Cannot create temporary parity fixture path.\n",stderr);
            result=23;
        } else {
            DeleteFileW(stub);
            const std::wstring png=std::wstring(stub)+L".png";
            if(!WriteParityPattern(png)) {
                std::fputs("Cannot encode known WIC parity pattern.\n",stderr);
                result=24;
            } else {
                const wchar_t* paths[]={png.c_str()};
                void* known=nullptr;
                if(cv_composite_open(paths,1,960,540,&known)!=0) {
                    std::fwprintf(stderr,L"Cannot open known GPU PNG: %ls\n",
                        cv_composite_error(nullptr));
                    result=25;
                } else {
                    LayerConstants neutral{};
                    neutral.transform={0,0,1,0};
                    neutral.colour={1,0,1,1};
                    neutral.colour2={1,0,0,0};
                    neutral.mask={.5f,.5f,1,1};
                    neutral.transition={0,1,1,0};
                    double sourceTime[]{0};
                    std::vector<unsigned char> bgra(960u*540u*4u);
                    for(int repeat=0;repeat<2;repeat++) {
                        int active=0;
                        if(cv_composite_render(known,sourceTime,&neutral,0,&active)!=0 ||
                            active!=1) {
                            std::fwprintf(stderr,L"Known PNG GPU render failed: %ls\n",
                                cv_composite_error(known));
                            result=26;
                            break;
                        }
                        if(repeat==0 &&
                            cv_composite_capture(known,0,bgra.data(),
                                static_cast<int>(bgra.size())-1)==0) {
                            std::fputs("Undersized GPU readback was accepted.\n",stderr);
                            result=27;
                            break;
                        }
                        std::fill(bgra.begin(),bgra.end(),0);
                        if(cv_composite_capture(known,0,bgra.data(),
                                static_cast<int>(bgra.size()))!=0 ||
                            !PatternPixelsMatch(bgra)) {
                            std::fwprintf(stderr,L"Native BGRA pixels wrong at repeat %d: %ls\n",
                                repeat,cv_composite_error(known));
                            result=28;
                            break;
                        }
                    }
                    if(result==0) {
                        // Ordered effects must be applied to the preceding
                        // raster, not all sampled from the original image.
                        // Test diffusion + vignette in both orders, repeat
                        // after pause trim, then restore the neutral path.
                        LayerConstants ordered=neutral;
                        ordered.advancedColour.w=1;
                        ordered.ordered[0].value={10,.8f,.5f,.5f};
                        ordered.ordered[1].value={17,.9f,8,0};
                        std::vector<unsigned char> forward(bgra.size()), reverse(bgra.size()), again(bgra.size());
                        const auto capture=[&](const LayerConstants& params,std::vector<unsigned char>& pixels) {
                            int active=0;
                            return cv_composite_render(known,sourceTime,&params,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        bool pass=capture(ordered,forward);
                        std::swap(ordered.ordered[0],ordered.ordered[1]);
                        pass=pass && capture(ordered,reverse) && forward!=reverse;
                        uint64_t evictions=0;
                        pass=pass && cv_composite_trim_paused(known,&evictions)==0 &&
                            evictions>=3 && capture(ordered,again) && again==reverse &&
                            capture(neutral,bgra) && PatternPixelsMatch(bgra);
                        if(!pass) {
                            std::fputs("Ordered GPU effects, texture trim or neutral restoration failed.\n",stderr);
                            result=48;
                        } else std::puts("Ordered GPU effects: non-commuting passes, trim/rebuild and neutral restoration PASSED.");
                    }
                    if(result==0) {
                        // Check the real shader kernels, not merely opcode
                        // admission, on the deterministic quadrant PNG.
                        const Float4 cases[]={
                            {19,12,1,0},{20,12,1,48},{21,.3f,0,0},
                            {22,2,0,0},{23,63,0,0},{24,1,0,0},
                            {25,.65f,.5f,.2f},{26,.5f,0,0},{27,1,0,0}
                        };
                        std::vector<unsigned char> clean(bgra.size()), filtered(bgra.size()), repeat(bgra.size());
                        const auto capture=[&](const LayerConstants& p,std::vector<unsigned char>& pixels) {
                            int active=0;
                            return cv_composite_render(known,sourceTime,&p,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        bool pass=capture(neutral,clean);
                        for(auto fx:cases) {
                            LayerConstants p=neutral;
                            p.advancedColour.w=1;
                            p.ordered[0].value=fx;
                            if(fx.x==27) p.ordered[0].first={-.5f,1,1,1};
                            pass=pass && capture(p,filtered) && capture(p,repeat) && filtered==repeat;
                            // Median and adaptive sharpen may be neutral on
                            // uniform quadrants, so don't assert changed pixels there.
                            if(fx.x!=22 && fx.x!=26) pass=pass && filtered!=clean;
                            if(pass && (fx.x==19 || fx.x==20)) {
                                const uint32_t phase=static_cast<uint32_t>(fx.w)%65521u;
                                for(unsigned y=0;y<540 && pass;y+=17)for(unsigned x=0;x<960;x+=19) {
                                    uint32_t h=(x*257u+y*911u+phase*3571u)%65521u;
                                    h=(h*h+12345u)%65521u;h=(h*25173u+13849u)%65521u;
                                    const float delta=fx.y*.01f*255*(2.f*h/65521.f-1.f);
                                    size_t index=(size_t(y)*960+x)*4;
                                    for(int channel=0;channel<3;channel++) {
                                        int expected=static_cast<int>(std::round(std::clamp(clean[index+channel]+delta,0.f,255.f)));
                                        if(std::abs(int(filtered[index+channel])-expected)>2)pass=false;
                                    }
                                    if(filtered[index+3]!=clean[index+3])pass=false;
                                }
                            }
                            if(fx.x==20) {
                                p.ordered[0].value.w+=1;
                                pass=pass && capture(p,repeat) && filtered!=repeat;
                                p.ordered[0].value.w-=1;
                                pass=pass && capture(p,repeat) && filtered==repeat;
                            }
                        }
                        if(!pass) {
                            std::fputs("Expanded GPU raster kernel or deterministic grain smoke failed.\n",stderr);
                            result=49;
                        }
                    }
                    if(result==0) {
                        LayerConstants p=neutral;
                        p.advancedColour.w=1;
                        p.ordered[31]={{10,.7f,.5f,.5f},{.7f,.7f,.2f,.8f},{.5f,.5f,0,0},{1,0,0,0}};
                        std::vector<unsigned char> lo(bgra.size()),hi(bgra.size()),mid(bgra.size());
                        const auto capture=[&](float centre,std::vector<unsigned char>& pixels) {
                            p.ordered[31].value.z=centre;
                            int active=0;
                            return cv_composite_render(known,sourceTime,&p,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        bool pass=capture(.2f,lo) && capture(.8f,hi) && capture(.5f,mid) && lo!=hi;
                        if(pass)for(size_t i=0;i<mid.size();i++)
                            if(std::abs(int(mid[i])-(int(lo[i])+int(hi[i]))*.5)>2) {pass=false;break;}
                        if(!pass){std::fputs("GPU endpoint animation blend failed.\n",stderr);result=50;}
                    }
                    if(result==0) {
                        // HSL qualifier opcode: wrapped red -> green, then
                        // green -> blue. Unselected quadrants and alpha stay
                        // unchanged. Editing the descriptor must invalidate
                        // a previously cached ordered effect result.
                        LayerConstants p=neutral;
                        p.advancedColour.w=1;
                        p.ordered[0]={{32,0,350,20},{0,.2f,1,.05f},{0,1,120,1},{}};
                        std::vector<unsigned char> filtered(bgra.size()), again(bgra.size());
                        const auto capture=[&](std::vector<unsigned char>& pixels) {
                            int active=0;
                            return cv_composite_render(known,sourceTime,&p,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        const auto pixel=[&](const std::vector<unsigned char>& pixels,int x,int y,int b,int g,int r) {
                            const size_t i=(size_t(y)*960+x)*4;
                            return std::abs(int(pixels[i])-b)<=4 && std::abs(int(pixels[i+1])-g)<=4 &&
                                std::abs(int(pixels[i+2])-r)<=4 && pixels[i+3]==255;
                        };
                        bool pass=capture(filtered) && pixel(filtered,240,135,0,255,0) &&
                            pixel(filtered,720,135,0,255,0) && pixel(filtered,240,405,255,0,0) &&
                            pixel(filtered,720,405,0,255,255);
                        p.ordered[1]={{32,0,120,20},{0,.2f,1,.05f},{0,1,120,1},{}};
                        pass=pass && capture(again) && pixel(again,240,135,255,0,0) &&
                            pixel(again,720,135,255,0,0) && pixel(again,720,405,0,255,255);
                        p.ordered[1]={};
                        pass=pass && capture(again) && again==filtered;
                        // Sub-8-bit threshold regression: first pass lifts red
                        // lightness from .5 to .501. The second qualifier
                        // selects lightness > .5005, which an 8-bit-only
                        // intermediate can round to the wrong side.
                        p.ordered[0]={{32,.001f,0,20},{0,.2f,1,0},{0,1,0,1},{}};
                        p.ordered[1]={{32,0,0,20},{0,.2f,1,0},{.5005f,1,120,1},{}};
                        pass=pass && capture(again) && pixel(again,240,135,0,255,0);
                        // Exercise all four fused descriptor positions.
                        p.ordered[2]={{32,0,120,20},{0,.2f,1,0},{0,1,120,1},{}};
                        p.ordered[3]={{32,0,240,20},{0,.2f,1,0},{0,1,120,1},{}};
                        pass=pass && capture(again) && pixel(again,240,135,0,0,255);
                        if(!pass) {std::fputs("Native HSL qualifier isolation/order/cache smoke failed.\n",stderr);result=51;}
                        else std::puts("Native HSL qualifier isolation/order/cache smoke PASSED.");
                    }
                    if(result==0) {
                        // The exact same native GPU pixel shader must support
                        // display-only false colour and zebras without an
                        // ABI change or another render target. Clean-mode
                        // pattern parity was checked immediately above.
                        neutral.additional={2,.90f,0,0}; // false colour
                        int active=0;
                        if(cv_composite_render(known,sourceTime,&neutral,0,&active)!=0 ||
                            cv_composite_capture(known,0,bgra.data(),
                                static_cast<int>(bgra.size()))!=0) {
                            std::fputs("GPU false-colour monitor render failed.\n",stderr);
                            result=29;
                        } else {
                            // Known solid red quarter becomes cyan, as red's
                            // Rec709 display luma falls in the 20-40% band.
                            const size_t red=(135u*960u+240u)*4u;
                            if(bgra[red+0]<160 || bgra[red+2]>100) {
                                std::fputs("GPU monitor false colour was not applied.\n",stderr);
                                result=30;
                            }
                        }
                        if(result==0) {
                            neutral.additional={1,.90f,0,0}; // zebra
                            if(cv_composite_render(known,sourceTime,&neutral,0,&active)!=0 ||
                                cv_composite_capture(known,0,bgra.data(),
                                    static_cast<int>(bgra.size()))!=0) {
                                std::fputs("GPU zebra monitor render failed.\n",stderr);
                                result=31;
                            } else {
                                // Yellow source patch has luma ~.928 and the
                                // chosen coordinate hits an amber zebra stripe.
                                const size_t yellow=(465u*960u+846u)*4u;
                                if(bgra[yellow+1]>240) {
                                    std::fputs("GPU zebra hatch did not mark bright patch.\n",stderr);
                                    result=32;
                                }
                            }
                        }
                    }
                    if(result==0) {
                        const double gap[]={-1};
                        neutral.additional={2,.90f,0,0};
                        int active=-1;
                        if(cv_composite_render(known,gap,&neutral,0,&active)!=0 ||
                            active!=0 || cv_composite_capture(known,0,bgra.data(),
                                static_cast<int>(bgra.size()))!=0 ||
                            bgra[0]<110 || bgra[0]>125 || bgra[1]>20 ||
                            bgra[2]<65 || bgra[2]>80) {
                            std::fputs("GPU gap false-colour band incorrect.\n",stderr);
                            result=33;
                        }
                        neutral.additional={};
                        if(result==0 && (cv_composite_render(known,sourceTime,&neutral,0,&active)!=0 ||
                            cv_composite_capture(known,0,bgra.data(),static_cast<int>(bgra.size()))!=0 ||
                            !PatternPixelsMatch(bgra))) {
                            std::fputs("GPU clean mode did not restore parity.\n",stderr);
                            result=34;
                        }
                    }
                    if(result==0) {
                        // Known PNG and a hard polygon: exercise cache hit,
                        // unrelated colour edit, geometry invalidation, and
                        // the same worker's pause-memory trim.
                        MaskCacheStats before{},first{},repeat{},changed{},trimmed{};
                        cv_composite_mask_cache_stats(known,&before);
                        LayerConstants masked=neutral;
                        masked.additional={};
                        masked.operation.z=1;
                        masked.maskBank[0]={3,0,0,4};
                        masked.maskBank[4]={.19f,.19f,.81f,.81f};
                        masked.maskBank[8]={.2f,.2f,0,0};
                        masked.maskBank[9]={.8f,.2f,0,0};
                        masked.maskBank[10]={.8f,.8f,0,0};
                        masked.maskBank[11]={.2f,.8f,0,0};
                        auto render=[&](std::vector<unsigned char>& pixels) {
                            int active=0;
                            return cv_composite_render(known,sourceTime,&masked,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        std::vector<unsigned char> cached(bgra.size()),modified(bgra.size());
                        if(before.geometryBytes!=0 || !render(bgra) ||
                            cv_composite_mask_cache_stats(known,&first)!=0 ||
                            !render(cached) || bgra!=cached ||
                            cv_composite_mask_cache_stats(known,&repeat)!=0) {
                            std::fputs("GPU mask raster repeat/geometry upload regression.\n",stderr);
                            result=36;
                        } else if(first.misses>before.misses &&
                            (repeat.hits!=first.hits+1 || repeat.geometryBytes!=first.geometryBytes)) {
                            std::fputs("GPU mask cache did not reuse identical geometry.\n",stderr);
                            result=37;
                        }
                        if(result==0) {
                            masked.colour.y=.15f;
                            if(!render(modified) || cv_composite_mask_cache_stats(known,&changed)!=0 ||
                                (repeat.misses>before.misses && changed.hits!=repeat.hits+1))result=38;
                            masked.colour.y=0;
                            masked.maskBank[0].w=-4;
                            if(result==0 && (!render(modified) || modified==cached ||
                                cv_composite_mask_cache_stats(known,&changed)!=0 ||
                                (repeat.misses>before.misses && changed.misses<=repeat.misses)))result=39;
                            uint64_t evictions=0;
                            if(result==0 && (cv_composite_trim_paused(known,&evictions)!=0 ||
                                cv_composite_mask_cache_stats(known,&trimmed)!=0 ||
                                trimmed.rasterBytes!=0 || !render(modified)))result=40;
                        }
                    }
                    if(result==0) {
                        // Same source PTS and constants, different dense payloads.
                        // The second render must not reuse the first alpha.
                        LayerConstants dense=neutral;
                        dense.additional={};dense.operation.z=1;
                        dense.maskBank[0]={4,0,0,1};dense.maskBank[8]={0,0,0,0};
                        std::vector<uint16_t> alpha(320*320,0);
                        std::vector<unsigned char> black(bgra.size()),visible(bgra.size()),half(bgra.size());
                        auto renderDense=[&](std::vector<unsigned char>& pixels) {
                            int active=0;
                            return cv_composite_render_dense(known,sourceTime,&dense,1,alpha.data(),
                                1,static_cast<int>(alpha.size()),0,&active)==0 && active==1 &&
                                cv_composite_capture(known,0,pixels.data(),static_cast<int>(pixels.size()))==0;
                        };
                        bool pass=renderDense(black);
                        std::fill(alpha.begin(),alpha.end(),65535);
                        pass=pass && renderDense(visible) && visible!=black;
                        std::fill(alpha.begin(),alpha.end(),32768);
                        pass=pass && renderDense(half) && half!=black && half!=visible;
                        std::fill(alpha.begin(),alpha.end(),65535);
                        dense.maskBank[0].w=-1;
                        pass=pass && renderDense(bgra) && bgra==black;
                        if(!pass) {std::fputs("Dense alpha upload/cache/inversion regression.\n",stderr);result=44;}
                    }
                    if(result==0) {
                        LayerConstants rings=neutral;
                        rings.additional={};
                        rings.operation.z=1;
                        rings.maskBank[0]={3,0,0,12};
                        rings.maskBank[4]={.05f,.1f,.95f,.9f};
                        const Float4 points[]={
                            {.05f,.1f,0,2},{.55f,.1f,0,3},{.55f,.9f,0,4},{.05f,.9f,0,1},
                            {.2f,.3f,0,6},{.4f,.3f,0,7},{.4f,.7f,0,8},{.2f,.7f,0,5},
                            {.7f,.3f,0,10},{.95f,.3f,0,11},{.95f,.7f,0,12},{.7f,.7f,0,9}};
                        std::copy(std::begin(points),std::end(points),rings.maskBank+8);
                        int active=0;
                        auto lit=[&](unsigned x,unsigned y) {
                            auto i=(y*960u+x)*4u;
                            return bgra[i]+bgra[i+1]+bgra[i+2]>50;
                        };
                        if(cv_composite_render(known,sourceTime,&rings,0,&active)!=0 ||
                            cv_composite_capture(known,0,bgra.data(),static_cast<int>(bgra.size()))!=0 ||
                            !lit(120,270) || lit(288,270) || !lit(800,270) || lit(600,270)) {
                            std::fputs("Compound GPU contour filled a hole or lost a region.\n",stderr);
                            result=41;
                        }
                    }
                    if(result==0) {
                        // Inverse projective path: exercise perspective,
                        // source sampling, transparent outside, repeated
                        // animated updates and seek back to identical pixels.
                        LayerConstants pin=neutral;
                        pin.additional={};
                        pin.operation={0,-1,0,0};
                        auto renderPin=[&](float g,std::vector<unsigned char>& pixels) {
                            pin.polygon[0]={2,0,-.5f,0};
                            pin.polygon[1]={2,-.5f,g,0};
                            int active=0;
                            return cv_composite_render(known,sourceTime,&pin,0,&active)==0 &&
                                active==1 && cv_composite_capture(known,0,pixels.data(),
                                    static_cast<int>(pixels.size()))==0;
                        };
                        auto pixel=[&](int x,int y,int b,int g,int r) {
                            auto i=(static_cast<size_t>(y)*960+x)*4;
                            return std::abs(static_cast<int>(bgra[i])-b)<=4 &&
                                std::abs(static_cast<int>(bgra[i+1])-g)<=4 &&
                                std::abs(static_cast<int>(bgra[i+2])-r)<=4;
                        };
                        if(!renderPin(0,bgra) || !pixel(360,202,0,0,255) ||
                            !pixel(600,202,0,255,0) || !pixel(360,337,255,0,0) ||
                            !pixel(600,337,0,255,255) || !pixel(40,40,0,0,0))result=42;
                        auto originalPin=bgra;
                        for(int frame=0;result==0 && frame<32;++frame)
                            if(!renderPin(.25f*frame/31,bgra))result=43;
                        if(result==0 && (!renderPin(0,bgra) || originalPin!=bgra))result=44;
                    }
                    cv_composite_close(known);
                }
            }
            if(result==0) {
                const auto replacement=png+L".replacement.png";
                if(!WriteParityPattern(replacement,true) ||
                    !TestIncrementalGraph(png.c_str(),replacement.c_str(),required) ||
                    !TestIdentityChange(png.c_str(),replacement.c_str(),required)) {
                    std::fputs("Incremental GPU graph parity/invalidation regression failed.\n",stderr);
                    result=36;
                }
                DeleteFileW(replacement.c_str());
            }
            DeleteFileW(png.c_str());
        }
    }
    if(result==0) {
        // GPU adjustment stage has NO FFmpeg decoder and MUST operate on
        // the accumulated HLSL composition. Polygon and effect uniform
        // payloads are exercised without allocating additional surfaces.
        const wchar_t* advancedPaths[]={argv[1],L""};
        void* advanced=nullptr;
        if(cv_composite_open(advancedPaths,2,960,540,&advanced)!=0) {
            std::fwprintf(stderr,L"Adjustment-stage GPU startup failed: %ls\n",
                cv_composite_error(nullptr));
            result=12;
        } else {
            LayerConstants params[2]{};
            for(auto& p:params) {
                p.transform={0,0,1,0};
                p.colour={1,0,1,1};
                p.colour2={1,0,0,0};
                p.mask={.5f,.5f,1,1};
                p.transition={0,1,1,.015f};
                p.maskControl={.02f,0,0,0};
            }
            params[1].operation={1,4,0,0}; // source-free adjustment, 4 vertices
            params[1].colour={.6f,.3f,1.1f,.9f};
            params[1].colour2.z=3; // polygon mask
            params[1].polygon[0]={.2f,.2f,.8f,.2f};
            params[1].polygon[1]={.8f,.8f,.2f,.8f};
            // Native bank: four-edge polygon, subtract a rectangle, and
            // independently limit the filtered adjustment to an ellipse.
            params[1].operation.z=3;
            params[1].maskBank[0]={3,0,0,4};
            params[1].maskBank[1]={1,1,0,1};
            params[1].maskBank[2]={2,0,1,1};
            params[1].maskBank[8]={.2f,.2f,.01f,0};
            params[1].maskBank[9]={.8f,.2f,.05f,0};
            params[1].maskBank[10]={.8f,.8f,.02f,0};
            params[1].maskBank[11]={.2f,.8f,0,0};
            params[1].maskBank[4]={.15f,.15f,.85f,.85f};
            params[1].maskBank[5]={.5f,.5f,.15f,.15f};
            params[1].maskBank[6]={.5f,.5f,.8f,.8f};
            params[1].maskBank[136]={0,0,.01f,0};
            params[1].maskBank[264]={0,0,.02f,0};
            // Opening/closing shutter samples for the subtracting rectangle.
            params[1].maskBank[521]={1,1,0,1};
            params[1].maskBank[1041]={1,1,0,1};
            params[1].maskBank[525]={.47f,.5f,.15f,.15f};
            params[1].maskBank[1045]={.53f,.5f,.15f,.15f};
            params[1].maskBank[656]={0,0,.01f,0};
            params[1].maskBank[1176]={0,0,.01f,0};
            for(int sample=3;sample<7;sample++) {
                int offset=sample*520;
                params[1].maskBank[offset+1]={1,1,0,1};
                params[1].maskBank[offset+5]={.5f+(sample%2?-1:1)*.01f,.5f,.15f,.15f};
                params[1].maskBank[offset+136]={0,0,.01f,0};
            }
            params[1].effects[0]={1,.75f,0,0}; // greyscale
            params[1].effects[1]={2,.25f,0,0}; // sepia
            double timeline[2]{.2,0};
            int stages=0;
            if(cv_composite_render(advanced,timeline,params,0,&stages)!=0 ||
                stages!=2) {
                std::fwprintf(stderr,L"Advanced polygon/adjustment shader failed: %ls\n",
                    cv_composite_error(advanced));
                result=13;
            } else {
                ComPtr<ID3D11Device> consumer;
                ComPtr<ID3D11DeviceContext> ctx;
                D3D_FEATURE_LEVEL level{};
                if(FAILED(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,
                    nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,
                    D3D11_SDK_VERSION,&consumer,&level,&ctx))) result=14;
                else {
                    ComPtr<ID3D11Texture2D> image;
                    auto share=cv_composite_shared_handle(advanced,0);
                    if(FAILED(consumer->OpenSharedResource(share,
                        __uuidof(ID3D11Texture2D),
                        reinterpret_cast<void**>(image.GetAddressOf()))))
                        result=15;
                    else {
                        ComPtr<IDXGIKeyedMutex> keyed;
                        if(FAILED(image.As(&keyed)) ||
                            keyed->AcquireSync(1,1000)!=S_OK ||
                            FAILED(keyed->ReleaseSync(0)))
                            result=16;
                    }
                }
            }
            cv_composite_close(advanced);
        }
    }
    if(result==0 && !TestDecoderPool(argv[1])) {
        std::fputs("Cross-compositor decoder pool regression failed.\n",stderr);
        result=35;
    }
    if(result==0) std::puts("Phase 5 GPU compositor shaders and fixed output pool PASSED.");
    return result;
}
