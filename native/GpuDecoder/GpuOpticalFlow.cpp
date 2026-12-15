#include "GpuOpticalFlow.h"
#include <d3dcompiler.h>
#include <cmath>
#include <cstring>
#include <stdexcept>
#include <string>
#include <array>
#include <algorithm>
#include <memory>
#include <vector>
#include <chrono>

namespace {
using Microsoft::WRL::ComPtr;
void Check(HRESULT hr, const char* message) {
    if (FAILED(hr)) throw std::runtime_error(message);
}
constexpr char kShader[] = R"HLSL(
Texture2D<float4> first : register(t0);
Texture2D<float4> second : register(t1);
Texture2D<float4> forwardFlow : register(t2);
Texture2D<float4> backwardFlow : register(t3);
Texture2D<float4> cutInfo : register(t4);
Texture2D<float4> halfFirst : register(t5);
Texture2D<float4> halfSecond : register(t6);
Texture2D<float4> quarterFirst : register(t7);
Texture2D<float4> quarterSecond : register(t8);
Texture2D<float4> denseForward : register(t9);
Texture2D<float4> denseBackward : register(t10);
RWTexture2D<float4> result : register(u0);
SamplerState linearClamp : register(s0);
cbuffer Parameters : register(b0) {
    uint width, height, gridWidth, gridHeight;
    float phase, shutter;
    uint cut, profile;
    uint rowOffset,denseStride,quality,padding;
};
float Luma(float4 c) { return dot(c.rgb, profile==0?float3(.2126,.7152,.0722):float3(.2627,.6780,.0593)); }
bool Inside(float2 p) { return all(p >= 0) && all(p <= float2(width-1,height-1)); }
float Cost(int2 p, int2 d) {
    float sum=0;
    [unroll] for(int y=-2;y<=2;y+=2) {
        [unroll] for(int x=-2;x<=2;x+=2) {
            int2 a=clamp(p+int2(x,y),int2(0,0),int2(width-1,height-1));
            int2 b=a+d;
            if(!Inside(float2(b))) sum+=1;
            else sum+=abs(Luma(first.Load(int3(a,0)))-Luma(second.Load(int3(b,0))));
        }
    }
    return sum/9.0;
}
// Build actual box-filtered GPU pyramids. Each level has ceil dimensions.
[numthreads(8,8,1)]
void DownsampleCS(uint3 id:SV_DispatchThreadID) {
    uint w,h,sw,sh;result.GetDimensions(w,h);first.GetDimensions(sw,sh);
    if(id.x>=w || id.y>=h)return;
    float sum=0;uint count=0;
    [unroll] for(uint y=0;y<2;y++) [unroll] for(uint x=0;x<2;x++) {
        uint2 p=id.xy*2+uint2(x,y);
        if(p.x<sw && p.y<sh){sum+=Luma(first.Load(int3(p,0)));count++;}
    }
    float l=sum/max(1u,count);result[id.xy]=float4(l,l,l,1);
}
float PyramidCost(int2 p,int2 d,bool quarter) {
    uint w,h;
    if(quarter)quarterFirst.GetDimensions(w,h);else halfFirst.GetDimensions(w,h);
    float sum=0;
    [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++) {
        int2 a=clamp(p+int2(x,y),0,int2(w-1,h-1)),b=a+d;
        if(any(b<0)||any(b>=int2(w,h)))sum+=1;
        else {
            float l=quarter?quarterFirst.Load(int3(a,0)).r:halfFirst.Load(int3(a,0)).r;
            float m=quarter?quarterSecond.Load(int3(b,0)).r:halfSecond.Load(int3(b,0)).r;
            sum+=abs(l-m);
        }
    }
    return sum/9;
}
void PyramidCandidate(int2 p,int2 d,bool quarter,inout int2 best,inout float score) {
    if(any(abs(d)>(quarter?16:32)))return;
    float cost=PyramidCost(p,d,quarter)+.00015*float(abs(d.x)+abs(d.y));
    if(cost<score){best=d;score=cost;}
}
void Candidate(int2 p, int2 d, inout int2 best, inout float score) {
    // Prefer the smallest motion when texture is ambiguous. Bound every
    // candidate even during refinement, independently of image dimensions.
    if(any(abs(d)>64)) return;
    float s=Cost(p,d)+.00015*float(abs(d.x)+abs(d.y));
    if(s<score) { score=s; best=d; }
}
[numthreads(8,8,1)]
void EstimateCS(uint3 id:SV_DispatchThreadID) {
    id.y+=rowOffset;
    if(id.x>=gridWidth || id.y>=gridHeight) return;
    int2 p=min(int2(id.xy*8+4),int2(width-1,height-1));
    int2 best=0;
    float score=Cost(p,best);
    // Directly test small displacements before the broad coarse search;
    // fine texture may not correlate at a four-pixel stride.
    [loop] for(int sy=-4;sy<=4;sy++)
        [loop] for(int sx=-4;sx<=4;sx++)
            Candidate(p,int2(sx,sy),best,score);
    int2 coarse=0;
    float coarseScore=PyramidCost(p/4,coarse,true);
    // Search a coarse lattice, then refine integer displacement; small textured features
    // are refined separately on the original raster.
    [loop] for(int y=-16;y<=16;y+=2)
        [loop] for(int x=-16;x<=16;x+=2)
            PyramidCandidate(p/4,int2(x,y),true,coarse,coarseScore);
    int2 origin4=coarse;
    [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++)
        PyramidCandidate(p/4,origin4+int2(x,y),true,coarse,coarseScore);
    int2 halfBest=coarse*2,origin2=halfBest;
    float halfScore=PyramidCost(p/2,halfBest,false)+.00015*float(abs(halfBest.x)+abs(halfBest.y));
    [loop] for(int y=-2;y<=2;y++) [loop] for(int x=-2;x<=2;x++)
        PyramidCandidate(p/2,origin2+int2(x,y),false,halfBest,halfScore);
    [loop] for(int cy=-3;cy<=3;cy++)
        [loop] for(int cx=-3;cx<=3;cx++)
            Candidate(p,halfBest*2+int2(cx,cy),best,score);
    [unroll] for(int level=0;level<2;level++) {
        int step=2-level;
        int2 origin=best;
        [unroll] for(int y=-1;y<=1;y++)
            [unroll] for(int x=-1;x<=1;x++)
                Candidate(p,origin+int2(x,y)*step,best,score);
    }
    float error=Cost(p,best);
    // Texture-less matches carry no reliable displacement; reject them
    // rather than moving a flat patch using an arbitrary tied candidate.
    float lo=1, hi=0;
    [unroll] for(int yy=-2;yy<=2;yy+=2)
        [unroll] for(int xx=-2;xx<=2;xx+=2) {
            float l=Luma(first.Load(int3(clamp(p+int2(xx,yy),int2(0,0),int2(width-1,height-1)),0)));
            lo=min(lo,l); hi=max(hi,l);
        }
    float confidence=saturate((hi-lo)*8)*saturate(1-error*5);
    float2 refined=float2(best);
    // A local parabolic fit gives subpixel motion on textured imperfect
    // matches. Do not perturb exact matches or extrapolate at the bound.
    if(error>.002 && confidence>.2) {
        float cx0=Cost(p,best-int2(1,0)),cx1=Cost(p,best+int2(1,0));
        float cy0=Cost(p,best-int2(0,1)),cy1=Cost(p,best+int2(0,1));
        float dx=cx0+cx1-2*error,dy=cy0+cy1-2*error;
        if(dx>.001 && abs(best.x)<64) refined.x+=clamp(.5*(cx0-cx1)/dx,-.5,.5);
        if(dy>.001 && abs(best.y)<64) refined.y+=clamp(.5*(cy0-cy1)/dy,-.5,.5);
    }
    result[id.xy]=float4(refined,error,confidence);
}
float2 ImageUV(float2 p) { return (p+.5)/float2(width,height); }
float2 FlowUV(float2 p) {
    return ((p-4)/8+.5)/float2(gridWidth,gridHeight);
}
// Edge-aware per-pixel field reconstruction from the compact vector grid.
float4 DenseField(float2 p,bool forward) {
    float2 q=(p-4)/8;int2 base=int2(floor(q));float2 fracQ=frac(q);
    float l=Luma(forward?first.SampleLevel(linearClamp,ImageUV(p),0):second.SampleLevel(linearClamp,ImageUV(p),0));
    float4 sum=0;float weights=0;
    [unroll] for(int y=0;y<=1;y++) [unroll] for(int x=0;x<=1;x++) {
        int2 cell=clamp(base+int2(x,y),0,int2(gridWidth-1,gridHeight-1));
        float4 v=forward?forwardFlow.Load(int3(cell,0)):backwardFlow.Load(int3(cell,0));
        float2 center=min(float2(cell*8+4),float2(width-1,height-1));
        float other=Luma(forward?first.SampleLevel(linearClamp,ImageUV(center),0):second.SampleLevel(linearClamp,ImageUV(center),0));
        float weight=(x?fracQ.x:1-fracQ.x)*(y?fracQ.y:1-fracQ.y);
        weight*=max(.01,1-abs(l-other))*max(.05,v.w);
        sum+=v*weight;weights+=weight;
    }
    return sum/max(weights,1e-6);
}
// Independently refine a full-resolution field from the hierarchical seed.
// A local photometric search and weak displacement prior preserve the
// coarse solution in textureless regions rather than amplifying noise.
float LocalCost(float2 p,float2 d) {
    float sum=0;
    [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++) {
        float2 a=clamp(p+float2(x,y),0,float2(width-1,height-1)),b=a+d;
        sum+=Inside(b)?abs(Luma(first.SampleLevel(linearClamp,ImageUV(a),0))-
            Luma(second.SampleLevel(linearClamp,ImageUV(b),0))):1;
    }
    return sum/9;
}
[numthreads(8,8,1)]
void RefineCS(uint3 id:SV_DispatchThreadID) {
    id.y+=rowOffset;
    uint dw,dh;result.GetDimensions(dw,dh);
    if(id.x>=dw || id.y>=dh)return;
    float2 p=min((float2(id.xy)+.5)*denseStride-.5,float2(width-1,height-1));
    float4 seed=DenseField(p,true);
    float2 best=seed.xy;
    float error=LocalCost(p,best),score=error;
    // Two bounded local levels around the interpolated field.
    [loop] for(int level=0;level<(quality==1?1:2);level++) {
        if(quality==1 && seed.w>.85 && error<.005)break;
        float stepSize=level==0?1:.5;
        float2 center=best;
        [unroll] for(int k=0;k<4;k++) {
            float2 axis=k==0?float2(1,0):k==1?float2(-1,0):k==2?float2(0,1):float2(0,-1);
            float2 trial=clamp(center+axis*stepSize,-64,64);
            float cost=LocalCost(p,trial);
            float value=cost+.004*length(trial-seed.xy);
            if(value<score) {best=trial;error=cost;score=value;}
        }
    }
    // Confidence includes local residual and the seed's uncertainty.
    float confidence=seed.w*saturate(1-error*5);
    result[id.xy]=float4(best,error,confidence);
}
float4 F(float2 p) { return denseForward.SampleLevel(linearClamp,ImageUV(p),0); }
float4 B(float2 p) { return denseBackward.SampleLevel(linearClamp,ImageUV(p),0); }
float4 AColor(float2 p) { return first.SampleLevel(linearClamp,ImageUV(p),0); }
float4 BColor(float2 p) { return second.SampleLevel(linearClamp,ImageUV(p),0); }
float Reliability(float4 v,float4 inverse) {
    return min(v.w,inverse.w)*saturate(1-length(v.xy+inverse.xy)/3);
}
// A bounded spatial sample of compensated RGB disagreement, not raw
// frame differences alone. A cut is a whole-pair property (no readback).
[numthreads(1,1,1)]
void ClassifyCS(uint3 id:SV_DispatchThreadID) {
    float raw=0, residual=0, bad=0;
    [loop] for(uint y=0;y<8;y++) {
        [loop] for(uint x=0;x<8;x++) {
            float2 p=(float2(x,y)+.5)*float2(width,height)/8-.5;
            float3 a=AColor(p).rgb;
            float4 f=F(p);
            float3 delta=abs(a-BColor(p).rgb);
            raw+=(delta.r+delta.g+delta.b)/3;
            float3 moved=abs(a-BColor(p+f.xy).rgb);
            float error=Inside(p+f.xy)?(moved.r+moved.g+moved.b)/3:1;
            residual+=error;
            bad+=error>.18 ? 1:0;
        }
    }
    result[uint2(0,0)]=float4(raw/64,residual/64,bad/64,
        (raw/64>.20 && residual/64>.16 && bad/64>.55)?1:0);
}
float3 DecodeSignal(float3 signal) {
    signal=saturate(signal);
    if(profile==1) {
        float3 p=pow(signal,1.0/(2523.0/32.0));
        return pow(max(p-3424.0/4096.0,0)/max(2413.0/128.0-2392.0/128.0*p,1e-6),1.0/(2610.0/16384.0));
    }
    if(profile==2) {
        const float a=.17883277,b=.28466892,c=.55991073;
        return lerp(signal*signal/3.0,(exp((signal-c)/a)+b)/12.0,step(.5,signal));
    }
    return signal;
}
float3 EncodeSignal(float3 light) {
    light=saturate(light);
    if(profile==1) {
        float3 p=pow(light,2610.0/16384.0);
        return pow((3424.0/4096.0+2413.0/128.0*p)/(1+2392.0/128.0*p),2523.0/32.0);
    }
    if(profile==2) {
        const float a=.17883277,b=.28466892,c=.55991073;
        return lerp(sqrt(3*light),a*log(max(12*light-b,1e-8))+c,step(1.0/12.0,light));
    }
    return light;
}
float4 LinearPixel(bool fromFirst,int2 p) {
    p=clamp(p,int2(0,0),int2(width-1,height-1));
    float4 c=fromFirst?first.Load(int3(p,0)):second.Load(int3(p,0));
    return float4(DecodeSignal(c.rgb),c.a);
}
float4 Working(bool fromFirst,float2 p) {
    if(profile==0)return fromFirst?AColor(p):BColor(p);
    int2 q=int2(floor(p));float2 f=frac(p);
    return lerp(lerp(LinearPixel(fromFirst,q),LinearPixel(fromFirst,q+int2(1,0)),f.x),
                lerp(LinearPixel(fromFirst,q+int2(0,1)),LinearPixel(fromFirst,q+1),f.x),f.y);
}
float4 At(float2 p,float t) {
    if(t<=0) return Working(true,p);
    if(t>=1) return Working(false,p);
    float2 a=p-t*F(p).xy;
    a=p-t*F(a).xy;
    float2 b=p-(1-t)*B(p).xy;
    b=p-(1-t)*B(b).xy;
    float4 f=F(a), g=B(b);
    float wa=Inside(a)&&Inside(a+f.xy) ? Reliability(f,B(a+f.xy))*(1-t) : 0;
    float wb=Inside(b)&&Inside(b+g.xy) ? Reliability(g,F(b+g.xy))*t : 0;
    if(wa+wb<.05) return Working(t<.5,p);
    return (Working(true,a)*wa+Working(false,b)*wb)/(wa+wb);
}
[numthreads(8,8,1)]
void SynthesizeCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height) return;
    float2 p=float2(id.xy);
    if(cut!=0 || cutInfo.Load(int3(0,0,0)).w>.5 ||
       (shutter<=0 && (phase<=0 || phase>=1))) {
        result[id.xy]=phase<.5?first.Load(int3(id.xy,0)):second.Load(int3(id.xy,0));
        return;
    }
    float4 color=0;
    if(shutter<=0)color=At(p,phase);
    else {
        [unroll] for(int i=0;i<5;i++)
            color+=At(p,saturate(phase+shutter*(i/4.0-.5)));
        color/=5;
    }
    result[id.xy]=float4(EncodeSignal(color.rgb),color.a);
}

