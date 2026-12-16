// Phase 4 native Direct3D11 GPU compositor. This builds into the Phase 3
// CrypticVideo.GpuDecode.dll and consumes its persistent libavcodec
// D3D11VA decoder instances. Normal playback stays entirely GPU-resident;
// an opt-in parity tool can read back an isolated diagnostic frame.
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
// Realtime rendering never reads back. An opt-in diagnostic API captures a
// single finished output through a temporary bounded staging texture.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi1_6.h>
#include <chrono>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <cstddef>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <vector>
#include <utility>
#include <atomic>
#include <limits>
#include <new>
#include <bcrypt.h>
#include <filesystem>
#include <fstream>
using Microsoft::WRL::ComPtr;
#include "GpuExportEncoder.h"
#include "GpuScopes.h"
#include "GpuOpticalFlow.h"
#include "GpuVectorRaster.h"

extern "C" {
int __cdecl cv_gpu_open_compositor(const wchar_t*, int, int, void**) noexcept;
int __cdecl cv_gpu_open_hdr_compositor(const wchar_t*,int,int,int,void**) noexcept;
int __cdecl cv_gpu_open_export_compositor(const wchar_t*,int,int,int,void**) noexcept;
int __cdecl cv_gpu_open_mixed_hdr_source(const wchar_t*,int,int,int,void**) noexcept;
int __cdecl cv_gpu_decode(void*, double, int, double*, int*) noexcept;
int __cdecl cv_gpu_decode_export(void*, double, int, double*, int*) noexcept;
int __cdecl cv_gpu_decode_bracket(void*,double,void (__cdecl *)(void*,int,double,int),void*) noexcept;
int __cdecl cv_gpu_decode_scrub(void*,double,int,double*,int*,int,int64_t*) noexcept;
void* __cdecl cv_gpu_shared_handle(void*, int) noexcept;
const wchar_t* __cdecl cv_gpu_error(void*) noexcept;
void __cdecl cv_gpu_close(void*) noexcept;
bool __cdecl cv_gpu_pool_info(void*,LUID,uint64_t*) noexcept;
bool __cdecl cv_gpu_prepare_reuse(void*) noexcept;
bool __cdecl cv_gpu_prepare_handoff(void*) noexcept;
int __cdecl cv_gpu_prepare_boundary(void*,double,int) noexcept;
bool __cdecl cv_gpu_decoder_adapter(void*,LUID*) noexcept;
double __cdecl cv_gpu_input_wait_ms(void*) noexcept;
}
namespace {
thread_local std::wstring gOpenFailure;
constexpr int kPoolSize = 3;
constexpr int kMaxStages = 12;
// Exact stage-local condition identities. At most two events per each
// of eighteen exposure samples; repeated pair identities are deduplicated.
struct FlowWitnessEvent { double lower,upper; uint32_t kind,padding; };
struct FlowWitnessStage {
    uint32_t flags{},count{};
    std::array<FlowWitnessEvent,36> events{};
    void Record(uint32_t kind,double lower,double upper) {
        flags|=kind;
        for(uint32_t k=0;k<count;k++)
            if(events[k].kind==kind && events[k].lower==lower && events[k].upper==upper)return;
        if(count>=events.size())throw std::runtime_error("Optical flow event budget exceeded.");
        events[count++]={lower,upper,kind,0};
    }
};
static_assert(sizeof(FlowWitnessEvent)==24 && sizeof(FlowWitnessStage)==872,"Flow witness wire layout");
constexpr int kMaxDecoders = 4;
constexpr DWORD kGpuTimeoutMs = 250;

struct GpuAllocationError : std::runtime_error {
    using std::runtime_error::runtime_error;
};
void Check(HRESULT hr, const char* text) {
    if(hr==E_OUTOFMEMORY)throw GpuAllocationError(text);
    if (FAILED(hr)) throw std::runtime_error(
        std::string(text) + " (D3D11 error " + std::to_string(
            static_cast<unsigned int>(hr)) + ")");
}
struct Float4 { float x, y, z, w; };
struct alignas(16) LayerConstants {
    Float4 transform,colour,colour2,mask,transition,maskControl;
    Float4 advancedColour,spatialEffects,additional,operation;
    Float4 polygon[8];
    Float4 effects[4];
    Float4 maskBank[3640];
    struct OrderedEffect { Float4 value,first,second,flags; } ordered[32];
    Float4 flowTiming,flowControl,flowSamples0,flowSamples1,flowAltSamples0,flowAltSamples1;
    int32_t flowPrefixSlots[8];
    struct FlowPrefixValue { Float4 value,second; } flowPrefixValues[144];
};
static_assert(sizeof(LayerConstants) == 65376,
    "Managed GpuLayerConstants must match 65376-byte native wire layout");

// All shaders are assembled from literals, never user-controlled filter text.
// Source images and output textures are GPU-resident throughout this path.
constexpr char kShader[] = R"HLSL(
Texture2D BaseImage  : register(t0);
Texture2D LayerImage : register(t1);
Texture2D<float2> MaskImage : register(t2);
Texture2D OriginalImage : register(t4);
Texture3D<float4> GradeLut : register(t5);
Texture2DArray<float> DenseAlpha : register(t6);
Buffer<float4> MaskBank : register(t3);
SamplerState LinearSampler : register(s0);
cbuffer Params : register(b0) {
    float4 Transform;       // pan X/Y, zoom, radians
    float4 Grade;           // opacity, exposure, contrast, saturation
    float4 Grade2;          // gamma, blend mode, mask shape, invert
    float4 Mask;            // centre, width, height
    float4 Transition;      // kind, entrance, exit, feather
    float4 MaskControl;     // mask feather, reserved
    float4 AdvancedColour;  // temperature, tint, vibrance, reserved
    float4 SpatialEffects;  // preset blur, sharpen, grayscale, sepia
    float4 Additional;      // viewer-only monitor mode, SDR threshold; final active stage
    float4 Operation;       // 0 media / 1 adjustment, polygon count
    float4 Polygon[8];     // 16 vertices (x,y pairs)
    float4 Effects[4];     // kind, animated amount, optional parameter 1 and 2
};
struct VSOut { float4 position : SV_POSITION; float2 uv : TEXCOORD0; };
VSOut VSMain(uint vertex : SV_VertexID) {
    float2 pos = vertex == 0 ? float2(-1,-1) :
        vertex == 1 ? float2(-1,3) : float2(3,-1);
    VSOut o;
    o.position=float4(pos,0,1);
    o.uv=float2((pos.x+1)*.5,(1-pos.y)*.5);
    return o;
}
float3 Blend(float3 base,float3 top,int mode) {
    if (mode==1) return base*top;
    if (mode==2) return 1-(1-base)*(1-top);
    if (mode==3) return lerp(base*top*2,
        1-2*(1-base)*(1-top),step(.5,base));
    if (mode==4) {
        float3 dark=base-(1-2*top)*base*(1-base);
        float3 light=base+(2*top-1)*(sqrt(max(0,base))-base);
        return lerp(dark,light,step(.5,top));
    }
    if (mode==5) return lerp(2*base*top,
        1-2*(1-base)*(1-top),step(.5,top));
    if (mode==6) return saturate(base+top);
    if (mode==7) return saturate(base-top);
    if (mode==8) return abs(base-top);
    if (mode==9) return max(base,top);
    if (mode==10) return min(base,top);
    if (mode==11) return saturate(base/max(.001,1-top));
    if (mode==12) return saturate(1-(1-base)/max(.001,top));
    return top;
}
float2 Vertex(int i) {
    float4 p=Polygon[min(7,i/2)];
    return (i%2)==0?p.xy:p.zw;
}
float PolygonCoverage(float2 uv,float feather) {
    int n=(int)Operation.y;
    bool inside=false;
    float distanceEdge=1000;
    [loop] for(int i=0;i<16;i++) {
        if(i>=n)break;
        float2 a=Vertex(i),b=Vertex((i+1)%n);
        if((a.y>uv.y)!=(b.y>uv.y)) {
            float cross=a.x+(uv.y-a.y)*(b.x-a.x)/
                (abs(b.y-a.y)<.00001?.00001:(b.y-a.y));
            if(uv.x<cross)inside=!inside;
        }
        float2 edge=b-a;
        float projection=saturate(dot(uv-a,edge)/max(.000001,dot(edge,edge)));
        distanceEdge=min(distanceEdge,length(uv-(a+projection*edge)));
    }
    float signedDistance=inside?distanceEdge:-distanceEdge;
    return smoothstep(-feather,feather,signedDistance);
}
float MaskCoverage(float2 uv) {
    int kind=(int)Grade2.z;
    if(kind==0)return 1;
    float feather=max(.00001,MaskControl.x);
    float coverage=1;
    if(kind==3)coverage=PolygonCoverage(uv,feather);
    else {
        float2 halfSize=max(Mask.zw*.5,.0001);
        float2 v=uv-Mask.xy;
        float d=kind==2
            ?(length(v/halfSize)-1)*min(halfSize.x,halfSize.y)
            :max(abs(v.x)-halfSize.x,abs(v.y)-halfSize.y);
        coverage=1-smoothstep(-feather,feather,d);
    }
    return Grade2.w>.5?1-coverage:coverage;
}
// Same normalized coverage equations as ClipMaskFilterBuilder.
// Keep the old single-mask slots only for native diagnostic clients using
// ABI 19; managed rendering always sends the bank count for active masks.
float BankMaskCoverage(float2 uv,int index,int offset) {
    float4 header=MaskBank[offset+index];
    int kind=(int)header.x;
    int first=offset+8+index*128;
    float alpha=0;
    if(kind==4) {
        // Analytic coverage uses the legacy integer-pixel origin.
        // Dense planes instead use the software rasterizer's pixel centres.
        float2 centre=uv+.5/max(MaskControl.zw,float2(1,1));
        alpha=DenseAlpha.SampleLevel(LinearSampler,float3(centre,MaskBank[first].x),0);
    } else if(kind==3) {
        float4 bounds=MaskBank[offset+4+index];
        if(any(uv<bounds.xy)||any(uv>bounds.zw)) return header.w<0?1:0;
        int count=clamp((int)abs(header.w),3,128);
        bool inside=false;
        float nearest=1000, feather=0;
        [loop] for(int j=0;j<128;j++) {
            if(j>=count) break;
            float4 point=MaskBank[first+j];
            int next=point.w>0?clamp((int)point.w-1,0,count-1):(j+1)%count;
            float2 a=point.xy,b=MaskBank[first+next].xy;
            if((a.y>uv.y)!=(b.y>uv.y)) {
                float cross=a.x+(uv.y-a.y)*(b.x-a.x)/(b.y-a.y);
                if(uv.x<cross) inside=!inside;
            }
            float2 edge=b-a;
            float projection=saturate(dot(uv-a,edge)/max(1e-12,dot(edge,edge)));
            float distance=length(uv-a-projection*edge);
            if(distance<nearest) {nearest=distance;feather=lerp(point.z,MaskBank[first+next].z,projection);}
        }
        float signedDistance=inside?nearest:-nearest;
        alpha=feather<=1e-7?(inside?1:0):smoothstep(-feather,feather,signedDistance);
    } else {
        float4 bounds=MaskBank[offset+4+index];
        float2 halfSize=max(bounds.zw*.5,.0001);
        float2 v=abs(uv-bounds.xy);
        float signedDistance=kind==2?1-length(v/halfSize):
            min(halfSize.x-v.x,halfSize.y-v.y);
        float feather=MaskBank[first].z;
        alpha=feather<1e-7?(signedDistance>0?1:0):saturate(signedDistance/feather);
    }
    return header.w<0?1-alpha:alpha;
}
float MaskGroup(float2 uv,int application) {
    int count=clamp((int)Operation.z,0,4);
    if(count==0) return application==0?MaskCoverage(uv):1;
    float coverage=1;
    bool found=false;
    [loop] for(int j=0;j<4;j++) {
        if(j>=count) break;
        float4 header=MaskBank[j];
        if((int)header.z!=application) continue;
        float next=BankMaskCoverage(uv,j,0);
        int shutterCount=1;
        [loop] for(int sample=1;sample<7;sample++) {
            int offset=sample*520;
            if(MaskBank[offset+j].x<=0)break;
            next+=BankMaskCoverage(uv,j,offset);
            shutterCount++;
        }
        next/=shutterCount;
        int combine=(int)header.y;
        if(!found) {coverage=combine==1?1-next:next;found=true;}
        else if(combine==1) coverage=min(coverage,1-next);
        else if(combine==2) coverage=min(coverage,next);
        else coverage=max(coverage,next);
    }
    return coverage;
}
float Reveal(float axis,float progress,float softness) {
    if(progress<=0)return 0;
    if(progress>=1)return 1;
    float span=max(.00001,softness);
    return smoothstep(axis-span*.5,axis+span*.5,progress);
}
float TransitionCoverage(float2 uv) {
    int kind=(int)Transition.x;
    float a=saturate(Transition.y),b=saturate(Transition.z);
    if(kind==0)return 1;
    if(kind==1)return a*b;
    // Slides/whips and zoom transitions move/scale the picture; FFmpeg
    // does not add a second dissolve alpha ramp to these motion effects.
    if(kind>=11)return 1;
    float axis=uv.x;
    if(kind==3)axis=1-uv.x;
    if(kind==4)axis=uv.y;
    if(kind==5)axis=1-uv.y;
    if(kind==6)axis=(uv.x+uv.y)*.5;
    if(kind==7)axis=1-(uv.x+uv.y)*.5;
    if(kind==8 || kind==9) {
        float radius=length(uv-.5)*1.41421356;
        axis=kind==8?radius:1-radius;
    }
    if(kind==10) {
        float angle=atan2(uv.y-.5,uv.x-.5);
        axis=frac((angle+6.2831853)/6.2831853);
    }
    return Reveal(axis,a,Transition.w)*Reveal(axis,b,Transition.w);
}
float2 ShiftForMotion(int kind,float entering,float exiting) {
    float into=1-entering,away=1-exiting;
    if(kind>=17) {into=into*into*into;away=away*away*away;}
    if(kind==11 ||kind==17)return float2(into-away,0); // left
    if(kind==12 ||kind==18)return float2(away-into,0); // right
    if(kind==13)return float2(0,into-away);
    if(kind==14)return float2(0,away-into);
    return float2(0,0);
}
float3 Sepia(float3 rgb) {
    return saturate(float3(
        dot(rgb,float3(.393,.769,.189)),
        dot(rgb,float3(.349,.686,.168)),
        dot(rgb,float3(.272,.534,.131))));
}
float3 SimpleColour(float3 rgb,float2 uv) {
    float3 over=rgb*exp2(Grade.y);
    over=(over-.5)*Grade.z+.5;
    float lum=dot(over,float3(.2126,.7152,.0722));
    over=lerp(float3(lum,lum,lum),over,Grade.w);
    over=pow(saturate(over),1/max(.01,Grade2.x));
    over+=float3(AdvancedColour.x*.16,
        -AdvancedColour.y*.13,-AdvancedColour.x*.16);
    float chroma=max(over.r,max(over.g,over.b))-
        min(over.r,min(over.g,over.b));
    over=lerp(float3(lum,lum,lum),over,
        saturate(1+AdvancedColour.z*chroma));
    if(SpatialEffects.z>.5) {
        float y=dot(over,float3(.2126,.7152,.0722));
        over=float3(y,y,y);
    }
    if(SpatialEffects.w>.5)over=Sepia(over);
    [unroll] for(int i=0;i<4;i++) {
        int kind=(int)Effects[i].x;
        float n=Effects[i].y;
        if(kind==1) {
            float y=dot(over,float3(.2126,.7152,.0722));
            over=lerp(over,float3(y,y,y),saturate(n));
        }
        if(kind==2)over=lerp(over,Sepia(over),saturate(n));
        if(kind==3)over*=exp2(n);
        if(kind==4)over=(over-.5)*n+.5;
        if(kind==5) {
            float y=dot(over,float3(.2126,.7152,.0722));
            over=lerp(float3(y,y,y),over,n);
        }
        if(kind==6)over=pow(saturate(over),1/max(.01,n));
        if(kind==7) {
            float y=dot(over,float3(.2126,.7152,.0722));
            over=lerp(float3(y,y,y),over,1+n*.4);
        }
        if(kind==10) {
            float2 d=uv-Effects[i].zw;
            over*=1-n*min(1,2*dot(d,d));
        }
        if(kind==11) {
            float2 d=uv-Effects[i].zw;
            float2 ghost=uv-(1-Effects[i].zw);
            float intensity=n*(.65*exp(-180*dot(d,d))+
                .25*exp(-14*dot(d,d))+.10*exp(-100*dot(ghost,ghost)));
            over=lerp(over,float3(1,.85,.55),intensity);
        }
    }
    return saturate(over);
}
// Five-tap cross filter, radius in canvas texels, bounded per frame.
// The native backend reserves only one spatial effect per clip.
float3 SpatialSample(float2 uv,float radius,float sharpen,bool adjustment) {
    uint width,height;
    if(adjustment)BaseImage.GetDimensions(width,height);
    else LayerImage.GetDimensions(width,height);
    float2 texel=float2(1.0/max(1,width),1.0/max(1,height));
    float4 center=adjustment?BaseImage.Sample(LinearSampler,uv)
        :LayerImage.Sample(LinearSampler,uv);
    if(radius<=.001 && sharpen<=.001)return center.rgb;
    float r=max(radius,1);
    float3 sample1=adjustment?
        BaseImage.Sample(LinearSampler,uv+float2(texel.x*r,0)).rgb:
        LayerImage.Sample(LinearSampler,uv+float2(texel.x*r,0)).rgb;
    float3 sample2=adjustment?
        BaseImage.Sample(LinearSampler,uv-float2(texel.x*r,0)).rgb:
        LayerImage.Sample(LinearSampler,uv-float2(texel.x*r,0)).rgb;
    float3 sample3=adjustment?
        BaseImage.Sample(LinearSampler,uv+float2(0,texel.y*r)).rgb:
        LayerImage.Sample(LinearSampler,uv+float2(0,texel.y*r)).rgb;
    float3 sample4=adjustment?
        BaseImage.Sample(LinearSampler,uv-float2(0,texel.y*r)).rgb:
        LayerImage.Sample(LinearSampler,uv-float2(0,texel.y*r)).rgb;
    float3 blur=(center.rgb*4+sample1+sample2+sample3+sample4)/8;
    if(sharpen>.001)return saturate(center.rgb+
        (center.rgb-blur)*sharpen);
    return blur;
}
// Bounded spatial operations use the fitted canvas texel size rather than
// the source's encoded dimensions. The managed plan admits only a static,
// first spatial filter with a neutral legacy/base grade.
float4 SampleEffectSource(float2 uv,bool adjustment) {
    return adjustment?BaseImage.Sample(LinearSampler,uv):
        LayerImage.Sample(LinearSampler,uv);
}
float4 ExpandedSpatialSample(float2 uv,float2 texel,bool adjustment,float4 effect,float sourceScale) {
    // The scale is explicit: viewer Additional.x is a monitoring mode,
    // not a source pixel scale.
    float2 referenceTexel=sourceScale>0?sourceScale*texel:float2(1.0/960.0,1.0/540.0);
    float4 original=SampleEffectSource(uv,adjustment);
    int kind=(int)effect.x;
    float amount=effect.y;
    if(amount<=.000001)return original;
    if(kind==12 || kind==13) {
        float angle=effect.z*3.141592653589793/180;
        float2 direction=amount*float2(cos(angle),sin(angle))*referenceTexel;
        if(kind==13) {
            original.r=SampleEffectSource(uv+direction,adjustment).r;
            original.b=SampleEffectSource(uv-direction,adjustment).b;
        } else {
            float3 total=0;
            [unroll] for(int j=-4;j<=4;j++)
                total+=SampleEffectSource(uv+direction*(j/4.0),adjustment).rgb;
            original.rgb=total/9;
        }
    }
    if(kind==14) {
        float2 target=effect.zw+.5*texel;
        float3 total=0;
        [unroll] for(int j=0;j<5;j++)
            total+=SampleEffectSource(lerp(uv,target,amount*j/4.0),adjustment).rgb;
        original.rgb=total/5;
    }
    if(kind==15) {
        float phase=effect.w*3.141592653589793/180;
        float x=amount*sin(2*3.141592653589793*(uv.y-.5*texel.y)*effect.z+phase);
        original=SampleEffectSource(uv+float2(x*referenceTexel.x,0),adjustment);
    }
    return original;
}
// Dedicated ordered SDR raster pass. t1 is the preceding straight-alpha
// image; t0 is the original input only for the second diffusion pass.
// Intermediate surfaces quantize to 8-bit, as does the software RGB stack.
float ShadowAlpha(float2 uv,float2 texel) {
    if(any(uv<.5*texel)||any(uv>1-.5*texel))return 0;
    return LayerImage.Sample(LinearSampler,uv).a;
}
// Discrete, normalized Gaussian with bilinear pairing of adjacent taps.
// Sampling actual raster texels avoids the old sparse reference-pixel kernel.
float4 DiffusionSample(float2 uv,float2 axis,float sigma) {
    if(sigma<.15)return LayerImage.Sample(LinearSampler,uv);
    int radius=min(384,(int)ceil(3*sigma));
    float4 sum=LayerImage.Sample(LinearSampler,uv);
    float total=1;
    [loop] for(int k=1;k<=radius;k+=2) {
        float x=(float)k;
        float w0=exp(-.5*x*x/(sigma*sigma));
        float w1=k<radius?exp(-.5*(x+1)*(x+1)/(sigma*sigma)):0;
        float w=w0+w1;
        float offset=x+w1/max(w,1e-12);
        sum+=(LayerImage.SampleLevel(LinearSampler,uv+axis*offset,0)+
              LayerImage.SampleLevel(LinearSampler,uv-axis*offset,0))*w;
        total+=2*w;
    }
    return sum/total;
}
float QualifierRange(float x,float lo,float hi,float feather) {
    if(feather<=0) return x>=lo && x<=hi ? 1.0 : 0.0;
    return min(lo==0 ? 1.0 : saturate((x-lo+feather)/feather),
               hi==1 ? 1.0 : saturate((hi-x+feather)/feather));
}
float3 QualifierSecondary(float3 rgb,float4 effect,float4 q,float4 correction) {
    float hi=max(rgb.r,max(rgb.g,rgb.b)),lo=min(rgb.r,min(rgb.g,rgb.b));
    float d=hi-lo,light=(hi+lo)*.5;
    float sat=d>0 ? saturate(d/max(.000001,1-abs(2*light-1))) : 0;
    float hue=0;
    if(d>0) hue=fmod(360+60*(hi==rgb.r ? (rgb.g-rgb.b)/d :
        hi==rgb.g ? 2+(rgb.b-rgb.r)/d : 4+(rgb.r-rgb.g)/d),360.0);
    float distance=abs(hue-effect.z);
    distance=min(distance,360-distance);
    float weight=effect.w>=180 ? 1.0 : q.x<=0 ?
        (distance<=effect.w ? 1.0 : 0.0) : saturate((effect.w+q.x-distance)/q.x);
    weight*=QualifierRange(sat,q.y,q.z,q.w)*QualifierRange(light,correction.x,correction.y,q.w);
    light=saturate(light+effect.y);
    sat=saturate(sat*correction.w);
    hue=fmod(hue+correction.z+360,360.0);
    float3 k=fmod(float3(0,8,4)+hue/30,12.0);
    float3 changed=light-sat*min(light,1-light)*clamp(min(k-3,9-k),-1,1);
    return saturate(lerp(rgb,changed,weight));
}
// Natural cubic interpolation for the fixed five grading knots.
float GradeCurve(float input,float3 offsets) {
    float code=round(saturate(input)*65535);
    if(code>=65535)return 1;
    float3 second=float3(offsets.y-2*offsets.x,offsets.x+offsets.z-2*offsets.y,offsets.y-2*offsets.z);
    float3 m=float3(dot(second,float3(15,-4,1)),dot(second,float3(-4,16,-4)),dot(second,float3(1,-4,15)))/56;
    int segment=code>=49151?3:code>=32767?2:code>=16383?1:0;
    float start=segment==3?49151:segment==2?32767:segment==1?16383:0;
    float t=(code-start)*4/65535,a=1-t;
    float y0=segment==0?0:segment==1?.25+offsets.x:segment==2?.5+offsets.y:.75+offsets.z;
    float y1=segment==0?.25+offsets.x:segment==1?.5+offsets.y:segment==2?.75+offsets.z:1;
    float m0=segment==0?0:segment==1?m.x:segment==2?m.y:m.z;
    float m1=segment==0?m.x:segment==1?m.y:segment==2?m.z:0;
    return floor(saturate(a*y0+t*y1+(a*a*a-a)*m0+(t*t*t-t)*m1)*65535)/65535;
}
float3 GradeWheels(float3 rgb,float3 lift,float3 mid,float3 gain) {
    float l=max(rgb.r,max(rgb.g,rgb.b))+min(rgb.r,min(rgb.g,rgb.b));
    float a=saturate((.333-l)*4+.5),b=saturate((l-.333)*4+.5)*saturate((1-l-.333)*4+.5),
        c=saturate((l+.333-1)*4+.5);
    return round(saturate(rgb+.7*(a*lift+b*mid+c*gain))*65535)/65535;
}
float3 GradeCube(float3 rgb) {
    uint w,h,d; GradeLut.GetDimensions(w,h,d);
    float3 p=saturate(rgb)*(w-1);
    int3 lo=(int3)floor(p),hi=min(lo+1,int3(w-1,h-1,d-1));
    float3 f=frac(p);
    float3 c0=GradeLut.Load(int4(lo,0)).rgb, c7=GradeLut.Load(int4(hi,0)).rgb;
    float3 ca,cb; float first,middle,last;
    if(f.x>=f.y && f.y>=f.z) {
        ca=GradeLut.Load(int4(hi.x,lo.y,lo.z,0)).rgb;cb=GradeLut.Load(int4(hi.x,hi.y,lo.z,0)).rgb;
        first=f.x;middle=f.y;last=f.z;
    } else if(f.x>=f.z && f.z>=f.y) {
        ca=GradeLut.Load(int4(hi.x,lo.y,lo.z,0)).rgb;cb=GradeLut.Load(int4(hi.x,lo.y,hi.z,0)).rgb;
        first=f.x;middle=f.z;last=f.y;
    } else if(f.z>=f.x && f.x>=f.y) {
        ca=GradeLut.Load(int4(lo.x,lo.y,hi.z,0)).rgb;cb=GradeLut.Load(int4(hi.x,lo.y,hi.z,0)).rgb;
        first=f.z;middle=f.x;last=f.y;
    } else if(f.y>=f.x && f.x>=f.z) {
        ca=GradeLut.Load(int4(lo.x,hi.y,lo.z,0)).rgb;cb=GradeLut.Load(int4(hi.x,hi.y,lo.z,0)).rgb;
        first=f.y;middle=f.x;last=f.z;
    } else if(f.y>=f.z && f.z>=f.x) {
        ca=GradeLut.Load(int4(lo.x,hi.y,lo.z,0)).rgb;cb=GradeLut.Load(int4(lo.x,hi.y,hi.z,0)).rgb;
        first=f.y;middle=f.z;last=f.x;
    } else {
        ca=GradeLut.Load(int4(lo.x,lo.y,hi.z,0)).rgb;cb=GradeLut.Load(int4(lo.x,hi.y,hi.z,0)).rgb;
        first=f.z;middle=f.y;last=f.x;
    }
    return floor(saturate(c0+(ca-c0)*first+(cb-ca)*middle+(c7-cb)*last)*65535)/65535;
}
float4 PSStack(VSOut i):SV_TARGET {
    float2 uv=i.uv;
    float2 texel=1.0/MaskControl.zw;
    float scale=Additional.x>0?Additional.x:MaskControl.z/960.0;
    float2 referenceTexel=Additional.x>0?scale*texel:float2(1.0/960.0,1.0/540.0);
    float4 effect=Effects[0];
    int kind=(int)effect.x;
    float amount=effect.y;
    float4 original=LayerImage.Sample(LinearSampler,uv);
    if(Operation.w==33)return float4(GradeWheels(original.rgb,Polygon[1].xyz,Polygon[2].xyz,Polygon[3].yzw),original.a);
    if(Operation.w==34) {
        float3 rgb=float3(GradeCurve(original.r,Polygon[1].xyz),GradeCurve(original.g,Polygon[2].xyz),GradeCurve(original.b,Polygon[3].yzw));
        return float4(GradeCurve(rgb.r,Polygon[0].yzw),GradeCurve(rgb.g,Polygon[0].yzw),GradeCurve(rgb.b,Polygon[0].yzw),original.a);
    }
    if(Operation.w==35)return float4(GradeCube(original.rgb),original.a);
    if(Operation.w==32) {
        float3 rgb=original.rgb;
        // Match the 16-bit reference boundary after each ordered slot.
        if(Operation.z>=1)rgb=round(QualifierSecondary(rgb,Polygon[0],Polygon[1],Polygon[2])*65535)/65535;
        if(Operation.z>=2)rgb=round(QualifierSecondary(rgb,Polygon[3],Polygon[4],Polygon[5])*65535)/65535;
        if(Operation.z>=3)rgb=round(QualifierSecondary(rgb,Polygon[6],Polygon[7],Effects[0])*65535)/65535;
        if(Operation.z>=4)rgb=round(QualifierSecondary(rgb,Effects[1],Effects[2],Effects[3])*65535)/65535;
        return float4(rgb,original.a);
    }
    if(kind==32)return float4(QualifierSecondary(original.rgb,effect,Polygon[0],Polygon[1]),original.a);
    if(kind==31)return lerp(BaseImage.Sample(LinearSampler,uv),original,amount);
    if(kind==30) {
        // Internal history accumulation: running weighted mean in FP16.
        if(amount>=1)return original;
        return float4(lerp(BaseImage.Sample(LinearSampler,uv).rgb,original.rgb,amount),original.a);
    }
    if(kind==28 || kind==29) {
        float priorWeight=kind==28?7.0/12.0:2.0/3.0;
        return float4(lerp(original.rgb,BaseImage.Sample(LinearSampler,uv).rgb,amount*priorWeight),original.a);
    }
    if(kind==8 || kind==17 || kind==18 || kind==25) {
        float sigma=kind==25?10.0:(kind==8?max(.001,amount):clamp(effect.z,1.0,32.0));
        if(kind!=8)sigma*=scale;
        float2 kernelTexel=texel;
        if(Operation.w<1.5) {
            float4 horizontal=DiffusionSample(uv,float2(kernelTexel.x,0),sigma);
            if(kind!=8)horizontal.a=original.a;
            return horizontal;
        }
        float4 input=BaseImage.Sample(LinearSampler,uv);
        float4 vertical=DiffusionSample(uv,float2(0,kernelTexel.y),sigma);
        if(kind==8)return vertical;
        float3 blurred=vertical.rgb;
        if(kind==25) {
            float weight=amount*saturate((abs(uv.y-.5*texel.y-effect.z)-effect.w*.5)/max(.05,.5-effect.w*.5));
            return float4(lerp(input.rgb,blurred,weight),input.a);
        }
        float3 screen=1-(1-input.rgb)*(1-blurred);
        float3 strength=kind==18?float3(amount,0,0):float3(amount,amount,amount);
        return float4(saturate(lerp(input.rgb,screen,strength)),input.a);
    }
    if(abs(amount)<.000001 && kind!=5)return original;
    if(kind>=12 && kind<=15)
        return ExpandedSpatialSample(uv,texel,false,effect,Additional.x);
    float2 d=uv-.5*texel-effect.zw;
    if(kind==10)original.rgb*=1-amount*min(1,2*dot(d,d));
    if(kind==11) {
        float2 ghost=uv-.5*texel-(1-effect.zw);
        float intensity=amount*(.65*exp(-180*dot(d,d))+
            .25*exp(-14*dot(d,d))+.10*exp(-100*dot(ghost,ghost)));
        original.rgb=lerp(original.rgb,float3(1,.85,.55),intensity);
    }
    if(kind==16) {
        float angle=effect.w*3.141592653589793/180;
        float2 pos=uv-effect.z*float2(cos(angle),sin(angle))*referenceTexel;
        float2 spread=3*referenceTexel;
        float soft=(ShadowAlpha(pos,texel)+ShadowAlpha(pos+float2(spread.x,0),texel)+
            ShadowAlpha(pos-float2(spread.x,0),texel)+ShadowAlpha(pos+float2(0,spread.y),texel)+
            ShadowAlpha(pos-float2(0,spread.y),texel))/5;
        float combined=original.a+amount*soft*(1-original.a);
        original.rgb*=original.a/max(1.0/255.0,combined);
        original.a=combined;
    }
    if(kind>=1 && kind<=7) {
        const bool hdr=Additional.y>.5;
        const float3 weights=hdr?float3(.2627,.6780,.0593):float3(.2126,.7152,.0722);
        float y=dot(original.rgb,weights);
        if(hdr && (kind==4 || kind==6)) {
            // eq changes the Y' plane; retain the original chroma.
            float code=(y*876.0+64.0)/1023.0;
            float result=kind==4?saturate((code-.5)*amount+.5):pow(saturate(code),1/max(.01,amount));
            original.rgb+=((result*1023.0-64.0)/876.0-y).xxx;
            return saturate(original);
        }
        if(kind==1)original.rgb=lerp(original.rgb,y.xxx,saturate(amount));
        if(kind==2)original.rgb=lerp(original.rgb,Sepia(original.rgb),saturate(amount));
        if(kind==3)original.rgb*=exp2(amount);
        if(kind==4)original.rgb=(original.rgb-.5)*amount+.5;
        if(kind==5)original.rgb=lerp(y.xxx,original.rgb,amount);
        if(kind==6)original.rgb=pow(saturate(original.rgb),1/max(.01,amount));
        if(kind==7)original.rgb=lerp(y.xxx,original.rgb,1+amount*.4);
    }
    if(kind==19 || kind==20) {
        // Shared version-1 hash, exact integer arithmetic on both backends.
        uint cell=max(1u,(uint)floor(effect.z*scale+.5));
        uint2 xy=(uint2)i.position.xy/cell;
        uint phase=(uint)max(0,effect.w)%65521u;
        uint h=(xy.x*257u+xy.y*911u+phase*3571u)%65521u;
        h=(h*h+12345u)%65521u;
        h=(h*25173u+13849u)%65521u;
        float noise=2.0*(float)h/65521.0-1.0;
        original.rgb+=amount*.01*noise;
    }
    if(kind==21) {
        float2 offset=uv-.5;
        float2 pixel=offset*MaskControl.zw;
        float radius2=dot(pixel,pixel)/max(1.0,dot(MaskControl.zw*.5,MaskControl.zw*.5));
        float2 pos=.5+offset*(1+amount*radius2+effect.z*radius2*radius2);
        if(any(pos<.5*texel)||any(pos>1-.5*texel))return float4(0,0,0,0);
        return LayerImage.Sample(LinearSampler,pos);
    }
    if(kind==23) {
        int block=max(1,(int)floor(amount*scale+.5));
        if(block<=1)return original;
        int2 p=int2(i.position.xy);
        int2 size=int2(MaskControl.zw);
        int2 blocks=(size+block-1)/block;
        // Compact horizontal means in the first columns, then compact
        // vertical means in the first rows. Only grid cells do reduction.
        if(Operation.w<1.5) {
            if(p.x>=blocks.x)return 0;
            int x=p.x*block;
            int width=min(block,size.x-x);
            float3 sum=0;
            [loop] for(int k=0;k<width;k++)
                sum+=LayerImage.Load(int3(x+k,p.y,0)).rgb;
            return float4(sum/width,1);
        }
        if(Operation.w<2.5) {
            if(any(p>=blocks))return 0;
            int y=p.y*block;
            int height=min(block,size.y-y);
            float3 sum=0;
            [loop] for(int k=0;k<height;k++)
                sum+=LayerImage.Load(int3(p.x,y+k,0)).rgb;
            return float4(sum/height,1);
        }
        return float4(LayerImage.Load(int3(p/block,0)).rgb,
            BaseImage.Load(int3(p,0)).a);
    }
    if(kind==22 || kind==24 || kind==26 || kind==9) {
        float radius=kind==22?max(1.0,floor(amount*scale+.5)):1;
        float2 step=texel*radius;
        float3 a=LayerImage.Sample(LinearSampler,uv+float2(-step.x,-step.y)).rgb;
        float3 b=LayerImage.Sample(LinearSampler,uv+float2(0,-step.y)).rgb;
        float3 c=LayerImage.Sample(LinearSampler,uv+float2(step.x,-step.y)).rgb;
        float3 d0=LayerImage.Sample(LinearSampler,uv+float2(-step.x,0)).rgb;
        float3 f=LayerImage.Sample(LinearSampler,uv+float2(step.x,0)).rgb;
        float3 g=LayerImage.Sample(LinearSampler,uv+float2(-step.x,step.y)).rgb;
        float3 h0=LayerImage.Sample(LinearSampler,uv+float2(0,step.y)).rgb;
        float3 j=LayerImage.Sample(LinearSampler,uv+float2(step.x,step.y)).rgb;
        if(kind==22 && radius>1) {
            // Exact per-channel order statistic on the quantized raster.
            // Binary search needs no large dynamically indexed arrays.
            int r=(int)radius;
            int target=(2*r+1)*(2*r+1)/2;
            int2 centre=int2(i.position.xy), edge=int2(MaskControl.zw)-1;
            uint3 low=0,high=255;
            [loop] for(int bit=0;bit<8;bit++) {
                uint3 mid=(low+high)/2;
                uint3 count=0;
                [loop] for(int dy=-r;dy<=r;dy++)
                    [loop] for(int dx=-r;dx<=r;dx++) {
                        uint3 codeValue=(uint3)round(saturate(LayerImage.Load(int3(clamp(centre+int2(dx,dy),0,edge),0)).rgb)*255);
                        count+=uint3(codeValue.r<=mid.r?1:0,codeValue.g<=mid.g?1:0,codeValue.b<=mid.b?1:0);
                    }
                low=uint3(count.r>target?low.r:mid.r+1,count.g>target?low.g:mid.g+1,count.b>target?low.b:mid.b+1);
                high=uint3(count.r>target?mid.r:high.r,count.g>target?mid.g:high.g,count.b>target?mid.b:high.b);
            }
            original.rgb=float3(low)/255;
        }
        if(kind==22 && radius==1) {
            float3 values[9]={a,b,c,d0,original.rgb,f,g,h0,j};
            // Exact 3x3 component-wise median, using constant-index sorting.
            // Constant indices avoid FXC nested-loop unroll failures on SM4.
            { float3 low=min(values[0],values[1]); values[1]=max(values[0],values[1]); values[0]=low; }
            { float3 low=min(values[0],values[2]); values[2]=max(values[0],values[2]); values[0]=low; }
            { float3 low=min(values[0],values[3]); values[3]=max(values[0],values[3]); values[0]=low; }
            { float3 low=min(values[0],values[4]); values[4]=max(values[0],values[4]); values[0]=low; }
            { float3 low=min(values[0],values[5]); values[5]=max(values[0],values[5]); values[0]=low; }
            { float3 low=min(values[0],values[6]); values[6]=max(values[0],values[6]); values[0]=low; }
            { float3 low=min(values[0],values[7]); values[7]=max(values[0],values[7]); values[0]=low; }
            { float3 low=min(values[0],values[8]); values[8]=max(values[0],values[8]); values[0]=low; }
            { float3 low=min(values[1],values[2]); values[2]=max(values[1],values[2]); values[1]=low; }
            { float3 low=min(values[1],values[3]); values[3]=max(values[1],values[3]); values[1]=low; }
            { float3 low=min(values[1],values[4]); values[4]=max(values[1],values[4]); values[1]=low; }
            { float3 low=min(values[1],values[5]); values[5]=max(values[1],values[5]); values[1]=low; }
            { float3 low=min(values[1],values[6]); values[6]=max(values[1],values[6]); values[1]=low; }
            { float3 low=min(values[1],values[7]); values[7]=max(values[1],values[7]); values[1]=low; }
            { float3 low=min(values[1],values[8]); values[8]=max(values[1],values[8]); values[1]=low; }
            { float3 low=min(values[2],values[3]); values[3]=max(values[2],values[3]); values[2]=low; }
            { float3 low=min(values[2],values[4]); values[4]=max(values[2],values[4]); values[2]=low; }
            { float3 low=min(values[2],values[5]); values[5]=max(values[2],values[5]); values[2]=low; }
            { float3 low=min(values[2],values[6]); values[6]=max(values[2],values[6]); values[2]=low; }
            { float3 low=min(values[2],values[7]); values[7]=max(values[2],values[7]); values[2]=low; }
            { float3 low=min(values[2],values[8]); values[8]=max(values[2],values[8]); values[2]=low; }
            { float3 low=min(values[3],values[4]); values[4]=max(values[3],values[4]); values[3]=low; }
            { float3 low=min(values[3],values[5]); values[5]=max(values[3],values[5]); values[3]=low; }
            { float3 low=min(values[3],values[6]); values[6]=max(values[3],values[6]); values[3]=low; }
            { float3 low=min(values[3],values[7]); values[7]=max(values[3],values[7]); values[3]=low; }
            { float3 low=min(values[3],values[8]); values[8]=max(values[3],values[8]); values[3]=low; }
            { float3 low=min(values[4],values[5]); values[5]=max(values[4],values[5]); values[4]=low; }
            { float3 low=min(values[4],values[6]); values[6]=max(values[4],values[6]); values[4]=low; }
            { float3 low=min(values[4],values[7]); values[7]=max(values[4],values[7]); values[4]=low; }
            { float3 low=min(values[4],values[8]); values[8]=max(values[4],values[8]); values[4]=low; }
            { float3 low=min(values[5],values[6]); values[6]=max(values[5],values[6]); values[5]=low; }
            { float3 low=min(values[5],values[7]); values[7]=max(values[5],values[7]); values[5]=low; }
            { float3 low=min(values[5],values[8]); values[8]=max(values[5],values[8]); values[5]=low; }
            { float3 low=min(values[6],values[7]); values[7]=max(values[6],values[7]); values[6]=low; }
            { float3 low=min(values[6],values[8]); values[8]=max(values[6],values[8]); values[6]=low; }
            { float3 low=min(values[7],values[8]); values[8]=max(values[7],values[8]); values[7]=low; }
            original.rgb=values[4];
        }
        if(kind==24) {
            float3 gx=c+2*f+j-a-2*d0-g;
            float3 gy=g+2*h0+j-a-2*b-c;
            original.rgb=amount*sqrt(gx*gx+gy*gy);
        }
        if(kind==9 || kind==26) {
            float3 mean=(b+d0+f+h0)*.25;
            float3 lo=min(original.rgb,min(min(b,d0),min(f,h0)));
            float3 hi=max(original.rgb,max(max(b,d0),max(f,h0)));
            if(kind==9)original.rgb+=amount*(original.rgb-mean);
            else {
                // Contrast-adaptive negative cross weights, with extrema
                // from the cross and its diagonal neighbourhood. Normalize
                // code values before applying the adaptive amplitude.
                float3 allLo=min(lo,min(min(a,c),min(g,j)));
                float3 allHi=max(hi,max(max(a,c),max(g,j)));
                float3 lower=lo+allLo,upper=hi+allHi;
                float3 amplitude=sqrt(saturate(min(lower,511.0/255.0-upper)/max(upper,1e-8)));
                float3 w=-amplitude/lerp(16.0,4.01,amount);
                original.rgb=(original.rgb+4*mean*w)/(1+4*w);
            }
        }
    }
    if(kind==27) {
        float4 look=Polygon[0];
        float4 extra=Polygon[1];
        float3 rgb=original.rgb*exp2(look.x*amount);
        if(Additional.y>.5) {
            const float3 weights=float3(.2627,.6780,.0593);
            float y=dot(rgb,weights);
            float code=(y*876.0+64.0)/1023.0;
            float adjusted=pow(saturate((code-.5)*lerp(1,look.y,amount)+.5),1/max(.01,lerp(1,look.w,amount)));
            rgb=(rgb-y)*lerp(1,look.z,amount)+(adjusted*1023.0-64.0)/876.0;
            return float4(saturate(rgb),original.a);
        }
        rgb=(rgb-.5)*lerp(1,look.y,amount)+.5;
        float lum=dot(rgb,float3(.2126,.7152,.0722));
        rgb=lerp(lum.xxx,rgb,lerp(1,look.z,amount));
        rgb=pow(saturate(rgb),1/max(.01,lerp(1,look.w,amount)));
        rgb+=amount*float3(extra.x*.16,-extra.y*.13,-extra.x*.16);
        lum=dot(rgb,float3(.2126,.7152,.0722));
        original.rgb=lerp(lum.xxx,rgb,1+extra.z*amount*.4);
    }
    return saturate(original);
}
// Display-referred Rec.709 monitoring overlays. Additional is populated
// only on the FINAL ACTIVE stage by C#, so effects, compositing and export
// parity stay unchanged. BGRA8 cannot represent raw HDR luminance in nits;
// false colour and zebra operate on the actual tone-mapped SDR output.
float3 MonitorSignal(float3 rgb,float2 pixel) {
    int mode=(int)Additional.x;
    if(mode==0)return rgb;
    float y=dot(saturate(rgb),float3(.2126,.7152,.0722));
    if(mode==1) {
        float stripes=frac((pixel.x+pixel.y)/16.0);
        return y>=Additional.y && stripes<.5
            ? lerp(rgb,float3(1.0,.72,.05),.85) : rgb;
    }
    if(mode==2) {
        if(y<.08)return float3(.28,.06,.46);
        if(y<.20)return float3(.08,.16,.82);
        if(y<.40)return float3(.06,.70,.85);
        if(y<.60)return float3(.11,.77,.29);
        if(y<.80)return float3(.82,.79,.13);
        if(y<.92)return float3(1.0,.48,.08);
        return float3(.98,.13,.19);
    }
    return rgb;
}
// Rasterize clip-local coverage independently of source pixels, colour
// effects, affine transforms and the accumulated composite.
float2 PSMask(VSOut i) : SV_TARGET {
    float2 uv=i.uv;
    // Match the old integer-pixel mask convention.
    uv=(i.position.xy-.5)/MaskControl.zw;
    return float2(MaskGroup(uv,0),MaskGroup(uv,1));
}
// HDR sources are driver-converted to full-range PQ Rec.2020 RGB10.
// Linear units are 10,000 nits; FP16 scratch preserves fractional light.
float3 PqLinear(float3 pq) {
    float3 p=pow(saturate(pq),1.0/(2523.0/32.0));
    return pow(max(p-3424.0/4096.0,0)/max(2413.0/128.0-2392.0/128.0*p,1e-6),1.0/(2610.0/16384.0));
}
float3 LinearPq(float3 linearLight) {
    float3 p=pow(saturate(linearLight),2610.0/16384.0);
    return pow((3424.0/4096.0+2413.0/128.0*p)/(1+2392.0/128.0*p),2523.0/32.0);
}
// Export-only source-space coverage. Apply effects and visibility masks
// before affine resampling; retain straight alpha from the original when
// the effect mix is masked. This raster is never used as a canvas target.
float4 PSDeliveryMask(VSOut i):SV_TARGET {
    float2 uv=(i.position.xy-.5)/MaskControl.zw;
    float4 filtered=LayerImage.Sample(LinearSampler,i.uv);
    float4 original=OriginalImage.Sample(LinearSampler,i.uv);
    float4 result=filtered;
    result.rgb=lerp(original.rgb,filtered.rgb,MaskGroup(uv,1));
    if(MaskControl.y>.5)result.a=original.a;
    result.a*=MaskGroup(uv,0);
    return result;
}
float DeliveryReveal(float axis,float progress) {
    if(progress<=0)return 0;
    if(progress>=1)return 1;
    float span=max(.0001,Transition.w);
    return saturate((progress-axis+.5*span)/span);
}
float DeliveryAxis(int kind,float2 uv) {
    if(kind==3)return 1-uv.x;
    if(kind==4)return uv.y;
    if(kind==5)return 1-uv.y;
    if(kind==6)return (uv.x+uv.y)*.5;
    if(kind==7)return 1-(uv.x+uv.y)*.5;
    if(kind==8 || kind==9) {
        float radius=length(uv-.5)*1.41421356;
        return kind==8?radius:1-radius;
    }
    if(kind==10)return frac((atan2(uv.y-.5,uv.x-.5)+6.2831853)/6.2831853);
    return uv.x;
}
float2 VisibleUV(float2 pixel,float2 size,float2 canvas,float2 pan) {
    float2 left=(canvas-size)*.5+pan*canvas;
    float2 first=max(0,-left),last=min(size,canvas-left);
    return (pixel-first)/max(1,last-first);
}
// Source rasters are already fitted. Work in real pixel coordinates so
// rotation, non-square scaling and clipping do not distort aspect ratio.
bool DeliveryUV(float2 uv,out float2 sampleUV,out float alpha) {
    float4 canvas=Polygon[5], layer=Polygon[6];
    float2 canvasSize=round(canvas.zw*MaskControl.zw);
    float2 local=(uv-canvas.xy)*MaskControl.zw;
    sampleUV=0; alpha=0;
    if(any(local<0)||any(local>=canvasSize))return false;
    float2 sourceSize=round(layer.zw*canvasSize);
    float2 rotated=sourceSize;
    if(Polygon[1].x>.5)rotated=ceil(length(sourceSize)*.5)*2;
    float2 transformed=rotated;
    if(Polygon[1].y>.5)transformed=max(1,trunc(transformed*max(.0001,Transform.z)));
    int kind=(int)Transition.x;
    float motionZoom=1;
    if(kind==15)motionZoom=(.82+.18*Transition.y)*(1+.18*(1-Transition.z));
    if(kind==16)motionZoom=(1.22-.22*Transition.y)*(1-.20*(1-Transition.z));
    if((kind==15 || kind==16) && Polygon[1].w>.5)
        transformed=max(2,trunc(transformed*motionZoom*.5)*2);
    float2 origin=trunc((canvasSize-transformed)*.5+
        (Transform.xy+ShiftForMotion(kind,Transition.y,Transition.z))*canvasSize);
    float2 pixel=local-origin;
    if(any(pixel<0)||any(pixel>=transformed))return false;
    float2 offset=(pixel/transformed-.5)*rotated;
    float s=sin(Transform.w),c=cos(Transform.w);
    float2 source=float2(c*offset.x+s*offset.y,-s*offset.x+c*offset.y)/sourceSize+.5;
    if(any(source<0)||any(source>=1))return false;
    float2 inset=.5/sourceSize;
    sampleUV=clamp(source,inset,1-inset);
    alpha=kind==1?Transition.y*Transition.z:1;
    if(kind>=2 && kind<=10) {
        float2 p=pixel-.5;
        alpha=DeliveryReveal(DeliveryAxis(kind,VisibleUV(p,transformed,canvasSize,Polygon[0].xy)),Transition.y)*
            DeliveryReveal(DeliveryAxis(kind,VisibleUV(p,transformed,canvasSize,Polygon[0].zw)),Transition.z);
    }
    return true;
}
float4 PSHdr(VSOut i):SV_TARGET {
    float2 uv=i.uv;
    float3 base=BaseImage.Sample(LinearSampler,uv).rgb;
    float2 offset=uv-.5-Transform.xy;
    float s=sin(Transform.w),c=cos(Transform.w);
    float2 sourceUV=float2(c*offset.x+s*offset.y,-s*offset.x+c*offset.y)/max(.0001,Transform.z)+.5;
    float3 result=base;
    bool inside=all(sourceUV>=0)&&all(sourceUV<=1);
    float transitionAlpha=TransitionCoverage(uv);
    if(Operation.y<-1.5)inside=DeliveryUV(uv,sourceUV,transitionAlpha);
    if(inside) {
        // Decode each of four neighbours before interpolating; never
        // interpolate PQ code values as if they were linear light.
        uint w,h; LayerImage.GetDimensions(w,h);
        float2 position=sourceUV*float2(w,h)-.5;
        int2 origin=int2(floor(position)); float2 fraction=frac(position);
        int2 edge=int2(w,h)-1;
        float3 a=PqLinear(LayerImage.Load(int3(clamp(origin,0,edge),0)).rgb);
        float3 b=PqLinear(LayerImage.Load(int3(clamp(origin+int2(1,0),0,edge),0)).rgb);
        float3 c0=PqLinear(LayerImage.Load(int3(clamp(origin+int2(0,1),0,edge),0)).rgb);
        float3 d=PqLinear(LayerImage.Load(int3(clamp(origin+1,0,edge),0)).rgb);
        float3 top=lerp(lerp(a,b,fraction.x),lerp(c0,d,fraction.x),fraction.y);
        float weight=saturate(Grade.x)*transitionAlpha;
        result=lerp(base,top,weight);
    }
    return float4(Additional.z>.5?LinearPq(result):result,1);
}
// Delivery uses the existing software contract: composite in the original
// transfer-encoded Rec.2020 signal (PQ or HLG). The NCL RGB<->YUV
// matrix is affine, so source-over in this space matches YUV source-over
// apart from bounded 10-bit rounding/chroma reconstruction. No EOTF or
// OETF is applied here; FP16 preserves intermediate code precision.
float3 HlgDisplayLinear(float3 signal,float nominalPeak);
// The production zscale cross-transfer filter applies the reference
// gamma per component, not the BT.2100 luminance-based display OOTF.
// Keep those domains separate: the display shader below still uses OOTF.
float3 ReferenceLinearHlg(float3 rgb) {
    const float a=.17883277,b=.28466892,c=.55991073;
    float3 scene=pow(max(rgb*10.0,0),1.0/1.2);
    return lerp(sqrt(3.0*scene),a*log(max(12.0*scene-b,1e-8))+c,step(1.0/12.0,scene));
}
float3 ReferenceHlgLinear(float3 signal) {
    const float a=.17883277,b=.28466892,c=.55991073;
    signal=max(signal,0);
    float3 scene=lerp(signal*signal/3.0,(exp((signal-c)/a)+b)/12.0,step(.5,signal));
    return .1*pow(max(scene,0),1.2);
}
// Conversion is source-specific and occurs once, before source-over in the
// declared project signal space. Never convert the same transfer twice.
float3 HdrSourceSignal(float3 signal) {
    int source=(int)Additional.x, working=(int)Additional.y;
    if(source==working)return signal;
    float3 light;
    if(source==0) {
        signal=saturate(signal);
        // zscale's SDR-to-HDR path is display-referred (BT.1886 zero black),
        // not the inverse Rec.709 camera OETF. SDR white sets absolute light.
        float3 rec709=pow(signal,2.4);
        light=float3(dot(rec709,float3(.627404,.329283,.043313)),
            dot(rec709,float3(.069097,.919540,.011362)),
            dot(rec709,float3(.016391,.088013,.895595)))*Additional.w;
    } else if(source==1)light=PqLinear(signal);
    // zscale's cross-transfer HLG reference is fixed at 1000 nits.
    // Out-of-range signal can exceed RGB10; independent offline parity
    // rejects unrepresentable delivery rather than certifying clipped output.
    else light=ReferenceHlgLinear(signal);
    return working==1?LinearPq(light):ReferenceLinearHlg(light);
}
float4 PSHdrNormalize(VSOut i):SV_TARGET {
    float4 source=LayerImage.Sample(LinearSampler,i.uv);
    return float4(HdrSourceSignal(source.rgb),source.a);
}
float4 PSHdrDelivery(VSOut i):SV_TARGET {
    float3 base=BaseImage.Sample(LinearSampler,i.uv).rgb;
    float2 sourceUV=i.uv;
    float alpha=1;
    if(Operation.x>.5) {
        // Adjustment operates on the already-composited working signal.
        alpha=Transition.x==1?Transition.y*Transition.z:1;
    } else if(!DeliveryUV(i.uv,sourceUV,alpha))return Operation.w>.5?float4(0,0,0,0):float4(base,1);
    float4 sourcePixel=LayerImage.Sample(LinearSampler,sourceUV);
    float3 top=HdrSourceSignal(sourcePixel.rgb);
    // Ordered source passes already applied the preset.
    if(SpatialEffects.z>.5 && AdvancedColour.w<.5)
        top=dot(top,float3(.2627,.6780,.0593)).xxx;
    float weight=saturate(Grade.x)*alpha*sourcePixel.a;
    // Independent one-source HDR alpha mode stores straight colour, not
    // the colour attenuated by its coverage over opaque black.
    if(Operation.w>.5)return float4(weight>0?top:float3(0,0,0),weight);
    return float4(lerp(base,top,weight),1);
}
// Viewer-only shoulder on absolute linear Rec.2020 light. Preserve RGB
// ratios; scope and export textures remain untouched. Use the reported
// display peak only when the driver supplies a credible value.
// HLG signal is preserved by the shared delivery compositor. Convert to
// absolute display light only at the monitor boundary (BT.2100 reference
// OOTF, zero black, configured nominal peak). Export remains HLG.
float3 HlgDisplayLinear(float3 signal,float nominalPeak) {
    const float a=.17883277,b=.28466892,c=.55991073;
    signal=saturate(signal);
    float3 scene=lerp(signal*signal/3.0,(exp((signal-c)/a)+b)/12.0,step(.5,signal));
    float lum=dot(scene,float3(.2627,.6780,.0593));
    float gamma=1.2+.42*log10(max(nominalPeak*10.0,.001));
    return saturate(nominalPeak*scene*pow(max(lum,1e-8),gamma-1.0));
}
float4 PSHdrDisplay(VSOut i):SV_TARGET {
    float3 signal=BaseImage.Load(int3(int2(i.position.xy),0)).rgb;
    float3 rgb=Additional.z>.5?HlgDisplayLinear(signal,Additional.y):PqLinear(signal);
    // Scope conversion uses the very same reference transform, before
    // display-dependent highlight compression.
    if(Additional.w>.5)return float4(LinearPq(rgb),1);
    float peak=max(rgb.r,max(rgb.g,rgb.b));
    float target=Additional.x, source=Additional.y;
    if(target<1.0) {
        // No unnecessary shoulder across the declared mastering range
        // on a capable display. Compress only outlying highlights there.
        float knee=source>target?target*.70:min(source,target*.95);
        if(peak>knee) {
            float span=max(target-knee,.00001);
            float mapped=knee+span*(1-exp(-(peak-knee)/span));
            rgb*=mapped/max(peak,.000001);
        }
    }
    return float4(LinearPq(rgb),1);
}
float4 PSMain(VSOut i) : SV_TARGET {
    float2 uv=i.uv;
    float4 base=BaseImage.Sample(LinearSampler,uv);
    bool adjust=Operation.x>.5;
    float2 offset=uv-.5-Transform.xy;
    int transition=(int)Transition.x;
    offset-=ShiftForMotion(transition,Transition.y,Transition.z);
    float zoom=max(.0001,Transform.z);
    if(transition==15)zoom*=(.82+.18*Transition.y)*(1+.18*(1-Transition.z));
    if(transition==16)zoom*=(1.22-.22*Transition.y)*(1-.20*(1-Transition.z));
    float s=sin(Transform.w),c=cos(Transform.w);
    float2 sourceUV=float2(c*offset.x+s*offset.y,
        -s*offset.x+c*offset.y)/zoom+.5;
    if(!adjust && Operation.y<-1.5) {
        float alpha=0;
        if(!DeliveryUV(uv,sourceUV,alpha))
            return float4(MonitorSignal(base.rgb,i.position.xy),base.a);
        // Colour/effects/masks are already resolved on the source raster.
        float4 image=LayerImage.Sample(LinearSampler,sourceUV);
        float weight=saturate(Grade.x)*alpha*image.a;
        float3 mixed=lerp(image.rgb,Blend(base.rgb,image.rgb,(int)Grade2.y),base.a);
        float resultAlpha=weight+base.a*(1-weight);
        return float4(saturate((mixed*weight+base.rgb*base.a*(1-weight))/max(.000001,resultAlpha)),
            saturate(resultAlpha));
    } else if(!adjust && Operation.y<-.5) {
        // The admitted native pin has no other masks/effects/affine
        // operations. Evaluate the same pixel-centre normalized inverse
        // homography as FFmpeg geq, with edge-clamped bilinear sampling.
        float2 size=MaskControl.zw;
        float2 dst=i.position.xy/size;
        float denominator=dot(Polygon[1].zw,dst)+1;
        if(denominator<.000001)
            return float4(MonitorSignal(base.rgb,i.position.xy),base.a);
        float2 warped=float2(dot(Polygon[0].xyz,float3(dst,1)),
            dot(float3(Polygon[0].w,Polygon[1].xy),float3(dst,1)))/denominator;
        if(any(warped<0)||any(warped>1))
            return float4(MonitorSignal(base.rgb,i.position.xy),base.a);
        sourceUV=clamp(warped,.5/size,1-.5/size);
    }
    if(!adjust&&(any(sourceUV<0)||any(sourceUV>1)))
        return float4(MonitorSignal(base.rgb,i.position.xy),base.a);

    bool ordered=AdvancedColour.w>.5;
    float4 image=adjust && !ordered?base:LayerImage.Sample(LinearSampler,adjust?uv:sourceUV);
    float4 unfiltered=ordered?(adjust?base:OriginalImage.Sample(LinearSampler,sourceUV)):image;
    float blur=SpatialEffects.x;
    float sharp=SpatialEffects.y;
    [unroll] for(int k=0;k<4;k++) {
        if((int)Effects[k].x==8)blur=max(blur,Effects[k].y);
        if((int)Effects[k].x==9)sharp=max(sharp,Effects[k].y);
    }
    float3 rgb=ordered?image.rgb:SpatialSample(adjust?uv:sourceUV,blur,sharp,adjust);
    // FFmpeg geq evaluates the integer canvas pixel, whereas UV addresses
    // pixel centres. Match its normalised coordinate convention.
    uint canvasWidth,canvasHeight;
    BaseImage.GetDimensions(canvasWidth,canvasHeight);
    float2 texel=1.0/float2(max(1,canvasWidth),max(1,canvasHeight));
    float2 effectUV=(adjust?uv:sourceUV)-.5*texel;
    if(!ordered && (int)Effects[0].x>=12 && (int)Effects[0].x<=15) {
        image=ExpandedSpatialSample(adjust?uv:sourceUV,texel,adjust,Effects[0],0);
        rgb=image.rgb;
    }
    if(!ordered)rgb=SimpleColour(rgb,effectUV);
    // Effect masks select filtered colour independently of clip visibility.
    // Do not change original media alpha when mixing colour.
    float2 maskUV=(adjust?uv:sourceUV)-.5*texel;
    float2 coverage;
    if(Operation.w>.5)
        coverage=MaskImage.Sample(LinearSampler,adjust?uv:sourceUV);
    else
        coverage=float2(MaskGroup(maskUV,0),MaskGroup(maskUV,1));
    rgb=lerp(unfiltered.rgb,rgb,coverage.y);
    float weight=saturate(Grade.x)*coverage.x
        *TransitionCoverage(uv);
    if(adjust) {
        if(ordered && Operation.z>.5)weight*=image.a;
        return float4(MonitorSignal(lerp(base.rgb,rgb,weight),i.position.xy),base.a);
    }

    weight*=MaskControl.y>.5?unfiltered.a:image.a; // preserve source alpha under effects masks
    float3 mixed=lerp(rgb,Blend(base.rgb,rgb,(int)Grade2.y),base.a);
    float resultAlpha=weight+base.a*(1-weight);
    float3 combined=(mixed*weight+base.rgb*base.a*(1-weight))/
        max(.000001,resultAlpha);
    return float4(MonitorSignal(saturate(combined),i.position.xy),
        saturate(resultAlpha));
}
)HLSL";

