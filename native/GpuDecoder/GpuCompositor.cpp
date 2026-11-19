// Phase 4 native Direct3D11 GPU compositor. This builds into the Phase 3
// CrypticVideo.GpuDecode.dll and consumes its persistent libavcodec
// D3D11VA decoder instances. All pixels remain on the GPU.
//
// The stream operations are planned by RenderExecutionGraph (C#).
// This native module only receives a bounded, explicitly validated set of
// SDR video sources and per-frame typed shader parameters.
//
// GPU ownership:
// - Each decoder creates one keyed-mutex shared BGRA texture used by this
//   compositor, not Avalonia. It releases key 1 after NV12/P010 conversion.
// - This compositor acquires key 1 and holds source textures until a GPU
//   event fence confirms ALL HLSL passes completed, then releases key 0.
// - The final 3-slot output pool is keyed 0->1 to Avalonia, and Avalonia
//   releases key 0 only after the drawing-surface present completes.
// There is no readback or unbounded intermediate texture allocation.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>
using Microsoft::WRL::ComPtr;

extern "C" {
int __cdecl cv_gpu_open(const wchar_t*, int, int, void**) noexcept;
int __cdecl cv_gpu_decode(void*, double, int, double*, int*) noexcept;
void* __cdecl cv_gpu_shared_handle(void*, int) noexcept;
const wchar_t* __cdecl cv_gpu_error(void*) noexcept;
void __cdecl cv_gpu_close(void*) noexcept;
}
namespace {
thread_local std::wstring gOpenFailure;
constexpr int kPoolSize = 3;
constexpr int kMaxSources = 4;
constexpr DWORD kGpuTimeoutMs = 250;

void Check(HRESULT hr, const char* text) {
    if (FAILED(hr)) throw std::runtime_error(
        std::string(text) + " (D3D11 error " + std::to_string(
            static_cast<unsigned int>(hr)) + ")");
}
struct Float4 { float x, y, z, w; };
struct alignas(16) LayerConstants {
    Float4 transform;   // offsetX/offsetY (normalized), zoom, radians
    Float4 colour;      // opacity, exposure, contrast, saturation
    Float4 colour2;     // gamma, blend mode, mask shape, inverted
    Float4 mask;        // centerX, centerY, width, height (source UV)
    Float4 transition;  // kind, fadeIn progression, fadeOut progression, wipe softness
    Float4 maskControl; // mask feather, reserved, reserved, reserved
};
static_assert(sizeof(LayerConstants) == 96, "Native layer parameter ABI changed");

constexpr char kShader[] = R"HLSL(
Texture2D BaseImage : register(t0);
Texture2D LayerImage : register(t1);
SamplerState LinearSampler : register(s0);
cbuffer Params : register(b0) {
    float4 Transform;   // translate UV, zoom, angle
    float4 Grade;       // opacity, exposure, contrast, saturation
    float4 Grade2;      // gamma, blend enum, mask enum, inversion
    float4 Mask;        // center.xy, size.xy in source coordinates
    float4 Transition;  // kind, in, out, wipe softness
    float4 MaskControl; // mask feather, reserved
};
struct VSOut { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vertex : SV_VertexID) {
    float2 pos = vertex == 0 ? float2(-1,-1)
        : vertex == 1 ? float2(-1,3) : float2(3,-1);
    VSOut result;
    result.position = float4(pos,0,1);
    result.uv = float2((pos.x+1)*.5,(1-pos.y)*.5);
    return result;
}
float3 Blend(float3 below, float3 layer, int mode) {
    if (mode == 1) return below * layer; // multiply
    if (mode == 2) return 1-(1-below)*(1-layer); // screen
    if (mode == 3) return lerp(2*below*layer,
        1-2*(1-below)*(1-layer), step(.5,below)); // overlay
    if (mode == 4) { // soft light (Adobe-style approximation)
        float3 dark = below-(1-2*layer)*below*(1-below);
        float3 bright = below+(2*layer-1)*(sqrt(max(0,below))-below);
        return lerp(dark, bright, step(.5,layer));
    }
    if (mode == 5) return lerp(2*below*layer,
        1-2*(1-below)*(1-layer), step(.5,layer)); // hard light
    if (mode == 6) return saturate(below+layer); // add
    if (mode == 7) return saturate(below-layer); // subtract
    if (mode == 8) return abs(below-layer); // difference
    if (mode == 9) return max(below,layer); // lighten
    if (mode == 10) return min(below,layer); // darken
    return layer; // normal
}
float MaskCoverage(float2 uv) {
    int kind = (int)Grade2.z;
    if (kind == 0) return 1.0;
    float2 halfSize = max(Mask.zw*.5, .0001);
    float2 v = uv - Mask.xy;
    float feather = max(MaskControl.x, .00001);
    // Ellipse distance normalized to its own axes; rectangle distance
    // normalized to source UV. Feather blends instead of hard cutting.
    float d = kind == 2
        ? (length(v/halfSize)-1)*min(halfSize.x,halfSize.y)
        : max(abs(v.x)-halfSize.x, abs(v.y)-halfSize.y);
    float coverage = 1-smoothstep(-feather, feather, d);
    return Grade2.w > .5 ? 1-coverage : coverage;
}
float Reveal(float coordinate, float progress, float feather) {
    if (progress <= 0.0) return 0.0;
    if (progress >= 1.0) return 1.0;
    return smoothstep(coordinate-max(.0001,feather)*.5,
        coordinate+max(.0001,feather)*.5, progress);
}
float TransitionCoverage(float2 uv) {
    int kind = (int)Transition.x;
    float incoming = saturate(Transition.y);
    float outgoing = saturate(Transition.z);
    if (kind == 0) return 1.0;
    if (kind == 1) return incoming * outgoing; // dissolve
    float axis = uv.x;
    if (kind == 3) axis = 1-uv.x;
    if (kind == 4) axis = uv.y;
    if (kind == 5) axis = 1-uv.y;
    if (kind == 6) axis = (uv.x+uv.y)*.5;
    if (kind == 7) axis = 1-(uv.x+uv.y)*.5;
    return Reveal(axis,incoming,Transition.w) *
        Reveal(axis,outgoing,Transition.w);
}
float4 PSMain(VSOut i) : SV_TARGET {
    float2 uv = i.uv;
    float3 under = BaseImage.Sample(LinearSampler,uv).rgb;
    float2 offset = uv-.5-Transform.xy;
    float s = sin(Transform.w), c = cos(Transform.w);
    float2 sourceUV = float2(c*offset.x+s*offset.y,
        -s*offset.x+c*offset.y)/max(.0001, Transform.z)+.5;
    if (any(sourceUV < 0) || any(sourceUV > 1))
        return float4(under,1);
    float3 over = LayerImage.Sample(LinearSampler,sourceUV).rgb;
    over *= exp2(Grade.y);
    over = (over-.5)*Grade.z+.5;
    float luma = dot(over,float3(.2126,.7152,.0722));
    over = lerp(float3(luma,luma,luma),over,Grade.w);
    over = pow(saturate(over), 1.0/max(.01,Grade2.x));
    float alpha = saturate(Grade.x) *
        MaskCoverage(sourceUV) * TransitionCoverage(uv);
    float3 blended = Blend(under, saturate(over), (int)Grade2.y);
    return float4(saturate(lerp(under,blended,alpha)),1);
}
)HLSL";