// Accumulate on the GPU. The preceding accumulator stores linear RGB sum
// and sample count. A detected cut discards the earlier shot, not the
// samples belonging to the shot containing the output timestamp.
[numthreads(8,8,1)]
void AccumulateCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height)return;
    float3 value=DecodeSignal(first.Load(int3(id.xy,0)).rgb);
    bool reset=cut!=0 || shutter>.5 || (phase>.5 && cutInfo.Load(int3(0,0,0)).w>.5);
    float4 prior=0;
    if(!reset)prior=second.Load(int3(id.xy,0));
    result[id.xy]=prior+float4(value,1);
}
[numthreads(8,8,1)]
void ResetExposureCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height)return;
    result[id.xy]=cutInfo.Load(int3(0,0,0)).w>.5?float4(0,0,0,0):first.Load(int3(id.xy,0));
}
[numthreads(8,8,1)]
void FinishCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height)return;
    float4 total=first.Load(int3(id.xy,0));
    result[id.xy]=float4(EncodeSignal(total.rgb/max(1,total.w)),cut!=0?second.Load(int3(id.xy,0)).a:1);
}
[numthreads(8,8,1)]
void CopyEndpointCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height)return;
    result[id.xy]=first.Load(int3(id.xy,0));
}
[numthreads(8,8,1)]
void MixEndpointCS(uint3 id:SV_DispatchThreadID) {
    if(id.x>=width || id.y>=height)return;
    result[id.xy]=lerp(first.Load(int3(id.xy,0)),second.Load(int3(id.xy,0)),phase);
}
)HLSL";
ComPtr<ID3D11ComputeShader> Compile(ID3D11Device* device,const char* entry) {
    ComPtr<ID3DBlob> bytes, errors;
    HRESULT hr=D3DCompile(kShader,std::strlen(kShader),"GpuOpticalFlow.hlsl",nullptr,nullptr,
        entry,"cs_5_0",D3DCOMPILE_ENABLE_STRICTNESS,0,&bytes,&errors);
    if(FAILED(hr)) throw std::runtime_error(errors ?
        std::string(static_cast<const char*>(errors->GetBufferPointer()),errors->GetBufferSize()) :
        "GPU optical flow shader compilation failed.");
    ComPtr<ID3D11ComputeShader> shader;
    Check(device->CreateComputeShader(bytes->GetBufferPointer(),bytes->GetBufferSize(),nullptr,&shader),
        "GPU optical flow shader creation failed.");
    return shader;
}
}
GpuOpticalFlow::GpuOpticalFlow(ID3D11Device* device,UINT w,UINT h,UINT profile,bool interactive)
    :device_(device),width_(w),height_(h),gridWidth_((w+Tile-1)/Tile),gridHeight_((h+Tile-1)/Tile),profile_(profile),interactive_(interactive) {
    if(!device || profile>2 || w<8 || h<8 || w>MaxWidth || h>MaxHeight ||
       device->GetFeatureLevel()<D3D_FEATURE_LEVEL_11_0)
        throw std::invalid_argument("Unsupported GPU optical flow raster or device.");
    downsample_=Compile(device,"DownsampleCS");
    estimate_=Compile(device,"EstimateCS");
    refine_=Compile(device,"RefineCS");
    classify_=Compile(device,"ClassifyCS");
    synthesize_=Compile(device,"SynthesizeCS");
    accumulate_=Compile(device,"AccumulateCS");finish_=Compile(device,"FinishCS");
    reset_=Compile(device,"ResetExposureCS");
    copy_=Compile(device,"CopyEndpointCS");mix_=Compile(device,"MixEndpointCS");
    D3D11_BUFFER_DESC cb{};
    cb.ByteWidth=sizeof(Constants); cb.Usage=D3D11_USAGE_DEFAULT; cb.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
    Check(device->CreateBuffer(&cb,nullptr,&constants_),"Optical flow constants allocation failed.");
    D3D11_SAMPLER_DESC s{};
    s.Filter=D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    s.AddressU=s.AddressV=s.AddressW=D3D11_TEXTURE_ADDRESS_CLAMP;
    s.ComparisonFunc=D3D11_COMPARISON_NEVER; s.MaxAnisotropy=1; s.MaxLOD=D3D11_FLOAT32_MAX;
    Check(device->CreateSamplerState(&s,&sampler_),"Optical flow sampler allocation failed.");
    forward_=Allocate(gridWidth_,gridHeight_);
    backward_=Allocate(gridWidth_,gridHeight_);
    for(int i=0;i<2;i++){half_[i]=Allocate((w+1)/2,(h+1)/2);quarter_[i]=Allocate((w+3)/4,(h+3)/4);}
    // Preserve independent full-resolution fields for offline proof. Preview
    // caps refinement raster to about 0.6M samples per direction.
    if(interactive_)while((uint64_t)((w+denseStride_-1)/denseStride_)*((h+denseStride_-1)/denseStride_)>600000 && denseStride_<4)denseStride_*=2;
    denseWidth_=(w+denseStride_-1)/denseStride_;denseHeight_=(h+denseStride_-1)/denseStride_;
    for(auto& field:dense_)field=Allocate(denseWidth_,denseHeight_,DXGI_FORMAT_R16G16B16A16_FLOAT);
    D3D11_QUERY_DESC work{D3D11_QUERY_EVENT,0};
    Check(device_->CreateQuery(&work,&workFence_),"Optical flow work fence allocation.");
    cut_=Allocate(1,1);
    output_=Allocate(width_,height_);
}
GpuOpticalFlow::Surface GpuOpticalFlow::Allocate(UINT w,UINT h,DXGI_FORMAT format) {
    Surface s;
    D3D11_TEXTURE2D_DESC d{};
    d.Width=w; d.Height=h; d.MipLevels=d.ArraySize=1;
    d.Format=format; d.SampleDesc.Count=1;
    d.Usage=D3D11_USAGE_DEFAULT;
    d.BindFlags=D3D11_BIND_SHADER_RESOURCE|D3D11_BIND_UNORDERED_ACCESS;
    Check(device_->CreateTexture2D(&d,nullptr,&s.texture),"Optical flow texture allocation failed.");
    Check(device_->CreateShaderResourceView(s.texture.Get(),nullptr,&s.srv),"Optical flow SRV failed.");
    Check(device_->CreateUnorderedAccessView(s.texture.Get(),nullptr,&s.uav),"Optical flow UAV failed.");
    return s;
}
void GpuOpticalFlow::ValidateContext(ID3D11DeviceContext* c) const {
    ComPtr<ID3D11Device> owner;
    if(c) c->GetDevice(&owner);
    if(!c || owner.Get()!=device_.Get() || c->GetType()!=D3D11_DEVICE_CONTEXT_IMMEDIATE)
        throw std::invalid_argument("Optical flow requires its own device's immediate context.");
    Check(device_->GetDeviceRemovedReason(),"Optical flow device removed.");
}
void GpuOpticalFlow::ValidateInput(ID3D11ShaderResourceView* v) const {
    if(!v) throw std::invalid_argument("Missing optical flow input.");
    ComPtr<ID3D11Device> owner;
    v->GetDevice(&owner);
    D3D11_SHADER_RESOURCE_VIEW_DESC view{};
    v->GetDesc(&view);
    ComPtr<ID3D11Resource> resource;
    v->GetResource(&resource);
    ComPtr<ID3D11Texture2D> texture;
    if(owner.Get()!=device_.Get() || view.ViewDimension!=D3D11_SRV_DIMENSION_TEXTURE2D ||
       view.Texture2D.MostDetailedMip!=0 || view.Texture2D.MipLevels!=1 ||
       FAILED(resource.As(&texture)))
        throw std::invalid_argument("Invalid optical flow source view.");
    D3D11_TEXTURE2D_DESC d{};
    texture->GetDesc(&d);
    if(d.Width!=width_ || d.Height!=height_ || d.SampleDesc.Count!=1 || d.ArraySize!=1 || d.MipLevels!=1 ||
       texture.Get()==output_.texture.Get() || texture.Get()==forward_.texture.Get() ||
       texture.Get()==backward_.texture.Get() ||
       (view.Format!=DXGI_FORMAT_B8G8R8A8_UNORM && view.Format!=DXGI_FORMAT_R8G8B8A8_UNORM &&
        !(profile_ && view.Format==DXGI_FORMAT_R10G10B10A2_UNORM) &&
        view.Format!=DXGI_FORMAT_R16G16B16A16_FLOAT && view.Format!=DXGI_FORMAT_R16G16B16A16_UNORM &&
        view.Format!=DXGI_FORMAT_R32G32B32A32_FLOAT))
        throw std::invalid_argument("Optical flow source raster/format mismatch or alias.");
}
void GpuOpticalFlow::Dispatch(ID3D11DeviceContext* c,ID3D11ComputeShader* shader,Surface& dest,
    ID3D11ShaderResourceView* const* inputs,const Constants& p,UINT w,UINT h) {
    // Compute slots 0..10, UAV 0, sampler 0 and CB 0 are owned for this
    // dispatch. Caller must unbind these resources from other pipeline stages.
    c->UpdateSubresource(constants_.Get(),0,nullptr,&p,0,0);
    ID3D11Buffer* cb=constants_.Get();
    ID3D11SamplerState* sampler=sampler_.Get();
    ID3D11UnorderedAccessView* uav=dest.uav.Get();
    c->CSSetShader(shader,nullptr,0);
    c->CSSetConstantBuffers(0,1,&cb);
    c->CSSetSamplers(0,1,&sampler);
    c->CSSetShaderResources(0,11,inputs);
    c->CSSetUnorderedAccessViews(0,1,&uav,nullptr);
    c->Dispatch((w+7)/8,(h+7)/8,1);
    ID3D11ShaderResourceView* empty[11]{};
    uav=nullptr; cb=nullptr; sampler=nullptr;
    c->CSSetUnorderedAccessViews(0,1,&uav,nullptr);
    c->CSSetShaderResources(0,11,empty);
    c->CSSetConstantBuffers(0,1,&cb);
    c->CSSetSamplers(0,1,&sampler);
    c->CSSetShader(nullptr,nullptr,0);
    Check(device_->GetDeviceRemovedReason(),"Optical flow dispatch device removed.");
}
void GpuOpticalFlow::DispatchBounded(ID3D11DeviceContext* c,ID3D11ComputeShader* shader,Surface& output,
    ID3D11ShaderResourceView* const* inputs,Constants p,UINT w,UINT h,UINT pixelsPerDispatch) {
    // Each stripe is an independent region of the same field; sampling
    // always uses absolute source coordinates. Wait between stripes to
    // prevent an arbitrarily long GPU command from exceeding the watchdog.
    const UINT rows=std::max(8u,(pixelsPerDispatch/std::max(1u,w)/8)*8);
    for(UINT y=0;y<h;y+=rows) {
        if(std::chrono::steady_clock::now()>=estimateDeadline_)
            throw std::runtime_error("Optical flow estimate exceeded its total latency budget.");
        p.rowOffset=y;
        Dispatch(c,shader,output,inputs,p,w,std::min(rows,h-y));
        c->End(workFence_.Get());c->Flush();
        const auto submitted=std::chrono::steady_clock::now();
        for(;;) {
            HRESULT status=c->GetData(workFence_.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH);
            if(status==S_OK)break;
            if(status!=S_FALSE || std::chrono::steady_clock::now()-submitted>std::chrono::milliseconds(250))
                throw std::runtime_error("Optical flow bounded dispatch timed out.");
            Sleep(0);
        }
        if(std::chrono::steady_clock::now()>=estimateDeadline_)
            throw std::runtime_error("Optical flow refinement exceeds its latency budget.");
    }
}
void GpuOpticalFlow::Estimate(ID3D11DeviceContext* c,ID3D11ShaderResourceView* a,ID3D11ShaderResourceView* b) {
    ready_=outputReady_=false;
    estimateDeadline_=std::chrono::steady_clock::now()+(interactive_?std::chrono::milliseconds(120):std::chrono::milliseconds(12000));
    first_.Reset(); second_.Reset();
    ValidateContext(c); ValidateInput(a); ValidateInput(b);
    Constants p{width_,height_,gridWidth_,gridHeight_,0,0,0,profile_};
    ID3D11ShaderResourceView* inputs[11]{};
    for(int i=0;i<2;i++) {
        inputs[0]=i?b:a;
        Dispatch(c,downsample_.Get(),half_[i],inputs,p,(width_+1)/2,(height_+1)/2);
        inputs[0]=half_[i].srv.Get();
        Dispatch(c,downsample_.Get(),quarter_[i],inputs,p,(width_+3)/4,(height_+3)/4);
    }
    inputs[0]=a;inputs[1]=b;
    inputs[5]=half_[0].srv.Get();inputs[6]=half_[1].srv.Get();
    inputs[7]=quarter_[0].srv.Get();inputs[8]=quarter_[1].srv.Get();
    DispatchBounded(c,estimate_.Get(),forward_,inputs,p,gridWidth_,gridHeight_,4096);
    inputs[0]=b; inputs[1]=a;
    std::swap(inputs[5],inputs[6]);std::swap(inputs[7],inputs[8]);
    DispatchBounded(c,estimate_.Get(),backward_,inputs,p,gridWidth_,gridHeight_,4096);
    inputs[0]=a;inputs[1]=b;inputs[2]=forward_.srv.Get();
    p.denseStride=denseStride_;p.quality=interactive_?1:0;
    DispatchBounded(c,refine_.Get(),dense_[0],inputs,p,denseWidth_,denseHeight_,65536);
    inputs[0]=b;inputs[1]=a;inputs[2]=backward_.srv.Get();
    DispatchBounded(c,refine_.Get(),dense_[1],inputs,p,denseWidth_,denseHeight_,65536);
    inputs[0]=a;inputs[1]=b;inputs[2]=forward_.srv.Get();inputs[3]=backward_.srv.Get();
    inputs[9]=dense_[0].srv.Get();inputs[10]=dense_[1].srv.Get();
    Dispatch(c,classify_.Get(),cut_,inputs,p,1,1);
    first_=a; second_=b; ready_=true;
}
void GpuOpticalFlow::Synthesize(ID3D11DeviceContext* c,float t,float shutter,bool cut) {
    outputReady_=false;
    ValidateContext(c);
    if(!ready_ || !std::isfinite(t) || t<0 || t>1 ||
       !std::isfinite(shutter) || shutter<0 || shutter>1)
        throw std::invalid_argument("Invalid optical flow synthesis request.");
    Constants p{width_,height_,gridWidth_,gridHeight_,t,shutter,cut?1u:0u,profile_};
    ID3D11ShaderResourceView* inputs[11]{first_.Get(),second_.Get(),forward_.srv.Get(),backward_.srv.Get(),cut_.srv.Get()};
    inputs[9]=dense_[0].srv.Get();inputs[10]=dense_[1].srv.Get();
    Dispatch(c,synthesize_.Get(),output_,inputs,p,width_,height_);
    outputReady_=true;
}