// Additive ABI: invalid timing is -1, unavailable budget is zero.
struct FrameMetrics {
    double gpuMs{-1}, decodeMs{-1};
    uint64_t usageBytes{}, budgetBytes{};
};
static_assert(sizeof(FrameMetrics)==32, "Managed telemetry ABI mismatch");

// File ID + size + both last-write and change timestamps prevent reuse
// after a proxy replacement or source edit at the same pathname. Unknown
// identities (remote/unsupported filesystems) opt out of pooling.
struct FileIdentity {
    FILE_ID_INFO id{};
    LARGE_INTEGER size{}, modified{}, changed{};
    bool valid{};
    bool Matches(const FileIdentity& other) const noexcept {
        return valid && other.valid &&
            id.VolumeSerialNumber==other.id.VolumeSerialNumber &&
            std::memcmp(id.FileId.Identifier,other.id.FileId.Identifier,16)==0 &&
            size.QuadPart==other.size.QuadPart &&
            modified.QuadPart==other.modified.QuadPart &&
            changed.QuadPart==other.changed.QuadPart;
    }
};
FileIdentity Identify(const std::wstring& path) noexcept {
    FileIdentity identity{};
    HANDLE file=CreateFileW(path.c_str(),FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,nullptr,
        OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
    if(file==INVALID_HANDLE_VALUE) return identity;
    FILE_BASIC_INFO basic{};
    FILE_STANDARD_INFO standard{};
    identity.valid=GetFileType(file)==FILE_TYPE_DISK &&
        GetFileInformationByHandleEx(file,FileIdInfo,&identity.id,
            sizeof(identity.id)) &&
        GetFileInformationByHandleEx(file,FileBasicInfo,&basic,sizeof(basic)) &&
        GetFileInformationByHandleEx(file,FileStandardInfo,&standard,sizeof(standard)) &&
        !standard.Directory && !standard.DeletePending;
    identity.size=standard.EndOfFile;
    identity.modified=basic.LastWriteTime;
    identity.changed=basic.ChangeTime;
    CloseHandle(file);
    return identity;
}

// Bounded process-wide async metadata probes. A callback owns its state
// and path, never a compositor/decoder pointer. A slow filesystem cannot
// stall a frame or teardown, nor accumulate an unbounded work queue.
using IdentityClock=std::chrono::steady_clock;
struct IdentityProbe {
    std::wstring path;
    FileIdentity expected;
    std::mutex gate;
    IdentityClock::time_point checked;
    bool pending{},changed{};
    IdentityProbe(std::wstring p,FileIdentity id):path(std::move(p)),expected(id),
        checked(IdentityClock::now()) {}
};
std::atomic<unsigned> gIdentityProbes{0};
struct ProbeWork {
    std::shared_ptr<IdentityProbe> probe;
    HMODULE module{};
};
void CALLBACK ProbeIdentity(PTP_CALLBACK_INSTANCE instance,void* context) noexcept {
    std::unique_ptr<ProbeWork> owner(static_cast<ProbeWork*>(context));
    // Pin the native module until the callback has returned, including
    // when the managed owner releases the DLL during slow filesystem I/O.
    FreeLibraryWhenCallbackReturns(instance,owner->module);
    auto& probe=*owner->probe;
    const auto started=IdentityClock::now();
    const bool same=probe.expected.Matches(Identify(probe.path));
    {
        std::lock_guard<std::mutex> lock(probe.gate);
        probe.changed|=!same;
        // Age from the start, not completion, of a potentially slow I/O.
        if(started>probe.checked)probe.checked=started;
        probe.pending=false;
    }
    --gIdentityProbes;
}
bool FreshIdentity(const std::shared_ptr<IdentityProbe>& probe) {
    if(!probe || !probe->expected.valid)return false;
    bool launch=false,fresh=false;
    {
        std::lock_guard<std::mutex> lock(probe->gate);
        if(probe->changed)throw std::runtime_error("GPU source changed; rebuild the render plan.");
        const auto age=IdentityClock::now()-probe->checked;
        fresh=age<std::chrono::milliseconds(500);
        if(age>=std::chrono::milliseconds(200) && !probe->pending) {
            probe->pending=true;
            launch=true;
        }
    }
    if(launch) {
        bool submitted=false;
        if(gIdentityProbes.fetch_add(1)<16) {
            auto* context=new(std::nothrow) ProbeWork{probe,nullptr};
            if(context && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(&ProbeIdentity),&context->module) &&
                TrySubmitThreadpoolCallback(ProbeIdentity,context,nullptr))
                submitted=true;
            else if(context) {
                if(context->module)FreeLibrary(context->module);
                delete context;
            }
        }
        if(!submitted) {
            --gIdentityProbes;
            std::lock_guard<std::mutex> lock(probe->gate);
            probe->pending=false;
        }
    }
    return fresh;
}

struct DecoderKey {
    FileIdentity file{};
    LUID adapter{};
    int width{},height{};
    bool Matches(const DecoderKey& other) const noexcept {
        return width==other.width && height==other.height &&
            adapter.HighPart==other.adapter.HighPart &&
            adapter.LowPart==other.adapter.LowPart && file.Matches(other.file);
    }
};

struct PoolStats {
    uint64_t hits{}, misses{}, returns{}, evictions{}, idle{}, estimatedBytes{};
};
static_assert(sizeof(PoolStats)==48,"Decoder pool telemetry ABI mismatch");

// Idle sessions only. A checkout removes the raw handle under the lock
// before it can be opened by another compositor. Entries contain no
// owning C++ destructors (FFmpeg DLL teardown must not run under loader
// lock); normal expiry/clear explicitly closes every retired handle.
class DecoderPool {
    using Clock=std::chrono::steady_clock;
    static constexpr size_t Capacity=2;
    static constexpr uint64_t ByteCap=1024ull*1024*1024;
    static constexpr auto Lifetime=std::chrono::seconds(10);
    struct Entry {
        void* handle{};
        DecoderKey key{};
        uint64_t bytes{};
        Clock::time_point returned{};
    };
    std::mutex _gate;
    std::array<Entry,Capacity> _entries{};
    uint64_t _epoch{1};
    bool _enabled{};
    PoolStats _stats{};