struct Source {
    void* decoder{};
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11ShaderResourceView> view;
    ComPtr<IDXGIKeyedMutex> mutex;
    bool acquired{};

    ~Source() {
        // Never destroy a native decoder while source key is held.
        if (acquired && mutex) mutex->ReleaseSync(0);
        view.Reset();
        mutex.Reset();
        texture.Reset();
        if (decoder) cv_gpu_close(decoder);
    }
    Source(const Source&) = delete;
    Source& operator=(const Source&) = delete;
    Source() = default;
};
struct RenderTexture {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11ShaderResourceView> view;
};
struct FinalTexture : RenderTexture {
    ComPtr<IDXGIKeyedMutex> mutex;
    HANDLE handle{}; // borrowed DXGI shared handle
};

class Compositor {
    int _width{},_height{};
    ComPtr<ID3D11Device> _device;
    ComPtr<ID3D11DeviceContext> _context;
    ComPtr<ID3D11VertexShader> _vs;
    ComPtr<ID3D11PixelShader> _ps;
    ComPtr<ID3D11SamplerState> _sampler;
    ComPtr<ID3D11Buffer> _constants;
    ComPtr<ID3D11Query> _fence;
    std::vector<std::unique_ptr<Source>> _sources;
    std::array<RenderTexture, 2> _pingpong;
    std::array<FinalTexture, kPoolSize> _outputs;
    std::wstring _lastError;