void GpuOpticalFlow::BeginExposure(ID3D11DeviceContext* c,UINT exposureProfile) {
    ValidateContext(c);exposureOpen_=false;outputReady_=false;
    exposureProfile_=exposureProfile==UINT(-1)?profile_:exposureProfile;
    if(exposureProfile_>2)throw std::invalid_argument("Invalid exposure transfer profile.");
    if(!HasExposureStorage()) {
        auto a=Allocate(width_,height_),b=Allocate(width_,height_);
        accum_[0]=std::move(a);accum_[1]=std::move(b);
    }
    exposureSamples_=0;exposureIndex_=0;exposureOpen_=true;
}
void GpuOpticalFlow::AccumulateExposure(ID3D11DeviceContext* c,ID3D11ShaderResourceView* sample,
    bool crossedCut,bool forceReset) {
    ValidateContext(c);
    if(!exposureOpen_ || exposureSamples_>=9 || !sample ||
        (sample==output_.srv.Get() && !outputReady_) || (crossedCut && !ready_))
        throw std::invalid_argument("Invalid optical flow exposure sample.");
    if(sample!=output_.srv.Get())ValidateInput(sample);
    const unsigned next=1-exposureIndex_;
    Constants p{width_,height_,gridWidth_,gridHeight_,crossedCut?1.f:0.f,
        exposureSamples_?0.f:1.f,forceReset?1u:0u,exposureProfile_};
    ID3D11ShaderResourceView* inputs[11]{sample,exposureSamples_?accum_[exposureIndex_].srv.Get():nullptr,
        nullptr,nullptr,crossedCut?cut_.srv.Get():nullptr};
    Dispatch(c,accumulate_.Get(),accum_[next],inputs,p,width_,height_);
    exposureIndex_=next;++exposureSamples_;
}
void GpuOpticalFlow::QueueCutReadback(ID3D11DeviceContext* c) {
    ValidateContext(c);
    if(!ready_)throw std::invalid_argument("No classified optical flow pair.");
    if(!cutReadback_) {
        D3D11_TEXTURE2D_DESC d{};cut_.texture->GetDesc(&d);
        d.Usage=D3D11_USAGE_STAGING;d.BindFlags=0;d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        Check(device_->CreateTexture2D(&d,nullptr,&cutReadback_),"Optical flow cut witness allocation.");
    }
    c->CopyResource(cutReadback_.Get(),cut_.texture.Get());
}
bool GpuOpticalFlow::ReadCutAfterFence(ID3D11DeviceContext* c) {
    ValidateContext(c);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    Check(c->Map(cutReadback_.Get(),0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&mapped),"Optical flow witness readback.");
    float v[4];std::memcpy(v,mapped.pData,sizeof(v));c->Unmap(cutReadback_.Get(),0);
    return v[3]>.5f;
}
void GpuOpticalFlow::ResetExposureOnCut(ID3D11DeviceContext* c) {
    ValidateContext(c);
    if(!exposureOpen_ || !exposureSamples_ || !ready_)return;
    const unsigned next=1-exposureIndex_;
    Constants p{width_,height_,gridWidth_,gridHeight_,0,0,0,profile_};
    ID3D11ShaderResourceView* inputs[11]{accum_[exposureIndex_].srv.Get(),nullptr,nullptr,nullptr,cut_.srv.Get()};
    Dispatch(c,reset_.Get(),accum_[next],inputs,p,width_,height_);
    exposureIndex_=next;
}
void GpuOpticalFlow::FinishExposure(ID3D11DeviceContext* c,ID3D11ShaderResourceView* alpha) {
    ValidateContext(c);outputReady_=false;
    if(!exposureOpen_ || !exposureSamples_)throw std::invalid_argument("Empty optical flow exposure.");
    exposureOpen_=false;
    // When the last prefix sample owns distinct straight alpha, retain it.
    // A synthesized opaque sample aliases the destination and needs no SRV.
    if(alpha==output_.srv.Get())alpha=nullptr;
    if(alpha)ValidateInput(alpha);
    Constants p{width_,height_,gridWidth_,gridHeight_,0,0,alpha?1u:0u,exposureProfile_};
    ID3D11ShaderResourceView* inputs[11]{accum_[exposureIndex_].srv.Get(),alpha};
    Dispatch(c,finish_.Get(),output_,inputs,p,width_,height_);
    outputReady_=true;
}

