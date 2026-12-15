// Compile the exact production HLSL without needing a D3D11 adapter.
#include <windows.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <initializer_list>
#include <iostream>
#include <stdexcept>
#include <string>
using Microsoft::WRL::ComPtr;

static std::string ReadShader(const std::filesystem::path& path) {
    std::ifstream input(path, std::ios::binary);
    if (!input) throw std::runtime_error("Cannot open shader source file");
    const std::string text((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
    const std::string begin = "R\"HLSL(";
    const std::string end = ")HLSL\"";
    auto start = text.find(begin);
    if (start == std::string::npos) throw std::runtime_error("Missing HLSL source");
    start += begin.size();
    const auto finish = text.find(end, start);
    if (finish == std::string::npos || text.find(begin, finish) != std::string::npos)
        throw std::runtime_error("Unexpected HLSL literal layout");
    return text.substr(start, finish - start);
}

static bool Compile(const std::string& code, const char* source, const char* entry,
                    const char* profile, UINT flags, const D3D_SHADER_MACRO* macros = nullptr) {
    ComPtr<ID3DBlob> bytes, errors;
    const HRESULT result = D3DCompile(code.data(), code.size(), source, macros,
        nullptr, entry, profile, flags, 0, &bytes, &errors);
    if (errors) std::cerr.write(static_cast<const char*>(errors->GetBufferPointer()),
                                static_cast<std::streamsize>(errors->GetBufferSize()));
    const bool pass = SUCCEEDED(result) && bytes && bytes->GetBufferSize() > 0;
    std::cout << (pass ? "PASS " : "FAIL ") << source << ' ' << entry << ' '
              << profile << (macros ? " HDR" : "") << '\n';
    return pass;
}

int wmain(int argc, wchar_t** argv) {
    if (argc != 2) {
        std::cerr << "Usage: CrypticVideo.ShaderCompileSmoke.exe <native/GpuDecoder source directory>\n";
        return 2;
    }
    try {
        const std::filesystem::path root(argv[1]);
        const auto composite = ReadShader(root / "GpuCompositor.cpp");
        const auto scopes = ReadShader(root / "GpuScopes.h");
        bool pass = true;
        for (const char* entry : {"PSMain", "PSHdr", "PSHdrDelivery", "PSHdrNormalize", "PSHdrDisplay", "PSDeliveryMask", "PSMask", "PSStack"})
            pass &= Compile(composite, "GpuComposite.hlsl", entry, "ps_4_0", D3DCOMPILE_ENABLE_STRICTNESS);
        pass &= Compile(composite, "GpuComposite.hlsl", "VSMain", "vs_4_0", D3DCOMPILE_ENABLE_STRICTNESS);
        pass &= Compile(scopes, "GpuScopes.h", "main", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3);
        const D3D_SHADER_MACRO hdr[] = {{"HDR", "1"}, {nullptr, nullptr}};
        pass &= Compile(scopes, "GpuScopes.h", "main", "cs_5_0", 0, hdr);
        const auto opticalFlow = ReadShader(root / "GpuOpticalFlow.cpp");
        for (const char* entry : {"DownsampleCS", "EstimateCS", "RefineCS", "ClassifyCS", "SynthesizeCS", "AccumulateCS", "ResetExposureCS", "FinishCS", "CopyEndpointCS", "MixEndpointCS"})
            pass &= Compile(opticalFlow, "GpuOpticalFlow.hlsl", entry, "cs_5_0", D3DCOMPILE_ENABLE_STRICTNESS);
        return pass ? 0 : 1;
    } catch (const std::exception& ex) {
        std::cerr << "FAIL shader compilation: " << ex.what() << '\n';
        return 1;
    }
}