    void InitTarget(RenderTexture& target, bool shared) {
        D3D11_TEXTURE2D_DESC td{};
        td.Width = static_cast<UINT>(_width);
        td.Height = static_cast<UINT>(_height);
        td.ArraySize = 1;
        td.MipLevels = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.MiscFlags = shared ? D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX : 0;
        Check(_device->CreateTexture2D(&td,nullptr,&target.texture),
            "Cannot allocate bounded GPU render target");
        Check(_device->CreateRenderTargetView(
            target.texture.Get(),nullptr,&target.target),
            "Cannot create native compositor render target");
        Check(_device->CreateShaderResourceView(
            target.texture.Get(),nullptr,&target.view),
            "Cannot create native compositor shader resource");
    }

    void WaitFence() {
        _context->End(_fence.Get());
        _context->Flush();
        const DWORD started=GetTickCount();
        HRESULT state=S_FALSE;
        do {
            state = _context->GetData(_fence.Get(),nullptr,0,
                D3D11_ASYNC_GETDATA_DONOTFLUSH);
            if (state == S_OK) break;
            if (state != S_FALSE)
                Check(state,"D3D11 compositing fence failed");
            if (GetTickCount()-started >= kGpuTimeoutMs)
                throw std::runtime_error("GPU compositor timed out after 250ms");
            Sleep(1);
        } while(true);
        Check(_device->GetDeviceRemovedReason(),
            "D3D11 compositor device removed");
    }
    void ReleaseSources() {
        for(auto& source : _sources) {
            if(source->acquired) {
                source->mutex->ReleaseSync(0);
                source->acquired=false;
            }
        }
    }
    void Draw(const Source& source,const LayerConstants& params,
        const RenderTexture& below,const RenderTexture& output) {
        _context->OMSetRenderTargets(1,output.target.GetAddressOf(),nullptr);
        D3D11_VIEWPORT viewport{};
        viewport.Width=static_cast<float>(_width);
        viewport.Height=static_cast<float>(_height);
        viewport.MinDepth=0;
        viewport.MaxDepth=1;
        _context->RSSetViewports(1,&viewport);
        _context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        _context->VSSetShader(_vs.Get(),nullptr,0);
        _context->PSSetShader(_ps.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,&params,0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        ID3D11ShaderResourceView* resources[]={
            below.view.Get(),source.view.Get()};
        _context->PSSetShaderResources(0,2,resources);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* nulls[]={nullptr,nullptr};
        _context->PSSetShaderResources(0,2,nulls);
        ID3D11RenderTargetView* nullTarget=nullptr;
        _context->OMSetRenderTargets(1,&nullTarget,nullptr);
    }

public:
    explicit Compositor(const wchar_t* const* paths,int count,
        int width,int height):_width(width),_height(height) {
        if(!paths || count<1 || count>kMaxSources ||
            width<2 ||height<2 ||width>1920 ||height>1080 ||
            (width&1)||(height&1))
            throw std::runtime_error("GPU compositor supports 1-4 sources and even <=1920x1080 output.");
        D3D_FEATURE_LEVEL level{};
        D3D_FEATURE_LEVEL requested[]={
            D3D_FEATURE_LEVEL_11_0,D3D_FEATURE_LEVEL_10_1};
        Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,requested,2,D3D11_SDK_VERSION,
            &_device,&level,&_context),
            "Cannot create hardware D3D11 compositing device");
        if(level<D3D_FEATURE_LEVEL_11_0)
            throw std::runtime_error("GPU compositing requires D3D11 feature level 11.");
        // All source decoders must be GPU-shareable with this device. This
        // fails cleanly on multi-adapter laptops if cross-GPU sharing is
        // unavailable; the FFmpeg graph remains the fallback.
        for(int i=0;i<count;i++) {
            if(!paths[i] ||!paths[i][0])
                throw std::runtime_error("Native compositor source path is empty.");
            auto source=std::make_unique<Source>();
            if(cv_gpu_open(paths[i],width,height,&source->decoder)!=0)
                throw std::runtime_error(
                    "Cannot create a persistent D3D11VA decoder for GPU layer.");
            auto shared=cv_gpu_shared_handle(source->decoder,0);
            if(!shared)
                throw std::runtime_error("GPU decoder did not export a shared texture.");
            Check(_device->OpenSharedResource(shared,
                __uuidof(ID3D11Texture2D),
                reinterpret_cast<void**>(source->texture.GetAddressOf())),
                "Decoder and compositor devices cannot share D3D11 textures");
            Check(source->texture.As(&source->mutex),
                "Decoder layer has no keyed mutex");
            Check(_device->CreateShaderResourceView(source->texture.Get(),
                nullptr,&source->view),
                "Decoder shared texture is not shader readable");
            _sources.push_back(std::move(source));
        }