void GpuOpticalFlow::SaveBase(ID3D11DeviceContext* c,ID3D11ShaderResourceView* sample) {
    ValidateContext(c);
    if(!sample || (sample==output_.srv.Get() && !outputReady_))throw std::invalid_argument("Missing shutter base.");
    if(sample!=output_.srv.Get())ValidateInput(sample);
    if(!HasBaseStorage())base_=Allocate(width_,height_);
    Constants p{width_,height_,gridWidth_,gridHeight_,0,0,0,profile_};
    ID3D11ShaderResourceView* inputs[11]{sample};
    Dispatch(c,copy_.Get(),base_,inputs,p,width_,height_);
}
void GpuOpticalFlow::SaveEndpoint(ID3D11DeviceContext* c,ID3D11ShaderResourceView* sample) {
    ValidateContext(c);
    if(!sample || (sample==output_.srv.Get() && !outputReady_))
        throw std::invalid_argument("Missing optical shutter endpoint.");
    if(sample!=output_.srv.Get())ValidateInput(sample);
    if(!HasEndpointStorage()) {auto a=Allocate(width_,height_),b=Allocate(width_,height_);saved_=std::move(a);mixed_=std::move(b);}
    Constants p{width_,height_,gridWidth_,gridHeight_,0,0,0,profile_};
    ID3D11ShaderResourceView* inputs[11]{sample};
    Dispatch(c,copy_.Get(),saved_,inputs,p,width_,height_);
}
void GpuOpticalFlow::MixEndpoints(ID3D11DeviceContext* c,ID3D11ShaderResourceView* sample,float fraction) {
    ValidateContext(c);
    if(!HasEndpointStorage() || !sample || !std::isfinite(fraction) || fraction<0 || fraction>1 ||
        (sample==output_.srv.Get() && !outputReady_))throw std::invalid_argument("Invalid optical shutter endpoint blend.");
    if(sample!=output_.srv.Get())ValidateInput(sample);
    Constants p{width_,height_,gridWidth_,gridHeight_,fraction,0,0,profile_};
    ID3D11ShaderResourceView* inputs[11]{saved_.srv.Get(),sample};
    Dispatch(c,mix_.Get(),mixed_,inputs,p,width_,height_);
    std::swap(output_,mixed_);outputReady_=true;
}