    static void CloseRetired(const std::array<void*,Capacity>& retired) noexcept {
        for(auto handle:retired) if(handle) cv_gpu_close(handle);
    }
    void Retire(size_t index,std::array<void*,Capacity>& retired,
        size_t& count) noexcept {
        retired[count++]=_entries[index].handle;
        _entries[index]=Entry{};
        ++_stats.evictions;
    }

public:
    void Enable() noexcept {
        std::lock_guard lock(_gate);
        _enabled=true;
    }
    uint64_t Epoch() noexcept {
        std::lock_guard lock(_gate);
        return _epoch;
    }
    void Trim(bool clear) noexcept {
        std::array<void*,Capacity> retired{};
        size_t count=0;
        {
            std::lock_guard lock(_gate);
            if(clear) ++_epoch;
            const auto now=Clock::now();
            for(size_t i=0;i<Capacity;++i) {
                const auto& entry=_entries[i];
                if(entry.handle && (clear || now-entry.returned>=Lifetime ||
                    !cv_gpu_pool_info(entry.handle,entry.key.adapter,nullptr)))
                    Retire(i,retired,count);
            }
        }
        CloseRetired(retired);
    }
    void* Take(const DecoderKey& key,uint64_t epoch) noexcept {
        Trim(false);
        void* result=nullptr;
        {
            std::lock_guard lock(_gate);
            if(_enabled && epoch==_epoch && key.file.valid) {
                for(auto& entry:_entries) {
                    if(entry.handle && entry.key.Matches(key)) {
                        result=entry.handle;
                        entry=Entry{};
                        break;
                    }
                }
            }
        }
        // Exclusive after removal. The adapter or mutex might have been
        // lost since return. A rejected session is destroyed, not recycled.
        if(result && (!cv_gpu_pool_info(result,key.adapter,nullptr) ||
            !cv_gpu_prepare_reuse(result))) {
            cv_gpu_close(result);
            result=nullptr;
            std::lock_guard lock(_gate);
            ++_stats.evictions;
        }
        {
            std::lock_guard lock(_gate);
            if(result) ++_stats.hits;
            else ++_stats.misses;
        }
        return result;
    }
    void Put(void* handle,const DecoderKey& key,uint64_t epoch) noexcept {
        if(!handle) return;
        bool enabled;
        {
            std::lock_guard lock(_gate);
            enabled=_enabled && epoch==_epoch;
        }
        if(!enabled) {cv_gpu_close(handle);return;}
        uint64_t bytes{};
        if(!key.file.valid ||
            !cv_gpu_pool_info(handle,key.adapter,&bytes) || bytes>ByteCap ||
            !cv_gpu_prepare_reuse(handle)) {
            cv_gpu_close(handle);
            return;
        }
        Trim(false);
        std::array<void*,Capacity> retired{};
        size_t count=0;
        bool stored=false;
        {
            std::lock_guard lock(_gate);
            if(_enabled && epoch==_epoch) {
                for(;;) {
                    size_t freeSlot=Capacity, oldest=Capacity;
                    uint64_t total=0;
                    for(size_t i=0;i<Capacity;++i) {
                        const auto& entry=_entries[i];
                        if(!entry.handle) {freeSlot=i;continue;}
                        total+=entry.bytes;
                        if(oldest==Capacity ||
                            entry.returned<_entries[oldest].returned) oldest=i;
                    }
                    if(freeSlot!=Capacity && total+bytes<=ByteCap) {
                        _entries[freeSlot]={handle,key,bytes,Clock::now()};
                        ++_stats.returns;
                        stored=true;
                        break;
                    }
                    if(oldest==Capacity) break;
                    Retire(oldest,retired,count);
                }
            }
        }
        CloseRetired(retired);
        if(!stored) cv_gpu_close(handle);
    }
    bool Stats(PoolStats& stats) noexcept {
        std::unique_lock lock(_gate,std::try_to_lock);
        if(!lock.owns_lock()) return false;
        stats=_stats;
        for(const auto& entry:_entries) if(entry.handle) {
            ++stats.idle;
            stats.estimatedBytes+=entry.bytes;
        }
        return true;
    }
};
DecoderPool gDecoderPool;

struct Source {
    void* decoder{};
    DecoderKey decoderKey{};
    FileIdentity expectedFile{};
    std::shared_ptr<IdentityProbe> identity;
    int64_t scrubPts=std::numeric_limits<int64_t>::min();
    bool adjustment{};
    bool still{};
    int motionRole{}; // 1: group child, 2: isolated parent
    int exportWidth{},exportHeight{},hdrProfile{};
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11ShaderResourceView> view;
    ComPtr<IDXGIKeyedMutex> mutex;
    bool acquired{};
    // Loose-clock requests can recycle only a known converted frame.
    bool repeatableFrame{};
    std::unique_ptr<GpuOpticalFlow> flow;
    std::array<ComPtr<ID3D11Texture2D>,2> flowFrames;
    std::array<ComPtr<ID3D11ShaderResourceView>,2> flowViews;
    double flowFirst=-1,flowSecond=-1;
    bool flowActive=false,flowSingle=false,flowCutKnown=false,flowCut=false,flowBaseActive=false,flowBracketCertified=false;
    int flowOutputProfile=0;
    ID3D11ShaderResourceView* FlowView() const noexcept {
        return flowSingle?flowViews[0].Get():flow->Output();
    }
    void DropFlow() noexcept {
        flowActive=false; flowBaseActive=false; flowCutKnown=false; flowBracketCertified=false; flowFirst=flowSecond=-1; flow.reset();
        for(auto& v:flowViews)v.Reset();
        for(auto& t:flowFrames)t.Reset();
    }
    std::wstring path;
    unsigned idleFrames{};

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
// Only persistent video decoders and their own conversion surfaces.
// No secondary compositor, shader pipeline, render targets or scope resources.
struct DecoderReservation {
    int width,height;
    uint64_t bytes{};
    std::vector<std::unique_ptr<Source>> sources;
    DecoderReservation(int w,int h):width(w),height(h) {
        if(w<2 || h<2 || w>3840 || h>2160 || (w&1) || (h&1))
            throw std::runtime_error("Invalid decoder reservation dimensions.");
    }
    void Add(const wchar_t* path,double time,int strict) {
        if(!path || !*path || sources.size()>=kMaxDecoders || !std::isfinite(time))
            throw std::runtime_error("Invalid decoder reservation source.");
        auto source=std::make_unique<Source>();
        source->path=path;
        const auto file=Identify(source->path);
        if(!file.valid || cv_gpu_open_compositor(path,width,height,&source->decoder)!=0)
            throw std::runtime_error("Cannot open reserved video decoder.");
        LUID adapter{};uint64_t estimate{};
        if(!cv_gpu_decoder_adapter(source->decoder,&adapter) ||
           !cv_gpu_pool_info(source->decoder,adapter,&estimate) ||
           estimate>1024ull*1024*1024-bytes)
            throw std::runtime_error("Decoder reservation exceeds GPU memory budget.");
        const auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(3);
        for(;;) {
            auto status=cv_gpu_prepare_boundary(source->decoder,time,strict);
            if(status==0)break;
            if(status!=1 || std::chrono::steady_clock::now()>=deadline)
                throw std::runtime_error("Cannot prepare reserved decoder boundary frame.");
            Sleep(10);
        }
        if(!file.Matches(Identify(source->path)) || !cv_gpu_prepare_handoff(source->decoder))
            throw std::runtime_error("Reserved decoder identity or fence changed.");
        source->decoderKey={file,adapter,width,height};
        bytes+=estimate;
        sources.push_back(std::move(source));
    }
};
struct RenderTexture {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11ShaderResourceView> view;
};
// Keep a bounded, device-local LRU of combined coverage textures. The
// full bank is retained only as a CPU equality key, not a per-draw upload.
struct MaskCacheStats {
    uint64_t hits{},misses{},geometryBytes{},headerBytes{},rasterBytes{},directDraws{};
};
static_assert(sizeof(MaskCacheStats)==48,"Mask cache telemetry ABI mismatch");
struct MaskCacheEntry {
    RenderTexture raster;
    std::array<Float4,3640> key{};
    int count{};
    uint64_t lastUse{};
};
// Prefixes are private device-local render targets, never shared output
// slots. A checkpoint contains the exact accumulated image after a stage.
struct PrefixCheckpoint {
    RenderTexture raster;
    bool valid{};
};
struct EffectCheckpoint {
    RenderTexture raster;
    LayerConstants params{};
    double time{};
    int64_t actualPts=std::numeric_limits<int64_t>::min();
    bool valid{};
};
struct PrefixCacheStats {
    uint64_t framesWithReuse{},stagesReused{},checkpointsWritten{},residentBytes{},evictions{};
    uint64_t effectHits{},effectWrites{},effectResidentBytes{},effectEvictions{};
};
static_assert(sizeof(PrefixCacheStats)==72,"Incremental cache telemetry ABI mismatch");
// Separate additive ABI: the existing 72-byte prefix statistics export
// remains compatible with older managed clients.
struct ScrubCacheStats {
    uint64_t prefixHits{},finalHits{},writes{},evictions{},residentBytes{};
};
static_assert(sizeof(ScrubCacheStats)==40,"Scrub cache telemetry ABI mismatch");
struct ScrubCheckpoint {
    RenderTexture raster;
    std::array<LayerConstants,kMaxStages> layers{};
    std::array<double,kMaxStages> times{};
    std::array<int64_t,kMaxStages> actualPts{};
    int end=-1;
    bool final{},valid{};
    uint64_t lastUse{},bytes{};
    DXGI_FORMAT format=DXGI_FORMAT_UNKNOWN;
};

// OrderedEffects reads the preset, base grade and ordered descriptors.
// The subsequent composite shader owns placement, opacity, blend,
// masks and transitions. Keep unsupported corner-pin admission checks
// even on a cache hit; no hash or rounded parameter comparison.
bool SameOrderedInputs(const LayerConstants& a,const LayerConstants& b) noexcept {
    const auto same=[](const Float4& x,const Float4& y) {
        return std::memcmp(&x,&y,sizeof(Float4))==0;
    };
    if(!std::isfinite(b.operation.z) || b.operation.z<0 || b.operation.z>4 ||
        b.operation.y<0) return false;
    for(int i=0;i<static_cast<int>(b.operation.z);++i)
        if(!std::isfinite(b.maskBank[i].z) || b.maskBank[i].z>1)return false;
    return a.colour.y==b.colour.y && a.colour.z==b.colour.z &&
        a.colour.w==b.colour.w && a.colour2.x==b.colour2.x &&
        a.additional.w==b.additional.w && a.operation.y==b.operation.y &&
        same(a.advancedColour,b.advancedColour) &&
        same(a.spatialEffects,b.spatialEffects) &&
        std::memcmp(a.ordered,b.ordered,sizeof(a.ordered))==0;
}

#include "GpuPngEncoder.h"

struct FinalTexture : RenderTexture {
    ComPtr<IDXGIKeyedMutex> mutex;
    HANDLE handle{}; // borrowed DXGI shared handle
};

class Compositor {
    int _width{},_height{};
    ComPtr<ID3D11Device> _device;
    ComPtr<ID3D11DeviceContext> _context;
    ComPtr<ID3D11VertexShader> _vs;
    ComPtr<ID3D11PixelShader> _ps, _maskPs, _stackPs, _deliveryMaskPs, _motionSdrPs;
    bool _residentMotion{};
    std::array<RenderTexture,2> _motionPingpong;
    RenderTexture _motionBoundary;
    // Two FP16 intermediates and one explicit 8-bit SDR boundary.
    static constexpr uint64_t kMotionScratchBytes=192ull*1024*1024;
    int _hdrProfile{};
    bool _deliveryMode{};
    bool _mixedHdrSources{};
    float _hdrNominalPeak=.1f,_hdrSdrWhite=.0203f;
    const bool _transparent;
    ComPtr<IDXGISwapChain4> _hdrSwap;
    HWND _hdrWindow{};
    HMONITOR _hdrMonitor{};
    ComPtr<ID3D11PixelShader> _hdrDisplayPs,_hdrNormalizePs;
    float _hdrDisplayPeak=1.0f,_hdrSourcePeak=1.0f,_hdrPeakOverride=0.0f;
    bool _hdrReferencePq=false;
    ComPtr<ID3D11Buffer> _maskGeometry;
    ComPtr<ID3D11ShaderResourceView> _maskGeometryView;
    ComPtr<ID3D11Texture2D> _denseTexture;
    ComPtr<ID3D11ShaderResourceView> _denseView;
    int _denseCapacity{},_denseCount{};
    uint64_t _denseRevision{};
    static constexpr int kDenseSide=320,kDensePixels=kDenseSide*kDenseSide,kDenseMax=kMaxStages*4;
    std::array<MaskCacheEntry,4> _maskCache;
    uint64_t _maskClock{};
    MaskCacheStats _maskStats{};
    bool _maskRasterUnavailable{};
    static constexpr uint64_t kMaskCacheBytes=64ull*1024*1024;
    static constexpr UINT kHeaderBytes=22*sizeof(Float4);
    ComPtr<ID3D11SamplerState> _sampler;
    ComPtr<ID3D11Buffer> _constants;
    ComPtr<ID3D11Query> _fence;
    ComPtr<ID3D11Query> _disjoint, _timestampBegin, _timestampEnd;
    ComPtr<IDXGIAdapter3> _adapter;
    FrameMetrics _metrics;
    std::array<FlowWitnessStage,kMaxStages> _flowWitnesses{};
    double _inputWaitMs{-1};
    ComPtr<ID3D11Texture2D> _staging;
    std::vector<std::unique_ptr<Source>> _sources;
    std::array<RenderTexture, 2> _pingpong;
    std::array<PrefixCheckpoint,kMaxStages> _prefix;
    std::array<LayerConstants,kMaxStages> _prefixLayers{};
    std::array<double,kMaxStages> _prefixTimes{};
    bool _prefixValid{};
    PrefixCacheStats _prefixStats{};
    static constexpr uint64_t kPrefixBytes=128ull*1024*1024;
    static constexpr int kPrefixLimit=4;
    // While scrubbing split the existing prefix budget 64/64 between
    // current checkpoints and a bounded history. No playback copy cost.
    static constexpr uint64_t kScrubBytes=64ull*1024*1024;
    std::array<ScrubCheckpoint,4> _scrub;
    ScrubCacheStats _scrubStats{};
    uint64_t _scrubClock{};
    bool _scrubEnabled{};
    bool _scrubAdmissionDisabled{}; // diagnostic pressure mode
    std::array<bool,kMaxStages> _identityFresh{};
    std::array<int64_t,kMaxStages> _framePts{};
    std::array<EffectCheckpoint,kMaxStages> _effectCache;
    bool _effectSnapshotValid{};
    static constexpr uint64_t kEffectCacheBytes=64ull*1024*1024;
    static constexpr int kEffectCacheLimit=2;
    std::array<RenderTexture, 4> _effectScratch;
    struct GradeLutEntry {
        std::array<uint16_t,8> key{};
        int size{};
        uint64_t used{};
        ComPtr<ID3D11ShaderResourceView> view;
    };
    std::array<GradeLutEntry,8> _gradeLuts;
    uint64_t _gradeLutClock{};
    struct DeliveryScratch {
        std::array<RenderTexture,4> effects;
        RenderTexture mask,normalized;
        int width{},height{};
    };
    std::array<DeliveryScratch,kMaxStages> _deliveryScratch, _motionDeliveryScratch;
    static constexpr uint64_t kDeliveryScratchBytes=128ull*1024*1024;
    static constexpr uint64_t kOrderedScratchBytes=256ull*1024*1024;
    static constexpr DXGI_FORMAT kOrderedFormat=DXGI_FORMAT_R16G16B16A16_UNORM;
    std::array<RenderTexture, 2> _historyScratch;
    struct HistoryFrame {
        RenderTexture raster;
        double timestamp=-1;
        uint64_t used=0;
    };
    std::array<HistoryFrame,4> _historyFrames;
    int _historySource=-1;
    uint64_t _historyClock=0;
    static constexpr uint64_t kHistoryCacheBytes=128ull*1024*1024;
    ID3D11ShaderResourceView* _historyView{};
    unsigned _historyIdle{};
    bool _effectScratchUsed{};
    unsigned _effectScratchIdle{};
    GpuScopes _scopes;
    RenderTexture _scopeSnapshot;
    bool _scopeRequested{},_scopeSnapshotReady{};
    DXGI_FORMAT _scratchFormat=DXGI_FORMAT_B8G8R8A8_UNORM;
    bool _scratchFormatChosen{};
    std::array<unsigned,2> _scratchIdle{};
    std::chrono::steady_clock::time_point _lastCapture{};
    uint64_t _textureEvictions{};
    std::array<FinalTexture, kPoolSize> _outputs;
    std::wstring _lastError;
    LUID _adapterId{};
    bool _hasAdapterId{};
    bool _poolHealthy{true};
    uint64_t _poolEpoch{};
    std::unique_ptr<cvexport::Encoder> _exportEncoder;
    std::unique_ptr<GpuPngEncoder> _pngEncoder;

    // Existing Skia title/shape renderer writes a deterministic, transparent
    // PNG. WIC decodes it once into a GPU texture; clip motion, opacity,
    // masks and transitions are thereafter entirely HLSL/D3D11 operations.
    // For clarity this is a one-time CPU texture upload, NOT a fully
    // GPU-rasterized typography engine.
    void LoadPng(Source& source,const wchar_t* path) {
        if(_hdrProfile) {
            const auto file=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
            if(file==INVALID_HANDLE_VALUE)throw std::runtime_error("Cannot inspect HDR overlay PNG.");
            unsigned char header[25]{};
            DWORD received=0;
            const auto ok=ReadFile(file,header,sizeof(header),&received,nullptr);
            CloseHandle(file);
            const unsigned char sig[]={137,80,78,71,13,10,26,10};
            if(!ok || received!=sizeof(header) || std::memcmp(header,sig,8)!=0 ||
                std::memcmp(header+12,"IHDR",4)!=0 ||
                (header[24]!=1 && header[24]!=2 && header[24]!=4 && header[24]!=8))
                throw std::runtime_error("HDR overlay requires an original PNG of at most 8-bit precision.");
        }
        struct Apartment {
            HRESULT state;
            Apartment():state(CoInitializeEx(nullptr,COINIT_MULTITHREADED)) {
                if(FAILED(state) && state!=RPC_E_CHANGED_MODE)
                    Check(state,"Windows COM image decoder initialization failed");
            }
            ~Apartment() {
                if(SUCCEEDED(state))CoUninitialize();
            }
        } apartment;

        // Optional vector recipe is part of the exact leased PNG file. If
        // unsupported or a driver rejects Direct2D, keep the established WIC
        // upload path; native delivery still compares against software pixels.
         ComPtr<IWICImagingFactory> factory;
        Check(CoCreateInstance(CLSID_WICImagingFactory,nullptr,
            CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&factory)),
            "Cannot create Windows PNG imaging factory");
        ComPtr<IWICBitmapDecoder> decoder;
        Check(factory->CreateDecoderFromFilename(path,nullptr,GENERIC_READ,
            WICDecodeMetadataCacheOnLoad,&decoder),
            "Cannot load cached motion-graphics PNG");
        ComPtr<IWICBitmapFrameDecode> image;
        Check(decoder->GetFrame(0,&image),
            "PNG motion-graphic frame missing");
        UINT imageWidth{},imageHeight{};
        Check(image->GetSize(&imageWidth,&imageHeight),
            "PNG dimensions unavailable");
        if(imageWidth==0 ||imageHeight==0 ||
            imageWidth>8192 || imageHeight>8192)
            throw std::runtime_error(
                "Native GPU title PNG dimensions exceed safe limits.");
        ComPtr<IWICBitmapScaler> scaler;
        Check(factory->CreateBitmapScaler(&scaler),
            "Cannot allocate bounded graphics image scaler");
        const int rasterWidth=source.exportWidth?source.exportWidth:_width;
        const int rasterHeight=source.exportHeight?source.exportHeight:_height;
        Check(scaler->Initialize(image.Get(),rasterWidth,rasterHeight,
            WICBitmapInterpolationModeFant),
            "Cannot size title PNG to GPU canvas");
        ComPtr<IWICFormatConverter> converter;
        Check(factory->CreateFormatConverter(&converter),
            "Cannot create PNG-to-BGRA converter");
        Check(converter->Initialize(scaler.Get(),
            GUID_WICPixelFormat32bppBGRA,
            WICBitmapDitherTypeNone,nullptr,0,
            WICBitmapPaletteTypeCustom),
            "Cannot decode transparent title pixels");
        const auto stride=static_cast<UINT>(rasterWidth*4);
        std::vector<uint8_t> pixels(static_cast<size_t>(stride)*rasterHeight);
        Check(converter->CopyPixels(nullptr,stride,
            static_cast<UINT>(pixels.size()),pixels.data()),
            "Cannot upload WIC title image");
        // Independently compare generated GPU artwork against WIC pixels.
        // This one-time load qualification is never a per-frame readback.
        if(cvgraphics::Enabled() && cvgraphics::TrustedArtworkPath(path)) {
            try {
                auto recipe=cvgraphics::ReadRecipe(path);
                if(!recipe.empty()) {
                    CheckNewScratchBytes(uint64_t(rasterWidth)*rasterHeight*28);
                    auto texture=cvgraphics::Render(_device.Get(),_context.Get(),recipe,rasterWidth,rasterHeight);
                    if(!cvgraphics::MatchesReference(_device.Get(),_context.Get(),texture.Get(),
                        pixels.data(),stride,rasterWidth,rasterHeight))
                        throw std::runtime_error("GPU vector artwork differs from authoritative PNG.");
                    ComPtr<ID3D11ShaderResourceView> view;
                    Check(_device->CreateShaderResourceView(texture.Get(),nullptr,&view),
                        "Cannot sample qualified native vector graphics");
                    source.texture=std::move(texture);source.view=std::move(view);
                    return;
                }
                if(cvgraphics::Required())throw std::runtime_error("Required vector recipe absent.");
            } catch(...) {
                if(cvgraphics::Required())throw;
            }
        } else if(cvgraphics::Required() && cvgraphics::Enabled())
            throw std::runtime_error("Required vector artwork is not a generated cache file.");
        D3D11_TEXTURE2D_DESC td{};
        td.Width=static_cast<UINT>(rasterWidth);
        td.Height=static_cast<UINT>(rasterHeight);
        td.MipLevels=td.ArraySize=1;
        td.Format=DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count=1;
        td.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        td.Usage=D3D11_USAGE_DEFAULT;
        D3D11_SUBRESOURCE_DATA upload{};
        upload.pSysMem=pixels.data();
        upload.SysMemPitch=stride;
        Check(_device->CreateTexture2D(&td,&upload,&source.texture),
            "Cannot create GPU title/shape layer");
        Check(_device->CreateShaderResourceView(source.texture.Get(),
            nullptr,&source.view),
            "Cannot sample transparent title GPU texture");
    }

    void CloseDecoder(Source& source) noexcept {
        source.DropFlow();
        source.repeatableFrame=false;
        source.scrubPts=std::numeric_limits<int64_t>::min();
        source.view.Reset();
        source.mutex.Reset();
        source.texture.Reset();
        if(source.decoder) cv_gpu_close(source.decoder);
        source.decoder=nullptr;
        source.decoderKey={};
    }

    void BindDecoder(Source& source) {
        auto shared=cv_gpu_shared_handle(source.decoder,0);
        if(!shared)
            throw std::runtime_error(
                "D3D11VA decoder did not export a shared texture.");
        Check(_device->OpenSharedResource(shared,
            __uuidof(ID3D11Texture2D),
            reinterpret_cast<void**>(source.texture.GetAddressOf())),
            "Decoder and GPU compositor devices cannot share D3D11 textures");
        D3D11_TEXTURE2D_DESC desc{}; source.texture->GetDesc(&desc);
        if(desc.Format!=(source.hdrProfile?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM) ||
           desc.Width!=static_cast<UINT>(source.exportWidth?source.exportWidth:_width) ||
           desc.Height!=static_cast<UINT>(source.exportHeight?source.exportHeight:_height))
            throw std::runtime_error("Decoder output format or dimensions do not match compositor.");
        Check(source.texture.As(&source.mutex),"D3D11VA layer has no keyed mutex");
        Check(_device->CreateShaderResourceView(source.texture.Get(),
            nullptr,&source.view),"Decoder source texture cannot be shader sampled");
    }

    // Only source open/reopen/rebind calls this synchronous check.
    // A fresh check also refreshes the async lease, but cannot undo a
    // previously observed identity mismatch.
    void VerifySource(const Source& source) {
        if(!source.expectedFile.valid)return;
        const auto checked=IdentityClock::now();
        if(!source.expectedFile.Matches(Identify(source.path)))
            throw std::runtime_error("GPU source changed; rebuild the render plan.");
        if(source.identity) {
            std::lock_guard<std::mutex> lock(source.identity->gate);
            if(source.identity->changed)
                throw std::runtime_error("GPU source changed; rebuild the render plan.");
            if(checked>source.identity->checked)source.identity->checked=checked;
        }
    }
    std::shared_ptr<IdentityProbe> MakeIdentity(const std::wstring& path,FileIdentity id) {
        for(const auto& source:_sources)
            if(source->identity && source->path==path && source->expectedFile.Matches(id))
                return source->identity;
        return std::make_shared<IdentityProbe>(path,id);
    }

    void OpenDecoder(Source& source) {
        VerifySource(source);
        if(source.exportWidth) {
            // Dedicated stretched output has a different semantic identity
            // from the viewer's fitted decoder. It must never enter its pool.
            const int opened=_mixedHdrSources?
                cv_gpu_open_mixed_hdr_source(source.path.c_str(),source.exportWidth,
                    source.exportHeight,source.hdrProfile,&source.decoder):
                cv_gpu_open_export_compositor(source.path.c_str(),source.exportWidth,
                    source.exportHeight,source.hdrProfile,&source.decoder);
            if(opened!=0)
                throw std::runtime_error("Cannot open dedicated GPU delivery raster.");
            BindDecoder(source);
            VerifySource(source);
            return;
        }
        const DecoderKey key{Identify(source.path),_adapterId,_width,_height};
        if(!_hdrProfile && _hasAdapterId && _poolHealthy && !MemoryPressured()) {
            source.decoder=gDecoderPool.Take(key,_poolEpoch);
            if(source.decoder) {
                try {
                    BindDecoder(source);
                    if(key.file.Matches(Identify(source.path))) {
                        source.decoderKey=key;
                        return;
                    }
                } catch(...) {
                    // A shared texture import can fail on a new D3D device.
                    // Retry once with a cold session; never retry a bad lease.
                }
                CloseDecoder(source);
            }
        }
        if((_hdrProfile?cv_gpu_open_hdr_compositor(source.path.c_str(),_width,_height,_hdrProfile,&source.decoder):
            cv_gpu_open_compositor(source.path.c_str(),_width,_height,&source.decoder))!=0)
            throw std::runtime_error(
                "Cannot create persistent D3D11VA decoder for GPU layer (check source tags, codec and driver support).");
        BindDecoder(source);
        VerifySource(source);
        if(!_hdrProfile && _hasAdapterId && key.file.Matches(Identify(source.path)))
            source.decoderKey=key;
    }

    void InitTelemetry() {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        if(SUCCEEDED(_device.As(&dxgi)) &&
            SUCCEEDED(dxgi->GetAdapter(&adapter))) {
            DXGI_ADAPTER_DESC desc{};
            if(SUCCEEDED(adapter->GetDesc(&desc))) {
                _adapterId=desc.AdapterLuid;
                _hasAdapterId=true;
            }
            adapter.As(&_adapter);
        }
        D3D11_QUERY_DESC desc{};
        desc.Query=D3D11_QUERY_TIMESTAMP_DISJOINT;
        if(FAILED(_device->CreateQuery(&desc,&_disjoint))) return;
        desc.Query=D3D11_QUERY_TIMESTAMP;
        if(FAILED(_device->CreateQuery(&desc,&_timestampBegin)) ||
            FAILED(_device->CreateQuery(&desc,&_timestampEnd))) {
            _disjoint.Reset();
            _timestampBegin.Reset();
            _timestampEnd.Reset();
        }
    }

    void SampleMemory() noexcept {
        DXGI_QUERY_VIDEO_MEMORY_INFO info{};
        if(_adapter && SUCCEEDED(_adapter->QueryVideoMemoryInfo(
            0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&info))) {
            _metrics.usageBytes=info.CurrentUsage;
            _metrics.budgetBytes=info.Budget;
        } else {
            _metrics.usageBytes=0;
            _metrics.budgetBytes=0;
        }
    }

    bool MemoryPressured() const noexcept {
        return _metrics.budgetBytes &&
            static_cast<double>(_metrics.usageBytes) /
                _metrics.budgetBytes >= .90;
    }

    void CheckNewScratchBytes(uint64_t additional) {
        if(!additional)return;
        SampleMemory();
        if(_metrics.budgetBytes && (static_cast<long double>(_metrics.usageBytes)+additional) >
            .90L*static_cast<long double>(_metrics.budgetBytes))
            throw GpuAllocationError("GPU effect scratch allocation exceeds the projected device budget.");
    }

    // Mandatory source/scratch preparation precedes optional admission.
    // Never evict a target once GPU work may sample it; this routine runs
    // only before choosing cache pointers or submitting any GPU commands.
    bool HasIncrementalTextures() const noexcept {
        for(const auto& entry:_prefix)if(entry.raster.texture)return true;
        for(const auto& entry:_effectCache)if(entry.raster.texture)return true;
        for(const auto& entry:_scrub)if(entry.raster.texture)return true;
        return false;
    }
    void ReleaseOptionalForMandatory(uint64_t additional,bool reopening) {
        SampleMemory();
        if(reopening || (_metrics.budgetBytes &&
            static_cast<long double>(_metrics.usageBytes)+additional >
                .85L*_metrics.budgetBytes)) {
            DropPrefixes();
            DropEffectCache();
            DropScrubCache();
            DropHistoryFrames();
            for(auto& entry:_maskCache)DropMask(entry);
            DropStaging();
            _scopeSnapshot=RenderTexture{};
            _scopeSnapshotReady=false;
            gDecoderPool.Trim(false);
            SampleMemory();
        }
    }

    static int OrderedScratchRequired(const LayerConstants& params) noexcept {
        int required=params.spatialEffects.x>0?3:2;
        for(const auto& entry:params.ordered) {
            if(entry.value.x==0)continue;
            if(entry.flags.x==1 || entry.value.x==36)required=4;
            const auto op=entry.value.x;
            if(op==8 || op==17 || op==18 || op==23 || op==25)
                required=std::max(required,3);
        }
        return required;
    }

    // Cache only verified, exact-time decoded pixels; never cache a
    // temporal result. Therefore a backward seek is equivalent to a cold
    // reconstruction, and sequential playback typically decodes once/frame.
    HistoryFrame* FindHistoryFrame(double timestamp) noexcept {
        for(auto& frame:_historyFrames)
            if(frame.raster.texture && frame.timestamp>=0 &&
                std::abs(frame.timestamp-timestamp)<=1e-6) {
                frame.used=++_historyClock;
                return &frame;
            }
        return nullptr;
    }
    HistoryFrame* ReserveHistoryFrame(double timestamp) {
        if(_scrubAdmissionDisabled || FindHistoryFrame(timestamp))return nullptr;
        const uint64_t frameBytes=uint64_t(_width)*_height*4;
        if(frameBytes*_historyFrames.size()>kHistoryCacheBytes)return nullptr;
        auto* frame=&*std::min_element(_historyFrames.begin(),_historyFrames.end(),
            [](const HistoryFrame& a,const HistoryFrame& b){return a.used<b.used;});
        if(!frame->raster.texture) {
            try {
                // Reserve room for required effect/composite targets before
                // admitting optional history cache storage.
                uint64_t reserve=frameBytes;
                for(const auto& scratch:_effectScratch)if(!scratch.texture)reserve+=frameBytes*2;
                for(const auto& scratch:_pingpong)if(!scratch.texture)reserve+=frameBytes*2;
                CheckNewScratchBytes(reserve);
                InitTarget(frame->raster,false);
            } catch(...) {
                // Optional cache allocation failure must not disable the
                // correctness-first decoder/reconstruction path.
                frame->raster=RenderTexture{};
                frame->timestamp=-1;
                return nullptr;
            }
        }
        frame->timestamp=-1; // publish only after the source copy fence
        frame->used=++_historyClock;
        return frame;
    }

    void BeginTiming() noexcept {
        if(!_disjoint) return;
        _context->Begin(_disjoint.Get());
        _context->End(_timestampBegin.Get());
    }

    void EndTiming() noexcept {
        if(!_disjoint) return;
        _context->End(_timestampEnd.Get());
        _context->End(_disjoint.Get());
    }

    // The existing output fence already completed; never flush or wait
    // for telemetry. Disjoint clocks and unavailable samples stay unknown.
    void ResolveTiming() noexcept {
        if(!_disjoint) return;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT clock{};
        UINT64 begin{},end{};
        constexpr auto flags=D3D11_ASYNC_GETDATA_DONOTFLUSH;
        if(_context->GetData(_disjoint.Get(),&clock,sizeof(clock),flags)==S_OK &&
            !clock.Disjoint && clock.Frequency &&
            _context->GetData(_timestampBegin.Get(),&begin,sizeof(begin),flags)==S_OK &&
            _context->GetData(_timestampEnd.Get(),&end,sizeof(end),flags)==S_OK &&
            end>=begin)
            _metrics.gpuMs=1000.0*static_cast<double>(end-begin)/clock.Frequency;
    }

    void DropSource(Source& source) noexcept {
        if(source.acquired) return;
        if(source.texture) ++_textureEvictions;
        CloseDecoder(source);
    }

    void DropScratch(size_t index) noexcept {
        if(_pingpong[index].texture) ++_textureEvictions;
        _pingpong[index]=RenderTexture{};
    }

    void DropPrefix(int index) noexcept {
        auto& entry=_prefix[index];
        if(entry.raster.texture) {
            ++_textureEvictions;
            ++_prefixStats.evictions;
        }
        entry=PrefixCheckpoint{};
    }

    void DropPrefixes() noexcept {
        _prefixValid=false;
        for(int i=0;i<Count();++i)DropPrefix(i);
    }