        ComPtr<ID3DBlob> bytecode,errors;
        auto compile=[&](const char* entry,const char* target) {
            bytecode.Reset();
            errors.Reset();
            const HRESULT result=D3DCompile(kShader,std::strlen(kShader),
                "GpuComposite.hlsl",nullptr,nullptr,entry,target,
                D3DCOMPILE_ENABLE_STRICTNESS,0,&bytecode,&errors);
            if(FAILED(result)) {
                std::string reason="HLSL GPU compositing shader compilation failed";
                if(errors) reason+=": "+std::string(
                    static_cast<const char*>(errors->GetBufferPointer()),
                    errors->GetBufferSize());
                throw std::runtime_error(reason);
            }
        };
        compile("VSMain","vs_4_0");
        Check(_device->CreateVertexShader(bytecode->GetBufferPointer(),
            bytecode->GetBufferSize(),nullptr,&_vs),
            "Cannot create HLSL vertex shader");
        compile("PSMain","ps_4_0");
        Check(_device->CreatePixelShader(bytecode->GetBufferPointer(),
            bytecode->GetBufferSize(),nullptr,&_ps),
            "Cannot create HLSL composite shader");
        D3D11_BUFFER_DESC cb{};
        cb.ByteWidth=sizeof(LayerConstants);
        cb.Usage=D3D11_USAGE_DEFAULT;
        cb.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        Check(_device->CreateBuffer(&cb,nullptr,&_constants),
            "Cannot allocate GPU shader constants");
        D3D11_SAMPLER_DESC sampler{};
        sampler.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sampler.AddressU=sampler.AddressV=sampler.AddressW=
            D3D11_TEXTURE_ADDRESS_CLAMP;
        sampler.MaxLOD=D3D11_FLOAT32_MAX;
        Check(_device->CreateSamplerState(&sampler,&_sampler),
            "Cannot create GPU compositor sampler");
        D3D11_QUERY_DESC query{};
        query.Query=D3D11_QUERY_EVENT;
        Check(_device->CreateQuery(&query,&_fence),
            "Cannot allocate GPU compositing fence");
        for(auto& temp:_pingpong) InitTarget(temp,false);
        for(auto& surface:_outputs) {
            InitTarget(surface,true);
            Check(surface.texture.As(&surface.mutex),
                "Cannot create output keyed mutex");
            ComPtr<IDXGIResource> dxgi;
            Check(surface.texture.As(&dxgi),
                "Cannot query output DXGI shared handle");
            Check(dxgi->GetSharedHandle(&surface.handle),
                "Cannot export compositor output texture");
        }
    }

    int Count() const {return static_cast<int>(_sources.size());}
    void* SharedHandle(int slot) const {
        return slot>=0 &&slot<kPoolSize?_outputs[slot].handle:nullptr;
    }
    const wchar_t* Error() const {return _lastError.c_str();}
    void SetError(const std::exception& ex) {
        const std::string text=ex.what();
        const int chars=MultiByteToWideChar(CP_UTF8,0,
            text.c_str(),-1,nullptr,0);
        if(chars>0) {
            std::wstring result(chars,L'\0');
            MultiByteToWideChar(CP_UTF8,0,text.c_str(),-1,
                result.data(),chars);
            if(!result.empty() &&result.back()==L'\0')result.pop_back();
            _lastError=std::move(result);
        } else _lastError=L"D3D11 shader compositing failure";
    }

    // Returns 0 if frame was written, 1 if hardware source/pool is busy.
    int Render(const double* times,const LayerConstants* layers,
        int slot,int* convertedCount) {
        if(!times ||!layers ||slot<0 ||slot>=kPoolSize)
            throw std::runtime_error("Invalid native compositing frame request");
        Check(_device->GetDeviceRemovedReason(),
            "D3D11 compositing GPU device was removed");
        auto& dest=_outputs[slot];
        HRESULT acquire=dest.mutex->AcquireSync(0,40);
        if(acquire==WAIT_TIMEOUT) return 1;
        Check(acquire,"Cannot acquire Avalonia GPU output slot");
        bool outputOwned=true;
        try {
            const FLOAT clear[]={0,0,0,1};
            _context->ClearRenderTargetView(_pingpong[0].target.Get(),clear);
            int current=0;
            int count=0;
            std::array<bool,kMaxSources> active{};
            // PREPARE all inputs before submitting GPU draws. If a decoder
            // is busy we can release every keyed source immediately: no
            // shader has started reading a previous source's memory.
            for(int i=0;i<Count();i++) {
                if(!std::isfinite(times[i]))
                    throw std::runtime_error("Nonfinite source PTS");
                if(times[i]<0)continue;
                double pts{};
                int bits{};
                const int decoded=cv_gpu_decode(_sources[i]->decoder,
                    times[i],0,&pts,&bits);
                if(decoded==1) {
                    ReleaseSources();
                    dest.mutex->ReleaseSync(0);
                    outputOwned=false;
                    return 1;
                }
                if(decoded!=0)
                    throw std::runtime_error(
                        "A video layer could not be decoded by D3D11VA.");
                auto& source=*_sources[i];
                acquire=source.mutex->AcquireSync(1,40);
                if(acquire==WAIT_TIMEOUT)
                    throw std::runtime_error(
                        "GPU layer's keyed texture is locked unexpectedly");
                Check(acquire,"Cannot acquire D3D11VA GPU layer");
                source.acquired=true;
                active[i]=true;
                count++;
            }
            // Composite in the exact bottom-to-top order determined by
            // RenderExecutionGraph. Inputs are held until the GPU fence.
            for(int i=0;i<Count();i++) {
                if(!active[i])continue;
                Draw(*_sources[i],layers[i],
                    _pingpong[current],_pingpong[1-current]);
                current=1-current;
            }
            _context->CopyResource(dest.texture.Get(),
                _pingpong[current].texture.Get());
            WaitFence();
            ReleaseSources(); // protects D3D11VA source array slices
            Check(dest.mutex->ReleaseSync(1),
                "Cannot release composed output to Avalonia");
            outputOwned=false;
            if(convertedCount)*convertedCount=count;
            return 0;
        }
        catch(...) {
            // One shader may have already been submitted when a later draw
            // fails. Keep decoder input slices leased until a bounded GPU
            // fence or a device-removal failure. The caller disposes this
            // compositor and activates FFmpeg on any error.
            try {WaitFence();} catch(...) {}
            ReleaseSources();
            if(outputOwned)dest.mutex->ReleaseSync(0);
            throw;
        }
    }
};
} // namespace

