#pragma once
// Direct2D vector artwork rasterized into textures on the compositor's D3D11
// device. A private PNG chunk carries only verified bounded path primitives;
// the same PNG remains the CPU/software reference. No native font lookup,
// external paths, scripts or CPU pixel upload on this optional raster path.
#include <d2d1_1.h>
#include <d2d1effects.h>
#include <d2d1_1helper.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <filesystem>
#include <fstream>
#include <vector>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <algorithm>
#include <string>
#include <cwchar>
#include <stdexcept>

namespace cvgraphics {
using Microsoft::WRL::ComPtr;
constexpr uint32_t MaxBytes=2*1024*1024, MaxVerbs=65536, MaxDraws=256;
inline bool TrustedArtworkPath(const wchar_t* path) {
    // Restrict optional recipe execution to the generated cache namespace.
    // File bytes remain untrusted and are independently pixel-qualified.
    wchar_t local[32768]{},full[32768]{};
    const DWORD n=GetEnvironmentVariableW(L"LOCALAPPDATA",local,32768);
    const DWORD m=GetFullPathNameW(path,32768,full,nullptr);
    if(!n || n>=32768 || !m || m>=32768)return false;
    const std::wstring prefix=std::wstring(local)+L"\\CrypticVideo\\GraphicCache\\";
    std::wstring actual(full);
    if(actual.size()!=prefix.size()+68 ||
        _wcsnicmp(actual.c_str(),prefix.c_str(),prefix.size())!=0 ||
        _wcsicmp(actual.c_str()+actual.size()-4,L".png")!=0)return false;
    for(size_t i=prefix.size();i<actual.size()-4;++i)
        if(!((actual[i]>=L'0'&&actual[i]<=L'9')||(actual[i]>=L'a'&&actual[i]<=L'f')))return false;
    return true;
}

inline bool MatchesReference(ID3D11Device* device,ID3D11DeviceContext* context,
    ID3D11Texture2D* texture,const uint8_t* reference,UINT stride,UINT width,UINT height) {
    D3D11_TEXTURE2D_DESC td{};texture->GetDesc(&td);
    if(td.Width!=width || td.Height!=height || td.Format!=DXGI_FORMAT_B8G8R8A8_UNORM)return false;
    td.Usage=D3D11_USAGE_STAGING;td.BindFlags=0;td.CPUAccessFlags=D3D11_CPU_ACCESS_READ;td.MiscFlags=0;
    ComPtr<ID3D11Texture2D> staging;
    if(FAILED(device->CreateTexture2D(&td,nullptr,&staging)))return false;
    context->CopyResource(staging.Get(),texture);
    context->Flush();
    D3D11_MAPPED_SUBRESOURCE map{};
    const auto deadline=GetTickCount64()+2000;
    for(;;) {
        const HRESULT hr=context->Map(staging.Get(),0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&map);
        if(SUCCEEDED(hr))break;
        if(hr!=DXGI_ERROR_WAS_STILL_DRAWING || GetTickCount64()>=deadline)return false;
        Sleep(1);
    }
    uint64_t error=0,high=0,covered=0;
    for(UINT y=0;y<height;++y) {
        auto* actual=static_cast<const uint8_t*>(map.pData)+size_t(y)*map.RowPitch;
        auto* expected=reference+size_t(y)*stride;
        for(UINT x=0;x<width;++x,actual+=4,expected+=4) {
            if(!actual[3] && !expected[3])continue;
            ++covered;
            int worst=std::abs(int(actual[3])-int(expected[3]));
            for(int c=0;c<3;++c)worst=std::max(worst,std::abs(
                (int(actual[c])*actual[3]+127)/255-(int(expected[c])*expected[3]+127)/255));
            error+=worst;if(worst>12)++high;
        }
    }
    context->Unmap(staging.Get(),0);
    // Sparse artwork must not pass by diluting error over transparent pixels.
    return error<=covered*2 && high*1000<=covered*5;
}

inline bool Required() noexcept {
    wchar_t value[3]{};
    return GetEnvironmentVariableW(L"CRYPTICVIDEO_REQUIRE_NATIVE_VECTOR_RASTER",value,3)==1 && value[0]==L'1';
}
inline bool Enabled() noexcept {
    wchar_t value[3]{};
    return GetEnvironmentVariableW(L"CRYPTICVIDEO_EXPERIMENTAL_NATIVE_VECTOR_RASTER",value,3)==1 && value[0]==L'1';
}
inline void Require(bool ok,const char* message) { if(!ok)throw std::runtime_error(message); }
inline void Hr(HRESULT hr,const char* message) { Require(SUCCEEDED(hr),message); }
inline uint32_t Be(const unsigned char* b) {
    return (uint32_t(b[0])<<24)|(uint32_t(b[1])<<16)|(uint32_t(b[2])<<8)|uint32_t(b[3]);
}
inline uint32_t Crc(const std::vector<uint8_t>& data) {
    uint32_t crc=0xffffffffu;
    auto step=[&](uint8_t b) {
        crc^=b; for(int i=0;i<8;++i)crc=(crc>>1)^((crc&1)?0xedb88320u:0u);
    };
    for(auto b:std::string("cvGr"))step(static_cast<uint8_t>(b));
    for(auto b:data)step(b);
    return ~crc;
}
inline std::vector<uint8_t> ReadRecipe(const wchar_t* path) {
    std::ifstream file(std::filesystem::path(path),std::ios::binary);
    unsigned char header[41]{};
    if(!file.read(reinterpret_cast<char*>(header),sizeof(header)))return {};
    const unsigned char sig[]{137,80,78,71,13,10,26,10};
    if(std::memcmp(header,sig,8)||Be(header+8)!=13||std::memcmp(header+12,"IHDR",4)||
        std::memcmp(header+37,"cvGr",4))return {};
    const auto size=Be(header+33);
    if(size<16||size>MaxBytes)return {};
    std::vector<uint8_t> data(size);
    unsigned char crc[4]{};
    if(!file.read(reinterpret_cast<char*>(data.data()),size)||
        !file.read(reinterpret_cast<char*>(crc),4)||Be(crc)!=Crc(data))return {};
    // Recipe canvas must be the original PNG canvas.
    uint32_t width{},height{};
    std::memcpy(&width,data.data()+4,4); std::memcpy(&height,data.data()+8,4);
    if(width!=Be(header+16)||height!=Be(header+20))return {};
    return data;
}
class Reader {
    const std::vector<uint8_t>& bytes; size_t at{};
public:
    explicit Reader(const std::vector<uint8_t>& value):bytes(value){}
    template<class T>T Read() {
        Require(sizeof(T)<=bytes.size()-at,"Truncated vector recipe.");
        T result{}; std::memcpy(&result,bytes.data()+at,sizeof(T)); at+=sizeof(T); return result;
    }
    float Coord() {
        const auto f=Read<float>(); Require(std::isfinite(f)&&std::abs(f)<=100000,"Invalid vector coordinate."); return f;
    }
    D2D1_POINT_2F Point() { const auto x=Coord(); const auto y=Coord(); return D2D1::Point2F(x,y); }
    bool Done() const { return at==bytes.size(); }
};
struct Draw {
    ComPtr<ID2D1PathGeometry> geometry;
    D2D1_COLOR_F colour{};
    float blur{};
};
inline ComPtr<ID3D11Texture2D> Texture(ID3D11Device* device,UINT w,UINT h) {
    D3D11_TEXTURE2D_DESC td{};
    td.Width=w;td.Height=h;td.MipLevels=td.ArraySize=1;
    td.Format=DXGI_FORMAT_B8G8R8A8_UNORM;td.SampleDesc.Count=1;
    td.Usage=D3D11_USAGE_DEFAULT;td.BindFlags=D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> result;
    Hr(device->CreateTexture2D(&td,nullptr,&result),"Allocate vector texture."); return result;
}
inline ComPtr<ID2D1Bitmap1> Bitmap(ID2D1DeviceContext* dc,ID3D11Texture2D* texture) {
    ComPtr<IDXGISurface> surface;
    Hr(texture->QueryInterface(IID_PPV_ARGS(&surface)),"Vector DXGI surface.");
    auto props=D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM,D2D1_ALPHA_MODE_PREMULTIPLIED),96,96);
    ComPtr<ID2D1Bitmap1> bitmap;
    Hr(dc->CreateBitmapFromDxgiSurface(surface.Get(),&props,&bitmap),"Vector GPU bitmap."); return bitmap;
}
inline void StraightAlpha(ID3D11Device* device,ID3D11DeviceContext* immediate,
    ID3D11Texture2D* premul, ID3D11Texture2D* output,UINT w,UINT h) {
    static const char shader[]=R"HLSL(
        Texture2D<float4> artwork : register(t0);
        float4 VS(uint id:SV_VertexID):SV_Position {
            float2 p=float2((id<<1)&2,id&2);
            return float4(p*float2(2,-2)+float2(-1,1),0,1);
        }
        float4 PS(float4 p:SV_Position):SV_Target {
            float4 c=artwork.Load(int3(int2(p.xy),0));
            return c.a>0 ? float4(saturate(c.rgb/c.a),c.a) : 0;
        }
    )HLSL";
    ComPtr<ID3DBlob> vsCode,psCode,errors;
    Hr(D3DCompile(shader,sizeof(shader)-1,"MotionVectorAlpha",nullptr,nullptr,"VS","vs_5_0",
        D3DCOMPILE_ENABLE_STRICTNESS,0,&vsCode,&errors),"Compile vector vertex shader.");
    errors.Reset();
    Hr(D3DCompile(shader,sizeof(shader)-1,"MotionVectorAlpha",nullptr,nullptr,"PS","ps_5_0",
        D3DCOMPILE_ENABLE_STRICTNESS,0,&psCode,&errors),"Compile vector alpha shader.");
    ComPtr<ID3D11VertexShader> vs;ComPtr<ID3D11PixelShader> ps;
    Hr(device->CreateVertexShader(vsCode->GetBufferPointer(),vsCode->GetBufferSize(),nullptr,&vs),"Vector vertex shader.");
    Hr(device->CreatePixelShader(psCode->GetBufferPointer(),psCode->GetBufferSize(),nullptr,&ps),"Vector pixel shader.");
    ComPtr<ID3D11ShaderResourceView> input;ComPtr<ID3D11RenderTargetView> target;
    Hr(device->CreateShaderResourceView(premul,nullptr,&input),"Vector alpha input view.");
    Hr(device->CreateRenderTargetView(output,nullptr,&target),"Vector alpha output view.");
    ComPtr<ID3D11DeviceContext> deferred;
    Hr(device->CreateDeferredContext(0,&deferred),"Vector alpha deferred context.");
    D3D11_VIEWPORT viewport{0,0,static_cast<float>(w),static_cast<float>(h),0,1};
    auto* rtv=target.Get(); auto* srv=input.Get();
    deferred->RSSetViewports(1,&viewport);
    deferred->OMSetRenderTargets(1,&rtv,nullptr);
    deferred->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    deferred->VSSetShader(vs.Get(),nullptr,0);deferred->PSSetShader(ps.Get(),nullptr,0);
    deferred->PSSetShaderResources(0,1,&srv);deferred->Draw(3,0);
    ComPtr<ID3D11CommandList> commands;
    Hr(deferred->FinishCommandList(FALSE,&commands),"Finish vector alpha pass.");
    immediate->ExecuteCommandList(commands.Get(),TRUE);
}
inline ComPtr<ID3D11Texture2D> Render(ID3D11Device* device,ID3D11DeviceContext* immediate,
    const std::vector<uint8_t>& bytes,UINT w,UINT h) {
    Reader reader(bytes);
    Require(reader.Read<uint32_t>()==0x31475643u,"Unsupported vector recipe.");
    auto cw=reader.Read<uint32_t>(),ch=reader.Read<uint32_t>(),count=reader.Read<uint32_t>();
    Require(cw>=2&&cw<=8192&&ch>=2&&ch<=8192&&count>0&&count<=MaxDraws&&
        w>=2&&h>=2&&uint64_t(w)*h<=16777216ull,"Invalid vector raster dimensions.");
    D2D1_FACTORY_OPTIONS options{};
    ComPtr<ID2D1Factory1> factory;
    Hr(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED,__uuidof(ID2D1Factory1),
        &options,reinterpret_cast<void**>(factory.GetAddressOf())),"Create Direct2D vector factory.");
    ComPtr<IDXGIDevice> dxgi;
    Hr(device->QueryInterface(IID_PPV_ARGS(&dxgi)),"Vector D3D device interface.");
    ComPtr<ID2D1Device> d2device;ComPtr<ID2D1DeviceContext> dc;
    Hr(factory->CreateDevice(dxgi.Get(),&d2device),"Create Direct2D GPU device.");
    Hr(d2device->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE,&dc),"Create Direct2D GPU context.");
    std::vector<Draw> draws;draws.reserve(count);uint32_t total=0,blurDraws=0;
    for(uint32_t i=0;i<count;++i) {
        Draw draw;const auto argb=reader.Read<uint32_t>();draw.blur=reader.Read<float>();
        auto fill=reader.Read<uint32_t>(),verbs=reader.Read<uint32_t>();
        Require(std::isfinite(draw.blur)&&draw.blur>=0&&draw.blur<=24&&fill<=1&&verbs>0&&
            verbs<=MaxVerbs-total,"Invalid vector draw.");
        total+=verbs;
        if(draw.blur>0)Require(++blurDraws<=12,"Vector shadow budget exceeded.");
        draw.colour=D2D1::ColorF(argb&0x00ffffffu,float(argb>>24)/255.f);
        Hr(factory->CreatePathGeometry(&draw.geometry),"Create vector geometry.");
        ComPtr<ID2D1GeometrySink> sink;
        Hr(draw.geometry->Open(&sink),"Open vector geometry.");
        sink->SetFillMode(fill?D2D1_FILL_MODE_ALTERNATE:D2D1_FILL_MODE_WINDING);
        bool open=false;
        for(uint32_t j=0;j<verbs;++j) {
            const auto verb=reader.Read<uint8_t>();
            if(verb==0) {
                if(open)sink->EndFigure(D2D1_FIGURE_END_OPEN);
                sink->BeginFigure(reader.Point(),D2D1_FIGURE_BEGIN_FILLED);open=true;
            } else {
                Require(open,"Vector path segment has no contour.");
                switch(verb) {
                    case 1:sink->AddLine(reader.Point());break;
                    case 2:{D2D1_QUADRATIC_BEZIER_SEGMENT q{reader.Point(),reader.Point()};sink->AddQuadraticBezier(q);break;}
                    case 3:{D2D1_BEZIER_SEGMENT c{reader.Point(),reader.Point(),reader.Point()};sink->AddBezier(c);break;}
                    case 4:sink->EndFigure(D2D1_FIGURE_END_CLOSED);open=false;break;
                    default:throw std::runtime_error("Unsupported vector path verb.");
                }
            }
        }
        if(open)sink->EndFigure(D2D1_FIGURE_END_OPEN);
        Hr(sink->Close(),"Finish vector geometry.");draws.push_back(std::move(draw));
    }
    Require(reader.Done(),"Trailing vector recipe data.");
    auto premul=Texture(device,w,h),output=Texture(device,w,h);
    auto main=Bitmap(dc.Get(),premul.Get());
    const auto sx=float(w)/float(cw),sy=float(h)/float(ch);
    const auto transform=D2D1::Matrix3x2F::Scale(sx,sy);
    dc->SetAntialiasMode(D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
    dc->SetTarget(main.Get());dc->BeginDraw();dc->Clear(D2D1::ColorF(0u,0.f));
    Hr(dc->EndDraw(),"Clear vector target.");
    ComPtr<ID3D11Texture2D> shadowTexture;ComPtr<ID2D1Bitmap1> shadow;
    for(const auto& draw:draws) {
        ComPtr<ID2D1SolidColorBrush> brush;
        Hr(dc->CreateSolidColorBrush(draw.colour,&brush),"Create vector brush.");
        if(draw.blur>0) {
            if(!shadow) {shadowTexture=Texture(device,w,h);shadow=Bitmap(dc.Get(),shadowTexture.Get());}
            dc->SetTarget(shadow.Get());dc->SetTransform(transform);
            dc->BeginDraw();dc->Clear(D2D1::ColorF(0u,0.f));
            dc->FillGeometry(draw.geometry.Get(),brush.Get());
            Hr(dc->EndDraw(),"Draw vector shadow.");
            dc->SetTarget(main.Get());dc->SetTransform(D2D1::Matrix3x2F::Identity());
            ComPtr<ID2D1Effect> effect;
            Hr(dc->CreateEffect(CLSID_D2D1GaussianBlur,&effect),"Create GPU shadow blur.");
            effect->SetInput(0,shadow.Get());
            Hr(effect->SetValue(D2D1_GAUSSIANBLUR_PROP_STANDARD_DEVIATION,
                draw.blur*std::sqrt(sx*sy)),"Set GPU shadow blur.");
            const D2D1_POINT_2F origin{0,0};
            const D2D1_RECT_F rect{0,0,float(w),float(h)};
            dc->BeginDraw();dc->DrawImage(effect.Get(),&origin,&rect);
            Hr(dc->EndDraw(),"Composite GPU shadow blur.");
        } else {
            dc->SetTarget(main.Get());dc->SetTransform(transform);dc->BeginDraw();
            dc->FillGeometry(draw.geometry.Get(),brush.Get());
            Hr(dc->EndDraw(),"Draw GPU vector artwork.");
        }
    }
    dc->SetTarget(nullptr);
    StraightAlpha(device,immediate,premul.Get(),output.Get(),w,h);
    return output;
}
} // namespace cvgraphics
