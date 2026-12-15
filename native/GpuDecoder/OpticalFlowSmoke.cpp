// Deterministic D3D11 WARP regression test. Readback is test-only.
#include "GpuOpticalFlow.h"
#include <array>
#include <dxgi1_4.h>
#include <chrono>
#include <cstdint>
#include <string_view>
#include <algorithm>
#include <cmath>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <vector>
using Microsoft::WRL::ComPtr;
namespace {
using Pixel=std::array<float,4>;
constexpr UINT W=145,H=97;
void Require(bool condition,const char* message) { if(!condition) throw std::runtime_error(message); }
void Check(HRESULT hr,const char* message) { Require(SUCCEEDED(hr),message); }
Pixel Pattern(int x,int y) {
    unsigned hash=static_cast<unsigned>(x+101)*747796405u ^ static_cast<unsigned>(y+101)*2891336453u;
    hash=(hash^(hash>>16))*2246822519u; hash^=hash>>13;
    float value=static_cast<float>(hash&255u)/255;
    return {value,value,value,1};
}
ComPtr<ID3D11ShaderResourceView> Input(ID3D11Device* d,int offset,bool flat=false,float flatValue=.3f) {
    std::vector<Pixel> data(W*H);
    for(UINT y=0;y<H;y++) for(UINT x=0;x<W;x++)
        data[y*W+x]=flat ? Pixel{flatValue,flatValue,flatValue,1} : Pattern(static_cast<int>(x)-offset,static_cast<int>(y));
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width=W; desc.Height=H; desc.MipLevels=desc.ArraySize=1;
    desc.Format=DXGI_FORMAT_R32G32B32A32_FLOAT; desc.SampleDesc.Count=1;
    desc.Usage=D3D11_USAGE_IMMUTABLE; desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA init{data.data(),W*sizeof(Pixel),0};
    ComPtr<ID3D11Texture2D> texture;
    Check(d->CreateTexture2D(&desc,&init,&texture),"create fixture texture");
    ComPtr<ID3D11ShaderResourceView> view;
    Check(d->CreateShaderResourceView(texture.Get(),nullptr,&view),"create fixture view");
    return view;
}
Pixel Read(ID3D11Device* d,ID3D11DeviceContext* c,ID3D11ShaderResourceView* view,UINT x,UINT y) {
    Require(view!=nullptr,"missing result view");
    ComPtr<ID3D11Resource> resource;
    view->GetResource(&resource);
    ComPtr<ID3D11Texture2D> texture, staging;
    Check(resource.As(&texture),"get result texture");
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    Require(x<desc.Width && y<desc.Height,"invalid readback coordinate");
    desc.Usage=D3D11_USAGE_STAGING; desc.BindFlags=0; desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    Check(d->CreateTexture2D(&desc,nullptr,&staging),"create staging");
    c->CopyResource(staging.Get(),texture.Get());
    D3D11_MAPPED_SUBRESOURCE mapped{};
    Check(c->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped),"map result");
    Pixel p{};
    std::memcpy(p.data(),static_cast<const char*>(mapped.pData)+y*mapped.RowPitch+x*sizeof(Pixel),sizeof(Pixel));
    c->Unmap(staging.Get(),0);
    return p;
}
double Linear(double v,int profile) {
    if(profile==1) {
        double p=std::pow(v,32.0/2523.0);
        return std::pow(std::max(p-3424.0/4096.0,0.0)/(2413.0/128.0-2392.0/128.0*p),16384.0/2610.0);
    }
    return v<=.5?v*v/3:(std::exp((v-.55991073)/.17883277)+.28466892)/12;
}
double Signal(double v,int profile) {
    if(profile==1) {
        double p=std::pow(v,2610.0/16384.0);
        return std::pow((3424.0/4096.0+2413.0/128.0*p)/(1+2392.0/128.0*p),2523.0/32.0);
    }
    return v<=1.0/12?std::sqrt(3*v):.17883277*std::log(12*v-.28466892)+.55991073;
}
void Near(Pixel actual,Pixel expected,float tolerance,const char* message) {
    for(unsigned i=0;i<4;i++) Require(std::isfinite(actual[i]) && std::abs(actual[i]-expected[i])<=tolerance,message);
}
}
namespace {
ComPtr<ID3D11ShaderResourceView> BenchmarkInput(ID3D11Device* d,UINT w,UINT h,int offset) {
    std::vector<uint32_t> pixels(static_cast<size_t>(w)*h);
    for(UINT y=0;y<h;y++)for(UINT x=0;x<w;x++) {
        uint32_t v=static_cast<uint32_t>(Pattern(static_cast<int>(x)-offset,y)[0]*255+.5f);
        pixels[static_cast<size_t>(y)*w+x]=0xff000000u|v*0x010101u;
    }
    D3D11_TEXTURE2D_DESC desc{};desc.Width=w;desc.Height=h;desc.MipLevels=desc.ArraySize=1;
    desc.Format=DXGI_FORMAT_R8G8B8A8_UNORM;desc.SampleDesc.Count=1;
    desc.Usage=D3D11_USAGE_IMMUTABLE;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA init{pixels.data(),w*4,0};
    ComPtr<ID3D11Texture2D> texture;ComPtr<ID3D11ShaderResourceView> view;
    Check(d->CreateTexture2D(&desc,&init,&texture),"benchmark fixture");
    Check(d->CreateShaderResourceView(texture.Get(),nullptr,&view),"benchmark view");
    return view;
}
void Benchmark() {
    ComPtr<ID3D11Device> d;ComPtr<ID3D11DeviceContext> c;D3D_FEATURE_LEVEL feature=D3D_FEATURE_LEVEL_11_0;
    Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE,nullptr,0,&feature,1,
        D3D11_SDK_VERSION,&d,nullptr,&c),"hardware benchmark device");
    ComPtr<IDXGIDevice> dxgi;ComPtr<IDXGIAdapter> adapter;ComPtr<IDXGIAdapter3> budget;
    Check(d.As(&dxgi),"DXGI device");Check(dxgi->GetAdapter(&adapter),"benchmark adapter");
    DXGI_ADAPTER_DESC desc{};Check(adapter->GetDesc(&desc),"adapter desc");
    adapter.As(&budget);
    std::cout<<"Optical flow hardware vendor="<<desc.VendorId<<" device="<<desc.DeviceId<<"\n";
    for(UINT w:{1920u,3840u}) {
        UINT h=w*9/16;
        DXGI_QUERY_VIDEO_MEMORY_INFO before{},after{};
        if(budget)budget->QueryVideoMemoryInfo(0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&before);
        const auto required=GpuOpticalFlow::RequiredBytes(w,h)+8ull*w*h+GpuOpticalFlow::ExposureBytes(w,h);
        Require(!before.Budget || before.CurrentUsage+required<before.Budget*.9,"benchmark GPU memory budget");
        auto a=BenchmarkInput(d.Get(),w,h,0),b=BenchmarkInput(d.Get(),w,h,8);
        GpuOpticalFlow flow(d.Get(),w,h);
        ComPtr<ID3D11Query> fence;D3D11_QUERY_DESC q{D3D11_QUERY_EVENT,0};
        Check(d->CreateQuery(&q,&fence),"benchmark fence");
        auto measure=[&](auto work) {
            auto start=std::chrono::steady_clock::now();work();
            c->End(fence.Get());c->Flush();
            for(;;) {
                HRESULT hr=c->GetData(fence.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH);
                if(hr==S_OK)break;
                Require(hr==S_FALSE && std::chrono::steady_clock::now()-start<std::chrono::seconds(15),"benchmark timeout");
                Sleep(1);
            }
            return std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count();
        };
        measure([&]{flow.Estimate(c.Get(),a.Get(),b.Get());flow.Synthesize(c.Get(),.5f);});
        std::vector<double> estimation,synthesis,exposure;
        for(int i=0;i<5;i++) {
            estimation.push_back(measure([&]{flow.Estimate(c.Get(),a.Get(),b.Get());}));
            synthesis.push_back(measure([&]{flow.Synthesize(c.Get(),.5f);}));
            exposure.push_back(measure([&]{flow.BeginExposure(c.Get());
                for(int j=0;j<9;j++){flow.Synthesize(c.Get(),j/8.f);flow.AccumulateExposure(c.Get(),flow.Output(),false,false);}
                flow.FinishExposure(c.Get());}));
        }
        auto stats=[](std::vector<double> v) {std::sort(v.begin(),v.end());return std::array<double,2>{v[v.size()/2],v.back()};};
        auto e=stats(estimation),s=stats(synthesis),x=stats(exposure);
        if(budget)budget->QueryVideoMemoryInfo(0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&after);
        std::cout<<w<<"x"<<h<<" estimate_median_ms="<<e[0]<<" estimate_max_ms="<<e[1]
            <<" synth_median_ms="<<s[0]<<" synth_max_ms="<<s[1]
            <<" exposure_median_ms="<<x[0]<<" exposure_max_ms="<<x[1]
            <<" planned_bytes="<<required<<" local_usage_before="<<before.CurrentUsage
            <<" local_usage_after="<<after.CurrentUsage<<" local_budget="<<after.Budget<<"\n";
    }
    std::cout<<"PASS optical flow hardware benchmark completed (timings are measurements, not throughput qualification)\n";
}
}
int main(int argc,char** argv) {
    try {
        if(argc==2 && std::string_view(argv[1])=="--benchmark") {Benchmark();return 0;}
        Require(argc==1,"usage: OpticalFlowSmoke [--benchmark]");
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        D3D_FEATURE_LEVEL feature=D3D_FEATURE_LEVEL_11_0;
        Check(D3D11CreateDevice(nullptr,D3D_DRIVER_TYPE_WARP,nullptr,0,&feature,1,
            D3D11_SDK_VERSION,&device,nullptr,&context),"create WARP device");
        auto a=Input(device.Get(),0), b=Input(device.Get(),4);
        GpuOpticalFlow flow(device.Get(),W,H);
        Require(!flow.Output() && !flow.Forward(),"uninitialized view published");
        bool rejected=false;
        try { flow.Synthesize(context.Get(),.5f); } catch(const std::invalid_argument&) { rejected=true; }
        Require(rejected,"synthesis before estimation accepted");
        flow.Estimate(context.Get(),a.Get(),b.Get());
        auto f=Read(device.Get(),context.Get(),flow.Forward(),3,3);
        auto g=Read(device.Get(),context.Get(),flow.Backward(),3,3);
        Require(std::abs(f[0]-4)<.01f && std::abs(f[1])<.01f && f[2]<.001f && f[3]>.5f,"forward flow");
        Require(std::abs(g[0]+4)<.01f && std::abs(g[1])<.01f && g[2]<.001f && g[3]>.5f,"backward flow");
        flow.Synthesize(context.Get(),0);
        Near(Read(device.Get(),context.Get(),flow.Output(),W-1,H-1),Pattern(W-1,H-1),.0001f,"first endpoint / odd raster");
        flow.Synthesize(context.Get(),1);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pattern(28,24),.0001f,"second endpoint");
        flow.Synthesize(context.Get(),.5f);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pattern(30,24),.001f,"motion-compensated midpoint");
        flow.Synthesize(context.Get(),.5f,1);
        Pixel average{};
        for(int x=28;x<=32;x++) { auto p=Pattern(x,24); for(unsigned i=0;i<4;i++) average[i]+=p[i]/5; }
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),average,.001f,"five-sample shutter");
        flow.Synthesize(context.Get(),.5f,1,true);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pattern(28,24),.0001f,"cut does not blend");
        // The same translated signal is reconstructed in linear HDR light,
        // then re-encoded to the original transfer for downstream composition.
        for(UINT profile: {1u,2u}) {
            GpuOpticalFlow hdr(device.Get(),W,H,profile);
            hdr.Estimate(context.Get(),a.Get(),b.Get());
            hdr.Synthesize(context.Get(),0);
            Near(Read(device.Get(),context.Get(),hdr.Output(),32,24),Pattern(32,24),.0001f,"HDR first endpoint");
            hdr.Synthesize(context.Get(),.5f,1);
            double total=0;
            for(int x=28;x<=32;x++)total+=Linear(Pattern(x,24)[0],profile)/5;
            float expected=static_cast<float>(Signal(total,profile));
            Near(Read(device.Get(),context.Get(),hdr.Output(),32,24),Pixel{expected,expected,expected,1},
                .002f,"HDR linear-light shutter oracle");
        }
        auto wide=Input(device.Get(),40);
        flow.Estimate(context.Get(),a.Get(),wide.Get());
        auto wideVector=Read(device.Get(),context.Get(),flow.Forward(),6,5);
        Require(std::abs(wideVector[0]-40)<.01f && std::abs(wideVector[1])<.01f &&
            wideVector[3]>.5f,"pyramid wide displacement");
        auto c=Input(device.Get(),8);
        flow.BeginExposure(context.Get());
        flow.Estimate(context.Get(),a.Get(),b.Get());
        flow.Synthesize(context.Get(),0);
        flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.Synthesize(context.Get(),1);
        flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.Estimate(context.Get(),b.Get(),c.Get());
        flow.Synthesize(context.Get(),1);
        flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.FinishExposure(context.Get());
        float expected=(Pattern(48,40)[0]+Pattern(44,40)[0]+Pattern(40,40)[0])/3;
        Near(Read(device.Get(),context.Get(),flow.Output(),48,40),Pixel{expected,expected,expected,1},.0001f,"multi-pair exposure");
        auto flat=Input(device.Get(),0,true);
        flow.Estimate(context.Get(),flat.Get(),flat.Get());
        Require(!flow.Output(),"old output published after new pair");
        auto v=Read(device.Get(),context.Get(),flow.Forward(),3,3);
        Require(v[0]==0 && v[1]==0 && v[3]==0,"flat region invents motion");
        flow.Synthesize(context.Get(),.5f,.5f);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{.3f,.3f,.3f,1},.0001f,"static flat region");
        auto black=Input(device.Get(),0,true,0), white=Input(device.Get(),0,true,1);
        flow.Estimate(context.Get(),black.Get(),white.Get());
        flow.Synthesize(context.Get(),.25f,1);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{0,0,0,1},.0001f,"automatic cut first");
        flow.Synthesize(context.Get(),.75f,1);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{1,1,1,1},.0001f,"automatic cut second");
        flow.BeginExposure(context.Get());
        flow.Synthesize(context.Get(),0);flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.Synthesize(context.Get(),1);flow.AccumulateExposure(context.Get(),flow.Output(),true,false);
        flow.FinishExposure(context.Get());
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{1,1,1,1},.0001f,"exposure resets across cut");
        // Pending cut must be applied before replacing the pair classifier.
        flow.BeginExposure(context.Get());
        flow.Synthesize(context.Get(),0);flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.ResetExposureOnCut(context.Get());
        flow.Estimate(context.Get(),white.Get(),white.Get());
        flow.Synthesize(context.Get(),1);flow.AccumulateExposure(context.Get(),flow.Output(),false,false);
        flow.FinishExposure(context.Get());
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{1,1,1,1},.0001f,"pending cut across pairs");
        flow.SaveEndpoint(context.Get(),black.Get());
        flow.MixEndpoints(context.Get(),white.Get(),.25f);
        Near(Read(device.Get(),context.Get(),flow.Output(),32,24),Pixel{.25f,.25f,.25f,1},.0001f,"animated endpoint blend");
        rejected=false;
        try { flow.Synthesize(context.Get(),-1); } catch(const std::invalid_argument&) { rejected=true; }
        Require(rejected && !flow.Output(),"invalid synthesis published old output");
        std::cout<<"PASS optical flow WARP translation, endpoints, shutter, cut, flat and invalidation\n";
        return 0;
    } catch(const std::exception& e) {
        std::cerr<<"FAIL optical flow: "<<e.what()<<'\n';
        return 1;
    }
}