    void DropScrub(ScrubCheckpoint& entry) noexcept {
        if(entry.raster.texture) {
            ++_textureEvictions;
            ++_scrubStats.evictions;
        }
        entry.raster=RenderTexture{};
        entry.valid=false;
        entry.end=-1;
        entry.lastUse=0;
        entry.bytes=0;
        entry.format=DXGI_FORMAT_UNKNOWN;
    }

    void DropScrubCache() noexcept {
        for(auto& entry:_scrub)DropScrub(entry);
    }

    uint64_t ScrubBytes() const noexcept {
        uint64_t bytes=0;
        for(const auto& entry:_scrub)bytes+=entry.bytes;
        return bytes;
    }

    // Only verified stills and existing strict-clock video requests can
    // survive nonconsecutive seeks. Loose-clock nearest-frame selection
    // depends on decoder state, so stop at that dependency instead.
    int ScrubEligibleEnd(const double* times,const LayerConstants* layers,
        bool scopeRequested) {
        if(!_scrubEnabled || _scrubAdmissionDisabled || (_hdrProfile && !_deliveryMode) || _exportEncoder || HasTemporal(times,layers) ||
            !_metrics.budgetBytes ||
            static_cast<long double>(_metrics.usageBytes)+PrefixReserve(layers,times,scopeRequested) >
                .85L*_metrics.budgetBytes) {
            DropScrubCache();
            return -1;
        }
        int end=-1;
        for(int i=0;i<Count();++i) {
            if(times[i]<0) {end=i;continue;}
            const auto& source=*_sources[i];
            if(!source.adjustment) {
                if(!_identityFresh[i] || (_hdrProfile && layers[i].additional.w!=2))break;
            }
            end=i;
        }
        if(end<0)DropScrubCache();
        return end;
    }

    bool ScrubMatches(const ScrubCheckpoint& entry,const double* times,
        const LayerConstants* layers,int end,bool final) const noexcept {
        if(!entry.valid || !entry.raster.texture || entry.end!=end || entry.final!=final)
            return false;
        for(int i=0;i<=end;++i) {
            if((times[i]>=0)!=(entry.times[i]>=0))return false;
            if(times[i]<0)continue;
            const auto& source=*_sources[i];
            if(!source.still && !source.adjustment &&
                (times[i]!=entry.times[i] || entry.actualPts[i]==std::numeric_limits<int64_t>::min()))return false;
            if(std::memcmp(&layers[i],&entry.layers[i],sizeof(LayerConstants))!=0)return false;
        }
        return true;
    }

    ScrubCheckpoint* FindScrub(const double* times,const LayerConstants* layers,
        int eligibleEnd,int lastActive) noexcept {
        ScrubCheckpoint* best=nullptr;
        for(auto& entry:_scrub) {
            if(entry.end>eligibleEnd || entry.end<0 ||
                (entry.final?entry.end!=Count()-1:entry.end>=lastActive) ||
                !ScrubMatches(entry,times,layers,entry.end,entry.final))continue;
            if(!best || entry.final || entry.end>best->end)best=&entry;
        }
        return best;
    }

    // Admission happens before drawing. Protect the texture being sampled
    // and any second pending write from eviction during this request.
    ScrubCheckpoint* ReserveScrub(int end,bool final,const double* times,
        const LayerConstants* layers,bool scopeRequested,
        const ScrubCheckpoint* protectedEntry,const ScrubCheckpoint* pending) {
        for(auto& entry:_scrub)
            if(ScrubMatches(entry,times,layers,end,final)) {
                entry.lastUse=++_scrubClock;
                return nullptr;
            }
        const auto format=final?(_hdrProfile?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM):_scratchFormat;
        const uint64_t bytes=uint64_t(_width)*_height*
            (format==DXGI_FORMAT_R16G16B16A16_FLOAT?8:4);
        // Do not evict useful older frames for a request that cannot
        // coexist with the protected/pending textures (notably 4K FP16
        // prefixes plus BGRA final frames).
        const uint64_t pinned=(protectedEntry?protectedEntry->bytes:0)+
            (pending && pending!=protectedEntry?pending->bytes:0);
        if(bytes+pinned>kScrubBytes)return nullptr;
        const auto oldest=[&](const ScrubCheckpoint* exclude) {
            ScrubCheckpoint* result=nullptr;
            for(auto& entry:_scrub) {
                if(&entry==protectedEntry || &entry==pending || &entry==exclude)continue;
                if(!result || entry.lastUse<result->lastUse)result=&entry;
            }
            return result;
        };
        auto* target=oldest(nullptr);
        if(!target)return nullptr;
        while(ScrubBytes()-target->bytes+bytes>kScrubBytes) {
            auto* victim=oldest(target);
            if(!victim || !victim->raster.texture) {
                // Empty entries may sort first; choose a resident victim.
                victim=nullptr;
                for(auto& entry:_scrub)
                    if(&entry!=target && &entry!=protectedEntry && &entry!=pending &&
                        entry.raster.texture && (!victim || entry.lastUse<victim->lastUse))
                        victim=&entry;
            }
            if(!victim)return nullptr;
            DropScrub(*victim);
        }
        target->valid=false;
        if(target->format!=format)DropScrub(*target);
        if(!target->raster.texture) {
            try {
                CheckNewScratchBytes(bytes+PrefixReserve(layers,times,scopeRequested));
                // A budget that disappears during optional allocation is
                // not permission to allocate unaccounted VRAM.
                if(!_metrics.budgetBytes)return nullptr;
                InitTarget(target->raster,false,format);
                target->bytes=bytes;
                target->format=format;
            } catch(...) {DropScrub(*target);return nullptr;}
        }
        target->end=end;
        target->final=final;
        target->lastUse=++_scrubClock;
        return target;
    }

    void PublishScrub(ScrubCheckpoint* entry,const double* times,
        const LayerConstants* layers) noexcept {
        if(!entry || !entry->raster.texture)return;
        for(int i=0;i<=entry->end;++i)if(times[i]>=0 && !_sources[i]->still && !_sources[i]->adjustment &&
            _framePts[i]==std::numeric_limits<int64_t>::min())return;
        std::copy_n(_framePts.begin(),entry->end+1,entry->actualPts.begin());
        std::copy_n(times,entry->end+1,entry->times.begin());
        std::memcpy(entry->layers.data(),layers,(entry->end+1)*sizeof(LayerConstants));
        entry->valid=true;
        ++_scrubStats.writes;
    }

    void DropEffectCheckpoint(int index) noexcept {
        auto& entry=_effectCache[index];
        if(entry.raster.texture) {
            ++_textureEvictions;
            ++_prefixStats.effectEvictions;
        }
        entry.raster=RenderTexture{};
        entry.valid=false;
    }

    void DropEffectCache() noexcept {
        _effectSnapshotValid=false;
        for(int i=0;i<Count();++i)DropEffectCheckpoint(i);
    }

    static bool StageTemporal(const LayerConstants& layer) noexcept {
        if(layer.additional.w>=3)return true;
        for(const auto& effect:layer.ordered)
            if(effect.value.x==28 || effect.value.x==29)return true;
        return false;
    }
    int FirstTemporal(const double* times,const LayerConstants* layers) const noexcept {
        for(int i=0;i<Count();++i)
            if(times[i]>=0 && StageTemporal(layers[i]))return i;
        return Count();
    }
    bool HasTemporal(const double* times,const LayerConstants* layers) const noexcept {
        return FirstTemporal(times,layers)<Count();
    }

    // Reserve the mandatory scratch and scope resources before optional
    // checkpoints. Use FP16 estimates even before precision is selected.
    uint64_t PrefixReserve(const LayerConstants* layers,const double* times,
        bool scopeRequested) const noexcept {
        const uint64_t pixels=uint64_t(_width)*_height;
        uint64_t bytes=0;
        for(const auto& target:_pingpong)if(!target.texture)bytes+=pixels*8;
        if(_residentMotion) {
            for(const auto& target:_motionPingpong)if(!target.texture)bytes+=pixels*8;
            if(!_motionBoundary.texture)bytes+=pixels*4;
            // Reserve separate SDR coverage scratch for child masks.
            for(int i=0;i<Count();++i)if(times[i]>=0 && _sources[i]->motionRole==1 &&
                layers[i].operation.y==-2 && layers[i].operation.z>0) {
                const auto& source=*_sources[i];
                bytes+=uint64_t(source.exportWidth)*source.exportHeight*4;
            }
        }
        bool ordered=false,masked=false;
        for(int i=0;i<Count();++i)if(times[i]>=0) {
            ordered|=layers[i].advancedColour.w>.5f;
            masked|=layers[i].operation.z>0;
            if(layers[i].additional.w>=3 && !_sources[i]->flow) {
                const auto& source=*_sources[i];
                const UINT w=source.exportWidth?source.exportWidth:_width,h=source.exportHeight?source.exportHeight:_height;
                bytes+=GpuOpticalFlow::RequiredBytes(w,h)+8ull*w*h;
            }
            if(layers[i].additional.w==5 && (!_sources[i]->flow || !_sources[i]->flow->HasExposureStorage())) {
                const auto& source=*_sources[i];
                const UINT w=source.exportWidth?source.exportWidth:_width,h=source.exportHeight?source.exportHeight:_height;
                bytes+=GpuOpticalFlow::ExposureBytes(w,h);
            }
            if(layers[i].additional.w==5 && layers[i].operation.z>0 &&
                (!_sources[i]->flow || !_sources[i]->flow->HasBaseStorage())) {
                const auto& source=*_sources[i];
                const UINT w=source.exportWidth?source.exportWidth:_width,h=source.exportHeight?source.exportHeight:_height;
                bytes+=16ull*w*h;
            }
            if(layers[i].additional.w==5 && layers[i].flowControl.y>0 &&
                (!_sources[i]->flow || !_sources[i]->flow->HasEndpointStorage())) {
                const auto& source=*_sources[i];
                const UINT w=source.exportWidth?source.exportWidth:_width,h=source.exportHeight?source.exportHeight:_height;
                bytes+=GpuOpticalFlow::EndpointBytes(w,h);
            }
        }
        if(ordered)
            for(const auto& target:_effectScratch)if(!target.texture)bytes+=pixels*8;
        if(masked)
            for(const auto& entry:_maskCache)if(!entry.raster.texture)bytes+=pixels*4;
        bool history=false;
        for(int i=0;i<Count();++i)if(times[i]>=0 && layers[i].additional.w<3 && StageTemporal(layers[i]))history=true;
        if(history)for(const auto& target:_historyScratch)if(!target.texture)bytes+=pixels*8;
        if(scopeRequested && !_scopeSnapshot.texture)bytes+=pixels*4;
        return bytes;
    }

    // Cache only consecutive successful frame requests. In particular a
    // loose-clock decoder can reuse its converted frame on an identical
    // request, but cannot be assumed to select the same frame after a seek.
    // Any busy/error path invalidates this snapshot before another request.
    int PlanPrefixes(const double* times,const LayerConstants* layers,
        int count,bool scopeRequested,std::array<bool,kMaxStages>& wanted) {
        const int temporalStage=FirstTemporal(times,layers);
        const uint64_t reserve=PrefixReserve(layers,times,scopeRequested);
        const uint64_t bytes=uint64_t(_width)*_height*8;
        if(_scrubAdmissionDisabled || _exportEncoder || count<2 ||
            !_metrics.budgetBytes ||
            static_cast<long double>(_metrics.usageBytes)+reserve >
                .85L*_metrics.budgetBytes) {
            DropPrefixes();
            return -1;
        }
        // Temporal reconstruction must still execute. Earlier unrelated
        // prefixes are ordinary deterministic composites. HDR prefixes
        // remain FP16 in the session's composition domain; legacy HDR
        // encodes PQ on the final pass, delivery HDR retains its signal.
        int eligible=0;
        for(int i=0;i<temporalStage;++i)if(times[i]>=0)++eligible;
        eligible=std::min(eligible,count-1);
        const int limit=std::min({eligible,kPrefixLimit,
            static_cast<int>((_scrubEnabled?kPrefixBytes-kScrubBytes:kPrefixBytes)/bytes)});
        if(limit<1) {DropPrefixes();return -1;}
        // Spread bounded checkpoints over the chain, preferring the last
        // intermediate when only one fits. Never cache the final BGRA slot.
        int ordinal=0;
        for(int i=0;i<Count();++i)if(times[i]>=0) {
            if(ordinal<eligible)
                for(int j=0;j<limit;++j) {
                    const int selected=limit==1?eligible-1:j*(eligible-1)/(limit-1);
                    if(ordinal==selected)wanted[i]=true;
                }
            ++ordinal;
        }
        int reuse=-1;
        bool same=_prefixValid;
        for(int i=0;i<Count();++i) {
            const bool active=times[i]>=0;
            if(same) {
                same=active==(_prefixTimes[i]>=0);
                if(same && active) {
                    const auto& source=*_sources[i];
                    same=(source.adjustment || source.still || times[i]==_prefixTimes[i]) &&
                        std::memcmp(&layers[i],&_prefixLayers[i],sizeof(LayerConstants))==0;
                    // Same path is not sufficient after an external change.
                    // Also require the decoder to still own its last frame.
                    if(same && !source.adjustment) {
                        same=_identityFresh[i] && source.texture &&
                            (source.still || (source.decoder && source.repeatableFrame));
                        if(same && _scrubEnabled && (!_hdrProfile || _deliveryMode) && !HasTemporal(times,layers) && !source.still)
                            same=source.scrubPts!=std::numeric_limits<int64_t>::min();
                    }
                }
            }
            if(!same)_prefix[i].valid=false;
            if(!wanted[i])DropPrefix(i);
            else if(same && _prefix[i].valid && _prefix[i].raster.texture)reuse=i;
        }
        return reuse;
    }

    void AllocatePrefixes(std::array<bool,kMaxStages>& wanted,
        const LayerConstants* layers,const double* times,bool scopeRequested,int reuse) {
        const uint64_t bytes=uint64_t(_width)*_height*8;
        for(int i=reuse+1;i<Count();++i)if(wanted[i] && !_prefix[i].raster.texture) {
            try {
                CheckNewScratchBytes(bytes+PrefixReserve(layers,times,scopeRequested));
                if(!_metrics.budgetBytes) {wanted[i]=false;continue;}
                InitTarget(_prefix[i].raster,false,_scratchFormat);
            } catch(...) {
                // An optional allocation never forces software fallback.
                // A lost device will still fail the normal fence/renderer.
                DropPrefix(i);
                wanted[i]=false;
            }
        }
    }

    // A non-adjustment ordered stack is independent of the accumulated
    // image. Keep its BGRA result when a lower stage is edited. Use a
    // dependency-specific key (not a hash or rounded parameter comparison).
    // Source pixels remain leased normally for masks/original-image blending.
    void PlanEffects(const double* times,const LayerConstants* layers,
        bool scopeRequested,std::array<bool,kMaxStages>& wanted,
        std::array<bool,kMaxStages>& hits) {
        const auto bytes=uint64_t(_width)*_height*8;
        const auto reserve=PrefixReserve(layers,times,scopeRequested);
        if(_scrubAdmissionDisabled || _hdrProfile || _exportEncoder ||
            !_metrics.budgetBytes ||
            static_cast<long double>(_metrics.usageBytes)+reserve >
                .85L*_metrics.budgetBytes) {
            DropEffectCache();
            return;
        }
        const int limit=std::min(kEffectCacheLimit,static_cast<int>(kEffectCacheBytes/bytes));
        std::array<int,kMaxStages> scores{};
        for(int i=0;i<Count();++i) {
            auto& entry=_effectCache[i];
            const auto& source=*_sources[i];
            const bool eligible=times[i]>=0 && !source.adjustment &&
                _identityFresh[i] && layers[i].advancedColour.w==1 && !StageTemporal(layers[i]);
            const bool same=eligible && _effectSnapshotValid &&
                entry.valid && entry.raster.texture && source.texture &&
                (source.still || (source.decoder && source.repeatableFrame && entry.time==times[i])) &&
                SameOrderedInputs(entry.params,layers[i]) &&
                (!_scrubEnabled || _hdrProfile || HasTemporal(times,layers) || source.still ||
                    (source.scrubPts!=std::numeric_limits<int64_t>::min() &&
                     source.scrubPts==entry.actualPts));
            // Source identity was sampled once for this request, above.
            hits[i]=same;
            entry.valid=same;
            if(eligible) {
                // Prefer a verified existing hit, then static inputs,
                // then the longest ordered stack when choosing two slots.
                int operations=0;
                for(const auto& effect:layers[i].ordered)if(effect.value.x!=0)++operations;
                scores[i]=1+operations+(source.still?64:0)+(same?128:0);
            }
        }
        for(int k=0;k<limit;++k) {
            const auto it=std::max_element(scores.begin(),scores.end());
            if(*it==0)break;
            const int i=static_cast<int>(it-scores.begin());
            wanted[i]=true;
            *it=0;
        }
        for(int i=0;i<Count();++i)if(!wanted[i]) {
            DropEffectCheckpoint(i);
            hits[i]=false;
        }
        _effectSnapshotValid=false;
    }

    void AllocateEffectCache(const double* times,const LayerConstants* layers,
        bool scopeRequested,int reuse,std::array<bool,kMaxStages>& wanted) {
        const auto bytes=uint64_t(_width)*_height*8;
        for(int i=reuse+1;i<Count();++i)if(wanted[i] && !_effectCache[i].raster.texture) {
            try {
                CheckNewScratchBytes(bytes+PrefixReserve(layers,times,scopeRequested));
                if(!_metrics.budgetBytes) {wanted[i]=false;continue;}
                InitTarget(_effectCache[i].raster,false,kOrderedFormat);
            } catch(...) {
                DropEffectCheckpoint(i);
                wanted[i]=false;
            }
        }
    }

    void DropHistoryFrames() noexcept {
        for(auto& frame:_historyFrames) {
            if(frame.raster.texture)++_textureEvictions;
            frame=HistoryFrame{};
        }
        _historySource=-1;
    }
    void DropHistoryScratch() noexcept {
        DropHistoryFrames();
        _historyView=nullptr;
        for(auto& surface:_historyScratch) {
            if(surface.texture) ++_textureEvictions;
            surface=RenderTexture{};
        }
        _historyIdle=0;
    }
    void DropDeliveryScratch() noexcept {
        for(auto& scratch:_deliveryScratch)scratch=DeliveryScratch{};
    }
    void DropEffectScratch() noexcept {
        DropDeliveryScratch();
        for(auto& lut:_gradeLuts)lut=GradeLutEntry{};
        for(auto& surface:_effectScratch) {
            if(surface.texture) ++_textureEvictions;
            surface=RenderTexture{};
        }
        _effectScratchIdle=0;
    }

    void DropStaging() noexcept {
        if(_staging) ++_textureEvictions;
        _staging.Reset();
    }

    void DropMask(MaskCacheEntry& entry) noexcept {
        if(entry.raster.texture) ++_textureEvictions;
        entry.raster=RenderTexture{};
        entry.count=0;
    }

    void EvictIdleTextures(const std::array<bool,kMaxStages>& active,int count,
        const std::array<bool,2>& scratchUsed) {
        const bool pressure=MemoryPressured();
        if(pressure || count<2)DropPrefixes();
        if(pressure)DropScrubCache();
        if(pressure || count==0)DropEffectCache();
        if(pressure || count==0) {
            for(auto& target:_motionPingpong)target=RenderTexture{};
            _motionBoundary=RenderTexture{};
            for(auto& workspace:_motionDeliveryScratch)workspace=DeliveryScratch{};
        }
        if(_historyView) _historyIdle=0;
        else _historyIdle=std::min(_historyIdle+1,120u);
        if(pressure || count==0 || _historyIdle>=120) DropHistoryScratch();
        if(_effectScratchUsed) _effectScratchIdle=0;
        else _effectScratchIdle=std::min(_effectScratchIdle+1,120u);
        if(pressure || count==0 || _effectScratchIdle>=120) DropEffectScratch();
        for(auto& entry:_maskCache) {
            if(entry.raster.texture && (pressure || count==0 || _maskClock-entry.lastUse>120)) {
                DropMask(entry);
            }
        }
        if(pressure) gDecoderPool.Trim(false);
        if(pressure || std::chrono::steady_clock::now()-_lastCapture>=
            std::chrono::seconds(10)) DropStaging();
        // Gap frames need no scratch; one active stage needs only the
        // black background target. The last stage draws directly to dest.
        for(size_t i=0;i<_pingpong.size();++i) {
            if(scratchUsed[i]) _scratchIdle[i]=0;
            else {
                _scratchIdle[i]=std::min(_scratchIdle[i]+1,120u);
                if(pressure || _scratchIdle[i]>=120) DropScratch(i);
            }
        }
        for(size_t i=0;i<_sources.size();++i) {
            auto& source=*_sources[i];
            if(active[i]) {source.idleFrames=0;continue;}
            source.idleFrames=std::min(source.idleFrames+1,120u);
            // This runs after the existing fence and ReleaseSources.
            // Inactive layers have no outstanding decoder or shader work.
            // Never reclaim an Avalonia output or an acquired source.
            const bool persistentHdr=_hdrProfile && _deliveryMode && !_transparent && !_exportEncoder;
            if((pressure && source.idleFrames>=30) ||
                (!persistentHdr && source.idleFrames>=120)) DropSource(source);
        }
    }

