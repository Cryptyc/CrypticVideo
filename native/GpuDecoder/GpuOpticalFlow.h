#pragma once
#include <d3d11.h>
#include <wrl/client.h>
#include <chrono>

// GPU-only SDR/PQ/HLG motion analysis. One instance per immediate context/raster;
// callers own synchronization, source texture lifetime and budget admission.
// Source texture contents must not change until queued synthesis completes.
// Compute slots are cleared, not restored; unbind inputs/outputs from other
// stages and rebind downstream state explicitly. Opaque sources only; HDR synthesis works in linear light.
// Borrowed views remain valid until the instance is destroyed; their contents
// change on the next Estimate/Synthesize. No CPU frame readback.
class GpuOpticalFlow final {
public:
    static constexpr UINT Tile = 8;
    static constexpr UINT MaxWidth = 4096, MaxHeight = 2160;
    static constexpr unsigned long long RequiredBytes(UINT w, UINT h) noexcept {
        return 16ull + 32ull*w*h + 32ull*((w+Tile-1)/Tile)*((h+Tile-1)/Tile)
            + 32ull*((w+1)/2)*((h+1)/2) + 32ull*((w+3)/4)*((h+3)/4);
    }
    GpuOpticalFlow(ID3D11Device* device, UINT width, UINT height, UINT profile=0,bool interactive=false);
    GpuOpticalFlow(const GpuOpticalFlow&) = delete;
    GpuOpticalFlow& operator=(const GpuOpticalFlow&) = delete;
    // Inputs: single-sample, single-mip, normalized RGBA (profile 0=SDR, 1=PQ, 2=HLG), same raster
    // and device. Vector xy is displacement in full-resolution pixels;
    // z is mean absolute luma error and w is match confidence (0..1).
    void Estimate(ID3D11DeviceContext* context, ID3D11ShaderResourceView* first,
                  ID3D11ShaderResourceView* second);
    // shutter is a fraction of one input frame interval, centered on phase.
    // Known cuts must set cut=true; this selects the nearest source with no blur.
    void Synthesize(ID3D11DeviceContext* context, float phase, float shutter=0,
                    bool cut=false);
    // Exposure accumulates synthesized samples from multiple frame pairs
    // in linear HDR light. Begin before the first sample; finish publishes Output.
    static constexpr unsigned long long ExposureBytes(UINT w,UINT h) noexcept {return 32ull*w*h;}
    bool HasExposureStorage() const noexcept {return !!accum_[0].texture && !!accum_[1].texture;}
    void BeginExposure(ID3D11DeviceContext*,UINT exposureProfile=UINT(-1));
    void AccumulateExposure(ID3D11DeviceContext*,ID3D11ShaderResourceView*,bool crossedCut,bool forceReset);
    void FinishExposure(ID3D11DeviceContext*,ID3D11ShaderResourceView* alpha=nullptr);
    bool HasBaseStorage() const noexcept {return !!base_.texture;}
    void SaveBase(ID3D11DeviceContext*,ID3D11ShaderResourceView*);
    ID3D11ShaderResourceView* BaseView() const noexcept {return base_.srv.Get();}
    void ResetExposureOnCut(ID3D11DeviceContext*);
    void QueueCutReadback(ID3D11DeviceContext*);
    bool ReadCutAfterFence(ID3D11DeviceContext*);
    static constexpr unsigned long long EndpointBytes(UINT w,UINT h) noexcept {return 32ull*w*h;}
    bool HasEndpointStorage() const noexcept {return !!saved_.texture && !!mixed_.texture;}
    void SaveEndpoint(ID3D11DeviceContext*,ID3D11ShaderResourceView*);
    void MixEndpoints(ID3D11DeviceContext*,ID3D11ShaderResourceView*,float);
    ID3D11ShaderResourceView* Forward() const noexcept { return ready_ ? forward_.srv.Get() : nullptr; }
    ID3D11ShaderResourceView* CutInfo() const noexcept {return ready_?cut_.srv.Get():nullptr;}
    ID3D11ShaderResourceView* Backward() const noexcept { return ready_ ? backward_.srv.Get() : nullptr; }
    ID3D11ShaderResourceView* Output() const noexcept { return outputReady_ ? output_.srv.Get() : nullptr; }
private:
    template<class T> using Ptr = Microsoft::WRL::ComPtr<T>;
    struct Surface {
        Ptr<ID3D11Texture2D> texture;
        Ptr<ID3D11ShaderResourceView> srv;
        Ptr<ID3D11UnorderedAccessView> uav;
    };
    struct alignas(16) Constants {
        UINT width, height, gridWidth, gridHeight;
        float phase, shutter;
        UINT cut, profile;
        UINT rowOffset=0,denseStride=1,quality=0,padding=0;
    };
    static_assert(sizeof(Constants)==48);
    void ValidateContext(ID3D11DeviceContext*) const;
    void ValidateInput(ID3D11ShaderResourceView*) const;
    void Dispatch(ID3D11DeviceContext*, ID3D11ComputeShader*, Surface&,
                  ID3D11ShaderResourceView* const*, const Constants&, UINT, UINT);
    void DispatchBounded(ID3D11DeviceContext*,ID3D11ComputeShader*,Surface&,
        ID3D11ShaderResourceView* const*,Constants,UINT,UINT,UINT);
    Surface Allocate(UINT,UINT,DXGI_FORMAT format=DXGI_FORMAT_R32G32B32A32_FLOAT);
    Ptr<ID3D11Device> device_;
    UINT width_, height_, gridWidth_, gridHeight_, profile_;
    UINT denseStride_=1,denseWidth_=0,denseHeight_=0;
    bool interactive_=false;
    std::chrono::steady_clock::time_point estimateDeadline_{};
    Ptr<ID3D11Query> workFence_;
    Ptr<ID3D11ComputeShader> downsample_, estimate_, refine_, classify_, synthesize_, accumulate_, finish_, reset_, copy_, mix_;
    Ptr<ID3D11Buffer> constants_;
    Ptr<ID3D11Texture2D> cutReadback_;
    Ptr<ID3D11SamplerState> sampler_;
    Ptr<ID3D11ShaderResourceView> first_, second_;
    Surface forward_, backward_, cut_, output_;
    Surface half_[2], quarter_[2], accum_[2], dense_[2], saved_, mixed_, base_;
    unsigned exposureSamples_=0, exposureIndex_=0, exposureProfile_=0;
    bool exposureOpen_=false;
    bool ready_=false, outputReady_=false;
};
