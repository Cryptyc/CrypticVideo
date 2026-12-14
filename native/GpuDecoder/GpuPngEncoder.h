#pragma once
// Lossless RGBA PNG encoder. Pixel filtering and fixed-Huffman DEFLATE
// happen on the GPU, one independent byte-aligned block per scanline.
// Only encoded block bytes and Adler summaries cross to host memory.
// PNG framing/CRC and the container mux are ordinary host I/O.
class GpuPngEncoder {
    UINT width{},height{},stride{};
    ComPtr<ID3D11ComputeShader> shader;
    ComPtr<ID3D11Buffer> blocks,staging,constants;
    ComPtr<ID3D11UnorderedAccessView> uav;
    static constexpr const char* code=R"HLSL(
Texture2D<float4> inputFrame : register(t0);
RWStructuredBuffer<uint> outputWords : register(u0);
cbuffer Params : register(b0) { uint width; uint height; uint stride; uint unused; };
struct Bits { uint base; uint words; uint pending; uint count; uint total; };
void put(inout Bits s,uint v,uint n) {
    s.pending |= v << s.count;
    s.total += n;
    uint sum=s.count+n;
    if(sum>=32) {
        outputWords[s.base+s.words++]=s.pending;
        uint shift=32-s.count;
        s.pending=shift<32 ? v >> shift : 0;
        sum-=32;
    }
    s.count=sum;
}
void symbol(inout Bits s,uint c) {
    uint n, v;
    if(c<144) {n=8;v=c+48;}
    else if(c<256) {n=9;v=c-144+400;}
    else if(c<280) {n=7;v=c-256;}
    else {n=8;v=c-280+192;}
    put(s,reversebits(v)>>(32-n),n);
}
void flushZeros(inout Bits s,inout uint run) {
    if(run==0)return;
    symbol(s,0); --run;
    // Distance-one repeats of zero: fixed length 258 or 3..10.
    [loop] while(run>=258) {symbol(s,285);put(s,0,5);run-=258;}
    [loop] while(run>=3) {
        uint n=min(run,10u);
        symbol(s,257+n-3);put(s,0,5);run-=n;
    }
    [loop] while(run>0) {symbol(s,0);--run;}
}
[numthreads(32,1,1)]
void main(uint3 id:SV_DispatchThreadID) {
    uint row=id.x;
    if(row>=height)return;
    uint base=row*stride;
    Bits s;
    s.base=base+3;s.words=0;s.pending=0;s.count=0;s.total=0;
    uint a=0,b=0,run=0;
    // Non-final fixed-Huffman block. PNG Sub filter (type 1).
    put(s,2,3);symbol(s,1);a=1;b=1;
    uint4 prev=uint4(0,0,0,0);
    [loop] for(uint x=0;x<width;++x) {
        uint4 rgba=(uint4)round(saturate(inputFrame.Load(int3(x,row,0)))*255.0);
        uint4 delta=(rgba-prev)&255;prev=rgba;
        [unroll] for(uint c=0;c<4;++c) {
            uint v=delta[c];
            a=(a+v)%65521;b=(b+a)%65521;
            if(v==0)++run;
            else {flushZeros(s,run);symbol(s,v);}
        }
    }
    flushZeros(s,run);
    symbol(s,256);
    // Non-final empty stored block aligns the next row to a byte boundary.
    put(s,0,3);
    uint pad=(8-(s.total&7))&7;
    if(pad)put(s,0,pad);
    put(s,0,16);put(s,65535,16);
    if(s.count)outputWords[s.base+s.words]=s.pending;
    outputWords[base]=s.total/8;outputWords[base+1]=a;outputWords[base+2]=b;
}
)HLSL";
    static void Be(std::vector<uint8_t>& out,uint32_t v) {
        out.push_back(uint8_t(v>>24));out.push_back(uint8_t(v>>16));
        out.push_back(uint8_t(v>>8));out.push_back(uint8_t(v));
    }
    static uint32_t Crc(const uint8_t* p,size_t n) {
        static const auto table=[] {
            std::array<uint32_t,256> t{};
            for(uint32_t i=0;i<256;++i) {
                uint32_t c=i;
                for(int j=0;j<8;++j)c=(c>>1)^((c&1)?0xedb88320u:0u);
                t[i]=c;
            }
            return t;
        }();
        uint32_t c=0xffffffffu;
        for(size_t i=0;i<n;++i)c=table[(c^p[i])&255]^(c>>8);
        return c^0xffffffffu;
    }
    static void Chunk(std::vector<uint8_t>& out,const char* name,const std::vector<uint8_t>& bytes) {
        Be(out,static_cast<uint32_t>(bytes.size()));
        const size_t start=out.size();
        out.insert(out.end(),name,name+4);
        out.insert(out.end(),bytes.begin(),bytes.end());
        Be(out,Crc(out.data()+start,out.size()-start));
    }
