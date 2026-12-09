#pragma once
// Included by the D3D11 compositor. All methods run on its serialized worker.
// Compute reads a private GPU snapshot, never an imported shared output.
class GpuScopes {
    static constexpr UINT bins=96, cells=bins*bins, words=1024+5*cells+1;
    ComPtr<ID3D11ComputeShader> shader, hdrShader;
    ComPtr<ID3D11Buffer> counts;
    struct Readback { ComPtr<ID3D11Buffer> staging; ComPtr<ID3D11Query> ready; bool pending{}, current{}; };
    std::array<Readback,3> ring;
    ComPtr<ID3D11UnorderedAccessView> uav;
    bool unavailable=false;
    static constexpr const char* code=R"HLSL(
Texture2D<float4> frame : register(t0);
RWStructuredBuffer<uint> counts : register(u0);
[numthreads(8,8,1)]
void main(uint3 tid:SV_DispatchThreadID) {
    uint w,h; frame.GetDimensions(w,h);
    uint x=tid.x*max(1u,w/240u), y=tid.y*max(1u,h/135u);
    if(x>=w || y>=h) return;
    uint3 rgb=(uint3)round(saturate(frame.Load(int3(x,y,0)).rgb)*255.0);
#ifdef HDR
    float3 p=pow(saturate(frame.Load(int3(x,y,0)).rgb),1.0/(2523.0/32.0));
    float3 linearLight=pow(max(p-3424.0/4096.0,0)/max(2413.0/128.0-2392.0/128.0*p,1e-6),1.0/(2610.0/16384.0));
    float lum=dot(linearLight,float3(.2627,.6780,.0593));
    float q=pow(saturate(lum),2610.0/16384.0);
    uint l=(uint)round(saturate(pow((3424.0/4096.0+2413.0/128.0*q)/(1+2392.0/128.0*q),2523.0/32.0))*255);
    float encodedLuma=dot(float3(rgb),float3(.2627,.6780,.0593));
    float u=(float(rgb.b)-encodedLuma)/1.8814/255.0;
    float v=(float(rgb.r)-encodedLuma)/1.4746/255.0;
#else
    uint l=(uint)round(dot(float3(rgb),float3(.2126,.7152,.0722)));
    float u=(float(rgb.b)-float(l))/1.8556/255.0;
    float v=(float(rgb.r)-float(l))/1.5748/255.0;
#endif
    uint wx=min(95u,x*96u/w);
    uint wy=95u-l*96u/256u;
#ifdef HDR
    float pqLum=saturate(pow((3424.0/4096.0+2413.0/128.0*q)/(1+2392.0/128.0*q),2523.0/32.0));
    wy=95u-min(95u,(uint)(pqLum*96.0));
#endif
    uint vx=(uint)clamp((u+.5)*96.0,0.0,95.0);
    uint vy=(uint)clamp((.5-v)*96.0,0.0,95.0);
    InterlockedAdd(counts[rgb.r],1);
    InterlockedAdd(counts[256+rgb.g],1);
    InterlockedAdd(counts[512+rgb.b],1);
    InterlockedAdd(counts[768+l],1);
    InterlockedAdd(counts[1024+wy*96+wx],1);
    InterlockedAdd(counts[1024+9216+vy*96+vx],1);
    InterlockedAdd(counts[1024+2*9216+(95-rgb.r*96/256)*96+wx],1);
    InterlockedAdd(counts[1024+3*9216+(95-rgb.g*96/256)*96+wx],1);
    InterlockedAdd(counts[1024+4*9216+(95-rgb.b*96/256)*96+wx],1);
    InterlockedAdd(counts[1024+5*9216],1);
}
)HLSL";
    bool Initialize(ID3D11Device* device,bool hdr) noexcept {
        if(unavailable) return false;
        if(shader) {
            if(!hdr || hdrShader) return true;
            ComPtr<ID3DBlob> bc,err;
            const D3D_SHADER_MACRO defines[]={{"HDR","1"},{nullptr,nullptr}};
            if(FAILED(D3DCompile(code,std::strlen(code),nullptr,defines,nullptr,"main","cs_5_0",0,0,&bc,&err)) ||
                FAILED(device->CreateComputeShader(bc->GetBufferPointer(),bc->GetBufferSize(),nullptr,&hdrShader))) {
                Reset(); unavailable=true; return false;
            }
            return true;
        }
        ComPtr<ID3DBlob> bytecode, errors;
        D3D11_BUFFER_DESC d{};
        d.ByteWidth=words*sizeof(UINT);
        d.Usage=D3D11_USAGE_DEFAULT;
        d.BindFlags=D3D11_BIND_UNORDERED_ACCESS;
        d.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
        d.StructureByteStride=sizeof(UINT);
        D3D11_UNORDERED_ACCESS_VIEW_DESC view{};
        view.Format=DXGI_FORMAT_UNKNOWN;
        view.ViewDimension=D3D11_UAV_DIMENSION_BUFFER;
        view.Buffer.NumElements=words;
        if(FAILED(D3DCompile(code,std::strlen(code),nullptr,nullptr,nullptr,
            "main","cs_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&bytecode,&errors)) ||
            FAILED(device->CreateBuffer(&d,nullptr,&counts)) ||
            FAILED(device->CreateUnorderedAccessView(counts.Get(),&view,&uav))) {
            Reset(); unavailable=true; return false;
        }
        d.Usage=D3D11_USAGE_STAGING;
        d.BindFlags=0; d.MiscFlags=0; d.StructureByteStride=0;
        d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        D3D11_QUERY_DESC query{}; query.Query=D3D11_QUERY_EVENT;
        for(auto& slot:ring) {
            if(FAILED(device->CreateBuffer(&d,nullptr,&slot.staging)) ||
               FAILED(device->CreateQuery(&query,&slot.ready))) {
                Reset(); unavailable=true; return false;
            }
        }
        if(FAILED(device->CreateComputeShader(bytecode->GetBufferPointer(),
                bytecode->GetBufferSize(),nullptr,&shader))) {
            Reset(); unavailable=true; return false;
        }
        return !hdr || Initialize(device,true);
    }
public:
    void Reset() noexcept {
        shader.Reset(); hdrShader.Reset(); counts.Reset(); uav.Reset();
        for(auto& slot:ring) slot=Readback{};
    }
    // Superseded frames cannot relabel a delayed scope result as current.
    void Invalidate() noexcept { for(auto& slot:ring) slot.current=false; }
    void Submit(ID3D11Device* device,ID3D11DeviceContext* context,
        ID3D11ShaderResourceView* input,UINT width,UINT height,bool hdr=false) noexcept {
        if(!Initialize(device,hdr)) return;
        Readback* free=nullptr;
        for(auto& slot:ring) {
            if(slot.pending && !slot.current && context->GetData(slot.ready.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH)==S_OK)
                slot.pending=false;
            if(!free && !slot.pending) free=&slot;
        }
        if(!free) return;
        const UINT zeros[4]{};
        context->ClearUnorderedAccessViewUint(uav.Get(),zeros);
        context->CSSetShader(hdr?hdrShader.Get():shader.Get(),nullptr,0);
        context->CSSetShaderResources(0,1,&input);
        context->CSSetUnorderedAccessViews(0,1,uav.GetAddressOf(),nullptr);
        const UINT sx=std::max(1u,width/240), sy=std::max(1u,height/135);
        context->Dispatch(((width+sx-1)/sx+7)/8,((height+sy-1)/sy+7)/8,1);
        ID3D11ShaderResourceView* noInput=nullptr;
        ID3D11UnorderedAccessView* noOutput=nullptr;
        context->CSSetShaderResources(0,1,&noInput);
        context->CSSetUnorderedAccessViews(0,1,&noOutput,nullptr);
        context->CSSetShader(nullptr,nullptr,0);
        context->CopyResource(free->staging.Get(),counts.Get());
        context->End(free->ready.Get());
        free->pending=true; free->current=true;
    }
    // Called only after the existing compositor fence; never introduces a
    // second wait or flush. If the result cannot be mapped, skip the sample.
    bool Read(ID3D11DeviceContext* context,UINT* output,int capacity) noexcept {
        if(!output || capacity!=static_cast<int>(words)) return false;
        for(auto& slot:ring) {
            if(!slot.pending || !slot.current ||
               context->GetData(slot.ready.Get(),nullptr,0,D3D11_ASYNC_GETDATA_DONOTFLUSH)!=S_OK) continue;
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if(context->Map(slot.staging.Get(),0,D3D11_MAP_READ,D3D11_MAP_FLAG_DO_NOT_WAIT,&mapped)!=S_OK)
                return false;
            std::memcpy(output,mapped.pData,words*sizeof(UINT));
            context->Unmap(slot.staging.Get(),0);
            slot.pending=false; slot.current=false;
            return true;
        }
        return false;
    }
};