extern "C" {
__declspec(dllexport) unsigned int __cdecl cv_composite_abi() noexcept {
    return 4;
}
__declspec(dllexport) int __cdecl cv_composite_open(
    const wchar_t* const* paths,int count,int width,int height,
    void** result) noexcept {
    if(!result) return -1;
    *result=nullptr;
    try {
        auto context=std::make_unique<Compositor>(paths,count,width,height);
        *result=context.release();
        gOpenFailure.clear();
        return 0;
    } catch(const std::exception& ex) {
        const auto message=ex.what();
        const int chars=MultiByteToWideChar(CP_UTF8,0,message,-1,nullptr,0);
        if(chars>0) {
            gOpenFailure.resize(chars);
            MultiByteToWideChar(CP_UTF8,0,message,-1,
                gOpenFailure.data(),chars);
            if(!gOpenFailure.empty()&&gOpenFailure.back()==L' ')
                gOpenFailure.pop_back();
        } else gOpenFailure=L"Native GPU compositor initialization failed.";
        return -1;
    } catch(...) {
        gOpenFailure=L"Unexpected GPU compositor initialization failure.";
        return -1;
    }
}
__declspec(dllexport) int __cdecl cv_composite_render(
    void* handle,const double* times,const LayerConstants* params,
    int slot,int* activeLayers) noexcept {
    if(!handle)return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {return compositor->Render(times,params,slot,activeLayers);}
    catch(const std::exception& ex) {
        compositor->SetError(ex);
        return -1;
    } catch(...) {return -1;}
}
__declspec(dllexport) const wchar_t* __cdecl cv_composite_error(
    void* handle) noexcept {
    return handle
        ?reinterpret_cast<Compositor*>(handle)->Error()
        :gOpenFailure.c_str();
}
__declspec(dllexport) void* __cdecl cv_composite_shared_handle(
    void* handle,int slot) noexcept {
    return handle
        ?reinterpret_cast<Compositor*>(handle)->SharedHandle(slot):nullptr;
}
__declspec(dllexport) int __cdecl cv_composite_surface_count(
    void* handle) noexcept {
    return handle?kPoolSize:0;
}
__declspec(dllexport) void __cdecl cv_composite_close(void* handle) noexcept {
    delete reinterpret_cast<Compositor*>(handle);
}
}