    void InitTarget(RenderTexture& target, bool shared,
        DXGI_FORMAT format=DXGI_FORMAT_B8G8R8A8_UNORM,int rasterWidth=0,int rasterHeight=0) {
        D3D11_TEXTURE2D_DESC td{};
        td.Width = static_cast<UINT>(rasterWidth?rasterWidth:_width);
        td.Height = static_cast<UINT>(rasterHeight?rasterHeight:_height);
        td.ArraySize = 1;
        td.MipLevels = 1;
        td.Format = format;
        td.SampleDesc.Count = 1;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.MiscFlags = shared ? D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX : 0;
        // Build transactionally: a failed view allocation must not leave
        // a nonnull texture with missing RTV/SRV on the retry path.
        RenderTexture next;
        Check(_device->CreateTexture2D(&td,nullptr,&next.texture),
            "Cannot allocate bounded GPU render target");
        Check(_device->CreateRenderTargetView(
            next.texture.Get(),nullptr,&next.target),
            "Cannot create native compositor render target");
        Check(_device->CreateShaderResourceView(
            next.texture.Get(),nullptr,&next.view),
            "Cannot create native compositor shader resource");
        target=std::move(next);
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
                if(source->mutex->ReleaseSync(0)!=S_OK)
                    _poolHealthy=false;
                source->acquired=false;
            }
        }
    }
    void UploadMaskGeometry(const LayerConstants& params,int count) {
        // WRITE_DISCARD avoids synchronizing with an earlier draw. Only
        // headers and referenced vertices are written; unused slots are
        // never read. All seven sample headers are explicitly initialized.
        D3D11_MAPPED_SUBRESOURCE mapped{};
        Check(_context->Map(_maskGeometry.Get(),0,D3D11_MAP_WRITE_DISCARD,0,&mapped),
            "Cannot upload GPU mask geometry");
        auto* dest=static_cast<Float4*>(mapped.pData);
        for(int sample=0;sample<7;++sample) {
            const int offset=sample*520;
            std::memcpy(dest+offset,params.maskBank+offset,8*sizeof(Float4));
            _maskStats.geometryBytes+=8*sizeof(Float4);
            for(int mask=0;mask<count;++mask) {
                const auto& h=params.maskBank[offset+mask];
                if(h.x<=0)continue;
                const int n=h.x==3?std::clamp(static_cast<int>(std::abs(h.w)),3,128):1;
                const int first=offset+8+mask*128;
                std::memcpy(dest+first,params.maskBank+first,n*sizeof(Float4));
                _maskStats.geometryBytes+=n*sizeof(Float4);
            }
        }
        _context->Unmap(_maskGeometry.Get(),0);
    }

    ID3D11ShaderResourceView* PrepareMask(const LayerConstants& params,
        std::array<Float4,22>& header,int count) {
        if(count==0)return nullptr;
        const uint64_t bytes=static_cast<uint64_t>(_width)*_height*4;
        // A single cheap primitive is usually faster in the composite
        // itself. Rasterize polygon masks and expensive combinations.
        bool complex=count>1,dense=false;
        for(int mask=0;mask<count;++mask) {
            dense=dense || params.maskBank[mask].x==4;
            complex=complex || params.maskBank[mask].x==3 || params.maskBank[520+mask].x>0;
        }
        auto direct=[&]()->ID3D11ShaderResourceView* {
            ++_maskStats.directDraws;
            UploadMaskGeometry(params,count);
            return nullptr;
        };
        if(dense || !complex || !_maskPs || _maskRasterUnavailable || MemoryPressured() || bytes>kMaskCacheBytes)
            return direct();
        const size_t capacity=static_cast<size_t>(std::min<uint64_t>(
            _maskCache.size(),kMaskCacheBytes/bytes));
        MaskCacheEntry* victim=nullptr;
        for(size_t i=0;i<capacity;++i) {
            auto& entry=_maskCache[i];
            if(entry.raster.texture && entry.count==count &&
                std::memcmp(entry.key.data(),params.maskBank,sizeof(params.maskBank))==0) {
                entry.lastUse=_maskClock;
                ++_maskStats.hits;
                return entry.raster.view.Get();
            }
            if(!victim || !entry.raster.texture ||
                (victim->raster.texture && entry.lastUse<victim->lastUse))victim=&entry;
        }
        if(!victim)return direct();
        if(!victim->raster.texture) {
            SampleMemory();
            if(_metrics.budgetBytes && _metrics.usageBytes+bytes>
                static_cast<uint64_t>(_metrics.budgetBytes*.90)) {
                return direct();
            }
            try {
                InitTarget(victim->raster,false,DXGI_FORMAT_R16G16_UNORM);
            } catch(...) {
                DropMask(*victim);
                Check(_device->GetDeviceRemovedReason(),"GPU mask raster device removed");
                // Avoid repeated allocation failure in the hot path.
                _maskRasterUnavailable=true;
                return direct();
            }
        }
        ++_maskStats.misses;
        UploadMaskGeometry(params,count);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _maskStats.headerBytes+=kHeaderBytes;
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetShaderResources(3,1,_maskGeometryView.GetAddressOf());
        _context->OMSetRenderTargets(1,victim->raster.target.GetAddressOf(),nullptr);
        _context->PSSetShader(_maskPs.Get(),nullptr,0);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* noGeometry=nullptr;
        _context->PSSetShaderResources(3,1,&noGeometry);
        ID3D11RenderTargetView* noTarget=nullptr;
        _context->OMSetRenderTargets(1,&noTarget,nullptr);
        std::memcpy(victim->key.data(),params.maskBank,sizeof(params.maskBank));
        victim->count=count;
        victim->lastUse=_maskClock;
        return victim->raster.view.Get();
    }

    static ComPtr<ID3DBlob> CompileShader(const char* entry,const char* target) {
            ComPtr<ID3DBlob> bytecode,errors;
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
            return bytecode;
    }

    void EnsureStackShader() {
        if(_stackPs)return;
        if(_hdrProfile && !_deliveryMode)throw std::runtime_error("HDR effects require delivery rasters.");
        static const auto bytes=CompileShader("PSStack","ps_4_0");
        Check(_device->CreatePixelShader(bytes->GetBufferPointer(),bytes->GetBufferSize(),nullptr,&_stackPs),
            "Create ordered effect shader");
    }

    void DrawStackPass(ID3D11ShaderResourceView* input,ID3D11ShaderResourceView* original,
        const RenderTexture& output,const Float4& effect,float mode,
        const Float4& look,const Float4& extra,int rasterWidth=0,int rasterHeight=0,float pixelScale=0) {
        std::array<Float4,22> header{};
        header[5].z=static_cast<float>(rasterWidth?rasterWidth:_width);
        header[5].w=static_cast<float>(rasterHeight?rasterHeight:_height);
        header[8].x=pixelScale;
        header[8].y=_hdrProfile?1.0f:0.0f;
        header[9].w=mode; header[18]=effect;
        header[10]=look; header[11]=extra;
        _context->PSSetShader(_stackPs.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        ID3D11ShaderResourceView* inputs[]={original,input};
        _context->PSSetShaderResources(0,2,inputs);
        _context->OMSetRenderTargets(1,output.target.GetAddressOf(),nullptr);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* empty[]={nullptr,nullptr};
        _context->PSSetShaderResources(0,2,empty);
        ID3D11RenderTargetView* target=nullptr;
        _context->OMSetRenderTargets(1,&target,nullptr);
    }

    ID3D11ShaderResourceView* GradeLutView(const LayerConstants::OrderedEffect& entry) {
        if(!std::isfinite(entry.value.y)||entry.value.y<2||entry.value.y>64||entry.value.y!=std::floor(entry.value.y))
            throw std::runtime_error("Invalid native grade LUT size.");
        int size=static_cast<int>(entry.value.y);
        const float words[]={entry.first.x,entry.first.y,entry.first.z,entry.first.w,
            entry.second.x,entry.second.y,entry.second.z,entry.second.w};
        std::array<uint16_t,8> key{};
        const wchar_t digits[]=L"0123456789ABCDEF";
        std::wstring name;
        for(int i=0;i<8;i++) {
            if(!std::isfinite(words[i]) || words[i]<0 || words[i]>65535 || words[i]!=std::floor(words[i]))
                throw std::runtime_error("Invalid native grade LUT digest.");
            key[i]=static_cast<uint16_t>(words[i]);
            for(int shift=12;shift>=0;shift-=4)name+=digits[(key[i]>>shift)&15];
        }
        if(size<2 || size>64 || entry.value.y!=size)throw std::runtime_error("Invalid native grade LUT size.");
        for(auto& item:_gradeLuts)if(item.view && item.key==key && item.size==size) {
            item.used=++_gradeLutClock;return item.view.Get();
        }
        std::array<wchar_t,32768> temp{};
        DWORD length=GetTempPathW(static_cast<DWORD>(temp.size()),temp.data());
        if(!length || length>=temp.size())throw std::runtime_error("Cannot resolve native LUT cache.");
        const auto path=std::filesystem::path(temp.data())/L"CrypticVideo"/L"NativeGradeLuts"/(name+L".rgba32");
        const size_t bytes=size_t(size)*size*size*sizeof(Float4);
        std::vector<Float4> data(size_t(size)*size*size);
        std::ifstream file(path,std::ios::binary);
        if(!file.read(reinterpret_cast<char*>(data.data()),static_cast<std::streamsize>(bytes)) ||
            file.peek()!=std::char_traits<char>::eof())
            throw std::runtime_error("Missing or malformed native grade LUT resource.");
        // Verify content, not only path/mtime. A stale or corrupted staged
        // asset must fail closed before the native renderer uses it.
        BCRYPT_ALG_HANDLE algorithm=nullptr;
        if(BCryptOpenAlgorithmProvider(&algorithm,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0)
            throw std::runtime_error("Cannot verify native grade LUT identity.");
        std::array<unsigned char,32> digest{};
        const auto status=BCryptHash(algorithm,nullptr,0,reinterpret_cast<PUCHAR>(data.data()),
            static_cast<ULONG>(bytes),digest.data(),static_cast<ULONG>(digest.size()));
        BCryptCloseAlgorithmProvider(algorithm,0);
        if(status<0)throw std::runtime_error("Native grade LUT digest failed.");
        for(int i=0;i<8;i++)if(key[i]!=(uint16_t(digest[2*i])*256+digest[2*i+1]))
            throw std::runtime_error("Native grade LUT content changed.");
        for(const auto& v:data)if(!std::isfinite(v.x)||!std::isfinite(v.y)||!std::isfinite(v.z)||
            v.x< -2||v.x>2||v.y< -2||v.y>2||v.z< -2||v.z>2||v.w!=1)
            throw std::runtime_error("Invalid native grade LUT sample.");
        auto* victim=&*std::min_element(_gradeLuts.begin(),_gradeLuts.end(),
            [](const GradeLutEntry& a,const GradeLutEntry& b){return a.used<b.used;});
        *victim=GradeLutEntry{};
        CheckNewScratchBytes(bytes);
        D3D11_TEXTURE3D_DESC description{};
        description.Width=description.Height=description.Depth=static_cast<UINT>(size);
        description.MipLevels=1;description.Format=DXGI_FORMAT_R32G32B32A32_FLOAT;
        description.Usage=D3D11_USAGE_IMMUTABLE;description.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA initial{data.data(),static_cast<UINT>(size*sizeof(Float4)),static_cast<UINT>(size*size*sizeof(Float4))};
        ComPtr<ID3D11Texture3D> texture;
        Check(_device->CreateTexture3D(&description,&initial,&texture),"Cannot allocate native grade LUT");
        Check(_device->CreateShaderResourceView(texture.Get(),nullptr,&victim->view),"Cannot create native grade LUT view");
        victim->key=key;victim->size=size;victim->used=++_gradeLutClock;
        return victim->view.Get();
    }
    void DrawAdvancedGradePass(ID3D11ShaderResourceView* input,const RenderTexture& output,
        const LayerConstants::OrderedEffect& entry) {
        std::array<Float4,22> header{};
        header[9].w=entry.value.x;
        header[10]=entry.value;header[11]=entry.first;header[12]=entry.second;header[13]=entry.flags;
        D3D11_TEXTURE2D_DESC dimensions{};output.texture->GetDesc(&dimensions);
        header[5].z=static_cast<float>(dimensions.Width);header[5].w=static_cast<float>(dimensions.Height);
        auto* lut=entry.value.x==35?GradeLutView(entry):nullptr;
        _context->PSSetShader(_stackPs.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        _context->PSSetShaderResources(1,1,&input);
        _context->PSSetShaderResources(5,1,&lut);
        _context->OMSetRenderTargets(1,output.target.GetAddressOf(),nullptr);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* empty=nullptr;
        _context->PSSetShaderResources(1,1,&empty);_context->PSSetShaderResources(5,1,&empty);
        ID3D11RenderTargetView* target=nullptr;_context->OMSetRenderTargets(1,&target,nullptr);
    }

    void DrawSecondaryPass(ID3D11ShaderResourceView* input,const RenderTexture& output,
        const LayerConstants::OrderedEffect* entries,int count) {
        std::array<Float4,22> header{};
        D3D11_TEXTURE2D_DESC dimensions{};
        output.texture->GetDesc(&dimensions);
        header[5].z=static_cast<float>(dimensions.Width);
        header[5].w=static_cast<float>(dimensions.Height);
        header[9].z=static_cast<float>(count);
        header[9].w=32;
        for(int k=0;k<count;k++) {
            header[10+3*k]=entries[k].value;
            header[11+3*k]=entries[k].first;
            header[12+3*k]=entries[k].second;
        }
        _context->PSSetShader(_stackPs.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        ID3D11ShaderResourceView* inputs[]={nullptr,input};
        _context->PSSetShaderResources(0,2,inputs);
        _context->OMSetRenderTargets(1,output.target.GetAddressOf(),nullptr);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* empty[]={nullptr,nullptr};
        _context->PSSetShaderResources(0,2,empty);
        ID3D11RenderTargetView* target=nullptr;
        _context->OMSetRenderTargets(1,&target,nullptr);
    }

    ID3D11ShaderResourceView* OrderedEffects(ID3D11ShaderResourceView* input,
        const LayerConstants& params,DeliveryScratch* deliveryScratch=nullptr,float pixelScale=0) {
        const bool delivery=deliveryScratch!=nullptr;
        const int effectWidth=delivery?deliveryScratch->width:_width;
        const int effectHeight=delivery?deliveryScratch->height:_height;
        const float scale=delivery?pixelScale:effectWidth/960.0f;
        auto& scratch=delivery?deliveryScratch->effects:_effectScratch;
        if((_hdrProfile && !delivery) || !input || (params.operation.y<0 && !delivery))
            throw std::runtime_error("Invalid ordered SDR effect stage.");
        EnsureStackShader();
        if(params.advancedColour.w!=1)throw std::runtime_error("Invalid ordered GPU flag.");
        int required=OrderedScratchRequired(params);
        uint64_t estimatedSamples=0;
        const uint64_t pixels=uint64_t(effectWidth)*effectHeight;
        for(int mask=0;mask<std::clamp(static_cast<int>(params.operation.z),0,4);mask++)
            if(static_cast<int>(params.maskBank[mask].z)>1)
                throw std::runtime_error("Ordered GPU corner pin unsupported.");
        for(const auto& entry:params.ordered) {
            const auto& effect=entry.value;
            if(effect.x==0)continue;
            if(effect.x<1 || (effect.x>29 && (effect.x<32 || effect.x>36)) || !std::isfinite(effect.x) ||
                effect.x!=std::floor(effect.x) || !std::isfinite(effect.y) ||
                !std::isfinite(effect.z) || !std::isfinite(effect.w) ||
                (entry.flags.x!=0 && entry.flags.x!=1))
                throw std::runtime_error("Unsupported ordered GPU effect.");
            if(effect.x==32) {
                if(_hdrProfile)throw std::runtime_error("Native HDR qualifiers need independent gamut/precision validation.");
                auto in=[](float v,float lo,float hi){return std::isfinite(v) && v>=lo && v<=hi;};
                const auto& q=entry.first; const auto& c=entry.second;
                if(entry.flags.x!=0 || !in(effect.y,-.5f,.5f) || !in(effect.z,0,360) || !in(effect.w,1,180) ||
                    !in(q.x,0,180) || !in(q.y,0,1) || !in(q.z,q.y,1) || !in(q.w,0,.5f) ||
                    !in(c.x,0,1) || !in(c.y,c.x,1) || !in(c.z,-180,180) || !in(c.w,0,2))
                    throw std::runtime_error("Invalid GPU secondary qualifier.");
            }
            if(effect.x>=33 && effect.x<=36) {
                if(_hdrProfile || !delivery || entry.flags.x!=0)
                    throw std::runtime_error("Advanced native grade is SDR delivery-only.");
                if(effect.x==36) {
                    if(effect.y<0||effect.y>1||effect.z<0||effect.z>8||effect.w<0||effect.w>8||
                        effect.z!=std::floor(effect.z)||effect.w!=std::floor(effect.w))
                        throw std::runtime_error("Invalid animated grade endpoints.");
                    int start=static_cast<int>(&entry-params.ordered)+1;
                    int end=start+static_cast<int>(effect.z+effect.w);
                    if(end>32)throw std::runtime_error("Animated grade endpoints exceed descriptor budget.");
                    for(int i=start;i<end;i++) {
                        const auto& child=params.ordered[i];
                        if(child.flags.x!=0 || (child.value.x!=27 && (child.value.x<32||child.value.x>35)))
                            throw std::runtime_error("Invalid nested grade endpoint opcode.");
                    }
                } else if(effect.x!=35) {
                    const float values[]={effect.y,effect.z,effect.w,entry.first.x,entry.first.y,entry.first.z,
                        entry.second.x,entry.second.y,entry.second.z,entry.flags.y,entry.flags.z,entry.flags.w};
                    for(float v:values)if(!std::isfinite(v)||std::abs(v)>1)
                        throw std::runtime_error("Invalid native advanced grade parameter.");
                }
            }
            // Estimate a conservative upper bound before issuing any stack
            // draws. A 32-slot stack must not imply unbounded GPU time.
            const bool animated=entry.flags.x==1;
            const float amount=animated?entry.first.y:effect.y;
            const float radiusParam=animated?entry.first.w:effect.z;
            if(!std::isfinite(amount) || !std::isfinite(radiusParam))
                throw std::runtime_error("Invalid ordered endpoint workload.");
            uint64_t taps=1;
            if(effect.x==22) {
                const int r=std::max(1,static_cast<int>(std::floor(std::clamp(amount,0.f,4.f)*scale+.5f)));
                taps=uint64_t(2*r+1)*(2*r+1)*(r==1?1:8);
            } else if(effect.x==8 || effect.x==17 || effect.x==18 || effect.x==25) {
                const float sigma=effect.x==8?std::clamp(amount,0.f,10.f):
                    (effect.x==25?10.f:std::clamp(radiusParam,1.f,32.f))*scale;
                taps=4+4*static_cast<uint64_t>(std::ceil(3*sigma)/2);
            } else if(effect.x==12 || effect.x==14 || effect.x==24 || effect.x==26 || effect.x==9)taps=9;
            else if(effect.x==23)taps=5; // compact reduction visits each input pixel only twice
            uint64_t corners=1;
            if(animated) {
                if(effect.x==27)corners=std::abs(entry.flags.z-entry.flags.y)>1e-6f?2:1;
                else {
                    if(std::abs(entry.first.y-entry.first.x)>1e-6f)corners*=2;
                    if(std::abs(entry.first.w-entry.first.z)>1e-6f)corners*=2;
                    if(std::abs(entry.second.y-entry.second.x)>1e-6f)corners*=2;
                }
            }
            estimatedSamples+=pixels*(taps+2)*corners;
            if(estimatedSamples>500000000ull)
                throw std::runtime_error("Ordered GPU stack exceeds bounded shader work; use software rendering.");
        }
        const uint64_t pixelBytes=8;
        const uint64_t bytes=uint64_t(effectWidth)*effectHeight*pixelBytes*required;
        if(bytes>(_hdrProfile?kDeliveryScratchBytes:kOrderedScratchBytes))
            throw std::runtime_error("Ordered GPU effect scratch exceeds the available budget.");
        uint64_t additional=0;
        for(int k=0;k<required;k++)
            if(!scratch[k].texture)additional+=uint64_t(effectWidth)*effectHeight*pixelBytes;
        CheckNewScratchBytes(additional);
        for(int k=0;k<required;k++)
            if(!scratch[k].texture) InitTarget(scratch[k],false,_hdrProfile?DXGI_FORMAT_R16G16B16A16_FLOAT:kOrderedFormat,effectWidth,effectHeight);
        _effectScratchUsed=true;
        auto pass=[&](ID3D11ShaderResourceView* src,ID3D11ShaderResourceView* original,const RenderTexture& dst,const Float4& effect,float mode,const Float4& look,const Float4& extra) {
            DrawStackPass(src,original,dst,effect,mode,look,extra,delivery?effectWidth:0,delivery?effectHeight:0,delivery?scale:0);
        };
        auto freeSlot=[&](ID3D11ShaderResourceView* first,ID3D11ShaderResourceView* second,
            ID3D11ShaderResourceView* third=nullptr) {
            for(int k=0;k<required;k++) {
                auto* view=scratch[k].view.Get();
                if(view!=first && view!=second && view!=third) return k;
            }
            throw std::runtime_error("No free GPU effect scratch texture.");
        };
        auto renderEffect=[&](ID3D11ShaderResourceView* src,const Float4& effect,
            const Float4& look,const Float4& extra,int slot,ID3D11ShaderResourceView* protectedView) -> ID3D11ShaderResourceView* {
            if(effect.x==0 || (effect.x!=5 && effect.x!=32 && std::abs(effect.y)<.000001f))return src;
            if(effect.x==22) {
                if(effect.y<0 || effect.y>4)throw std::runtime_error("Invalid GPU median radius.");
                const int radius=std::max(1,static_cast<int>(std::floor(effect.y*scale+.5f)));
                const uint64_t samples=uint64_t(effectWidth)*effectHeight*(2*radius+1)*(2*radius+1)*8;
                if(radius>1 && samples>350000000ull)
                    throw std::runtime_error("Exact GPU median exceeds bounded sampling workload; use software median.");
            }
            if(effect.x==23 && std::floor(effect.y*scale+.5f)<=1)return src;
            int next=freeSlot(src,protectedView);
            if(effect.x==23) {
                pass(src,nullptr,scratch[next],effect,1,look,extra);
                auto* horizontal=scratch[next].view.Get();
                next=freeSlot(src,horizontal,protectedView);
                pass(horizontal,nullptr,scratch[next],effect,2,look,extra);
                auto* compact=scratch[next].view.Get();
                next=freeSlot(src,compact,protectedView);
                pass(compact,src,scratch[next],effect,3,look,extra);
            } else if(effect.x==8 || effect.x==17 || effect.x==18 || effect.x==25) {
                pass(src,nullptr,scratch[next],effect,1,look,extra);
                auto* horizontal=scratch[next].view.Get();
                next=freeSlot(src,horizontal,protectedView);
                pass(horizontal,src,scratch[next],effect,2,look,extra);
            } else if(effect.x==28 || effect.x==29) {
                if(slot!=0 || !_historyView) throw std::runtime_error("Missing exact GPU temporal history.");
                pass(src,_historyView,scratch[next],effect,0,look,extra);
            } else pass(src,nullptr,scratch[next],effect,0,look,extra);
            return scratch[next].view.Get();
        };
        auto runEffect=[&](const Float4& effect,const Float4& look,const Float4& extra,int slot) {
            input=renderEffect(input,effect,look,extra,slot,nullptr);
        };
        // Mirror production ordering: preset, base grade, then stack.
        // Neutral values skip their passes; temporal admission rejects any
        // non-neutral prepass because prior frames are decoded unfiltered.
        if(params.spatialEffects.x>0)runEffect(Float4{8,params.spatialEffects.x,0,0},Float4{},Float4{},-1);
        if(params.spatialEffects.y>0)runEffect(Float4{9,params.spatialEffects.y,0,0},Float4{},Float4{},-1);
        if(params.spatialEffects.z>.5f)runEffect(Float4{1,1,0,0},Float4{},Float4{},-1);
        if(params.spatialEffects.w>.5f)runEffect(Float4{2,1,0,0},Float4{},Float4{},-1);
        if(std::abs(params.colour.y)>1e-6f || std::abs(params.colour.z-1)>1e-6f ||
            std::abs(params.colour.w-1)>1e-6f || std::abs(params.colour2.x-1)>1e-6f ||
            std::abs(params.advancedColour.x)>1e-6f || std::abs(params.advancedColour.y)>1e-6f ||
            std::abs(params.advancedColour.z)>1e-6f)
            runEffect(Float4{27,1,0,0},Float4{params.colour.y,params.colour.z,params.colour.w,params.colour2.x},
                Float4{params.advancedColour.x,params.advancedColour.y,params.advancedColour.z,0},-1);
        for(int slot=0;slot<32;slot++) {
            const auto& entry=params.ordered[slot];
            const auto& effect=entry.value;
            if(effect.x==36) {
                // Endpoint appearances must start from the identical input.
                // Keep that input and the low result protected while rendering
                // the high endpoint. Every child is a one-pass colour kernel.
                auto* original=input;
                auto endpoint=[&](int start,int count,ID3D11ShaderResourceView* protectedView) {
                    auto* current=original;
                    for(int k=start;k<start+count;k++) {
                        const auto& child=params.ordered[k];
                        const int target=freeSlot(current,original,protectedView);
                        if(child.value.x==32)DrawSecondaryPass(current,scratch[target],&child,1);
                        else if(child.value.x>=33 && child.value.x<=35)DrawAdvancedGradePass(current,scratch[target],child);
                        else pass(current,nullptr,scratch[target],child.value,0,child.first,child.second);
                        current=scratch[target].view.Get();
                    }
                    return current;
                };
                int lowCount=static_cast<int>(effect.z),highCount=static_cast<int>(effect.w);
                if(effect.y<=0)input=endpoint(slot+1,lowCount,nullptr);
                else if(effect.y>=1)input=endpoint(slot+1+lowCount,highCount,nullptr);
                else {
                    auto* low=endpoint(slot+1,lowCount,nullptr);
                    auto* high=endpoint(slot+1+lowCount,highCount,low);
                    if(low==high)input=low;
                    else {
                        int target=freeSlot(low,high);
                        pass(high,low,scratch[target],Float4{31,effect.y,0,0},0,Float4{},Float4{});
                        input=scratch[target].view.Get();
                    }
                }
                slot+=lowCount+highCount;
                continue;
            }
            if(effect.x>=33 && effect.x<=35) {
                const int next=freeSlot(input,nullptr);
                DrawAdvancedGradePass(input,scratch[next],entry);
                input=scratch[next].view.Get();
                continue;
            }
            if(effect.x==32) {
                int count=1;
                while(count<4 && slot+count<32 && params.ordered[slot+count].value.x==32)++count;
                const int next=freeSlot(input,nullptr);
                DrawSecondaryPass(input,scratch[next],&entry,count);
                input=scratch[next].view.Get();
                slot+=count-1;
                continue;
            }
            const Float4 look=effect.x==27?entry.first:Float4{};
            const Float4 extra=effect.x==27?entry.second:Float4{};
            if(entry.flags.x==0) {
                runEffect(effect,look,extra,slot);
                continue;
            }
            if(effect.x==0 || effect.x>=28)
                throw std::runtime_error("Unsupported animated native opcode.");
            const auto& first=entry.first;
            const auto& second=entry.second;
            const float lo[]={effect.x==27?entry.flags.y:first.x,effect.x==27?0:first.z,effect.x==27?0:second.x};
            const float hi[]={effect.x==27?entry.flags.z:first.y,effect.x==27?0:first.w,effect.x==27?0:second.y};
            const float value[]={effect.y,effect.z,effect.w};
            float fraction[3]{};
            for(int axis=0;axis<3;axis++) {
                if(!std::isfinite(lo[axis]) || !std::isfinite(hi[axis]) || hi[axis]<lo[axis])
                    throw std::runtime_error("Invalid GPU effect endpoint range.");
                if(hi[axis]-lo[axis]>1e-6f)
                    fraction[axis]=std::clamp((value[axis]-lo[axis])/(hi[axis]-lo[axis]),0.0f,1.0f);
            }
            // Evaluate each corner of the appearance cube from the SAME
            // preceding raster, accumulating a normalized trilinear blend.
            // Four reusable targets suffice even for a two-pass diffusion
            // corner while retaining both input and previous accumulation.
            auto* original=input;
            ID3D11ShaderResourceView* accumulated=nullptr;
            float total=0;
            for(int corner=0;corner<8;corner++) {
                float weight=1;
                for(int axis=0;axis<3;axis++)
                    weight*=corner&(1<<axis)?fraction[axis]:1-fraction[axis];
                if(weight<=0)continue;
                Float4 variant{effect.x,corner&1?hi[0]:lo[0],corner&2?hi[1]:lo[1],corner&4?hi[2]:lo[2]};
                if(effect.x==20)variant.w=corner&4?second.w:second.z;
                auto* rendered=renderEffect(original,variant,look,extra,slot,accumulated);
                if(!accumulated) accumulated=rendered;
                else if(accumulated!=rendered) {
                    int target=freeSlot(original,accumulated,rendered);
                    pass(rendered,accumulated,scratch[target],
                        Float4{31,weight/(total+weight),0,0},0,Float4{},Float4{});
                    accumulated=scratch[target].view.Get();
                }
                total+=weight;
            }
            if(!accumulated)throw std::runtime_error("No GPU effect endpoint evaluated.");
            input=accumulated;
        }
        return input;
    }

    ID3D11ShaderResourceView* PrepareDeliveryRaster(const Source& source,const LayerConstants& params,
        std::array<Float4,22> header,int count,ID3D11ShaderResourceView* base=nullptr,
        ID3D11ShaderResourceView* overrideOriginal=nullptr,bool forceNormalize=false) {
        const int width=source.adjustment?_width:source.exportWidth,
            height=source.adjustment?_height:source.exportHeight;
        const bool ordered=params.advancedColour.w>.5f;
        auto* original=overrideOriginal?overrideOriginal:(source.adjustment?base:(source.flowActive?source.FlowView():source.view.Get()));
        if(!original)throw std::runtime_error("Missing native delivery source.");
        if(!ordered && !count && !forceNormalize)return original;
        const int inputProfile=(!overrideOriginal && source.flowActive)?source.flowOutputProfile:source.hdrProfile;
        const bool normalize=_hdrProfile && !source.adjustment && inputProfile!=_hdrProfile;
        // Stable size-keyed workspaces avoid reallocating on every layer of
        // every frame. All sizes share one hard resident scratch budget.
        DeliveryScratch* workspace=nullptr;
        uint64_t resident=0;
        for(auto& entry:_deliveryScratch) {
            if(entry.width==width && entry.height==height)workspace=&entry;
            const uint64_t bytes=uint64_t(entry.width)*entry.height*(_hdrProfile?8:4);
            for(const auto& texture:entry.effects)if(texture.texture)resident+=uint64_t(entry.width)*entry.height*8;
            if(entry.mask.texture)resident+=bytes;
            if(entry.normalized.texture)resident+=bytes;
        }
        if(!workspace)for(auto& entry:_deliveryScratch)if(!entry.width) {
            workspace=&entry; entry.width=width; entry.height=height; break;
        }
        if(!workspace)throw std::runtime_error("Delivery scratch table exhausted.");
        const uint64_t bytes=uint64_t(width)*height*(_hdrProfile?8:4);
        const int required=ordered?OrderedScratchRequired(params):0;
        uint64_t missing=count && !workspace->mask.texture?bytes:0;
        if(normalize && !workspace->normalized.texture)missing+=bytes;
        for(int k=0;k<required;k++)if(!workspace->effects[k].texture)missing+=uint64_t(width)*height*8;
        if(_hdrProfile && resident+missing>kDeliveryScratchBytes) {
            // Earlier layers have already drawn into the composite. Their
            // source-space workspaces are not inputs to the next layer.
            // D3D11 retains submitted resources until their draws complete.
            for(auto& entry:_deliveryScratch)if(&entry!=workspace && entry.width) {
                const auto oldBytes=uint64_t(entry.width)*entry.height*8;
                for(const auto& texture:entry.effects)if(texture.texture)resident-=oldBytes;
                if(entry.mask.texture)resident-=oldBytes;
                if(entry.normalized.texture)resident-=oldBytes;
                entry=DeliveryScratch{};
            }
        }
        if(resident+missing>(_hdrProfile?kDeliveryScratchBytes:kOrderedScratchBytes))
            throw std::runtime_error("Delivery source effects exceed aggregate scratch memory.");
        CheckNewScratchBytes(missing);
        D3D11_VIEWPORT viewport{};
        viewport.Width=static_cast<float>(width); viewport.Height=static_cast<float>(height);
        viewport.MaxDepth=1;
        _context->RSSetViewports(1,&viewport);
        if(normalize) {
            if(!_hdrNormalizePs) {
                static const auto code=CompileShader("PSHdrNormalize","ps_4_0");
                Check(_device->CreatePixelShader(code->GetBufferPointer(),code->GetBufferSize(),nullptr,&_hdrNormalizePs),
                    "Create HDR source normalization shader");
            }
            if(!workspace->normalized.texture)
                InitTarget(workspace->normalized,false,DXGI_FORMAT_R16G16B16A16_FLOAT,width,height);
            std::array<Float4,22> conversion{};
            conversion[8]=Float4{static_cast<float>(inputProfile),static_cast<float>(_hdrProfile),
                _hdrNominalPeak,_hdrSdrWhite};
            _context->UpdateSubresource(_constants.Get(),0,nullptr,conversion.data(),0,0);
            _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
            _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
            _context->PSSetShader(_hdrNormalizePs.Get(),nullptr,0);
            _context->PSSetShaderResources(1,1,&original);
            _context->OMSetRenderTargets(1,workspace->normalized.target.GetAddressOf(),nullptr);
            _context->Draw(3,0);
            ID3D11ShaderResourceView* empty=nullptr;
            ID3D11RenderTargetView* target=nullptr;
            _context->PSSetShaderResources(1,1,&empty);
            _context->OMSetRenderTargets(1,&target,nullptr);
            original=workspace->normalized.view.Get();
        }
        auto* filtered=original;
        if(ordered) filtered=OrderedEffects(filtered,params,workspace,
            source.adjustment?_width/960.0f:params.polygon[1].z);
        _effectScratchUsed=true;
        if(!count)return filtered;
        if(!workspace->mask.texture) {
            CheckNewScratchBytes(bytes);
            InitTarget(workspace->mask,false,_hdrProfile?DXGI_FORMAT_R16G16B16A16_FLOAT:DXGI_FORMAT_B8G8R8A8_UNORM,width,height);
        }
        if(!_deliveryMaskPs) {
            static const auto bytecode=CompileShader("PSDeliveryMask","ps_4_0");
            Check(_device->CreatePixelShader(bytecode->GetBufferPointer(),bytecode->GetBufferSize(),
                nullptr,&_deliveryMaskPs),"Create source coverage shader");
        }
        UploadMaskGeometry(params,count);
        header[5].z=static_cast<float>(width); header[5].w=static_cast<float>(height);
        _context->PSSetShader(_deliveryMaskPs.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        auto* maskBase=source.flowBaseActive && !overrideOriginal?source.flow->BaseView():original;
        ID3D11ShaderResourceView* inputs[]={nullptr,filtered,nullptr,_maskGeometryView.Get(),maskBase};
        _context->PSSetShaderResources(0,5,inputs);
        _context->PSSetShaderResources(6,1,_denseView.GetAddressOf());
        _context->OMSetRenderTargets(1,workspace->mask.target.GetAddressOf(),nullptr);
        _context->Draw(3,0);
        ID3D11ShaderResourceView* empty[]={nullptr,nullptr,nullptr,nullptr,nullptr};
        _context->PSSetShaderResources(0,5,empty);
        _context->PSSetShaderResources(6,1,empty);
        ID3D11RenderTargetView* target=nullptr;
        _context->OMSetRenderTargets(1,&target,nullptr);
        return workspace->mask.view.Get();
    }

    bool Draw(const Source& source,const LayerConstants& originalParams,
        const RenderTexture& below,const RenderTexture& output,
        EffectCheckpoint* checkpoint,bool reuseEffect) {
        // The exposure has already consumed the preset, primary grade and
        // prefix descriptors. Preserve compositing/transform uniforms and
        // execute each downstream ordered descriptor exactly once.
        std::unique_ptr<LayerConstants> suffix;
        if(source.flowActive && originalParams.additional.w==5 && originalParams.flowControl.z>=2) {
            const int count=static_cast<int>(originalParams.flowControl.z)-2;
            if(count<0 || count>32)throw std::runtime_error("Invalid shutter prefix count.");
            suffix=std::make_unique<LayerConstants>(originalParams);
            for(int k=0;k<32;k++)suffix->ordered[k]=k+count<32?originalParams.ordered[k+count]:LayerConstants::OrderedEffect{};
            suffix->colour.y=0;suffix->colour.z=suffix->colour.w=1;
            suffix->colour2.x=1;
            suffix->advancedColour.x=suffix->advancedColour.y=suffix->advancedColour.z=0;
            suffix->spatialEffects=Float4{};
            for(auto& e:suffix->effects)e=Float4{};
        }
        const auto& params=suffix?*suffix:originalParams;
        const bool delivery=params.operation.y==-2;
        if(delivery) {
            if(!_deliveryMode || (!_exportEncoder && !_hdrProfile && !_residentMotion) || source.adjustment || !source.exportWidth ||
                params.operation.z<0 || params.operation.z>4 ||
                !std::isfinite(params.polygon[1].z) || params.polygon[1].z<=0)
                throw std::runtime_error("Invalid native delivery geometry stage.");
            const auto& canvas=params.polygon[5];
            const auto& layer=params.polygon[6];
            const auto& texture=params.polygon[7];
            const auto finite=[](const Float4& v) {
                return std::isfinite(v.x) && std::isfinite(v.y) &&
                    std::isfinite(v.z) && std::isfinite(v.w);
            };
            if(!finite(canvas) || !finite(layer) || !finite(texture) ||
                canvas.x<0 || canvas.y<0 || canvas.z<=0 || canvas.w<=0 ||
                canvas.x+canvas.z>1.00001f || canvas.y+canvas.w>1.00001f ||
                layer.z<=0 || layer.w<=0 || texture.x!=0 || texture.y!=0 ||
                texture.z!=1 || texture.w!=1 ||
                std::abs(layer.z*canvas.z*_width-source.exportWidth)>.01f ||
                std::abs(layer.w*canvas.w*_height-source.exportHeight)>.01f)
                throw std::runtime_error("Invalid native export source rectangle.");
        } else if(source.exportWidth)
            throw std::runtime_error("Dedicated export raster requires geometry mode.");
        bool effectWritten=false;
        D3D11_VIEWPORT viewport{};
        viewport.Width=static_cast<float>(_width);
        viewport.Height=static_cast<float>(_height);
        viewport.MinDepth=0;
        viewport.MaxDepth=1;
        _context->RSSetViewports(1,&viewport);
        _context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        _context->VSSetShader(_vs.Get(),nullptr,0);
        std::array<Float4,22> header{};
        std::memcpy(header.data(),&params,kHeaderBytes);
        const int count=std::clamp(static_cast<int>(params.operation.z),0,4);
        // MaskControl.y is an internal effects-alpha flag; zw are raster size.
        header[5].y=0;
        header[5].z=static_cast<float>(_width);
        header[5].w=static_cast<float>(_height);
        for(int mask=0;mask<count;++mask)
            if(static_cast<int>(params.maskBank[mask].z)==1)header[5].y=1;
        auto* layerView=source.flowActive?source.FlowView():source.view.Get();
        const bool hdrAdjustment=_hdrProfile && _deliveryMode && source.adjustment;
        if(hdrAdjustment) {
            layerView=PrepareDeliveryRaster(source,params,header,count,below.view.Get());
            _context->RSSetViewports(1,&viewport);
        } else if(delivery) {
            layerView=PrepareDeliveryRaster(source,params,header,count);
            _context->RSSetViewports(1,&viewport);
        } else if(params.advancedColour.w>.5f) {
            if(reuseEffect && checkpoint)layerView=checkpoint->raster.view.Get();
            else {
                layerView=OrderedEffects(source.adjustment?below.view.Get():layerView,params);
                if(checkpoint && checkpoint->raster.texture) {
                    for(auto& target:_effectScratch)if(target.view.Get()==layerView) {
                        // Both are private 16-bit UNORM targets. Transfer ownership
                        // of the completed result and leave an equivalent
                        // spare for later stages: no additional GPU copy.
                        std::swap(target,checkpoint->raster);
                        effectWritten=true;
                        break;
                    }
                }
            }
        }
        auto* coverage=(_hdrProfile || delivery)?nullptr:PrepareMask(params,header,count);
        header[9].w=(_hdrProfile && _deliveryMode)?(_transparent?1.0f:0.0f):(coverage?1.0f:0.0f);
        if(_hdrProfile && _deliveryMode)
            header[8]=Float4{static_cast<float>((hdrAdjustment || count || params.advancedColour.w>.5f)?_hdrProfile:(source.flowActive?source.flowOutputProfile:source.hdrProfile)),static_cast<float>(_hdrProfile),
                _hdrNominalPeak,_hdrSdrWhite};
        _context->OMSetRenderTargets(1,output.target.GetAddressOf(),nullptr);
        _context->PSSetShader(_ps.Get(),nullptr,0);
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _maskStats.headerBytes+=kHeaderBytes;
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetSamplers(0,1,_sampler.GetAddressOf());
        ID3D11ShaderResourceView* resources[]={
            below.view.Get(),layerView,coverage,
            count && !coverage && !delivery?_maskGeometryView.Get():nullptr,
            params.advancedColour.w>.5f && !source.adjustment && !delivery?(source.flowBaseActive?source.flow->BaseView():(source.flowActive?source.FlowView():source.view.Get())):nullptr};
        _context->PSSetShaderResources(0,5,resources);
        _context->PSSetShaderResources(6,1,_denseView.GetAddressOf());
        _context->Draw(3,0);
        ID3D11ShaderResourceView* nulls[]={nullptr,nullptr,nullptr,nullptr,nullptr};
        _context->PSSetShaderResources(0,5,nulls);
        _context->PSSetShaderResources(6,1,nulls);
        ID3D11RenderTargetView* nullTarget=nullptr;
        _context->OMSetRenderTargets(1,&nullTarget,nullptr);
        return effectWritten;
    }

public:
    explicit Compositor(const wchar_t* const* paths,int count,
        int width,int height,int profile=0,bool transparent=false,const int* rasters=nullptr,
        const int* sourceProfiles=nullptr,int nominalPeak=1000,int sdrWhite=203):
        _width(width),_height(height),_hdrProfile(profile),_deliveryMode(rasters!=nullptr),
        _mixedHdrSources(sourceProfiles!=nullptr),_hdrNominalPeak(nominalPeak/10000.0f),
        _hdrSdrWhite(sdrWhite/10000.0f),_transparent(transparent) {
        if(sourceProfiles && (!profile || !rasters || nominalPeak<400 || nominalPeak>10000 ||
            sdrWhite<80 || sdrWhite>300))
            throw std::runtime_error("Invalid mixed HDR delivery colour contract.");
        if(transparent && (count<1 || count>kMaxStages || (profile && (count!=1 || !rasters || !sourceProfiles))))
            throw std::runtime_error("Transparent compositor requires one source and explicit HDR raster when applicable.");
        if(profile<0 || profile>2) throw std::runtime_error("Invalid HDR profile");
        if(!paths || count<1 || count>kMaxStages ||
            width<2 ||height<2 ||width>3840 ||height>2160 ||
            (width&1)||(height&1))
            throw std::runtime_error("GPU compositor supports 1-4 sources and even <=3840x2160 output.");
        if(rasters) {
            if(transparent && !profile)throw std::runtime_error("SDR delivery rasters cannot use transparent preview.");
            uint64_t pixels=0;
            for(int i=0;i<count;++i) {
                int rw=rasters[i*2],rh=rasters[i*2+1];
                if(rw==0 && rh==0) {
                    if(profile && (!sourceProfiles || !paths[i] || *paths[i]))throw std::runtime_error("HDR delivery requires explicit source rasters.");
                    continue;
                }
                if(!paths[i] || !*paths[i] || rw<2 || rh<2 || rw>8192 || rh>8192 ||
                    uint64_t(rw)*rh>33554432ull)
                    throw std::runtime_error("Invalid delivery raster dimensions.");
                pixels+=uint64_t(rw)*rh;
                if(pixels>67108864ull)throw std::runtime_error("Delivery raster budget exceeded.");
            }
        }
        D3D_FEATURE_LEVEL level{};
        D3D_FEATURE_LEVEL requested[]={
            D3D_FEATURE_LEVEL_11_0,D3D_FEATURE_LEVEL_10_1};
        Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,requested,2,D3D11_SDK_VERSION,
            &_device,&level,&_context),
            "Cannot create hardware D3D11 compositing device");
        if(level<D3D_FEATURE_LEVEL_11_0)
            throw std::runtime_error("GPU compositing requires D3D11 feature level 11.");
        _poolEpoch=gDecoderPool.Epoch();
        InitTelemetry();
        SampleMemory();
        if(MemoryPressured()) gDecoderPool.Trim(false);
        // All source decoders must be GPU-shareable with this device. This
        // fails cleanly on multi-adapter laptops if cross-GPU sharing is
        // unavailable; the FFmpeg graph remains the fallback.
        int hardwareDecoders=0, groupChildren=0;
        for(int i=0;i<count;i++) {
            if(!paths[i])
                throw std::runtime_error("GPU render plan contains null source path.");
            auto source=std::make_unique<Source>();
            source->hdrProfile=sourceProfiles?sourceProfiles[i]:profile;
            if(source->hdrProfile<0 || source->hdrProfile>2)
                throw std::runtime_error("Invalid HDR source transfer profile.");
            std::wstring path(paths[i]);
            const std::wstring childMarker=L"cv-motion-child|",parentMarker=L"cv-motion-parent|";
            if(path.rfind(childMarker,0)==0) {
                source->motionRole=1;path.erase(0,childMarker.size());++groupChildren;
                _residentMotion=true;
            } else if(path.rfind(parentMarker,0)==0) {
                source->motionRole=2;path.erase(0,parentMarker.size());
                if(!groupChildren)throw std::runtime_error("Resident motion parent has no child stages.");
                groupChildren=0;_residentMotion=true;
            } else if(groupChildren)throw std::runtime_error("Interrupted resident motion group.");
            if(source->motionRole && (_transparent || source->hdrProfile!=0 ||
                path.size()<4 || _wcsicmp(path.c_str()+path.size()-4,L".png")!=0))
                throw std::runtime_error("Invalid resident motion source binding.");
            if(rasters) {
                source->exportWidth=rasters[i*2]; source->exportHeight=rasters[i*2+1];
                if(source->exportWidth)CheckNewScratchBytes(uint64_t(source->exportWidth)*source->exportHeight*4);
            }
            if(_hdrProfile && !sourceProfiles &&
                (path.empty() || (path.size()>=4 && _wcsicmp(path.c_str()+path.size()-4,L".png")==0)))
                throw std::runtime_error("Legacy HDR compositor accepts tagged video only.");
            if(_transparent && path.empty())throw std::runtime_error("Transparent compositor requires a real source.");
            if(_hdrProfile && path.empty() && source->hdrProfile!=profile)
                throw std::runtime_error("HDR adjustment must use the working transfer.");
            if(_hdrProfile && path.size()>=4 && _wcsicmp(path.c_str()+path.size()-4,L".png")==0 && source->hdrProfile!=0)
                throw std::runtime_error("HDR still path accepts SDR PNG only.");
            if(path.empty()) {
                // Source-free adjustment clip. Shader uses accumulated
                // image as its input. No decoder, no texture allocation.
                source->adjustment=true;
            } else if(path.size()>=4 &&
                _wcsicmp(path.c_str()+path.size()-4,L".png")==0) {
                source->still=true;
                source->path=path;
                source->expectedFile=Identify(path);
                source->identity=MakeIdentity(path,source->expectedFile);
                // The parent binding carries geometry and immutable identity
                // only. Its actual texture is produced by the group passes.
                if(source->motionRole!=2)LoadPng(*source,path.c_str());
                VerifySource(*source);
            } else {
                if(++hardwareDecoders>kMaxDecoders)
                    throw std::runtime_error(
                        "GPU plan exceeds four persistent hardware decoders.");
                source->path=path;
                source->expectedFile=Identify(path);
                source->identity=MakeIdentity(path,source->expectedFile);
                OpenDecoder(*source);
            }
            if(source->exportWidth) {
                SampleMemory();
                if(MemoryPressured())throw std::runtime_error("Delivery source exceeds GPU memory budget.");
            }
            _sources.push_back(std::move(source));
        }

        if(groupChildren)throw std::runtime_error("Unterminated resident motion group.");
        // Bytecode is device-independent; cache the two fixed shader
        // variants once per process, but create device-local shader objects.
        static const auto vertexBytecode=CompileShader("VSMain","vs_4_0");
        static const auto pixelBytecode=CompileShader("PSMain","ps_4_0");
        auto selectedBytecode=_hdrProfile?CompileShader(_deliveryMode?"PSHdrDelivery":"PSHdr","ps_4_0"):pixelBytecode;
        Check(_device->CreateVertexShader(vertexBytecode->GetBufferPointer(),
            vertexBytecode->GetBufferSize(),nullptr,&_vs),
            "Cannot create HLSL vertex shader");
        Check(_device->CreatePixelShader(selectedBytecode->GetBufferPointer(),
            selectedBytecode->GetBufferSize(),nullptr,&_ps),
            "Cannot create HLSL composite shader");
        if(_residentMotion) {
            Check(_device->CreatePixelShader(pixelBytecode->GetBufferPointer(),
                pixelBytecode->GetBufferSize(),nullptr,&_motionSdrPs),"Create resident SDR group shader");
        }
        if(_hdrProfile) {
            auto displayBytecode=CompileShader("PSHdrDisplay","ps_4_0");
            Check(_device->CreatePixelShader(displayBytecode->GetBufferPointer(),
                displayBytecode->GetBufferSize(),nullptr,&_hdrDisplayPs),"Create HDR display shader");
        }
        D3D11_BUFFER_DESC cb{};
        cb.ByteWidth=kHeaderBytes;
        cb.Usage=D3D11_USAGE_DEFAULT;
        cb.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        Check(_device->CreateBuffer(&cb,nullptr,&_constants),
            "Cannot allocate GPU shader constants");
        // Geometry is a typed SRV rather than a 58 KiB constant buffer.
        // Keep the managed wire ABI unchanged.
        static_assert(offsetof(LayerConstants,maskBank)==kHeaderBytes,"Mask header ABI mismatch");
        D3D11_BUFFER_DESC geometry{};
        geometry.ByteWidth=sizeof(Float4)*3640;
        geometry.Usage=D3D11_USAGE_DYNAMIC;
        geometry.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        geometry.CPUAccessFlags=D3D11_CPU_ACCESS_WRITE;
        Check(_device->CreateBuffer(&geometry,nullptr,&_maskGeometry),"Cannot allocate mask geometry buffer");
        D3D11_SHADER_RESOURCE_VIEW_DESC geometryView{};
        geometryView.Format=DXGI_FORMAT_R32G32B32A32_FLOAT;
        geometryView.ViewDimension=D3D11_SRV_DIMENSION_BUFFER;
        geometryView.Buffer.FirstElement=0;
        geometryView.Buffer.NumElements=3640;
        Check(_device->CreateShaderResourceView(_maskGeometry.Get(),&geometryView,&_maskGeometryView),
            "Cannot create mask geometry SRV");
        UINT support=0;
        if(SUCCEEDED(_device->CheckFormatSupport(DXGI_FORMAT_R16G16_UNORM,&support)) &&
            (support&D3D11_FORMAT_SUPPORT_RENDER_TARGET) && (support&D3D11_FORMAT_SUPPORT_SHADER_SAMPLE)) {
            static const auto maskBytecode=CompileShader("PSMask","ps_4_0");
            Check(_device->CreatePixelShader(maskBytecode->GetBufferPointer(),
                maskBytecode->GetBufferSize(),nullptr,&_maskPs),"Cannot create mask raster shader");
        }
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
        // Scratch textures are allocated on demand for actual layer
        // count, not on open. The imported three-slot ring stays fixed.
        for(auto& surface:_outputs) {
            InitTarget(surface,true,_hdrProfile?(_transparent?DXGI_FORMAT_R16G16B16A16_UNORM:DXGI_FORMAT_R10G10B10A2_UNORM):DXGI_FORMAT_B8G8R8A8_UNORM);
            Check(surface.texture.As(&surface.mutex),
                "Cannot create output keyed mutex");
            ComPtr<IDXGIResource> dxgi;
            Check(surface.texture.As(&dxgi),
                "Cannot query output DXGI shared handle");
            Check(dxgi->GetSharedHandle(&surface.handle),
                "Cannot export compositor output texture");
        }
    }

    ~Compositor() noexcept {
        _exportEncoder.reset();
        // Managed teardown has joined the render worker and released its
        // imported outputs. Native diagnostic callers follow the same
        // single-owner contract. A failed render/device is never pooled.
        SampleMemory();
        if(_hdrProfile || !_poolHealthy || !_hasAdapterId || MemoryPressured() ||
            _device->GetDeviceRemovedReason()!=S_OK) {
            gDecoderPool.Trim(false);
            return; // Source destructors close the sessions.
        }
        for(auto& source:_sources) {
            if(!source->decoder || source->acquired || source->exportWidth ||
                !source->decoderKey.file.Matches(Identify(source->path))) continue;
            // Drop all consumer references BEFORE handing the exclusive
            // decoder lease to another device. No pool-owned imported view.
            source->view.Reset();
            source->mutex.Reset();
            source->texture.Reset();
            auto handle=source->decoder;
            source->decoder=nullptr;
            gDecoderPool.Put(handle,source->decoderKey,_poolEpoch);
        }
    }

    void OpenHdrWindow(HWND window,int peak,int cll,int fall) {
        if(!_hdrProfile || _transparent || !IsWindow(window) || peak<400 || peak>10000 ||
           cll<0 || cll>10000 || fall<0 || fall>cll)
            throw std::runtime_error("Invalid HDR monitor settings.");
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        Check(_device.As(&dxgi),"HDR DXGI device");
        Check(dxgi->GetAdapter(&adapter),"HDR adapter");
        Check(adapter->GetParent(IID_PPV_ARGS(&factory)),"HDR swapchain factory");
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width=_width; desc.Height=_height;
        desc.Format=DXGI_FORMAT_R10G10B10A2_UNORM;
        desc.SampleDesc.Count=1; desc.BufferUsage=DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount=2; desc.Scaling=DXGI_SCALING_STRETCH;
        desc.SwapEffect=DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode=DXGI_ALPHA_MODE_IGNORE;
        ComPtr<IDXGISwapChain1> chain;
        Check(factory->CreateSwapChainForHwnd(_device.Get(),window,&desc,nullptr,nullptr,&chain),
            "Create native HDR10 swapchain");
        Check(chain.As(&_hdrSwap),"HDR swapchain 4 unavailable");
        _hdrWindow=window;
        _hdrSourcePeak=peak/10000.0f;
        ValidateHdrOutput();
        // User-configured mastering target, not measured display/source metadata.
        DXGI_HDR_METADATA_HDR10 metadata{};
        metadata.RedPrimary[0]=35400; metadata.RedPrimary[1]=14600;
        metadata.GreenPrimary[0]=8500; metadata.GreenPrimary[1]=39850;
        metadata.BluePrimary[0]=6550; metadata.BluePrimary[1]=2300;
        metadata.WhitePoint[0]=15635; metadata.WhitePoint[1]=16450;
        metadata.MaxMasteringLuminance=static_cast<UINT>(peak); // DXGI uses whole nits
        metadata.MaxContentLightLevel=static_cast<UINT16>(cll);
        metadata.MaxFrameAverageLightLevel=static_cast<UINT16>(fall);
        Check(_hdrSwap->SetHDRMetaData(DXGI_HDR_METADATA_TYPE_HDR10,sizeof(metadata),&metadata),"Set HDR10 metadata");
    }
    bool ValidateHdrOutput() {
        if(!_hdrSwap || !IsWindow(_hdrWindow)) throw std::runtime_error("HDR monitor closed.");
        ComPtr<IDXGIOutput> output;
        ComPtr<IDXGIOutput6> modern;
        DXGI_OUTPUT_DESC1 desc{};
        Check(_hdrSwap->GetContainingOutput(&output),"Locate HDR output");
        DXGI_OUTPUT_DESC baseDesc{};
        Check(output->GetDesc(&baseDesc),"Read HDR output identity");
        if(baseDesc.Monitor!=MonitorFromWindow(_hdrWindow,MONITOR_DEFAULTTONULL))
            throw std::runtime_error("HDR window moved to an incompatible adapter/output; reopen monitor.");
        Check(output.As(&modern),"HDR output 6 unavailable");
        Check(modern->GetDesc1(&desc),"Read HDR output state");
        if(desc.ColorSpace!=DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 || desc.BitsPerColor<10)
            throw std::runtime_error("Enable Windows HDR on a 10-bit HDR display.");
        const float peak=std::isfinite(desc.MaxLuminance) && desc.MaxLuminance>=100 && desc.MaxLuminance<=10000
            ? desc.MaxLuminance/10000.0f : 1.0f;
        const bool changed=_hdrMonitor!=desc.Monitor || std::abs(_hdrDisplayPeak-peak)>.00001f;
        if(changed) {
            UINT support{};
            Check(_hdrSwap->CheckColorSpaceSupport(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020,&support),"Recheck HDR10 presentation");
            if(!(support&DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT))
                throw std::runtime_error("HDR10 presentation is unavailable on the current output.");
            Check(_hdrSwap->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020),"Reapply HDR10 colour space");
        }
        _hdrMonitor=desc.Monitor; _hdrDisplayPeak=peak;
        return changed;
    }
    void SetHdrDisplayPolicy(bool referencePq,int peak) {
        if(!_hdrSwap || (peak!=0 && (peak<100 || peak>10000)))
            throw std::runtime_error("Invalid HDR display policy.");
        _hdrReferencePq=referencePq;
        _hdrPeakOverride=peak/10000.0f;
    }
    bool PresentHdr(int slot,int (__cdecl *mayPresent)()=nullptr) {
        if(slot<0 || slot>=kPoolSize) throw std::runtime_error("Invalid HDR slot.");
        if(!_poolHealthy) throw std::runtime_error("HDR compositor is no longer reusable.");
        ValidateHdrOutput();
        auto& dest=_outputs[slot];
        if(dest.mutex->AcquireSync(1,kGpuTimeoutMs)!=S_OK)
            throw std::runtime_error("HDR output unavailable.");
        bool submitted=false, released=false;
        try {
        ComPtr<ID3D11Texture2D> buffer;
        Check(_hdrSwap->GetBuffer(0,IID_PPV_ARGS(&buffer)),"HDR swapchain back buffer");
        ComPtr<ID3D11RenderTargetView> target;
        Check(_device->CreateRenderTargetView(buffer.Get(),nullptr,&target),"HDR swapchain target");
        D3D11_VIEWPORT viewport{};
        viewport.Width=static_cast<float>(_width); viewport.Height=static_cast<float>(_height); viewport.MaxDepth=1;
        _context->RSSetViewports(1,&viewport);
        _context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        _context->VSSetShader(_vs.Get(),nullptr,0);
        _context->PSSetShader(_hdrDisplayPs.Get(),nullptr,0);
        std::array<Float4,22> header{};
        header[8].x=_hdrReferencePq?1.0f:(_hdrPeakOverride>0?_hdrPeakOverride:_hdrDisplayPeak);
        header[8].y=_hdrSourcePeak;
        const bool hlgSignal=_deliveryMode && _hdrProfile==2;
        header[8].z=hlgSignal?1.0f:0.0f;
        // The delivery surface contains HLG code values, not PQ. Convert
        // the private scope snapshot before dispatch so PQ nits/scopes
        // never interpret HLG as ST2084. No CPU pixels or encoder changes.
        if(hlgSignal && _scopeSnapshotReady) {
            header[8].w=1.0f;
            _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
            _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
            _context->PSSetShaderResources(0,1,dest.view.GetAddressOf());
            _context->OMSetRenderTargets(1,_scopeSnapshot.target.GetAddressOf(),nullptr);
            submitted=true;
            _context->Draw(3,0);
            header[8].w=0.0f;
        }
        _context->UpdateSubresource(_constants.Get(),0,nullptr,header.data(),0,0);
        _context->PSSetConstantBuffers(0,1,_constants.GetAddressOf());
        _context->PSSetShaderResources(0,1,dest.view.GetAddressOf());
        _context->OMSetRenderTargets(1,target.GetAddressOf(),nullptr);
        submitted=true;
        _context->Draw(3,0);
        ID3D11ShaderResourceView* noSource=nullptr;
        ID3D11RenderTargetView* noTarget=nullptr;
        _context->PSSetShaderResources(0,1,&noSource);
        _context->OMSetRenderTargets(1,&noTarget,nullptr);
        WaitFence();
        Check(dest.mutex->ReleaseSync(0),"Recycle HDR output");
        released=true;
        // The managed request may have expired or been superseded while the
        // display conversion/fence was executing. The output key is already
        // recycled; do not submit a stale swapchain buffer.
        if(mayPresent && !mayPresent()) {_scopeSnapshotReady=false;return false;}
        // No wait for vertical blank on the editor worker. Drop busy presents.
        auto hr=_hdrSwap->Present(0,DXGI_PRESENT_DO_NOT_WAIT);
        if(hr==DXGI_ERROR_WAS_STILL_DRAWING || hr==DXGI_STATUS_OCCLUDED) {
            _scopeSnapshotReady=false;
            return false;
        }
        Check(hr,"Present HDR10");
        SubmitScopeSnapshot();
        return true;
        } catch(...) {
            // A submitted draw with uncertain fence completion must never
            // hand the texture back to another consumer. Retire the device.
            if(!submitted && !released) dest.mutex->ReleaseSync(0);
            _poolHealthy=false;
            throw;
        }
    }
    void StartPng() {
        if(!_poolHealthy || _hdrProfile || _exportEncoder || _pngEncoder)
            throw std::runtime_error("Invalid lossless GPU encoder session.");
        DropPrefixes();DropEffectCache();DropScrubCache();DropStaging();
        CheckNewScratchBytes(GpuPngEncoder::Bytes(_width,_height));
        _pngEncoder=std::make_unique<GpuPngEncoder>(_device.Get(),_width,_height);
        DisableOptionalCaches(true);
    }
    int EncodePng(int slot,uint8_t* bytes,int capacity) {
        if(!_poolHealthy || !_pngEncoder || slot<0 || slot>=kPoolSize || !bytes ||
           capacity<0 || size_t(capacity)<GpuPngEncoder::MaximumPacket(_width,_height))
            throw std::runtime_error("Invalid lossless GPU packet buffer.");
        auto& dest=_outputs[slot];
        if(dest.mutex->AcquireSync(1,kGpuTimeoutMs)!=S_OK)
            throw std::runtime_error("Lossless GPU output mutex unavailable.");
        // On an uncertain GPU fence failure, the worker retires this device.
        _pngEncoder->Submit(_context.Get(),dest.view.Get());
        WaitFence();
        Check(dest.mutex->ReleaseSync(0),"Recycle lossless GPU output");
        return static_cast<int>(_pngEncoder->Packet(_context.Get(),bytes,size_t(capacity)));
    }
    void StartExport(const wchar_t* path,int hevc,int rateNum,int rateDen,int kbps,int cll=0,int fall=0) {
        if(!_poolHealthy || _transparent || _exportEncoder || _pngEncoder || (_hdrProfile && !_deliveryMode))
            throw std::runtime_error("Invalid native export session (HDR requires delivery compositor).");
        if(!_hdrProfile) {
            for(size_t i=0;i<_pingpong.size();++i) DropScratch(i);
            _scratchFormat=DXGI_FORMAT_B8G8R8A8_UNORM;
            _scratchFormatChosen=true;
        }
        _exportEncoder=std::make_unique<cvexport::Encoder>(_device.Get(),
            _context.Get(),_width,_height,path,hevc,rateNum,rateDen,kbps,_hdrProfile,cll,fall);
    }
    void EncodeExportFrame(int slot,int64_t frameIndex) {
        if(!_poolHealthy || !_exportEncoder || slot<0 || slot>=kPoolSize)
            throw std::runtime_error("Invalid native export frame.");
        auto& dest=_outputs[slot];
        if(dest.mutex->AcquireSync(1,kGpuTimeoutMs)!=S_OK)
            throw std::runtime_error("Native export output mutex unavailable.");
        // Never recycle the source slot until the GPU conversion has
        // finished. On any uncertain fence/device failure retire the whole
        // compositor instead of passing a potentially live texture onward.
        _exportEncoder->Convert(dest.texture.Get());
        WaitFence();
        Check(dest.mutex->ReleaseSync(0),"Recycle native export output");
        _exportEncoder->Submit(frameIndex);
    }
    void FinishExport(int64_t expectedFrames) {
        if(!_exportEncoder) throw std::runtime_error("Native export is not open.");
        _exportEncoder->Finish(expectedFrames);
        _exportEncoder.reset();
    }

    // The single render worker may rebind an existing PNG stage between
    // fenced frames. A fresh immutable raster is loaded before replacing
    // the old source. Video decoder and output pool ownership is unchanged.
    void ReplaceStill(int index,const wchar_t* path) {
        if(!_poolHealthy || _hdrProfile || _exportEncoder || _residentMotion || index<0 ||
            index>=Count() || !_sources[index]->still || !path)
            throw std::runtime_error("Invalid live PNG stage replacement.");
        const std::wstring replacement(path);
        if(replacement.size()<4 ||
            _wcsicmp(replacement.c_str()+replacement.size()-4,L".png")!=0)
            throw std::runtime_error("Live still replacement requires PNG.");
        Check(_device->GetDeviceRemovedReason(),"GPU device removed before PNG replacement");
        SampleMemory();
        const auto bytes=uint64_t(_width)*_height*4;
        if(MemoryPressured() || (_metrics.budgetBytes &&
            static_cast<long double>(_metrics.usageBytes)+bytes>.90L*_metrics.budgetBytes)) {
            DropPrefixes();
            DropEffectCache();
            DropScrubCache();
        }
        CheckNewScratchBytes(bytes);
        auto next=std::make_unique<Source>();
        next->still=true;
        next->path=replacement;
        next->expectedFile=Identify(next->path);
        next->identity=MakeIdentity(next->path,next->expectedFile);
        if(!next->expectedFile.valid)
            throw std::runtime_error("Live PNG replacement identity unavailable.");
        LoadPng(*next,next->path.c_str());
        VerifySource(*next);
        _sources[index]=std::move(next);
        for(int i=index;i<Count();++i)_prefix[i].valid=false;
        _effectCache[index].valid=false;
        for(auto& entry:_scrub)if(entry.end>=index)DropScrub(entry);
    }

    // Serialized render-worker operation. Build all new identities before
    // transferring any old source ownership. Retain compatible decoders;
    // new media opens lazily in Render under its existing memory budget.
    int RebindSources(const wchar_t* const* paths,int count,Compositor* prepared=nullptr,
        DecoderReservation* reservation=nullptr) {
        if(!_poolHealthy || _hdrProfile || _transparent || _exportEncoder || _pngEncoder || _residentMotion ||
           !paths || count<1 || count>kMaxStages)
            throw std::runtime_error("Invalid rolling SDR source plan.");
        Check(_device->GetDeviceRemovedReason(),"GPU device removed before source rebind");
        for(const auto& s:_sources) if(s->acquired)
            throw std::runtime_error("Source rebind requires a fenced frame.");
        std::vector<std::unique_ptr<Source>> next(static_cast<size_t>(count));
        std::vector<int> reuse(static_cast<size_t>(count),-1);
        std::vector<bool> used(_sources.size(),false);
        int videos=0;
        for(int i=0;i<count;++i) {
            if(!paths[i]) throw std::runtime_error("Null rolling source.");
            std::wstring path(paths[i]);
            if(path.rfind(L"cv-motion-child|",0)==0 || path.rfind(L"cv-motion-parent|",0)==0)
                throw std::runtime_error("Resident motion requires a fresh compositor.");
            const bool still=path.size()>=4 && _wcsicmp(path.c_str()+path.size()-4,L".png")==0;
            if(!path.empty() && !still && ++videos>kMaxDecoders)
                throw std::runtime_error("Rolling plan exceeds native decoder budget.");
            for(int j=0;j<Count();++j)
                if(!used[j] && _wcsicmp(path.c_str(),_sources[j]->path.c_str())==0) {
                    reuse[i]=j; used[j]=true; break;
                }
            if(reuse[i]>=0) continue;
            auto source=std::make_unique<Source>();
            source->path=path; source->adjustment=path.empty(); source->still=still;
            if(!source->adjustment) {
                source->expectedFile=Identify(path);
                source->identity=MakeIdentity(path,source->expectedFile);
                VerifySource(*source);
            }
            next[i]=std::move(source);
        }
        int transferred=0;
        // Consume a private, completed lookahead session directly. Its
        // decoder leases cannot be evicted by the process-wide idle pool.
        // No warm device is used concurrently with this transfer.
        auto* candidates=reservation && reservation->width==_width && reservation->height==_height
            ? &reservation->sources : nullptr;
        if(!candidates && prepared && prepared!=this && prepared->_poolHealthy &&
           !prepared->_hdrProfile && prepared->_width==_width && prepared->_height==_height &&
           prepared->_device->GetDeviceRemovedReason()==S_OK)
            candidates=&prepared->_sources;
        if(candidates && !MemoryPressured()) {
            for(int i=0;i<count;++i) {
                // A matching topology does not imply a resident decoder.
                // Adopt a reservation into a reused but reclaimed source too.
                auto* source=reuse[i]>=0?_sources[reuse[i]].get():next[i].get();
                if(!source || source->adjustment || source->still || source->decoder)continue;
                const DecoderKey key{Identify(source->path),_adapterId,_width,_height};
                for(auto& candidate:*candidates) {
                    if(!candidate->decoder || candidate->acquired ||
                       !candidate->decoderKey.Matches(key) ||
                       _wcsicmp(candidate->path.c_str(),source->path.c_str())!=0 ||
                       !cv_gpu_pool_info(candidate->decoder,_adapterId,nullptr))continue;
                    candidate->view.Reset();candidate->mutex.Reset();candidate->texture.Reset();
                    source->decoder=candidate->decoder;candidate->decoder=nullptr;
                    source->decoderKey=key;
                    try {
                        if(!cv_gpu_prepare_handoff(source->decoder))
                            throw std::runtime_error("Prepared decoder no longer reusable.");
                        BindDecoder(*source);
                        VerifySource(*source);
                        ++transferred;
                    } catch(...) {
                        // Cold open remains the safe fallback; never pool
                        // a failed prepared decoder.
                        CloseDecoder(*source);
                    }
                    break;
                }
            }
        }
        DropPrefixes(); DropEffectCache(); DropScrubCache(); DropHistoryScratch();
        for(auto& entry:_maskCache)DropMask(entry);
        _scopes.Invalidate(); _scopeSnapshotReady=false;
        SampleMemory();
        for(int j=0;j<Count();++j) {
            if(used[j])continue;
            auto& source=_sources[j];
            if(source->decoder && _hasAdapterId && !MemoryPressured() &&
                source->decoderKey.file.Matches(Identify(source->path))) {
                source->view.Reset(); source->mutex.Reset(); source->texture.Reset();
                auto handle=source->decoder; source->decoder=nullptr;
                gDecoderPool.Put(handle,source->decoderKey,_poolEpoch);
            }
        }
        for(int i=0;i<count;++i)
            if(reuse[i]>=0)next[i]=std::move(_sources[reuse[i]]);
        _sources=std::move(next);
        _identityFresh.fill(false);
        _framePts.fill(std::numeric_limits<int64_t>::min());
        return transferred;
    }

    void DiscardOwnDecoders() noexcept {_poolHealthy=false;}

    void InvalidatePool() noexcept {
        _poolHealthy=false;
        gDecoderPool.Trim(true);
    }

    // A superseded shader-parameter epoch must be discarded without ever
    // being displayed. The render released keyed mutex 1; consume that key
    // and restore 0 so this bounded output slot can be reused safely.
    void Discard(int slot) {
        if(slot<0 ||slot>=kPoolSize)
            throw std::runtime_error("Invalid stale compositor output slot.");
        auto& dest=_outputs[slot];
        const HRESULT acquired=dest.mutex->AcquireSync(1,40);
        if(acquired==WAIT_TIMEOUT)
            throw std::runtime_error("Stale GPU output mutex timed out.");
        if(acquired!=S_OK)
            throw std::runtime_error("Stale GPU output mutex was abandoned or unavailable.");
        Check(dest.mutex->ReleaseSync(0),
            "Cannot recycle stale GPU output texture");
    }

    // Diagnostic-only: copy the completed output into CPU BGRA without
    // modifying the real-time Avalonia presentation path. Each call consumes
    // key 1 and restores key 0 exactly once. One diagnostic staging surface may be reused until memory pressure.
    bool ValidCapture(int slot,const uint8_t* pixels,int capacity,int pixelBytes=4) const noexcept {
        return slot>=0 && slot<kPoolSize && pixels &&
            static_cast<int64_t>(capacity)>=static_cast<int64_t>(_width)*_height*pixelBytes;
    }
    void Capture(int slot,uint8_t* pixels,int capacity,bool retainForPng=false,bool hdrAlpha=false,bool hdrSignal=false) {
        if(hdrSignal ? (!_hdrProfile || !_deliveryMode || _transparent || retainForPng || hdrAlpha) :
            hdrAlpha ? (!_hdrProfile || !_transparent || retainForPng) : _hdrProfile!=0)
            throw std::runtime_error("Capture format does not match compositor precision.");
        const int pixelBytes=hdrAlpha?8:4;
        if(retainForPng && !_pngEncoder)
            throw std::runtime_error("Diagnostic PNG capture requires an active encoder.");
        if(!ValidCapture(slot,pixels,capacity,pixelBytes))
            throw std::runtime_error("Invalid GPU parity capture buffer.");
        if(!_poolHealthy) throw std::runtime_error("GPU compositor is no longer reusable.");
        auto& dest=_outputs[slot];
        const HRESULT acquired=dest.mutex->AcquireSync(1,kGpuTimeoutMs);
        if(acquired!=S_OK)
            throw std::runtime_error("Parity capture keyed mutex unavailable.");
        bool owned=true;
        bool copySubmitted=false, fenceComplete=false;
        try {
            D3D11_TEXTURE2D_DESC desc{};
            dest.texture->GetDesc(&desc);
            if(hdrSignal && desc.Format!=DXGI_FORMAT_R10G10B10A2_UNORM)
                throw std::runtime_error("HDR signal capture requires packed 10-bit RGB.");
            desc.Usage=D3D11_USAGE_STAGING;
            desc.BindFlags=0;
            desc.MiscFlags=0;
            desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
            if(!_staging)
                Check(_device->CreateTexture2D(&desc,nullptr,&_staging),
                    "Cannot allocate diagnostic GPU staging texture");
            copySubmitted=true;
            _context->CopyResource(_staging.Get(),dest.texture.Get());
            WaitFence();
            fenceComplete=true;
            D3D11_MAPPED_SUBRESOURCE mapped{};
            Check(_context->Map(_staging.Get(),0,D3D11_MAP_READ,0,&mapped),
                "Cannot map GPU parity staging frame");
            const size_t rowBytes=static_cast<size_t>(_width)*pixelBytes;
            for(int y=0;y<_height;y++) {
                std::memcpy(pixels+static_cast<size_t>(y)*rowBytes,
                    static_cast<const uint8_t*>(mapped.pData)+
                        static_cast<size_t>(y)*mapped.RowPitch,rowBytes);
            }
            _context->Unmap(_staging.Get(),0);
            _lastCapture=std::chrono::steady_clock::now();
            SampleMemory();
            if(MemoryPressured()) DropStaging();
            // Qualification only: leave the exact same completed texture
            // at key 1 for the subsequent GPU PNG encoder to consume.
            Check(dest.mutex->ReleaseSync(retainForPng?1:0),
                "Cannot release captured GPU parity texture");
            owned=false;
        } catch(...) {
            // Never publish an output key while the diagnostic GPU copy
            // might still read it. The failed compositor is torn down.
            if(owned && (!copySubmitted || fenceComplete)) dest.mutex->ReleaseSync(0);
            throw;
        }
    }

    // Only called by the same serialized worker after a completed frame.
    // Keep the displayed Avalonia image and output handles alive while
    // dropping every source and transient texture during a long pause.
    uint64_t TrimPaused() {
        Check(_device->GetDeviceRemovedReason(),"GPU device removed before idle trim");
        const auto before=_textureEvictions;
        DropStaging();
        DropPrefixes();
        DropEffectCache();
        DropScrubCache();
        _scopes.Reset();
        _scopeSnapshot=RenderTexture{}; _scopeSnapshotReady=false;
        for(auto& entry:_maskCache) DropMask(entry);
        _maskRasterUnavailable=false;
        _denseView.Reset();_denseTexture.Reset();_denseCapacity=0;
        for(size_t i=0;i<_pingpong.size();++i) DropScratch(i);
        DropEffectScratch();
        DropHistoryScratch();
        for(auto& source:_sources) DropSource(*source);
        gDecoderPool.Trim(false);
        return _textureEvictions-before;
    }
    void SetScrubCache(bool enabled) noexcept {
        if((_transparent && _hdrProfile) || _residentMotion)enabled=false;
        if(_scrubEnabled==enabled)return;
        _scrubEnabled=enabled;
        DropPrefixes();
        DropEffectCache();
        if(!enabled)DropScrubCache();
        // Replan current checkpoint capacity at the next frame.
    }
    void DisableOptionalCaches(bool disabled) noexcept {
        _scrubAdmissionDisabled=disabled;
        if(disabled) {DropPrefixes();DropEffectCache();DropScrubCache();}
    }
    ScrubCacheStats ScrubStats() const noexcept {
        auto stats=_scrubStats;
        stats.residentBytes=ScrubBytes();
        return stats;
    }
    PrefixCacheStats PrefixStats() const noexcept {
        auto stats=_prefixStats;
        const auto bytes=uint64_t(_width)*_height*
            (_scratchFormat==DXGI_FORMAT_R16G16B16A16_FLOAT?8:4);
        for(const auto& entry:_prefix)if(entry.raster.texture)stats.residentBytes+=bytes;
        for(const auto& entry:_effectCache)if(entry.raster.texture)
            stats.effectResidentBytes+=uint64_t(_width)*_height*8;
        return stats;
    }
    MaskCacheStats MaskStats() const noexcept {
        auto stats=_maskStats;
        for(const auto& entry:_maskCache)
            if(entry.raster.texture) stats.rasterBytes+=static_cast<uint64_t>(_width)*_height*4;
        return stats;
    }
    // Diagnostic query on the actual device, not an enumeration that
    // guesses which adapter D3D11 selected. Driver version is optional
    // because CheckInterfaceSupport is unavailable on some WDDM drivers.
    int AdapterInfo(wchar_t* name,int capacity,uint32_t* vendor,uint32_t* device,
        uint64_t* driverVersion) noexcept {
        if(!name || capacity<2 || !vendor || !device || !driverVersion) return -1;
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        if(FAILED(_device.As(&dxgi)) || FAILED(dxgi->GetAdapter(&adapter)) ||
            FAILED(adapter->GetDesc(&desc))) return -1;
        int i=0;
        for(;i<capacity-1 && i<127 && desc.Description[i];++i)name[i]=desc.Description[i];
        name[i]=0;
        *vendor=desc.VendorId;*device=desc.DeviceId;*driverVersion=0;
        LARGE_INTEGER version{};
        if(SUCCEEDED(adapter->CheckInterfaceSupport(__uuidof(IDXGIDevice),&version)))
            *driverVersion=static_cast<uint64_t>(version.QuadPart);
        return 0;
    }
    FrameMetrics Metrics() const noexcept {return _metrics;}
    void FlowWitnesses(void* output) const noexcept {std::memcpy(output,_flowWitnesses.data(),sizeof(_flowWitnesses));}
    double InputWaitMs() const noexcept {return _inputWaitMs;}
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
    void RequestScopes(bool enabled) noexcept { _scopeRequested=enabled; }
    void SubmitScopeSnapshot() noexcept {
        if(!_scopeSnapshotReady) return;
        _scopeSnapshotReady=false;
        _scopes.Submit(_device.Get(),_context.Get(),_scopeSnapshot.view.Get(),
            _width,_height,_hdrProfile!=0);
        // Submit without waiting. Scope queries and the UI poll own readback.
        _context->Flush();
    }
    bool ReadScopes(UINT* bins,int capacity) noexcept { return _scopes.Read(_context.Get(),bins,capacity); }
    // Child stages are evaluated in their own SDR signal and alpha target.
    // The ordinary parent Draw samples that texture exactly once. Root
    // checkpoints cannot cross group boundaries, so this path deliberately
    // disables prefix/history reuse until group-aware cache identities exist.
    void PrepareResidentMotionTargets(const LayerConstants* layers,
        const std::array<bool,kMaxStages>& active) {
        const uint64_t pixels=uint64_t(_width)*_height;
        if(pixels*20>kMotionScratchBytes)throw std::runtime_error("Resident motion scratch budget exceeded.");
        uint64_t missing=0,coverageBytes=0;
        for(const auto& target:_motionPingpong)if(!target.texture)missing+=pixels*8;
        if(!_motionBoundary.texture)missing+=pixels*4;
        // Child delivery masks are the only new source-space effects admitted
        // inside a group. Allocate their unique size-keyed workspace before
        // submitting any group draws; root effects keep their existing path.
        std::array<bool,kMaxStages> needed{};
        for(int i=0;i<Count();++i)if(active[i] && _sources[i]->motionRole==1 &&
            layers[i].operation.y==-2 && layers[i].operation.z>0) {
            const auto& source=*_sources[i];
            if(source.exportWidth<=0 || source.exportHeight<=0)
                throw std::runtime_error("Invalid resident child mask raster.");
            int slot=-1;
            for(int j=0;j<kMaxStages;++j)if(_motionDeliveryScratch[j].width==source.exportWidth &&
                _motionDeliveryScratch[j].height==source.exportHeight) {slot=j;break;}
            if(slot<0)for(int j=0;j<kMaxStages;++j)if(!_motionDeliveryScratch[j].width) {
                slot=j;_motionDeliveryScratch[j].width=source.exportWidth;
                _motionDeliveryScratch[j].height=source.exportHeight;break;
            }
            if(slot<0)throw std::runtime_error("Resident child mask workspace exhausted.");
            needed[slot]=true;
        }
        for(int i=0;i<kMaxStages;++i) {
            const auto& workspace=_motionDeliveryScratch[i];
            const auto bytes=uint64_t(workspace.width)*workspace.height*4;
            if(needed[i] && !workspace.mask.texture)missing+=bytes;
            if(needed[i] || workspace.mask.texture)coverageBytes+=bytes;
        }
        if(pixels*20+coverageBytes>256ull*1024*1024)
            throw std::runtime_error("Resident motion and coverage exceed aggregate scratch allowance.");
        uint64_t rootMissing=0;
        for(const auto& target:_pingpong)if(!target.texture)rootMissing+=pixels*8;
        CheckNewScratchBytes(missing+rootMissing);
        for(auto& target:_motionPingpong)if(!target.texture)
            InitTarget(target,false,DXGI_FORMAT_R16G16B16A16_FLOAT);
        if(!_motionBoundary.texture)InitTarget(_motionBoundary,false,DXGI_FORMAT_B8G8R8A8_UNORM);
        for(int i=0;i<kMaxStages;++i)if(needed[i]) {
            auto& workspace=_motionDeliveryScratch[i];
            if(!workspace.mask.texture)InitTarget(workspace.mask,false,
                DXGI_FORMAT_B8G8R8A8_UNORM,workspace.width,workspace.height);
        }
    }

    void DrawResidentMotion(const LayerConstants* layers,
        const std::array<bool,kMaxStages>& active,RenderTexture& dest) {
        const FLOAT opaque[]={0,0,0,1},transparent[]={0,0,0,0};
        RenderTexture* root=&_pingpong[0];
        _context->ClearRenderTargetView(root->target.Get(),opaque);
        int remaining=0;
        for(int i=0;i<Count();++i)if(active[i] && _sources[i]->motionRole!=1)++remaining;
        if(!remaining) {_context->ClearRenderTargetView(dest.target.Get(),opaque);return;}
        int first=-1;
        for(int i=0;i<Count();++i) {
            const auto& stage=*_sources[i];
            if(stage.motionRole==1) {if(first<0)first=i;continue;}
            if(stage.motionRole==2 && first<0)throw std::runtime_error("Missing resident group boundary.");
            if(!active[i]) {first=-1;continue;}
            RenderTexture* target=--remaining==0?&dest:
                (root==&_pingpong[0]?&_pingpong[1]:&_pingpong[0]);
            auto params=layers[i];
            if(_hdrProfile)params.additional.z=remaining==0?1.f:0.f;
            if(stage.motionRole==2) {
                RenderTexture* group=&_motionPingpong[0];
                _context->ClearRenderTargetView(group->target.Get(),transparent);
                const int profile=_hdrProfile;
                auto rootShader=_ps;
                // SDR source effects must not share HDR raster formats.
                std::swap(_deliveryScratch,_motionDeliveryScratch);
                _hdrProfile=0;_ps=_motionSdrPs;
                try {
                    int last=-1;
                    for(int j=first;j<i;++j)if(active[j])last=j;
                    if(last<0) {
                        _context->ClearRenderTargetView(_motionBoundary.target.Get(),transparent);
                        group=&_motionBoundary;
                    } else for(int j=first;j<=last;++j)if(active[j]) {
                        auto child=layers[j];child.additional.x=0;child.additional.z=0;
                        auto* next=j==last?&_motionBoundary:
                            (group==&_motionPingpong[0]?&_motionPingpong[1]:&_motionPingpong[0]);
                        Draw(*_sources[j],child,*group,*next,nullptr,false);
                        group=next;
                    }
                } catch(...) {
                    _ps=rootShader;_hdrProfile=profile;
                    std::swap(_deliveryScratch,_motionDeliveryScratch);
                    throw;
                }
                _ps=rootShader;_hdrProfile=profile;
                std::swap(_deliveryScratch,_motionDeliveryScratch);
                Source isolated;
                isolated.still=true;isolated.hdrProfile=0;
                isolated.exportWidth=stage.exportWidth;isolated.exportHeight=stage.exportHeight;
                isolated.texture=group->texture;isolated.view=group->view;
                Draw(isolated,params,*root,*target,nullptr,false);
            } else Draw(stage,params,*root,*target,nullptr,false);
            root=target;first=-1;
        }
    }

    // Stamp the native copy so prefix/scrub equality cannot reuse old alpha.
    int RenderDense(const double* times,const LayerConstants* layers,int stages,
        const uint16_t* alpha,int slices,int samples,int slot,int* convertedCount) {
        if(!times || !layers || !alpha || stages!=Count() || stages<1 || stages>kMaxStages ||
            slices<1 || slices>kDenseMax || samples!=slices*kDensePixels || slot<0 || slot>=kPoolSize)
            throw std::runtime_error("Invalid dense alpha frame payload.");
        if(_hdrProfile && !_deliveryMode)
            throw std::runtime_error("Dense alpha requires the unified HDR delivery compositor.");
        std::array<bool,kDenseMax> seen{};
        int used=0;
        std::vector<LayerConstants> stamped(layers,layers+stages);
        const uint64_t revision=++_denseRevision;
        for(int stage=0;stage<stages;++stage) {
            if(times[stage]<0)continue;
            auto& layer=stamped[stage];
            if(!std::isfinite(layer.operation.z) || layer.operation.z<0 || layer.operation.z>4 ||
                layer.operation.z!=static_cast<int>(layer.operation.z))
                throw std::runtime_error("Invalid dense alpha stage mask count.");
            for(int mask=0;mask<static_cast<int>(layer.operation.z);++mask) {
                if(layer.maskBank[mask].x!=4)continue;
                const int first=8+mask*128;
                const float slice=layer.maskBank[first].x;
                if(!std::isfinite(slice) || slice<0 || slice>=slices ||
                    slice!=static_cast<int>(slice) || seen[static_cast<int>(slice)])
                    throw std::runtime_error("Invalid dense alpha texture slice.");
                for(int sample=1;sample<7;++sample)
                    if(layer.maskBank[sample*520+mask].x>0)
                        throw std::runtime_error("Dense mask shutter sampling is unsupported.");
                seen[static_cast<int>(slice)]=true;++used;
                layer.maskBank[first+1]=Float4{float(revision&65535),float((revision>>16)&65535),
                    float((revision>>32)&65535),float(revision>>48)};
            }
        }
        if(used!=slices)throw std::runtime_error("Unused dense alpha texture slice.");
        if(_denseCapacity<slices) {
            _denseView.Reset();_denseTexture.Reset();_denseCapacity=0;
            CheckNewScratchBytes(uint64_t(slices)*kDensePixels*2);
            D3D11_TEXTURE2D_DESC desc{};
            desc.Width=kDenseSide;desc.Height=kDenseSide;desc.MipLevels=1;desc.ArraySize=slices;
            desc.Format=DXGI_FORMAT_R16_UNORM;desc.SampleDesc.Count=1;
            desc.Usage=D3D11_USAGE_DEFAULT;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            Check(_device->CreateTexture2D(&desc,nullptr,&_denseTexture),"Create dense alpha texture array");
            D3D11_SHADER_RESOURCE_VIEW_DESC view{};
            view.Format=desc.Format;view.ViewDimension=D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
            view.Texture2DArray.MipLevels=1;view.Texture2DArray.ArraySize=slices;
            Check(_device->CreateShaderResourceView(_denseTexture.Get(),&view,&_denseView),"Create dense alpha texture view");
            _denseCapacity=slices;
        }
        for(int i=0;i<slices;++i)
            _context->UpdateSubresource(_denseTexture.Get(),D3D11CalcSubresource(0,i,1),nullptr,
                alpha+size_t(i)*kDensePixels,kDenseSide*2,0);
        _denseCount=slices;
        try {
            int result=Render(times,stamped.data(),slot,convertedCount);
            _denseCount=0;return result;
        } catch(...) {_denseCount=0;throw;}
    }

    int Render(const double* times,const LayerConstants* layers,
        int slot,int* convertedCount,bool retryAllowed=true) {
        const bool scopeRequested=_scopeRequested;
        _scopeRequested=false;
        _scopeSnapshotReady=false;
        if(scopeRequested) _scopes.Invalidate();
        _metrics=FrameMetrics{};_flowWitnesses={};
        const auto flowFrameDeadline=std::chrono::steady_clock::now()+std::chrono::milliseconds(180);
        _inputWaitMs=-1;
        if(!_poolHealthy) throw std::runtime_error("GPU compositor is no longer reusable.");
        SampleMemory();
        if(!times ||!layers ||slot<0 ||slot>=kPoolSize)
            throw std::runtime_error("Invalid native compositing frame request");
        for(int stage=0;stage<Count();++stage)if(times[stage]>=0)
            for(int mask=0;mask<4 && mask<layers[stage].operation.z;++mask)
                if(layers[stage].maskBank[mask].x==4 && _denseCount==0)
                    throw std::runtime_error("Dense alpha stage requires frame-local texture upload.");
        Check(_device->GetDeviceRemovedReason(),
            "D3D11 compositing GPU device was removed");
        auto& dest=_outputs[slot];
        HRESULT acquire=dest.mutex->AcquireSync(0,40);
        if(acquire==WAIT_TIMEOUT) return 1;
        if(acquire!=S_OK)
            throw std::runtime_error("Avalonia GPU output mutex was abandoned or unavailable.");
        bool outputOwned=true;
        bool timing=false, submitted=false, fenceAttempted=false, fenceComplete=false;
        try {
            const auto decodeStart=std::chrono::steady_clock::now();
            int count=0;
            _inputWaitMs=0;
            std::array<bool,kMaxStages> active{}, wanted{}, written{};
            std::array<bool,kMaxStages> effectWanted{},effectHits{},effectWritten{};
            std::array<bool,2> scratchUsed{};
            for(int i=0;i<Count();++i) {
                if(!std::isfinite(times[i]))
                    throw std::runtime_error("Nonfinite source PTS");
                if(times[i]>=0) {active[i]=true;++count;}
            }
            int lastActive=-1;
            _framePts.fill(std::numeric_limits<int64_t>::min());
            _identityFresh.fill(false);
            for(int i=0;i<Count();++i) {
                auto& source=*_sources[i];
                source.flowActive=false;source.flowSingle=false;source.flowBaseActive=false;source.flowOutputProfile=source.hdrProfile;
                if(!active[i] || layers[i].additional.w<3 || MemoryPressured())source.DropFlow();
            }
            for(int i=0;i<Count();++i)if(active[i]) {
                lastActive=i;
                auto& source=*_sources[i];
                if(!source.adjustment) {
                    bool shared=false;
                    for(int j=0;j<i;++j)if(active[j] && source.identity && source.identity==_sources[j]->identity) {
                        _identityFresh[i]=_identityFresh[j];shared=true;break;
                    }
                    if(!shared)_identityFresh[i]=FreshIdentity(source.identity);
                }
            }
            // Missing active sources can allocate decoder surfaces far
            // larger than the compositor raster. Evict optional targets
            // before reopening, then sample the real budget again. This
            // is conservative: an idle-reclaimed source takes a cold path.
            bool reopening=false;
            for(int i=0;i<Count();++i)if(active[i]) {
                const auto& source=*_sources[i];
                reopening|=!source.adjustment && source.motionRole!=2 && !source.texture;
            }
            ReleaseOptionalForMandatory(PrefixReserve(layers,times,scopeRequested),reopening);
            if(reopening)for(int i=0;i<Count();++i)if(active[i]) {
                auto& source=*_sources[i];
                if(source.adjustment || source.motionRole==2 || source.texture)continue;
                if(source.still) {
                    VerifySource(source);
                    LoadPng(source,source.path.c_str());
                    VerifySource(source);
                } else OpenDecoder(source);
                _identityFresh[i]=FreshIdentity(source.identity);
            }
            ReleaseOptionalForMandatory(PrefixReserve(layers,times,scopeRequested),false);
            int reuse=_residentMotion?-1:PlanPrefixes(times,layers,count,scopeRequested,wanted);
            const int eligibleEnd=_residentMotion?-1:ScrubEligibleEnd(times,layers,scopeRequested);
            auto* scrubHit=count && !_residentMotion?FindScrub(times,layers,eligibleEnd,lastActive):nullptr;
            if(scrubHit && !scrubHit->final && scrubHit->end<=reuse)scrubHit=nullptr;
            const bool fullHit=scrubHit && scrubHit->final;
            if(scrubHit) {
                reuse=scrubHit->end;
                scrubHit->lastUse=++_scrubClock;
                // A historical result is not the current converted decoder
                // texture. Never publish it as a consecutive decoder hit.
                for(int i=0;i<=reuse;++i)if(active[i])
                    _sources[i]->repeatableFrame=false;
            }
            for(int i=0;i<=reuse;++i)if(active[i])
                _framePts[i]=scrubHit?scrubHit->actualPts[i]:_sources[i]->scrubPts;
            if(!_residentMotion)PlanEffects(times,layers,scopeRequested,effectWanted,effectHits);
            _effectSnapshotValid=false;
            int reusedCount=0;
            for(int i=0;i<=reuse;++i)if(active[i])++reusedCount;
            // Do not publish metadata until all GPU work and source releases
            // complete. An early busy return cannot authorize future reuse.
            _prefixValid=false;
            _historyView=nullptr;
            int cacheCurrentSource=-1;
            HistoryFrame* pendingCurrent=nullptr;
            if(!fullHit)for(int i=reuse+1;i<Count();i++)
                if(times[i]>=0 && layers[i].advancedColour.w>.5f && !effectHits[i]) {EnsureStackShader();break;}
            // PREPARE all inputs before submitting GPU draws. If a decoder
            // is busy we can release every keyed source immediately: no
            // shader has started reading a previous source's memory.
            for(int i=reuse+1;i<Count();i++) {
                if(!active[i])continue;
                if(_sources[i]->still ||_sources[i]->adjustment)continue;
                double pts{};
                int bits{};
                if(!_sources[i]->decoder)
                    throw std::runtime_error("Mandatory GPU source preparation did not complete.");
                const auto& temporal=layers[i].ordered[0].value;
                if((temporal.x==28 || temporal.x==29) && temporal.y>0.000001f) {
                    auto& source=*_sources[i];
                    if(_historySource!=i || !_identityFresh[i]) {DropHistoryFrames();_historySource=i;}
                    cacheCurrentSource=i;
                    if(_historyView || _hdrProfile || layers[i].additional.w!=1 ||
                        !std::isfinite(temporal.z) || temporal.z<=0 || temporal.z>1 ||
                        !std::isfinite(temporal.w) || temporal.w<0 || temporal.w>4 ||
                        temporal.w!=std::floor(temporal.w) ||
                        uint64_t(_width)*_height*16>128ull*1024*1024)
                        throw std::runtime_error("GPU temporal history exceeds supported clock or memory bounds.");
                    EnsureStackShader();
                    uint64_t historyBytes=0;
                    for(const auto& target:_historyScratch)
                        if(!target.texture)historyBytes+=uint64_t(_width)*_height*8;
                    CheckNewScratchBytes(historyBytes);
                    for(auto& target:_historyScratch)
                        if(!target.texture) InitTarget(target,false,DXGI_FORMAT_R16G16B16A16_FLOAT);
                    const int prior=temporal.x==28?4:2;
                    const int weights[]={1,1,2,3};
                    int total=0;
                    D3D11_VIEWPORT viewport{};
                    viewport.Width=static_cast<float>(_width); viewport.Height=static_cast<float>(_height);
                    viewport.MaxDepth=1;
                    _context->RSSetViewports(1,&viewport);
                    _context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                    _context->VSSetShader(_vs.Get(),nullptr,0);
                    for(int k=0;k<prior;k++) {
                        const int back=std::min(prior-k,static_cast<int>(temporal.w));
                        const double request=std::max(0.0,times[i]-back*static_cast<double>(temporal.z));
                        const int weight=temporal.x==28?weights[k]:1;
                        total+=weight;
                        if(auto* cached=FindHistoryFrame(request)) {
                            submitted=true;fenceAttempted=false;fenceComplete=false;
                            DrawStackPass(cached->raster.view.Get(),_historyView,_historyScratch[k%2],
                                Float4{30,static_cast<float>(weight)/total,0,0},0,Float4{},Float4{});
                            fenceAttempted=true;WaitFence();fenceComplete=true;
                            submitted=false;fenceAttempted=false;fenceComplete=false;
                            _historyView=_historyScratch[k%2].view.Get();
                            continue;
                        }
                        const int historyDecoded=cv_gpu_decode_export(source.decoder,request,0,&pts,&bits);
                        _inputWaitMs+=cv_gpu_input_wait_ms(source.decoder);
                        if(historyDecoded!=0) throw std::runtime_error("Cannot decode exact GPU temporal history frame.");
                        if(source.mutex->AcquireSync(1,40)!=S_OK)
                            throw std::runtime_error("Cannot acquire GPU temporal history frame.");
                        source.acquired=true;
                        if(bits!=8)throw std::runtime_error("GPU temporal history requires 8-bit video.");
                        auto* cached=_identityFresh[i]?ReserveHistoryFrame(request):nullptr;
                        submitted=true; fenceAttempted=false; fenceComplete=false;
                        if(cached)_context->CopyResource(cached->raster.texture.Get(),source.texture.Get());
                        DrawStackPass(source.view.Get(),_historyView,_historyScratch[k%2],
                            Float4{30,static_cast<float>(weight)/total,0,0},0,Float4{},Float4{});
                        fenceAttempted=true;
                        WaitFence(); fenceComplete=true;
                        if(cached)cached->timestamp=request;
                        const auto release=source.mutex->ReleaseSync(0);
                        source.acquired=false;
                        if(release!=S_OK) {
                            _poolHealthy=false;
                            throw std::runtime_error("Release GPU temporal history source failed.");
                        }
                        submitted=false; fenceAttempted=false; fenceComplete=false;
                        _historyView=_historyScratch[k%2].view.Get();
                    }
                }
                const bool flowMode=layers[i].additional.w>=3;
                const bool bracketMode=layers[i].additional.w==4 || layers[i].additional.w==5;
                const bool blurMode=layers[i].additional.w==5;
                if(flowMode) {
                    auto& source=*_sources[i];
                    const auto timing=layers[i].flowTiming;
                    const auto control=layers[i].flowControl;
                    const bool scheduled=blurMode && control.z>=1;
                    const bool hasPrefix=scheduled && control.z>=2;
                    const bool freeze=blurMode?control.w==1:timing.w==1;
                    if(blurMode && (!std::isfinite(control.x) || control.x<0 || control.x>1 ||
                        !std::isfinite(control.y) || control.y<0 || control.y>1 ||
                        !std::isfinite(control.z) || control.z<0 || control.z>34 || control.z!=std::floor(control.z) ||
                        (control.w!=0 && control.w!=1)))
                        throw std::runtime_error("Invalid optical flow shutter controls.");
                    const int prefixCount=hasPrefix?static_cast<int>(control.z)-2:0;
                    const double n=timing.x,d=timing.y;
                    float phase=timing.z;
                    const float strength=blurMode?timing.z:0;
                    if((layers[i].additional.w!=3 && !bracketMode) || !std::isfinite(timing.w) || timing.w<0 || timing.w>2)
                        throw std::runtime_error("Invalid optical flow mode or exposure.");
                    const int flowWidth=source.exportWidth?source.exportWidth:_width;
                    const int flowHeight=source.exportHeight?source.exportHeight:_height;
                    if((_hdrProfile && !_deliveryMode) || source.still || source.adjustment ||
                        !std::isfinite(n) || !std::isfinite(d) ||
                        n<1 || n>60000 || d<1 || d>1001 || n!=std::floor(n) || d!=std::floor(d) ||
                        n/d<1 || n/d>120 || !std::isfinite(phase) || phase<0 || phase>1 ||
                        flowWidth<8 || flowHeight<8 || flowWidth>static_cast<int>(GpuOpticalFlow::MaxWidth) || flowHeight>static_cast<int>(GpuOpticalFlow::MaxHeight))
                        throw std::runtime_error("Invalid or unsupported native optical flow descriptor.");
                    if(phase>0 || bracketMode) {
                        double first=times[i], second=first+d/n;
                        if(!source.flow) {
                            const auto bytes=GpuOpticalFlow::RequiredBytes(flowWidth,flowHeight)+8ull*flowWidth*flowHeight;
                            CheckNewScratchBytes(bytes);
                            // Publish only a complete workspace; allocation retries
                            // must never see a flow object with missing private inputs.
                            auto engine=std::make_unique<GpuOpticalFlow>(_device.Get(),flowWidth,flowHeight,source.hdrProfile,!_exportEncoder && !_pngEncoder && !_transparent);
                            std::array<ComPtr<ID3D11Texture2D>,2> frames;
                            std::array<ComPtr<ID3D11ShaderResourceView>,2> views;
                            D3D11_TEXTURE2D_DESC desc{}; source.texture->GetDesc(&desc);
                            desc.MiscFlags=0; desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
                            for(int k=0;k<2;k++) {
                                Check(_device->CreateTexture2D(&desc,nullptr,&frames[k]),"Optical flow input copy allocation failed.");
                                Check(_device->CreateShaderResourceView(frames[k].Get(),nullptr,&views[k]),"Optical flow input copy view failed.");
                            }
                            source.flowFrames=std::move(frames);source.flowViews=std::move(views);
                            source.flow=std::move(engine);
                        }
                        if(bracketMode) {
                            double cachedFirst=(!_scrubAdmissionDisabled && _identityFresh[i] && source.flowBracketCertified)?source.flowFirst:-1;
                            double cachedSecond=cachedFirst>=0?source.flowSecond:-1;
                            source.flowFirst=source.flowSecond=-1;
                            source.flowBracketCertified=false;
                            const double target=times[i];
                            const bool mixedExposure=blurMode && _hdrProfile && source.hdrProfile!=_hdrProfile;
                            bool effectMask=false;
                            for(int mask=0;mask<std::clamp(static_cast<int>(layers[i].operation.z),0,4);mask++)
                                effectMask|=layers[i].maskBank[mask].z==1;
                            if(blurMode && effectMask && mixedExposure)throw std::runtime_error("Mixed-transfer optical effect mask unsupported.");
                            std::unique_ptr<LayerConstants> prefix;
                            if(hasPrefix || mixedExposure) {
                                if(prefixCount<0 || prefixCount>32 || (hasPrefix && layers[i].advancedColour.w!=1))
                                    throw std::runtime_error("Unsupported optical shutter exposure prefix.");
                                prefix=std::make_unique<LayerConstants>(layers[i]);
                                prefix->operation.z=0;
                                if(!hasPrefix)prefix->advancedColour.w=0;
                                for(int k=prefixCount;k<32;k++)prefix->ordered[k]=LayerConstants::OrderedEffect{};
                                std::array<bool,32> assigned{};
                                for(int slot:prefix->flowPrefixSlots)if(slot!=0) {
                                    if(slot<1 || slot>prefixCount || assigned[slot-1])throw std::runtime_error("Invalid optical flow prefix override slot.");
                                    assigned[slot-1]=true;
                                }
                            }
                            auto applyPrefix=[&](ID3D11ShaderResourceView* image,int sample) {
                                if(!prefix)return image;
                                for(int k=0;k<8;k++)if(int slot=prefix->flowPrefixSlots[k]) {
                                    auto& item=prefix->ordered[slot-1];
                                    const auto& change=prefix->flowPrefixValues[sample*8+k];
                                    if(change.value.x!=item.value.x)throw std::runtime_error("Optical flow prefix opcode changed.");
                                    item.value=change.value;item.second=change.second;
                                }
                                D3D11_VIEWPORT viewport{};
                                viewport.Width=static_cast<float>(flowWidth);viewport.Height=static_cast<float>(flowHeight);
                                viewport.MaxDepth=1;
                                _context->RSSetViewports(1,&viewport);
                                _context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                                _context->VSSetShader(_vs.Get(),nullptr,0);
                                if(source.exportWidth) {
                                    std::array<Float4,22> header{};
                                    std::memcpy(header.data(),prefix.get(),kHeaderBytes);
                                    return PrepareDeliveryRaster(source,*prefix,header,0,nullptr,image,mixedExposure);
                                }
                                return OrderedEffects(image,*prefix);
                            };
                            const bool collectWitnesses=!!_exportEncoder || !!_pngEncoder || _transparent;
                            auto& witness=_flowWitnesses[i];
                            if(collectWitnesses && freeze)witness.flags|=8;
                            auto renderExposure=[&](bool alternate) {
                            double previousSample=-1,previousUpper=-1,previousLower=-1;
                            // Trailing shutter covers up to two sequence frame periods,
                            // bounded by the original clip start and nine samples.
                            const double exposure=blurMode?std::min({2.0*d/n*strength,
                                static_cast<double>(timing.w),target}):0.0;
                            const auto o0=alternate?layers[i].flowAltSamples0:layers[i].flowSamples0;
                            const auto o1=alternate?layers[i].flowAltSamples1:layers[i].flowSamples1;
                            std::array<double,9> offsets{o0.x,o0.y,o0.z,o0.w,o1.x,o1.y,o1.z,o1.w,0};
                            if(!scheduled)for(int j=0;j<9;j++)offsets[j]=-exposure*(8-j)/8;
                            const bool backwards=offsets[0]>0;
                            for(int j=0;j<9;j++)if(!std::isfinite(offsets[j]) || std::abs(offsets[j])>16*d/n+1e-5 ||
                                target+offsets[j]<-1e-6 || (j && (backwards?offsets[j]>offsets[j-1]+1e-6:offsets[j]<offsets[j-1]-1e-6)))
                                throw std::runtime_error("Invalid optical flow sample clock.");
                            const bool integrate=blurMode && (scheduled?
                                std::min(2*d/n*(alternate?control.x:strength),static_cast<double>(timing.w))>1e-8:
                                std::abs(offsets[0])>1e-8);
                            const bool accumulate=integrate || !!prefix;
                            const int samples=integrate?9:1;
                            if(collectWitnesses && integrate)witness.flags|=16;
                            if(accumulate) {
                                if(!source.flow->HasExposureStorage())
                                    CheckNewScratchBytes(GpuOpticalFlow::ExposureBytes(flowWidth,flowHeight));
                                source.flow->BeginExposure(_context.Get(),mixedExposure?static_cast<UINT>(_hdrProfile):static_cast<UINT>(source.hdrProfile));
                            }
                            ID3D11ShaderResourceView* lastAlpha=nullptr;
                            for(int sample=0;sample<samples;sample++) {
                                if(!_exportEncoder && !_pngEncoder && !_transparent && std::chrono::steady_clock::now()>=flowFrameDeadline)
                                    throw std::runtime_error("Optical flow preview exceeded its frame budget; use software preview.");
                                const double at=integrate?std::max(0.0,target+offsets[sample]):target;
                                // A tiny backward request at exact PTS lets the shutter
                                // classify the preceding cut even at an interval endpoint.
                                const double request=integrate?std::max(0.0,at-1e-6):at;
                                const bool cached=cachedFirst>=0 && cachedSecond>cachedFirst &&
                                    request>=cachedFirst && request<cachedSecond;
                                if(!cached) {
                                    // Resolve a previous pair's still-pending cut before its field is overwritten.
                                    if(integrate && sample>0 && previousUpper>previousLower &&
                                        ((!backwards && previousSample<(previousLower+previousUpper)*.5 && request>=previousUpper) ||
                                         (backwards && previousSample>=(previousLower+previousUpper)*.5 && request<previousLower))) {
                                        submitted=true;
                                        source.flow->ResetExposureOnCut(_context.Get());
                                        fenceAttempted=true;WaitFence();fenceComplete=true;
                                        submitted=false;fenceAttempted=false;fenceComplete=false;
                                    }
                                    struct PairCopy {
                                        Compositor* self; Source* source;
                                        bool* submitted; bool* attempted; bool* complete;
                                        double pts[2]{-1,-1};
                                    } copy{this,&source,&submitted,&fenceAttempted,&fenceComplete};
                                    const auto consume=+[](void* opaque,int index,double timestamp,int depth) {
                                        auto& c=*static_cast<PairCopy*>(opaque);
                                        auto& s=*c.source;
                                        if(index<0 || index>1 || !std::isfinite(timestamp) || timestamp<0 ||
                                            s.mutex->AcquireSync(1,40)!=S_OK)
                                            throw std::runtime_error("Cannot acquire bracket texture.");
                                        s.acquired=true;
                                        if(depth!=(s.hdrProfile?10:8))throw std::runtime_error("Optical flow bracket bit depth changed.");
                                        *c.submitted=true; *c.attempted=false; *c.complete=false;
                                        c.self->_context->CopyResource(s.flowFrames[index].Get(),s.texture.Get());
                                        *c.attempted=true; c.self->WaitFence(); *c.complete=true;
                                        auto released=s.mutex->ReleaseSync(0);s.acquired=false;
                                        if(released!=S_OK) {c.self->_poolHealthy=false;throw std::runtime_error("Bracket texture release failed.");}
                                        *c.submitted=false; *c.attempted=false; *c.complete=false;
                                        c.pts[index]=timestamp;
                                    };
                                    const int status=cv_gpu_decode_bracket(source.decoder,request,consume,&copy);
                                    _inputWaitMs+=cv_gpu_input_wait_ms(source.decoder);
                                    if(status!=0 || copy.pts[0]<0 || copy.pts[0]>request+1e-7 ||
                                        (copy.pts[1]>=0 && copy.pts[1]<=request))
                                        throw std::runtime_error("Cannot certify optical flow PTS bracket.");
                                    cachedFirst=copy.pts[0];cachedSecond=copy.pts[1];source.flowCutKnown=false;
                                    if(cachedSecond>=0) {
                                        submitted=true;
                                        source.flow->Estimate(_context.Get(),source.flowViews[0].Get(),source.flowViews[1].Get());
                                    }
                                }
                                source.flowSingle=cachedSecond<0;
                                ID3D11ShaderResourceView* image=source.flowViews[0].Get();
                                bool crossedCut=false,readCut=false;
                                if(collectWitnesses && source.flowSingle && at>cachedFirst+1e-6)witness.Record(4,cachedFirst,-1);
                                if(!source.flowSingle) {
                                    phase=static_cast<float>(std::clamp((at-cachedFirst)/(cachedSecond-cachedFirst),0.0,1.0));
                                    submitted=true;
                                    if(collectWitnesses) {
                                        if(!freeze && phase>1e-5f && phase<1-1e-5f)witness.flags|=1;
                                        if(!source.flowCutKnown) {source.flow->QueueCutReadback(_context.Get());readCut=true;}
                                        else if(source.flowCut)witness.Record(2,cachedFirst,cachedSecond);
                                    }
                                    // Freeze selects the first presentation at or after its source anchor.
                                    source.flow->Synthesize(_context.Get(),freeze && phase>0?1.f:phase);
                                    image=source.flow->Output();
                                    const double midpoint=(cachedFirst+cachedSecond)*.5;
                                    crossedCut=sample>0 && (backwards?previousSample>=midpoint && at<midpoint:
                                        previousSample<midpoint && at>=midpoint);
                                }
                                if(blurMode && effectMask && sample==samples-1) {
                                    if(!source.flow->HasBaseStorage())CheckNewScratchBytes(16ull*flowWidth*flowHeight);
                                    submitted=true;source.flow->SaveBase(_context.Get(),image);source.flowBaseActive=true;
                                }
                                if(prefix) {
                                    submitted=true;
                                    image=applyPrefix(image,(alternate?9:0)+(integrate?sample:8));
                                }
                                lastAlpha=image;
                                if(accumulate) {
                                    // If a sparse sample skipped an entire uncertified
                                    // source interval, discard old exposure conservatively.
                                    const bool gap=sample>0 && (backwards?
                                        (cachedSecond>=0 && cachedSecond<previousLower-1e-7):cachedFirst>previousUpper+1e-7);
                                    submitted=true;
                                    if(collectWitnesses && gap)witness.Record(32,backwards?previousLower:previousUpper,backwards?cachedSecond:cachedFirst);
                                    source.flow->AccumulateExposure(_context.Get(),image,crossedCut,gap);
                                }
                                previousSample=at;
                                previousLower=cachedFirst;
                                previousUpper=source.flowSingle?cachedFirst:cachedSecond;
                                if(submitted) {
                                    fenceAttempted=true;WaitFence();fenceComplete=true;
                                    submitted=false;fenceAttempted=false;fenceComplete=false;
                                    if(readCut) {
                                        source.flowCut=source.flow->ReadCutAfterFence(_context.Get());source.flowCutKnown=true;
                                        if(source.flowCut)witness.Record(2,cachedFirst,cachedSecond);
                                    }
                                }
                            }
                            if(accumulate) {
                                submitted=true;source.flow->FinishExposure(_context.Get(),lastAlpha);
                                fenceAttempted=true;WaitFence();fenceComplete=true;
                                submitted=false;fenceAttempted=false;fenceComplete=false;
                                source.flowSingle=false;
                            }
                            };
                            renderExposure(false);
                            if(scheduled && control.y>0) {
                                if(!source.flow->HasEndpointStorage())
                                    CheckNewScratchBytes(GpuOpticalFlow::EndpointBytes(flowWidth,flowHeight));
                                submitted=true;
                                source.flow->SaveEndpoint(_context.Get(),source.FlowView());
                                fenceAttempted=true;WaitFence();fenceComplete=true;
                                submitted=false;fenceAttempted=false;fenceComplete=false;
                                renderExposure(true);
                                submitted=true;
                                source.flow->MixEndpoints(_context.Get(),source.FlowView(),control.y);
                                fenceAttempted=true;WaitFence();fenceComplete=true;
                                submitted=false;fenceAttempted=false;fenceComplete=false;
                                source.flowSingle=false;
                            }
                            if(_identityFresh[i] && cachedSecond>cachedFirst) {
                                source.flowFirst=cachedFirst;source.flowSecond=cachedSecond;source.flowBracketCertified=true;
                            }
                            source.flowOutputProfile=mixedExposure?_hdrProfile:source.hdrProfile;
                            source.flowActive=true;source.repeatableFrame=false;
                            source.scrubPts=std::numeric_limits<int64_t>::min();
                            continue;
                        } else if(_scrubAdmissionDisabled || !_identityFresh[i] || source.flowBracketCertified || source.flowFirst!=first || source.flowSecond!=second) {
                            source.flowFirst=source.flowSecond=-1;
                            for(int k=0;k<2;k++) {
                                const double request=k?second:first;
                                const int status=cv_gpu_decode_export(source.decoder,request,0,&pts,&bits);
                                _inputWaitMs+=cv_gpu_input_wait_ms(source.decoder);
                                if(status!=0)throw std::runtime_error("Cannot decode exact optical flow source pair.");
                                if(source.mutex->AcquireSync(1,40)!=S_OK)
                                    throw std::runtime_error("Cannot acquire optical flow source texture.");
                                source.acquired=true;
                                if(bits!=(source.hdrProfile?10:8))throw std::runtime_error("Optical flow source bit depth changed.");
                                submitted=true; fenceAttempted=false; fenceComplete=false;
                                _context->CopyResource(source.flowFrames[k].Get(),source.texture.Get());
                                fenceAttempted=true; WaitFence(); fenceComplete=true;
                                const auto released=source.mutex->ReleaseSync(0);
                                source.acquired=false;
                                if(released!=S_OK) { _poolHealthy=false; throw std::runtime_error("Optical flow source release failed."); }
                                submitted=false; fenceAttempted=false; fenceComplete=false;
                            }
                            submitted=true;
                            source.flow->Estimate(_context.Get(),source.flowViews[0].Get(),source.flowViews[1].Get());
                        }
                        submitted=true; fenceAttempted=false; fenceComplete=false;
                        source.flow->Synthesize(_context.Get(),phase);
                        fenceAttempted=true; WaitFence(); fenceComplete=true;
                        submitted=false; fenceAttempted=false; fenceComplete=false;
                        source.flowFirst=_identityFresh[i]?first:-1; source.flowSecond=_identityFresh[i]?second:-1;
                        source.flowBracketCertified=false;source.flowCutKnown=false;
                        source.flowSingle=false;source.flowActive=true; source.repeatableFrame=false;
                        source.scrubPts=std::numeric_limits<int64_t>::min();
                        continue;
                    }
                }
                const bool exactClock=layers[i].additional.w==1;
                const bool strictPts=exactClock || layers[i].additional.w==2 || flowMode;
                _sources[i]->repeatableFrame=false;
                const bool canonical=_scrubEnabled && (!_hdrProfile || (_deliveryMode && strictPts)) && !_exportEncoder &&
                    !HasTemporal(times,layers);
                int64_t identity=std::numeric_limits<int64_t>::min();
                const int decoded=canonical ?
                    cv_gpu_decode_scrub(_sources[i]->decoder,times[i],0,&pts,&bits,strictPts?1:0,&identity) :
                    (_exportEncoder || _pngEncoder || strictPts) ?
                    cv_gpu_decode_export(_sources[i]->decoder,times[i],0,&pts,&bits) :
                    cv_gpu_decode(_sources[i]->decoder,times[i],0,&pts,&bits);
                _inputWaitMs+=cv_gpu_input_wait_ms(_sources[i]->decoder);
                if(decoded==1) {
                    ReleaseSources();
                    if(!_poolHealthy)
                        throw std::runtime_error("D3D11VA source mutex release failed.");
                    Check(dest.mutex->ReleaseSync(0),"Cannot release busy output slot");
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
                if(acquire!=S_OK)
                    throw std::runtime_error("D3D11VA source mutex was abandoned or unavailable.");
                source.acquired=true;
                if((_exportEncoder || _pngEncoder || strictPts || layers[i].advancedColour.w>.5f) && bits!=(source.hdrProfile?10:8))
                    throw std::runtime_error("Native effect/export source changed from the required bit depth.");
                // Strict decode validated its tolerance. Loose-clock reuse
                // is conservative: do not skip a request for an earlier
                // PTS near the decoder's tolerance boundary.
                source.scrubPts=identity;
                _framePts[i]=identity;
                // An independent effect hit still needs the original
                // source image. If canonical decode did not certify the
                // same raw PTS, never combine old filtered/new raw pixels.
                if(canonical && effectHits[i] &&
                    (identity==std::numeric_limits<int64_t>::min() ||
                     identity!=_effectCache[i].actualPts)) {
                    effectHits[i]=false;
                    _effectCache[i].valid=false;
                    EnsureStackShader();
                }
                source.repeatableFrame=std::isfinite(pts) && (strictPts || pts>=times[i]) &&
                    (!canonical || identity!=std::numeric_limits<int64_t>::min());
            }
            // Allocate the mandatory suffix effect targets before any
            // optional checkpoint write. A later ordered draw therefore
            // cannot lose its scratch budget to a newly admitted cache.
            int orderedRequired=0;
            for(int i=reuse+1;i<Count();++i)if(active[i] &&
                layers[i].advancedColour.w>.5f && layers[i].operation.y!=-2 && !(_hdrProfile && _deliveryMode) && !effectHits[i])
                orderedRequired=std::max(orderedRequired,OrderedScratchRequired(layers[i]));
            if(orderedRequired) {
                const uint64_t bytes=uint64_t(_width)*_height*8;
                if(bytes*orderedRequired>kOrderedScratchBytes)
                    throw std::runtime_error("Ordered GPU effect scratch exceeds the available budget.");
                uint64_t missing=0;
                for(int i=0;i<orderedRequired;++i)if(!_effectScratch[i].texture)missing+=bytes;
                CheckNewScratchBytes(missing);
                for(int i=0;i<orderedRequired;++i)
                    if(!_effectScratch[i].texture)InitTarget(_effectScratch[i],false,kOrderedFormat);
            }
            _metrics.decodeMs=std::chrono::duration<double,std::milli>(
                std::chrono::steady_clock::now()-decodeStart).count();
            // Allocate only needed scratch targets before GPU timestamps.
            // Preserve fractional values between SDR shader passes. The
            // final shared texture remains BGRA8 for the Avalonia ABI.
            const bool initialPrecision=!_scratchFormatChosen;
            if(initialPrecision) {
                UINT formatSupport{};
                constexpr UINT needed=D3D11_FORMAT_SUPPORT_RENDER_TARGET |
                    D3D11_FORMAT_SUPPORT_SHADER_SAMPLE | D3D11_FORMAT_SUPPORT_TEXTURE2D;
                if((_hdrProfile || !MemoryPressured()) && SUCCEEDED(_device->CheckFormatSupport(
                    DXGI_FORMAT_R16G16B16A16_FLOAT,&formatSupport)) && (formatSupport&needed)==needed)
                    _scratchFormat=DXGI_FORMAT_R16G16B16A16_FLOAT;
                else if(_hdrProfile)
                    throw std::runtime_error("HDR requires FP16 scratch targets.");
            }
            // Worst-case live scratch set for the remaining suffix, even
            // if every optional checkpoint allocation fails. A cached
            // prefix replaces the initial clear; one final draw needs no
            // ping-pong texture at all. Allocate before shader submission.
            const int scratchNeeded=_residentMotion && count?2:fullHit?0:
                std::clamp(count-reusedCount-(reuse>=0?1:0),0,2);
            if(_residentMotion && count)PrepareResidentMotionTargets(layers,active);
            try {
                for(int i=0;i<scratchNeeded;++i)
                    if(!_pingpong[i].texture) InitTarget(_pingpong[i],false,_scratchFormat);
            } catch(...) {
                if(!initialPrecision || _hdrProfile || _scratchFormat==DXGI_FORMAT_B8G8R8A8_UNORM) throw;
                for(size_t k=0;k<_pingpong.size();++k) DropScratch(k);
                _scratchFormat=DXGI_FORMAT_B8G8R8A8_UNORM;
                for(int k=0;k<scratchNeeded;++k)
                    InitTarget(_pingpong[k],false,_scratchFormat);
            }
            // Allocate mandatory group resources before submitting any group
            // shader work, with the same projected device-budget admission.
            // Gaps do not lock in a precision before allocation has been tested.
            if(count) _scratchFormatChosen=true;
            SampleMemory();
            ScrubCheckpoint* pendingPrefix=nullptr;
            ScrubCheckpoint* pendingFinal=nullptr;
            bool prefixCopied=false;
            if(!_residentMotion && !fullHit && _metrics.budgetBytes && !MemoryPressured()) {
                AllocatePrefixes(wanted,layers,times,scopeRequested,reuse);
                AllocateEffectCache(times,layers,scopeRequested,reuse,effectWanted);
                if(eligibleEnd>=0 && count) {
                    // Store the full verified frame first. A remaining
                    // history slot may hold the deepest eligible non-final
                    // prefix, so an upper edit need not redo an older frame.
                    if(eligibleEnd==Count()-1)
                        pendingFinal=ReserveScrub(Count()-1,true,times,layers,
                            scopeRequested,scrubHit,nullptr);
                    int end=-1;
                    for(int i=0;i<=eligibleEnd && i<lastActive;++i)
                        if(active[i])end=i;
                    if(end>=0 && end>=reuse)
                        pendingPrefix=ReserveScrub(end,false,times,layers,
                            scopeRequested,scrubHit,pendingFinal);
                }
            }
            ++_maskClock;
            _effectScratchUsed=false;
            BeginTiming();
            timing=true;
            submitted=true;
            if(cacheCurrentSource>=0) {
                if(_identityFresh[cacheCurrentSource])pendingCurrent=ReserveHistoryFrame(times[cacheCurrentSource]);
                if(pendingCurrent)_context->CopyResource(pendingCurrent->raster.texture.Get(),
                    _sources[cacheCurrentSource]->texture.Get());
            }
            const FLOAT clear[]={0,0,0,_transparent?0.0f:1.0f};
            if(fullHit) {
                _context->CopyResource(dest.texture.Get(),scrubHit->raster.texture.Get());
            } else if(count==0) {
                const FLOAT darkBand[]={.28f,.06f,.46f,1};
                _context->ClearRenderTargetView(dest.target.Get(),
                    Count()>0 && layers[0].additional.x==2.0f ? darkBand : clear);
            } else if(_residentMotion) {
                DrawResidentMotion(layers,active,dest);
                scratchUsed[0]=scratchUsed[1]=true;
            } else {
                RenderTexture* below=&_pingpong[0];
                if(scrubHit)below=&scrubHit->raster;
                else if(reuse>=0)below=&_prefix[reuse].raster;
                else {
                    _context->ClearRenderTargetView(below->target.Get(),clear);
                    scratchUsed[0]=true;
                }
                if(pendingPrefix && pendingPrefix->end==reuse) {
                    _context->CopyResource(pendingPrefix->raster.texture.Get(),below->texture.Get());
                    prefixCopied=true;
                }
                int remaining=count-reusedCount;
                for(int i=reuse+1;i<Count();i++) {
                    if(!active[i])continue;
                    // Keep the final presentation pass direct. Checkpoints
                    // replace scratch destinations, not extra copy passes.
                    auto* effect=effectWanted[i]?&_effectCache[i]:nullptr;
                    if(--remaining==0) {
                        auto final=layers[i];
                        if(_hdrProfile) final.additional.z=1;
                        effectWritten[i]=Draw(*_sources[i],final,*below,dest,effect,effectHits[i]);
                    } else {
                        auto intermediate=layers[i];
                        if(_hdrProfile) intermediate.additional.z=0;
                        auto* target=wanted[i] && _prefix[i].raster.texture?
                            &_prefix[i].raster :
                            (below==&_pingpong[0]?&_pingpong[1]:&_pingpong[0]);
                        effectWritten[i]=Draw(*_sources[i],intermediate,*below,*target,effect,effectHits[i]);
                        if(target==&_prefix[i].raster)written[i]=true;
                        else scratchUsed[target==&_pingpong[0]?0:1]=true;
                        if(pendingPrefix && pendingPrefix->end==i) {
                            _context->CopyResource(pendingPrefix->raster.texture.Get(),target->texture.Get());
                            prefixCopied=true;
                        }
                        below=target;
                    }
                }
            }
            if(pendingFinal)_context->CopyResource(pendingFinal->raster.texture.Get(),dest.texture.Get());
            if(scopeRequested && !MemoryPressured()) {
                // Copy on GPU while holding the output key. Only this copy
                // (not histogram atomics, queries or readback) is fenced
                // with composition. At most one private 4-byte/pixel image.
                try {
                    if(!_scopeSnapshot.texture)
                        InitTarget(_scopeSnapshot,false,_hdrProfile?
                            DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM);
                    _context->CopyResource(_scopeSnapshot.texture.Get(),dest.texture.Get());
                    _scopeSnapshotReady=true;
                } catch(...) { _scopeSnapshot=RenderTexture{}; _scopeSnapshotReady=false; }
            }
            EndTiming();
            timing=false;
            fenceAttempted=true;
            WaitFence();
            fenceComplete=true;
            ResolveTiming();
            if(pendingCurrent)pendingCurrent->timestamp=times[cacheCurrentSource];
            ReleaseSources(); // protects D3D11VA source array slices
            if(!_poolHealthy)
                throw std::runtime_error("D3D11VA source mutex release failed.");
            SampleMemory();
            EvictIdleTextures(active,count,scratchUsed);
            Check(dest.mutex->ReleaseSync(1),
                "Cannot release composed output to Avalonia");
            outputOwned=false;
            if(prefixCopied)PublishScrub(pendingPrefix,times,layers);
            PublishScrub(pendingFinal,times,layers);
            if(scrubHit) {
                if(fullHit)++_scrubStats.finalHits;
                else ++_scrubStats.prefixHits;
            }
            // The fence and keyed source/output releases succeeded. Only
            // now publish exact descriptor bytes and active/source times.
            // Pressure eviction may already have dropped optional targets.
            for(int i=0;i<Count();++i) {
                if(written[i] && _prefix[i].raster.texture) {
                    _prefix[i].valid=true;
                    ++_prefixStats.checkpointsWritten;
                } else if(i>reuse)_prefix[i].valid=false;
                if(_prefix[i].valid)_prefixValid=true;
            }
            if(_prefixValid) {
                std::memcpy(_prefixLayers.data(),layers,Count()*sizeof(LayerConstants));
                std::copy_n(times,Count(),_prefixTimes.begin());
            }
            for(int i=0;i<Count();++i) {
                auto& entry=_effectCache[i];
                if(effectWritten[i] && entry.raster.texture) {
                    entry.params=layers[i];
                    entry.time=times[i];
                    entry.actualPts=_framePts[i];
                    entry.valid=true;
                    ++_prefixStats.effectWrites;
                } else if(effectHits[i] && entry.raster.texture) {
                    entry.valid=true;
                    if(i>reuse)++_prefixStats.effectHits;
                } else entry.valid=false;
                if(entry.valid)_effectSnapshotValid=true;
            }
            if(reusedCount) {
                ++_prefixStats.framesWithReuse;
                _prefixStats.stagesReused+=reusedCount;
            }
            if(MemoryPressured()) { _scopeSnapshotReady=false; _scopeSnapshot=RenderTexture{}; _scopes.Reset(); }
            else if(!_hdrProfile) SubmitScopeSnapshot();
            // HDR monitor dispatches only after its own presentation fence.
            if(convertedCount)*convertedCount=count;
            return 0;
        }
        catch(...) {
            // One shader may have already been submitted when a later draw
            // fails. Keep decoder input slices leased until a bounded GPU
            // fence or a device-removal failure. The caller disposes this
            // compositor and activates FFmpeg on any error.
            _prefixValid=false;
            _effectSnapshotValid=false;
            // Submitted but unpublished history targets are never reusable.
            // A failed frame retires the compositor through the existing ABI.
            if(timing) EndTiming();
            // Never re-End the same pending event query after a timeout.
            // If submission failed before the fence was issued, try once.
            if(submitted && !fenceAttempted) {
                try {WaitFence();fenceComplete=true;} catch(...) {}
            }
            bool canRetry=false;
            if(!submitted || fenceComplete) {
                ReleaseSources();
                if(outputOwned) {
                    const auto released=dest.mutex->ReleaseSync(0);
                    if(released!=S_OK)_poolHealthy=false;
                    else canRetry=true;
                }
            } else {
                // Completion is unknown. Retire this graph and its decoder
                // devices without releasing keys to another consumer.
                _poolHealthy=false;
                for(auto& source:_sources) source->acquired=false;
            }
            // A budget/driver allocation failure can race the initial
            // admission sample. Retry once without optional storage only
            // after all submitted work is fenced and keys are released.
            // Do not retry device loss, malformed input or delivery errors.
            bool allocationFailure=false;
            try {throw;}catch(const GpuAllocationError&) {allocationFailure=true;}
            catch(...) {}
            if(allocationFailure && retryAllowed && canRetry && _poolHealthy &&
                !_exportEncoder && !_scrubAdmissionDisabled && HasIncrementalTextures() &&
                _device->GetDeviceRemovedReason()==S_OK) {
                ReleaseOptionalForMandatory(0,true);
                struct ResetAdmission {
                    bool& flag;
                    ~ResetAdmission(){flag=false;}
                } reset{_scrubAdmissionDisabled};
                _scrubAdmissionDisabled=true;
                _scopeRequested=scopeRequested;
                return Render(times,layers,slot,convertedCount,false);
            }
            throw;
        }
    }
};
} // namespace

extern "C" {
// Query the output containing the largest part of this window. This is
// diagnostics only: output colour space is NOT the app's swapchain space.
__declspec(dllexport) int __cdecl cv_query_hdr_output(
    HWND window,int* bits,int* space,float* minNits,float* maxNits,float* fullNits) noexcept {
    if(!window || !bits || !space || !minNits || !maxNits || !fullNits) return -1;
    HMONITOR monitor=MonitorFromWindow(window,MONITOR_DEFAULTTONULL);
    if(!monitor) return 1;
    ComPtr<IDXGIFactory1> factory;
    if(FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return 1;
    for(UINT i=0;;++i) {
        ComPtr<IDXGIAdapter1> adapter;
        if(factory->EnumAdapters1(i,&adapter)!=S_OK) break;
        for(UINT j=0;;++j) {
            ComPtr<IDXGIOutput> output;
            if(adapter->EnumOutputs(j,&output)!=S_OK) break;
            DXGI_OUTPUT_DESC desc{};
            if(FAILED(output->GetDesc(&desc)) || desc.Monitor!=monitor) continue;
            ComPtr<IDXGIOutput6> modern;
            DXGI_OUTPUT_DESC1 advanced{};
            if(FAILED(output.As(&modern)) || FAILED(modern->GetDesc1(&advanced))) return 1;
            *bits=static_cast<int>(advanced.BitsPerColor);
            *space=static_cast<int>(advanced.ColorSpace);
            *minNits=advanced.MinLuminance;
            *maxNits=advanced.MaxLuminance;
            *fullNits=advanced.MaxFullFrameLuminance;
            return 0;
        }
    }
    return 1;
}
// Optional additive ABI: legacy preview/export clients remain compatible.
__declspec(dllexport) void __cdecl cv_composite_request_scopes(void* handle,int enabled) noexcept {
    if(handle) reinterpret_cast<Compositor*>(handle)->RequestScopes(enabled!=0);
}
__declspec(dllexport) int __cdecl cv_composite_read_scopes(void* handle,UINT* output,int capacity) noexcept {
    return handle && reinterpret_cast<Compositor*>(handle)->ReadScopes(output,capacity) ? 0 : 1;
}
__declspec(dllexport) int __cdecl cv_composite_hdr_window(void* handle,HWND window,int peak,int cll,int fall) noexcept {
    if(!handle) return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->OpenHdrWindow(window,peak,cll,fall);return 0;}
    catch(const std::exception& e){c->SetError(e);return -1;}
    catch(...){return -1;}
}
// Capability boundary: older DLLs can open a delivery raster but would
// interpret an HLG delivery texture as PQ. Require this entry point for
// the unified monitor; retain the legacy ABI for older applications.
__declspec(dllexport) int __cdecl cv_composite_hdr_window_unified(void* handle,HWND window,int peak,int cll,int fall) noexcept {
    return cv_composite_hdr_window(handle,window,peak,cll,fall);
}
__declspec(dllexport) int __cdecl cv_composite_hdr_validate(void* handle) noexcept {
    if(!handle) return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->ValidateHdrOutput()?1:0;}
    catch(const std::exception& e){c->SetError(e);return -1;}
    catch(...){return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_hdr_display_policy(void* handle,int referencePq,int peak) noexcept {
    if(!handle) return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->SetHdrDisplayPolicy(referencePq!=0,peak);return 0;}
    catch(const std::exception& e){c->SetError(e);return -1;}
    catch(...){return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_hdr_present(void* handle,int slot) noexcept {
    if(!handle) return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->PresentHdr(slot)?0:1;}
    catch(const std::exception& e){c->InvalidatePool();c->SetError(e);return -1;}
    catch(...){c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_hdr_present_checked(void* handle,int slot,int (__cdecl *mayPresent)()) noexcept {
    if(!handle || !mayPresent)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->PresentHdr(slot,mayPresent)?0:1;}
    catch(const std::exception& e){c->InvalidatePool();c->SetError(e);return -1;}
    catch(...){c->InvalidatePool();return -1;}
}
__declspec(dllexport) unsigned int __cdecl cv_composite_abi() noexcept {
    // ABI 12 adds explicit ring successor indices to mask vertices.
    // ABI 15 adds ordered raster effect opcodes and the AdvancedColour.w flag.
    // ABI 20 adds strict cached PTS (Additional.w == 2) and reclaimed-source handoff.
    // ABI 21 adds lightweight decoder-only reservations.
    // ABI 23 requires fused 16-bit ordered secondary passes.
    // ABI 24 adds content-addressed advanced SDR grading stages.
    // ABI 25 adds complete grade endpoint groups.
    // ABI 26 adds exact CFR optical flow mode and reserved descriptor flags.
    // ABI 27 adds actual timestamp bracket mode 4 and causal shutter mode 5.
    // ABI 28 gives source reconstruction its own timing, controls and sample offsets.
    // ABI 29 requires rendered optical flow condition telemetry.
    // ABI 30 adds bounded per-sample upstream descriptor overrides.
    return 31;
}
static int OpenComposite(const wchar_t* const* paths,int count,int width,int height,int profile,void** result,bool transparent=false,const int* rasters=nullptr,
    const int* sourceProfiles=nullptr,int nominalPeak=1000,int sdrWhite=203) noexcept {
    if(!result) return -1;
    *result=nullptr;
    try {
        auto context=std::make_unique<Compositor>(paths,count,width,height,profile,transparent,rasters,sourceProfiles,nominalPeak,sdrWhite);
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
            if(!gOpenFailure.empty()&&gOpenFailure.back()==L'\0')
                gOpenFailure.pop_back();
        } else gOpenFailure=L"Native GPU compositor initialization failed.";
        return -1;
    } catch(...) {
        gOpenFailure=L"Unexpected GPU compositor initialization failure.";
        return -1;
    }
}
__declspec(dllexport) int __cdecl cv_composite_open(const wchar_t* const* paths,int count,int width,int height,void** result) noexcept {
    return OpenComposite(paths,count,width,height,0,result);
}
// Additive offline-only alpha mode; the normal viewer ABI remains opaque.
__declspec(dllexport) int __cdecl cv_composite_open_alpha(const wchar_t* const* paths,int count,int width,int height,void** result) noexcept {
    return OpenComposite(paths,count,width,height,0,result,true);
}
__declspec(dllexport) int __cdecl cv_composite_open_hdr(const wchar_t* const* paths,int count,int width,int height,int profile,void** result) noexcept {
    if(profile<1 || profile>2) { if(result) *result=nullptr; return -1; }
    return OpenComposite(paths,count,width,height,profile,result);
}
__declspec(dllexport) int __cdecl cv_composite_render(
    void* handle,const double* times,const LayerConstants* params,
    int slot,int* activeLayers) noexcept {
    if(!handle)return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {return compositor->Render(times,params,slot,activeLayers);}
    catch(const std::exception& ex) {
        compositor->InvalidatePool();
        compositor->SetError(ex);
        return -1;
    } catch(...) {compositor->InvalidatePool();return -1;}
}
// Additive ABI 31 extension: older clients still render analytic masks.
__declspec(dllexport) int __cdecl cv_composite_render_dense(
    void* handle,const double* times,const LayerConstants* params,int stages,
    const uint16_t* alpha,int slices,int samples,int slot,int* activeLayers) noexcept {
    if(!handle)return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {return compositor->RenderDense(times,params,stages,alpha,slices,samples,slot,activeLayers);}
    catch(const std::exception& ex) {compositor->InvalidatePool();compositor->SetError(ex);return -1;}
    catch(...) {compositor->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_rebind_sources(
    void* handle,const wchar_t* const* paths,int count) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->RebindSources(paths,count);return 0;}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_rebind_prepared(
    void* handle,const wchar_t* const* paths,int count,void* prepared) noexcept {
    if(!handle || !prepared || handle==prepared)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->RebindSources(paths,count,reinterpret_cast<Compositor*>(prepared));}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
}
__declspec(dllexport) void* __cdecl cv_reservation_open(int width,int height) noexcept {
    try {return new DecoderReservation(width,height);} catch(...) {return nullptr;}
}
__declspec(dllexport) int __cdecl cv_reservation_add(void* handle,const wchar_t* path,
    double time,int strict) noexcept {
    if(!handle)return -1;
    try {reinterpret_cast<DecoderReservation*>(handle)->Add(path,time,strict);return 0;}
    catch(...) {return -1;}
}
__declspec(dllexport) void __cdecl cv_reservation_close(void* handle) noexcept {
    delete reinterpret_cast<DecoderReservation*>(handle);
}
__declspec(dllexport) int __cdecl cv_composite_rebind_reservation(
    void* handle,const wchar_t* const* paths,int count,void* reservation) noexcept {
    if(!handle || !reservation)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->RebindSources(paths,count,nullptr,reinterpret_cast<DecoderReservation*>(reservation));}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_replace_still(
    void* handle,int index,const wchar_t* path) noexcept {
    if(!handle)return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->ReplaceStill(index,path);return 0;}
    catch(const std::exception& ex) {compositor->SetError(ex);return -1;}
    catch(...) {return -1;}
}

__declspec(dllexport) void __cdecl cv_composite_set_scrub_cache(void* handle,int enabled) noexcept {
    if(handle)reinterpret_cast<Compositor*>(handle)->SetScrubCache(enabled!=0);
}

__declspec(dllexport) void __cdecl cv_composite_disable_optional_caches(void* handle,int disabled) noexcept {
    if(handle)reinterpret_cast<Compositor*>(handle)->DisableOptionalCaches(disabled!=0);
}

__declspec(dllexport) int __cdecl cv_composite_scrub_cache_stats(
    void* handle,ScrubCacheStats* stats) noexcept {
    if(!handle || !stats)return -1;
    *stats=reinterpret_cast<Compositor*>(handle)->ScrubStats();
    return 0;
}

__declspec(dllexport) int __cdecl cv_composite_prefix_cache_stats(
    void* handle,PrefixCacheStats* stats) noexcept {
    if(!handle || !stats)return -1;
    *stats=reinterpret_cast<Compositor*>(handle)->PrefixStats();
    return 0;
}

__declspec(dllexport) int __cdecl cv_composite_mask_cache_stats(
    void* handle,MaskCacheStats* stats) noexcept {
    if(!handle || !stats)return -1;
    *stats=reinterpret_cast<Compositor*>(handle)->MaskStats();
    return 0;
}
// Additive pool ABI. Older managed clients still work; new clients trim
// on a managed timer and explicitly clear before a device-reset teardown.
__declspec(dllexport) void __cdecl cv_composite_enable_decoder_pool() noexcept {
    gDecoderPool.Enable();
}
__declspec(dllexport) void __cdecl cv_composite_trim_decoder_pool(int clear) noexcept {
    gDecoderPool.Trim(clear!=0);
}
__declspec(dllexport) int __cdecl cv_composite_decoder_pool_stats(PoolStats* stats) noexcept {
    if(!stats) return -1;
    return gDecoderPool.Stats(*stats)?0:1;
}
__declspec(dllexport) int __cdecl cv_composite_trim_paused(
    void* handle,uint64_t* evictions) noexcept {
    if(!handle || !evictions) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {*evictions=compositor->TrimPaused();return 0;}
    catch(...) {compositor->InvalidatePool();return -1;}
}
__declspec(dllexport) double __cdecl cv_composite_input_wait_ms(void* handle) noexcept {
    return handle ? reinterpret_cast<Compositor*>(handle)->InputWaitMs() : -1;
}
__declspec(dllexport) int __cdecl cv_composite_adapter_info(
    void* handle,wchar_t* name,int capacity,uint32_t* vendor,uint32_t* device,
    uint64_t* driverVersion) noexcept {
    return handle ? reinterpret_cast<Compositor*>(handle)->AdapterInfo(name,capacity,
        vendor,device,driverVersion) : -1;
}
__declspec(dllexport) int __cdecl cv_composite_flow_witnesses(void* handle,void* output,int bytes) noexcept {
    if(!handle || !output || bytes!=int(sizeof(FlowWitnessStage)*kMaxStages))return -1;
    reinterpret_cast<Compositor*>(handle)->FlowWitnesses(output);return 0;
}
__declspec(dllexport) int __cdecl cv_composite_metrics(
    void* handle,FrameMetrics* metrics) noexcept {
    if(!handle || !metrics) return -1;
    *metrics=reinterpret_cast<Compositor*>(handle)->Metrics();
    return 0;
}
__declspec(dllexport) int __cdecl cv_composite_discard(
    void* handle,int slot) noexcept {
    if(!handle) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->Discard(slot);return 0;}
    catch(const std::exception& ex) {
        compositor->InvalidatePool();
        compositor->SetError(ex);
        return -1;
    } catch(...) {compositor->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_png_open(void* handle) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->StartPng();return 0;}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_png_packet(
    void* handle,int slot,uint8_t* bytes,int capacity) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {return c->EncodePng(slot,bytes,capacity);}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_capture(
    void* handle,int slot,uint8_t* pixels,int capacity) noexcept {
    if(!handle)return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    // Argument rejection is not a device failure and must not poison a
    // valid pending output (the caller may retry with the right buffer).
    if(!compositor->ValidCapture(slot,pixels,capacity)) {
        try {throw std::invalid_argument("Invalid GPU parity capture buffer.");}
        catch(const std::exception& ex) {compositor->SetError(ex);}
        return -1;
    }
    try {compositor->Capture(slot,pixels,capacity);return 0;}
    catch(const std::exception& ex) {
        compositor->InvalidatePool();
        compositor->SetError(ex);
        return -1;
    } catch(...) {compositor->InvalidatePool();return -1;}
}
// Test-only additive ABI. Production PNG encoding never reads pixels back.
__declspec(dllexport) int __cdecl cv_composite_capture_for_png_test(
    void* handle,int slot,uint8_t* pixels,int capacity) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    if(!c->ValidCapture(slot,pixels,capacity))return -1;
    try {c->Capture(slot,pixels,capacity,true);return 0;}
    catch(const std::exception& ex) {c->InvalidatePool();c->SetError(ex);return -1;}
    catch(...) {c->InvalidatePool();return -1;}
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
// Additive export ABI; preview does not require any of these entry points.
__declspec(dllexport) int __cdecl cv_composite_export_open_hdr(
    void* handle,const wchar_t* path,int hevc,int rateNum,int rateDen,int kbps,int cll,int fall) noexcept {
    if(!handle) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->StartExport(path,hevc,rateNum,rateDen,kbps,cll,fall);return 0;}
    catch(const std::exception& ex) {compositor->SetError(ex);return -1;}
    catch(...) {return -1;}
}
__declspec(dllexport) unsigned int __cdecl cv_composite_export_abi() noexcept { return 8; }
__declspec(dllexport) int __cdecl cv_composite_open_delivery(
    const wchar_t* const* paths,int count,int width,int height,int profile,const int* rasters,void** result) noexcept {
    if(!rasters) { if(result)*result=nullptr; return -1; }
    return OpenComposite(paths,count,width,height,profile,result,false,rasters);
}
// Additive HDR colour contract. Legacy SDR and matching-profile clients
// retain their original entry points and wire layout.
__declspec(dllexport) int __cdecl cv_composite_open_hdr_delivery(
    const wchar_t* const* paths,int count,int width,int height,int profile,const int* rasters,
    const int* sourceProfiles,int nominalPeak,int sdrWhite,void** result) noexcept {
    if(!rasters || !sourceProfiles || !profile) { if(result)*result=nullptr; return -1; }
    return OpenComposite(paths,count,width,height,profile,result,false,rasters,sourceProfiles,nominalPeak,sdrWhite);
}
// Offline-only straight-alpha HDR carrier. Neither an Avalonia surface
// nor the Main10 encoder may consume these RGBA16 output textures.
__declspec(dllexport) int __cdecl cv_composite_open_hdr_alpha(
    const wchar_t* const* paths,int count,int width,int height,int profile,const int* rasters,
    const int* sourceProfiles,int nominalPeak,int sdrWhite,void** result) noexcept {
    if(!rasters || !sourceProfiles || !profile || count!=1) { if(result)*result=nullptr; return -1; }
    return OpenComposite(paths,count,width,height,profile,result,true,rasters,sourceProfiles,nominalPeak,sdrWhite);
}
__declspec(dllexport) int __cdecl cv_composite_capture_hdr_signal(
    void* handle,int slot,uint8_t* pixels,int capacity) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->Capture(slot,pixels,capacity,false,false,true);return 0;}
    catch(const std::exception& e){c->InvalidatePool();c->SetError(e);return -1;}
    catch(...){c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_capture_hdr_alpha(
    void* handle,int slot,uint8_t* pixels,int capacity) noexcept {
    if(!handle)return -1;
    auto* c=reinterpret_cast<Compositor*>(handle);
    try {c->Capture(slot,pixels,capacity,false,true);return 0;}
    catch(const std::exception& e){c->InvalidatePool();c->SetError(e);return -1;}
    catch(...){c->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_export_open(
    void* handle,const wchar_t* path,int hevc,int rateNum,int rateDen,int kbps) noexcept {
    if(!handle) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->StartExport(path,hevc,rateNum,rateDen,kbps);return 0;}
    catch(const std::exception& ex) {compositor->SetError(ex);return -1;}
    catch(...) {return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_export_frame(
    void* handle,int slot,int64_t frameIndex) noexcept {
    if(!handle) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->EncodeExportFrame(slot,frameIndex);return 0;}
    catch(const std::exception& ex) {
        compositor->InvalidatePool();compositor->SetError(ex);return -1;
    } catch(...) {compositor->InvalidatePool();return -1;}
}
__declspec(dllexport) int __cdecl cv_composite_export_finish(
    void* handle,int64_t expectedFrames) noexcept {
    if(!handle) return -1;
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    try {compositor->FinishExport(expectedFrames);return 0;}
    catch(const std::exception& ex) {compositor->SetError(ex);return -1;}
    catch(...) {return -1;}
}
__declspec(dllexport) void __cdecl cv_composite_close_unpooled(void* handle) noexcept {
    auto* compositor=reinterpret_cast<Compositor*>(handle);
    if(compositor) compositor->DiscardOwnDecoders();
    delete compositor;
}
__declspec(dllexport) void __cdecl cv_composite_close(void* handle) noexcept {
    delete reinterpret_cast<Compositor*>(handle);
}
}