public:
    static UINT RowStride(UINT w) {return 3+((9*(4*w+1)+80+31)/32);}
    static uint64_t Bytes(UINT w,UINT h) {return uint64_t(RowStride(w))*h*4;}
    static size_t MaximumPacket(UINT w,UINT h) {return size_t(Bytes(w,h))+128;}
    GpuPngEncoder(ID3D11Device* device,UINT w,UINT h):width(w),height(h),stride(RowStride(w)) {
        ComPtr<ID3DBlob> bytecode,errors;
        HRESULT result=D3DCompile(code,std::strlen(code),nullptr,nullptr,nullptr,
            "main","cs_5_0",D3DCOMPILE_OPTIMIZATION_LEVEL3,0,&bytecode,&errors);
        if(FAILED(result))throw std::runtime_error(errors?
            std::string(static_cast<const char*>(errors->GetBufferPointer()),errors->GetBufferSize()):
            "GPU PNG compute shader compilation failed.");
        Check(device->CreateComputeShader(bytecode->GetBufferPointer(),bytecode->GetBufferSize(),
            nullptr,&shader),"Create GPU PNG encoder");
        D3D11_BUFFER_DESC d{};
        d.ByteWidth=static_cast<UINT>(Bytes(w,h));d.Usage=D3D11_USAGE_DEFAULT;
        d.BindFlags=D3D11_BIND_UNORDERED_ACCESS;d.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
        d.StructureByteStride=4;
        Check(device->CreateBuffer(&d,nullptr,&blocks),"Allocate GPU PNG blocks");
        D3D11_UNORDERED_ACCESS_VIEW_DESC u{};
        u.Format=DXGI_FORMAT_UNKNOWN;u.ViewDimension=D3D11_UAV_DIMENSION_BUFFER;
        u.Buffer.NumElements=d.ByteWidth/4;
        Check(device->CreateUnorderedAccessView(blocks.Get(),&u,&uav),"Create GPU PNG block view");
        d.Usage=D3D11_USAGE_STAGING;d.BindFlags=0;d.MiscFlags=0;
        d.StructureByteStride=0;d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        Check(device->CreateBuffer(&d,nullptr,&staging),"Allocate encoded block staging");
        D3D11_BUFFER_DESC cb{};cb.ByteWidth=16;cb.Usage=D3D11_USAGE_IMMUTABLE;
        cb.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        const UINT data[]={width,height,stride,0};
        D3D11_SUBRESOURCE_DATA initial{};initial.pSysMem=data;
        Check(device->CreateBuffer(&cb,&initial,&constants),"Create GPU PNG constants");
    }
    void Submit(ID3D11DeviceContext* context,ID3D11ShaderResourceView* input) {
        context->CSSetShader(shader.Get(),nullptr,0);
        context->CSSetConstantBuffers(0,1,constants.GetAddressOf());
        context->CSSetShaderResources(0,1,&input);
        context->CSSetUnorderedAccessViews(0,1,uav.GetAddressOf(),nullptr);
        context->Dispatch((height+31)/32,1,1);
        ID3D11ShaderResourceView* noInput=nullptr;
        ID3D11UnorderedAccessView* noOutput=nullptr;
        context->CSSetShaderResources(0,1,&noInput);
        context->CSSetUnorderedAccessViews(0,1,&noOutput,nullptr);
        context->CSSetShader(nullptr,nullptr,0);
        context->CopyResource(staging.Get(),blocks.Get());
    }
    size_t Packet(ID3D11DeviceContext* context,uint8_t* destination,size_t capacity) {
        std::vector<uint8_t> zlib{0x78,0x01};
        zlib.reserve(MaximumPacket(width,height));
        D3D11_MAPPED_SUBRESOURCE mapped{};
        Check(context->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped),"Map encoded GPU PNG blocks");
        uint32_t a=1,b=0;
        try {
            auto* rows=static_cast<const uint32_t*>(mapped.pData);
            for(UINT y=0;y<height;++y) {
                auto* row=rows+size_t(y)*stride;
                const uint32_t n=row[0];
                if(!n || n>(stride-3)*4 || row[1]>=65521 || row[2]>=65521)
                    throw std::runtime_error("Invalid GPU PNG row descriptor.");
                auto* encoded=reinterpret_cast<const uint8_t*>(row+3);
                zlib.insert(zlib.end(),encoded,encoded+n);
                b=static_cast<uint32_t>((uint64_t(b)+uint64_t(4*width+1)*a+row[2])%65521);
                a=(a+row[1])%65521;
            }
        } catch(...) {context->Unmap(staging.Get(),0);throw;}
        context->Unmap(staging.Get(),0);
        // Final empty stored block and network-order zlib Adler-32.
        zlib.insert(zlib.end(),{1,0,0,255,255});
        Be(zlib,(b<<16)|a);
        std::vector<uint8_t> png{137,80,78,71,13,10,26,10},header;
        Be(header,width);Be(header,height);
        header.insert(header.end(),{8,6,0,0,0}); // RGBA8, straight alpha
        Chunk(png,"IHDR",header);Chunk(png,"IDAT",zlib);Chunk(png,"IEND",{});
        if(png.size()>capacity)throw std::runtime_error("GPU PNG packet exceeds bounded buffer.");
        std::memcpy(destination,png.data(),png.size());
        return png.size();
    }
};