// Optional translation tracking seed. The existing grayscale decoder and
// CPU bidirectional verifier remain authoritative. Only compact fields are
// read back; production video synthesis continues to be GPU-resident.
namespace {
class TrackingFlowSession {
    static constexpr UINT W=512,H=288,GW=W/8,GH=H/8;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    std::unique_ptr<GpuOpticalFlow> engine;
    std::array<ComPtr<ID3D11Texture2D>,2> inputs,staging;
    std::array<ComPtr<ID3D11ShaderResourceView>,2> views;
    ComPtr<ID3D11Query> fence;
    ComPtr<ID3D11Texture2D> cutStaging;
    std::array<std::vector<unsigned char>,2> cachedGray{std::vector<unsigned char>(W*H),std::vector<unsigned char>(W*H)};
    bool cached=false,cut=false;
    std::vector<unsigned> rgba=std::vector<unsigned>(W*H);
    using Vector=std::array<float,4>;
    std::array<std::vector<Vector>,2> fields{
        std::vector<Vector>(GW*GH),std::vector<Vector>(GW*GH)};
public:
    TrackingFlowSession() {
        D3D_FEATURE_LEVEL level=D3D_FEATURE_LEVEL_11_0;
        Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&level,1,
            D3D11_SDK_VERSION,&device,nullptr,&context),"Cannot open optical flow tracking device.");
        engine=std::make_unique<GpuOpticalFlow>(device.Get(),W,H);
        D3D11_TEXTURE2D_DESC d{};
        d.Width=W;d.Height=H;d.MipLevels=d.ArraySize=1;d.SampleDesc.Count=1;
        d.Format=DXGI_FORMAT_R8G8B8A8_UNORM;d.Usage=D3D11_USAGE_DEFAULT;
        d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        for(int i=0;i<2;i++) {
            Check(device->CreateTexture2D(&d,nullptr,&inputs[i]),"Tracking flow input allocation.");
            Check(device->CreateShaderResourceView(inputs[i].Get(),nullptr,&views[i]),"Tracking flow input view.");
        }
        d.Width=GW;d.Height=GH;d.Format=DXGI_FORMAT_R32G32B32A32_FLOAT;
        d.Usage=D3D11_USAGE_STAGING;d.BindFlags=0;d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        for(auto& t:staging)Check(device->CreateTexture2D(&d,nullptr,&t),"Tracking field staging.");
        d.Width=d.Height=1;
        Check(device->CreateTexture2D(&d,nullptr,&cutStaging),"Tracking cut staging.");
        D3D11_QUERY_DESC q{D3D11_QUERY_EVENT,0};
        Check(device->CreateQuery(&q,&fence),"Tracking flow fence.");
    }
    bool Predict(const unsigned char* a,const unsigned char* b,float x,float y,float& dx,float& dy) {
        if(!cached || std::memcmp(cachedGray[0].data(),a,W*H)!=0 ||
            std::memcmp(cachedGray[1].data(),b,W*H)!=0) {
        cached=false;
        for(int i=0;i<2;i++) {
            const auto* src=i?b:a;
            std::memcpy(cachedGray[i].data(),src,W*H);
            for(UINT p=0;p<W*H;p++)rgba[p]=0xff000000u|0x010101u*src[p];
            context->UpdateSubresource(inputs[i].Get(),0,nullptr,rgba.data(),W*4,0);
        }
        engine->Estimate(context.Get(),views[0].Get(),views[1].Get());
        ID3D11ShaderResourceView* flow[]={engine->Forward(),engine->Backward()};
        for(int i=0;i<2;i++) {
            ComPtr<ID3D11Resource> src;flow[i]->GetResource(&src);
            context->CopyResource(staging[i].Get(),src.Get());
        }
        ComPtr<ID3D11Resource> cutResource;engine->CutInfo()->GetResource(&cutResource);
        context->CopyResource(cutStaging.Get(),cutResource.Get());
        context->End(fence.Get()); context->Flush();
        auto start=GetTickCount64();
        for(;;) {
            HRESULT hr=context->GetData(fence.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH);
            if(hr==S_OK)break;
            if(hr!=S_FALSE || GetTickCount64()-start>250)
                throw std::runtime_error("GPU tracking flow fence timeout.");
            Sleep(1);
        }
        for(int i=0;i<2;i++) {
            D3D11_MAPPED_SUBRESOURCE map{};
            Check(context->Map(staging[i].Get(),0,D3D11_MAP_READ,0,&map),"Tracking field map.");
            for(UINT row=0;row<GH;row++)std::memcpy(fields[i].data()+row*GW,
                static_cast<const char*>(map.pData)+row*map.RowPitch,GW*sizeof(Vector));
            context->Unmap(staging[i].Get(),0);
        }
        D3D11_MAPPED_SUBRESOURCE cutMap{};
        Check(context->Map(cutStaging.Get(),0,D3D11_MAP_READ,0,&cutMap),"Tracking cut map.");
        Vector cutValue{};std::memcpy(cutValue.data(),cutMap.pData,sizeof(Vector));
        context->Unmap(cutStaging.Get(),0);cut=cutValue[3]>.5f;cached=true;
        }
        if(cut)return false;
        const int gx=static_cast<int>(std::round((x-4)/8)),gy=static_cast<int>(std::round((y-4)/8));
        float sum=0;dx=dy=0;int accepted=0;
        for(int yy=gy-1;yy<=gy+1;yy++)for(int xx=gx-1;xx<=gx+1;xx++) {
            if(xx<0 || yy<0 || xx>=static_cast<int>(GW) || yy>=static_cast<int>(GH))continue;
            const auto& f=fields[0][yy*GW+xx];
            if(f[3]<.55f || f[2]>.12f || !std::isfinite(f[0]) || !std::isfinite(f[1]))continue;
            int bx=xx+static_cast<int>(std::round(f[0]/8)),by=yy+static_cast<int>(std::round(f[1]/8));
            if(bx<0 || by<0 || bx>=static_cast<int>(GW) || by>=static_cast<int>(GH))continue;
            const auto& g=fields[1][by*GW+bx];
            if(g[3]<.55f || std::hypot(f[0]+g[0],f[1]+g[1])>2)continue;
            float weight=std::min(f[3],g[3]);
            dx+=f[0]*weight;dy+=f[1]*weight;sum+=weight;++accepted;
        }
        if(accepted<3 || sum<1.5f)return false;
        dx/=sum;dy/=sum;
        return std::isfinite(dx)&&std::isfinite(dy)&&std::hypot(dx,dy)<=91;
    }
};
}
extern "C" {
__declspec(dllexport) void* __cdecl cv_flow_tracker_open() noexcept {
    try {return new TrackingFlowSession();} catch(...) {return nullptr;}
}
__declspec(dllexport) int __cdecl cv_flow_tracker_predict(void* h,const unsigned char* a,
    const unsigned char* b,int length,float x,float y,float* dx,float* dy) noexcept {
    if(!h || !a || !b || length!=512*288 || !dx || !dy ||
       !std::isfinite(x)||!std::isfinite(y)||x<0||x>=512||y<0||y>=288)return -1;
    try {return static_cast<TrackingFlowSession*>(h)->Predict(a,b,x,y,*dx,*dy)?0:1;}
    catch(...) {return -1;}
}
__declspec(dllexport) void __cdecl cv_flow_tracker_close(void* h) noexcept {
    delete static_cast<TrackingFlowSession*>(h);
}
}
