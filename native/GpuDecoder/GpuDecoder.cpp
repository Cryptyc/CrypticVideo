// CrypticVideo Phase 3: persistent FFmpeg 9 D3D11VA decoder.
// Copyright (c) CrypticVideo contributors. See THIRD_PARTY notices for
// dynamically loaded FFmpeg libraries and their licensing obligations.
//
// IMPORTANT: FFmpeg's stable C API is used through version-pinned, runtime-
// resolved function pointers. This allows MSVC to build without trying to
// link against GyanD's MinGW import libraries.
//
// Contract: one native decoder is called by one managed worker at a time.
// GPU output slot 0..2 MUST NOT be decoded again until the matching Avalonia
// UpdateWithKeyedMutexAsync task completes and releases mutex key 0.
// No libav* function or D3D11 texture is used by the application after Close.
// CMakeLists.txt also defines these; guard to avoid C4005 redefinitions.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cerrno>
#include <cmath>
#include <chrono>
#include <cstdio>
#include <cstdint>
#include <filesystem>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>
#include <utility>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/avutil.h>
#include <libavutil/buffer.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/pixfmt.h>
}
using Microsoft::WRL::ComPtr;

extern "C" IMAGE_DOS_HEADER __ImageBase;

namespace {
constexpr unsigned int kOutputs = 3;
constexpr int kMaximumPacketsPerRequest = 720;
constexpr double kSeekingThresholdSeconds = 0.6;

std::wstring Utf16(std::string_view input) {
    if (input.empty()) return L"";
    const int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
        input.data(), static_cast<int>(input.size()), nullptr, 0);
    if (count <= 0) return L"Invalid UTF-8 from FFmpeg.";
    std::wstring result(count, L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, input.data(),
        static_cast<int>(input.size()), result.data(), count);
    return result;
}
std::string Utf8(std::wstring_view input) {
    const int count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS,
        input.data(), static_cast<int>(input.size()), nullptr, 0, nullptr, nullptr);
    if (count <= 0) throw std::runtime_error("Invalid Unicode source filename.");
    std::string result(count, '\0');
    WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, input.data(),
        static_cast<int>(input.size()), result.data(), count, nullptr, nullptr);
    return result;
}
[[noreturn]] void Error(const char* message) {
    throw std::runtime_error(message);
}
void CheckHr(HRESULT hr, const char* message) {
    if (FAILED(hr)) throw std::runtime_error(
        std::string(message) + " HRESULT=0x" +
        [&] {
            char buffer[16]{};
            sprintf_s(buffer, "%08X", static_cast<unsigned int>(hr));
            return std::string(buffer);
        }());
}

// Unlike FFmpeg's .exe distributed with CrypticVideo, the native decoder
// loads *shared* FFmpeg 9.0.2 runtime DLLs. Restrict resolution to the DLL's
// own pinned gpu-native folder; do not try PATH or DLL search fallbacks.
std::filesystem::path ModuleDirectory() {
    wchar_t path[32768]{};
    const DWORD length = GetModuleFileNameW(
        reinterpret_cast<HMODULE>(&__ImageBase), path, 32768);
    if (length == 0 || length >= 32768) Error("Cannot resolve native decoder directory.");
    return std::filesystem::path(path).parent_path();
}
HMODULE LoadPinnedModule(const std::filesystem::path& parent,
    const wchar_t* name) {
    const auto fullPath = parent / name;
    HMODULE result = LoadLibraryExW(fullPath.c_str(), nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!result) throw std::runtime_error(
        "Pinned FFmpeg shared runtime missing or cannot load ("
        "expected DLLs beside CrypticVideo.GpuDecode.dll).");
    return result;
}

struct FfmpegApi {
    HMODULE util{}, codec{}, format{};

    decltype(&::avformat_version) avformat_version{};
    decltype(&::avformat_open_input) avformat_open_input{};
    decltype(&::avformat_find_stream_info) avformat_find_stream_info{};
    decltype(&::av_find_best_stream) av_find_best_stream{};
    decltype(&::avformat_close_input) avformat_close_input{};
    decltype(&::av_read_frame) av_read_frame{};
    decltype(&::av_seek_frame) av_seek_frame{};

    decltype(&::avcodec_version) avcodec_version{};
    decltype(&::avcodec_find_decoder) avcodec_find_decoder{};
    decltype(&::avcodec_get_hw_config) avcodec_get_hw_config{};
    decltype(&::avcodec_alloc_context3) avcodec_alloc_context3{};
    decltype(&::avcodec_parameters_to_context) avcodec_parameters_to_context{};
    decltype(&::avcodec_open2) avcodec_open2{};
    decltype(&::avcodec_free_context) avcodec_free_context{};
    decltype(&::avcodec_send_packet) avcodec_send_packet{};
    decltype(&::avcodec_receive_frame) avcodec_receive_frame{};
    decltype(&::avcodec_flush_buffers) avcodec_flush_buffers{};

    decltype(&::avutil_version) avutil_version{};
    decltype(&::av_hwdevice_ctx_create) av_hwdevice_ctx_create{};
    decltype(&::av_buffer_ref) av_buffer_ref{};
    decltype(&::av_buffer_unref) av_buffer_unref{};
    decltype(&::av_frame_alloc) av_frame_alloc{};
    decltype(&::av_frame_free) av_frame_free{};
    decltype(&::av_frame_unref) av_frame_unref{};
    decltype(&::av_frame_ref) av_frame_ref{};
    decltype(&::av_packet_alloc) av_packet_alloc{};
    decltype(&::av_packet_free) av_packet_free{};
    decltype(&::av_packet_unref) av_packet_unref{};
    decltype(&::av_strerror) av_strerror{};

    template <typename T>
    void Symbol(HMODULE module, T& function, const char* name) {
        function = reinterpret_cast<T>(GetProcAddress(module, name));
        if (function == nullptr)
            throw std::runtime_error(std::string("FFmpeg 9 export missing: ") + name);
    }

    void Load() {
        const auto parent = ModuleDirectory();
        util = LoadPinnedModule(parent, L"avutil-61.dll");
        codec = LoadPinnedModule(parent, L"avcodec-63.dll");
        format = LoadPinnedModule(parent, L"avformat-63.dll");
#define BIND(lib, name) Symbol(lib, name, #name)
        BIND(format, avformat_version);
        BIND(format, avformat_open_input);
        BIND(format, avformat_find_stream_info);
        BIND(format, av_find_best_stream);
        BIND(format, avformat_close_input);
        BIND(format, av_read_frame);
        BIND(format, av_seek_frame);

        BIND(codec, avcodec_version);
        BIND(codec, avcodec_find_decoder);
        BIND(codec, avcodec_get_hw_config);
        BIND(codec, avcodec_alloc_context3);
        BIND(codec, avcodec_parameters_to_context);
        BIND(codec, avcodec_open2);
        BIND(codec, avcodec_free_context);
        BIND(codec, avcodec_send_packet);
        BIND(codec, avcodec_receive_frame);
        BIND(codec, avcodec_flush_buffers);

        BIND(util, avutil_version);
        BIND(util, av_hwdevice_ctx_create);
        BIND(util, av_buffer_ref);
        BIND(util, av_buffer_unref);
        BIND(util, av_frame_alloc);
        BIND(util, av_frame_free);
        BIND(util, av_frame_unref);
        BIND(util, av_frame_ref);
        BIND(util, av_packet_alloc);
        BIND(util, av_packet_free);
        BIND(util, av_packet_unref);
        BIND(util, av_strerror);
#undef BIND

        if ((avcodec_version() >> 16) != 63 ||
            (avformat_version() >> 16) != 63 ||
            (avutil_version() >> 16) != 61)
            Error("FFmpeg shared library major version is not 9.0.x (63/63/61).");
    }
    ~FfmpegApi() {
        if (format) FreeLibrary(format);
        if (codec) FreeLibrary(codec);
        if (util) FreeLibrary(util);
    }
    FfmpegApi(const FfmpegApi&) = delete;
    FfmpegApi& operator=(const FfmpegApi&) = delete;
    FfmpegApi() = default;

    std::string Describe(int rc) const {
        char message[256]{};
        if (av_strerror && av_strerror(rc, message, sizeof(message)) == 0)
            return std::string(message);
        return "FFmpeg error " + std::to_string(rc);
    }
};

struct Output {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<IDXGIKeyedMutex> mutex;
    ComPtr<ID3D11VideoProcessorOutputView> view;
    HANDLE handle{}; // borrowed IDXGIResource shared handle: never CloseHandle
};

struct Decoder {
    // Declare FFmpeg API first, so it outlives all structures it allocated.
    FfmpegApi api;
    AVFormatContext* input{};
    AVCodecContext* codec{};
    AVBufferRef* hardware{};
    AVPacket* packet{};
    AVFrame* frame{};
    AVStream* stream{};
    int streamIndex{-1};
    double lastDecodedTime{-1.0};
    bool reachedEof{false};
    bool forceSeek{false};
    double inputWaitMs{};
    double lastRequest{-1}, convertedPts{-1};
    int convertedDepth{};
    bool convertedValid{};
    bool canonicalCursor{};
    bool fatal{};
    bool hwFormatChosen{false};
    std::wstring error;
    int width{}, height{};
    int hdrProfile{}; // 0=SDR, 1=PQ, 2=HLG; HDR outputs full-range Rec.2020 PQ RGB10
    int sourceWidth{}, sourceHeight{};
    bool deliveryRaster{};
    bool strictRec709{};
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    // Keep libavcodec's decoded source surface referenced until the GPU
    // conversion has actually finished (not just until command submission).
    ComPtr<ID3D11Query> conversionFence;
    std::array<Output, kOutputs> output{};
    unsigned int outputCount{kOutputs};

    ~Decoder() {
        // Tear down GPU views before FFmpeg releases decoder-owned hardware.
        for (auto& s : output) {
            s.view.Reset();
            s.mutex.Reset();
            s.texture.Reset();
        }
        conversionFence.Reset();
        processor.Reset();
        enumerator.Reset();
        videoContext.Reset();
        videoDevice.Reset();
        context.Reset();
        device.Reset();
        if (frame && api.av_frame_free) api.av_frame_free(&frame);
        if (packet && api.av_packet_free) api.av_packet_free(&packet);
        if (codec && api.avcodec_free_context) api.avcodec_free_context(&codec);
        if (input && api.avformat_close_input) api.avformat_close_input(&input);
        if (hardware && api.av_buffer_unref) api.av_buffer_unref(&hardware);
    }

    [[noreturn]] void Fail(std::string_view reason) {
        error = Utf16(reason);
        throw std::runtime_error(std::string(reason));
    }
    void CheckAv(int rc, const char* name) {
        if (rc < 0) Fail(std::string(name) + ": " + api.Describe(rc));
    }

    // Signature fixed by AVCodecContext::get_format; the context is unused.
    static AVPixelFormat GetHardwareFormat(AVCodecContext* /*context*/,
        const AVPixelFormat* formats) {
        // No silent system-memory decode: management explicitly falls back
        // to the existing FFmpeg subprocess if D3D11VA is not negotiated.
        for (auto p = formats; *p != AV_PIX_FMT_NONE; ++p)
            if (*p == AV_PIX_FMT_D3D11)
                return AV_PIX_FMT_D3D11;
        return AV_PIX_FMT_NONE;
    }

    void Open(const std::wstring& path, int targetWidth, int targetHeight,
        unsigned int slots=kOutputs, int profile=0, bool exportRaster=false, bool taggedSdr=false) {
        hdrProfile=profile;
        deliveryRaster=exportRaster;
        strictRec709=taggedSdr;
        if(profile<0 || profile>2 || (profile && slots!=1)) Fail("Invalid HDR decoder mode.");
        if(slots!=1 && slots!=kOutputs) Fail("Invalid decoder output count.");
        outputCount=slots;
        if (path.empty() || targetWidth < 2 || targetHeight < 2 ||
            (exportRaster ? (slots!=1 || targetWidth>8192 || targetHeight>8192 ||
                uint64_t(targetWidth)*targetHeight>33554432ull) :
                (targetWidth > 3840 || targetHeight > 2160 ||
                 (targetWidth & 1) || (targetHeight & 1))))
            Fail("Output dimensions must be even and no greater than 3840x2160.");
        width = targetWidth;
        height = targetHeight;
        api.Load();
        const auto utf8 = Utf8(path);
        CheckAv(api.avformat_open_input(&input, utf8.c_str(), nullptr, nullptr),
            "avformat_open_input");
        CheckAv(api.avformat_find_stream_info(input, nullptr), "avformat_find_stream_info");
        streamIndex = api.av_find_best_stream(input, AVMEDIA_TYPE_VIDEO, -1, -1,
            nullptr, 0);
        CheckAv(streamIndex, "av_find_best_stream");
        stream = input->streams[streamIndex];
        if (!stream || !stream->codecpar) Fail("Missing source video parameters.");
        const AVCodec* impl = api.avcodec_find_decoder(stream->codecpar->codec_id);
        if (!impl) Fail("FFmpeg does not provide a decoder for the source codec.");
        bool supported = false;
        for (int i = 0;; ++i) {
            const auto* cfg = api.avcodec_get_hw_config(impl, i);
            if (!cfg) break;
            if (cfg->pix_fmt == AV_PIX_FMT_D3D11 &&
                (cfg->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX)) {
                supported = true;
                break;
            }
        }
        if (!supported) Fail("Video codec does not support D3D11VA hardware decode.");

        codec = api.avcodec_alloc_context3(impl);
        if (!codec) Fail("Cannot allocate persistent FFmpeg decoder.");
        CheckAv(api.avcodec_parameters_to_context(codec, stream->codecpar),
            "avcodec_parameters_to_context");
        codec->get_format = &Decoder::GetHardwareFormat;
        // FFmpeg needs its reference/DPB surfaces, but decoded output
        // leaves libavcodec immediately. We reserve only 3 extra frames.
        codec->extra_hw_frames = 3;
        CheckAv(api.av_hwdevice_ctx_create(&hardware, AV_HWDEVICE_TYPE_D3D11VA,
            nullptr, nullptr, 0), "av_hwdevice_ctx_create(D3D11VA)");
        codec->hw_device_ctx = api.av_buffer_ref(hardware);
        if (!codec->hw_device_ctx) Fail("Cannot reference FFmpeg's D3D11 device.");
        CheckAv(api.avcodec_open2(codec, impl, nullptr), "avcodec_open2(D3D11VA)");
        sourceWidth = codec->width;
        sourceHeight = codec->height;
        if (sourceWidth < 2 || sourceHeight < 2 ||
            sourceWidth > 8192 || sourceHeight > 8192)
            Fail("Unsupported input dimensions for native D3D11VA processing.");

        auto* hwDevice = reinterpret_cast<AVHWDeviceContext*>(hardware->data);
        auto* d3d = reinterpret_cast<AVD3D11VADeviceContext*>(hwDevice->hwctx);
        if (!d3d || !d3d->device || !d3d->device_context)
            Fail("FFmpeg D3D11VA device does not expose D3D11 interfaces.");
        device = d3d->device;
        context = d3d->device_context;
        {
            ComPtr<IDXGIDevice> dxgiDevice;
            CheckHr(device.As(&dxgiDevice),
                "FFmpeg decoder did not expose a DXGI device");
            ComPtr<IDXGIAdapter> adapter;
            CheckHr(dxgiDevice->GetAdapter(&adapter),
                "Cannot identify D3D11VA hardware adapter");
            ComPtr<IDXGIAdapter1> adapter1;
            CheckHr(adapter.As(&adapter1),
                "D3D11VA GPU adapter does not support DXGI 1.1");
            DXGI_ADAPTER_DESC1 adapterDesc{};
            CheckHr(adapter1->GetDesc1(&adapterDesc),
                "Cannot query D3D11VA GPU adapter");
            if ((adapterDesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                Fail("Software WARP adapter is not a native hardware decoder.");
        }
        CheckHr(device.As(&videoDevice), "ID3D11VideoDevice unavailable");
        CheckHr(context.As(&videoContext), "ID3D11VideoContext unavailable");

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputWidth = static_cast<UINT>(sourceWidth);
        desc.InputHeight = static_cast<UINT>(sourceHeight);
        desc.OutputWidth = static_cast<UINT>(width);
        desc.OutputHeight = static_cast<UINT>(height);
        desc.InputFrameRate = {30, 1};
        desc.OutputFrameRate = {30, 1};
        desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        CheckHr(videoDevice->CreateVideoProcessorEnumerator(
            &desc, &enumerator), "Cannot create D3D11 video processor");
        UINT supportedFormats{};
        const auto outputFormat=hdrProfile?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM;
        CheckHr(enumerator->CheckVideoProcessorFormat(
            outputFormat, &supportedFormats),
            "D3D11 output format query failed");
        if (!(supportedFormats & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT))
            Fail("D3D11 driver cannot convert video into the requested RGB output.");
        CheckHr(videoDevice->CreateVideoProcessor(enumerator.Get(), 0,
            &processor), "Cannot create D3D11 colour converter");
        D3D11_QUERY_DESC fenceDesc{};
        fenceDesc.Query = D3D11_QUERY_EVENT;
        CheckHr(device->CreateQuery(&fenceDesc, &conversionFence),
            "Cannot create D3D11 frame conversion fence");
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE inputColour{};
        inputColour.Usage = 0;
        inputColour.RGB_Range = 0;
        inputColour.YCbCr_Matrix = 1; // BT.709
        inputColour.YCbCr_xvYCC = 0;
        inputColour.Nominal_Range = 1; // limited-range YCbCr
        videoContext->VideoProcessorSetStreamColorSpace(
            processor.Get(), 0, &inputColour);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE outputColour{};
        outputColour.RGB_Range = 0; // full-range RGB
        outputColour.YCbCr_Matrix = 1;
        videoContext->VideoProcessorSetOutputColorSpace(
            processor.Get(), &outputColour);
        if(hdrProfile) {
            ComPtr<ID3D11VideoContext1> explicitContext;
            ComPtr<ID3D11VideoProcessorEnumerator1> explicitEnumerator;
            CheckHr(videoContext.As(&explicitContext),"HDR requires video context 1");
            CheckHr(enumerator.As(&explicitEnumerator),"HDR requires video enumerator 1");
            // Delivery preserves the transfer-encoded code values. For HLG
            // use the same-transfer PQ-labelled matrix carrier on BOTH sides
            // of the processor (including top-left chroma siting), so the
            // driver performs only the Rec.2020 NCL matrix/range conversion,
            // not HLG -> PQ tone/transfer mapping. Actual frame tags are
            // still checked in ConvertFrame; the viewer retains HLG -> PQ.
            const auto inputSpace=hdrProfile==1?
                DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_LEFT_P2020:
                deliveryRaster?DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_TOPLEFT_P2020:
                DXGI_COLOR_SPACE_YCBCR_STUDIO_GHLG_TOPLEFT_P2020;
            const auto outputSpace=DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
            BOOL supported=FALSE;
            CheckHr(explicitEnumerator->CheckVideoProcessorFormatConversion(
                DXGI_FORMAT_P010,inputSpace,outputFormat,outputSpace,&supported),
                "Query P010 HDR colour conversion");
            if(!supported) Fail("Driver does not support explicit P010 to Rec.2020 PQ RGB10.");
            explicitContext->VideoProcessorSetStreamColorSpace1(processor.Get(),0,inputSpace);
            explicitContext->VideoProcessorSetOutputColorSpace1(processor.Get(),outputSpace);
        }
        videoContext->VideoProcessorSetStreamFrameFormat(
            processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        videoContext->VideoProcessorSetStreamAutoProcessingMode(
            processor.Get(), 0, FALSE);
        videoContext->VideoProcessorSetStreamAlpha(
            processor.Get(), 0, TRUE, 1.0f);
        // Explicitly black out the unused canvas outside the clip's fitted
        // rectangle, instead of exposing uninitialised GPU texture pixels.
        D3D11_VIDEO_COLOR black{};
        black.RGBA.A = 1.0f;
        videoContext->VideoProcessorSetOutputBackgroundColor(
            processor.Get(), FALSE, &black);

        // Standalone presentation needs three outputs. A compositor
        // synchronously consumes slot zero and never uses the other two.
        // FFmpeg still owns its independent reference-picture pool.
        for (unsigned int i=0;i<outputCount;++i) {
            auto& s=output[i];
            D3D11_TEXTURE2D_DESC tex{};
            tex.Width = static_cast<UINT>(width);
            tex.Height = static_cast<UINT>(height);
            tex.MipLevels = 1;
            tex.ArraySize = 1;
            tex.Format = outputFormat;
            tex.SampleDesc.Count = 1;
            tex.Usage = D3D11_USAGE_DEFAULT;
            tex.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            tex.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
            CheckHr(device->CreateTexture2D(&tex, nullptr, &s.texture),
                "Cannot create bounded shared BGRA texture pool");
            ComPtr<IDXGIResource> dxgi;
            CheckHr(s.texture.As(&dxgi), "DXGI resource sharing unavailable");
            CheckHr(dxgi->GetSharedHandle(&s.handle),
                "Cannot export shared D3D11 texture handle");
            CheckHr(s.texture.As(&s.mutex), "DXGI keyed mutex unavailable");
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outView{};
            outView.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            outView.Texture2D.MipSlice = 0;
            CheckHr(videoDevice->CreateVideoProcessorOutputView(
                s.texture.Get(), enumerator.Get(), &outView, &s.view),
                "D3D11 output view creation failed");
        }
        packet = api.av_packet_alloc();
        frame = api.av_frame_alloc();
        if (!packet || !frame) Fail("Cannot allocate FFmpeg packet/frame.");
        if(outputCount==1 && input->pb &&
            (input->pb->seekable & AVIO_SEEKABLE_NORMAL)) forceSeek=true;
    }

    int ConvertFrame(unsigned int slot) {
        if (slot >= outputCount) Fail("Output texture slot out of range.");
        if (device->GetDeviceRemovedReason() != S_OK)
            Fail("D3D11 device removed; restart hardware decoder.");
        if (frame->format != AV_PIX_FMT_D3D11 || !frame->data[0])
            Fail("Decoder returned a CPU frame; native GPU decode refused.");
        // 10-bit SDR P010 and 8-bit SDR NV12 are supported. PQ/HLG HDR
        // requires the later FP16/colour-managed renderer: never display
        // it with an incorrect SDR transfer function.
        if(hdrProfile) {
            if(frame->color_trc!=(hdrProfile==1?AVCOL_TRC_SMPTE2084:AVCOL_TRC_ARIB_STD_B67) ||
               frame->color_primaries!=AVCOL_PRI_BT2020 || frame->colorspace!=AVCOL_SPC_BT2020_NCL ||
               frame->color_range!=AVCOL_RANGE_MPEG ||
               frame->chroma_location!=(hdrProfile==1?AVCHROMA_LOC_LEFT:AVCHROMA_LOC_TOPLEFT))
                Fail("HDR source must carry matching explicit transfer, Rec.2020, limited range and chroma siting.");
        } else {
        if(strictRec709 && (frame->color_trc!=AVCOL_TRC_BT709 ||
            frame->color_primaries!=AVCOL_PRI_BT709 || frame->colorspace!=AVCOL_SPC_BT709 ||
            frame->color_range!=AVCOL_RANGE_MPEG))
            Fail("Mixed HDR composition requires explicitly tagged limited Rec.709 video.");
        if (frame->color_trc == AVCOL_TRC_SMPTE2084 ||
            frame->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
            frame->color_primaries == AVCOL_PRI_BT2020 ||
            frame->colorspace == AVCOL_SPC_BT2020_NCL)
            Fail("HDR PQ/HLG/BT.2020 requires the established colour-managed FFmpeg renderer.");
        if (frame->colorspace != AVCOL_SPC_UNSPECIFIED &&
            frame->colorspace != AVCOL_SPC_BT709)
            Fail("Non-Rec.709 YCbCr requires the established colour-managed FFmpeg renderer.");
        if (frame->color_range == AVCOL_RANGE_JPEG)
            Fail("Full-range YCbCr needs the colour-managed FFmpeg renderer.");
        }
        if (frame->sample_aspect_ratio.num > 0 &&
            frame->sample_aspect_ratio.den > 0 &&
            frame->sample_aspect_ratio.num != frame->sample_aspect_ratio.den)
            Fail("Anamorphic pixel aspect ratio is not supported by the native preview.");
        auto* source = reinterpret_cast<ID3D11Texture2D*>(frame->data[0]);
        const auto arraySlice = static_cast<UINT>(
            reinterpret_cast<uintptr_t>(frame->data[1]));
        D3D11_TEXTURE2D_DESC description{};
        source->GetDesc(&description);
        if (description.Format != DXGI_FORMAT_NV12 &&
            description.Format != DXGI_FORMAT_P010)
            Fail("D3D11 hardware frame is not NV12 or P010.");
        if(hdrProfile && description.Format!=DXGI_FORMAT_P010) Fail("HDR requires a P010 hardware surface.");
        if (arraySlice >= description.ArraySize)
            Fail("Invalid D3D11VA decoded frame array index.");
        UINT formats{};
        CheckHr(enumerator->CheckVideoProcessorFormat(description.Format, &formats),
            "D3D11 input format query failed");
        if (!(formats & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT))
            Fail("D3D11 driver does not support this NV12/P010 input format.");

        auto& s = output[slot];
        const HRESULT acquired = s.mutex->AcquireSync(0, 50);
        if (acquired == WAIT_TIMEOUT) return 1; // compositor still reading
        if (acquired != S_OK)
            Fail("D3D11 frame pool keyed mutex acquisition failed or was abandoned.");

        bool owned = true;
        bool submitted=false, fenceComplete=false;
        try {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inputViewDesc{};
            inputViewDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            inputViewDesc.Texture2D.MipSlice = 0;
            inputViewDesc.Texture2D.ArraySlice = arraySlice;
            ComPtr<ID3D11VideoProcessorInputView> inputView;
            CheckHr(videoDevice->CreateVideoProcessorInputView(
                source, enumerator.Get(), &inputViewDesc, &inputView),
                "Cannot create input view of D3D11VA decoder surface");
            // AVCodec may allocate aligned textures (e.g. 1088 rows
            // for a 1080-line picture). Process the visible frame rect.
            const int visibleWidth = std::max(2, frame->width);
            const int visibleHeight = std::max(2, frame->height);
            RECT sourceRect{0, 0, visibleWidth, visibleHeight};
            videoContext->VideoProcessorSetStreamSourceRect(
                processor.Get(), 0, TRUE, &sourceRect);
            RECT outputRect{0, 0, width, height};
            const double factor = std::min(
                static_cast<double>(width) / visibleWidth,
                static_cast<double>(height) / visibleHeight);
            const LONG drawWidth = std::max<LONG>(1,
                static_cast<LONG>(std::round(visibleWidth * factor)));
            const LONG drawHeight = std::max<LONG>(1,
                static_cast<LONG>(std::round(visibleHeight * factor)));
            RECT destRect{
                (width - drawWidth) / 2, (height - drawHeight) / 2,
                (width + drawWidth) / 2, (height + drawHeight) / 2
            };
            if(deliveryRaster)destRect=outputRect;
            videoContext->VideoProcessorSetOutputTargetRect(
                processor.Get(), TRUE, &outputRect);
            videoContext->VideoProcessorSetStreamDestRect(
                processor.Get(), 0, TRUE, &destRect);
            D3D11_VIDEO_PROCESSOR_STREAM processorStream{};
            processorStream.Enable = TRUE;
            processorStream.pInputSurface = inputView.Get();
            submitted=true;
            CheckHr(videoContext->VideoProcessorBlt(
                processor.Get(), s.view.Get(), 0, 1, &processorStream),
                "NV12/P010 GPU video processor conversion failed");
            context->End(conversionFence.Get());
            context->Flush();
            // D3D11VA array slices remain owned by libavcodec. Unref'ing
            // the AVFrame before this fence signals could let the decoder
            // reuse an input slice while the video processor still reads it.
            // This is intentionally bounded: a hung GPU triggers software
            // fallback instead of freezing audio or the UI indefinitely.
            const DWORD started = GetTickCount();
            HRESULT queryStatus = context->GetData(
                conversionFence.Get(), nullptr, 0,
                D3D11_ASYNC_GETDATA_DONOTFLUSH);
            while (queryStatus == S_FALSE) {
                if (GetTickCount() - started >= 250)
                    Fail("D3D11 GPU conversion fence timeout.");
                Sleep(1);
                queryStatus = context->GetData(conversionFence.Get(),
                    nullptr, 0, D3D11_ASYNC_GETDATA_DONOTFLUSH);
            }
            CheckHr(queryStatus, "D3D11 conversion fence query failed");
            fenceComplete=true;
            CheckHr(device->GetDeviceRemovedReason(),
                "D3D11 GPU was removed during colour conversion");
            CheckHr(s.mutex->ReleaseSync(1),
                "D3D11 GPU texture release to Avalonia failed");
            owned = false;
        } catch (...) {
            // Do not release a possibly in-flight conversion to another
            // owner. The fatal error causes this decoder to be discarded.
            if (owned && (!submitted || fenceComplete)) s.mutex->ReleaseSync(0);
            throw;
        }
        return description.Format == DXGI_FORMAT_P010 ? 10 : 8;
    }

    // No graphics commands or decoder operations are allowed while idle.
    // Query device health and the actual adapter's process-local budget.
    bool PoolInfo(LUID expected, uint64_t* estimate) noexcept {
        if (fatal || !device || device->GetDeviceRemovedReason()!=S_OK ||
            !input || !input->pb || !(input->pb->seekable & AVIO_SEEKABLE_NORMAL))
            return false;
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIAdapter3> budgetAdapter;
        DXGI_ADAPTER_DESC desc{};
        DXGI_QUERY_VIDEO_MEMORY_INFO memory{};
        if (FAILED(device.As(&dxgi)) ||
            FAILED(dxgi->GetAdapter(&adapter)) ||
            FAILED(adapter->GetDesc(&desc)) ||
            desc.AdapterLuid.HighPart!=expected.HighPart ||
            desc.AdapterLuid.LowPart!=expected.LowPart ||
            FAILED(adapter.As(&budgetAdapter)) ||
            FAILED(budgetAdapter->QueryVideoMemoryInfo(
                0,DXGI_MEMORY_SEGMENT_GROUP_LOCAL,&memory)) ||
            !memory.Budget ||
            static_cast<double>(memory.CurrentUsage)/memory.Budget>=.75)
            return false;
        // Conservative accounting heuristic, not a measurement of driver
        // allocations: 24 four-byte reference surfaces + actual BGRA outputs.
        const uint64_t bytes=24ull*4*sourceWidth*sourceHeight+
            static_cast<uint64_t>(outputCount)*4*width*height;
        if(bytes>memory.Budget/8) return false;
        if(estimate) *estimate=bytes;
        return true;
    }

    bool PrepareReuse(bool preserveCursor=false) noexcept {
        if(fatal || !device || device->GetDeviceRemovedReason()!=S_OK)return false;
        // Only the compositor-only decoder path calls this, after its
        // consumer references are gone and all source fences completed.
        // A stuck key or abandoned resource must never enter another graph.
        for(unsigned int i=0;i<outputCount;++i) {
            auto& slot=output[i];
            if(!slot.mutex || slot.mutex->AcquireSync(0,0)!=S_OK)
                return false;
            if(slot.mutex->ReleaseSync(0)!=S_OK) return false;
        }
        // Direct private lookahead transfers retain a verified, fenced
        // decoder cursor; arbitrary seeks still use DecodeAt's normal guards.
        if(preserveCursor)return true;
        canonicalCursor=false;
        // The next owner seeks even if its first target is zero, identical,
        // or just after the previous owner's cursor. Do not carry EOF,
        // pending packets or a stale reference picture across ownership.
        if(frame) api.av_frame_unref(frame);
        if(packet) api.av_packet_unref(packet);
        api.avcodec_flush_buffers(codec);
        forceSeek=true;
        convertedValid=false;
        lastRequest=-1;
        lastDecodedTime=-1;
        reachedEof=false;
        error.clear();
        return true;
    }

    // 0 = new GPU frame presented to output slot; 1 = no frame / busy
    // negative = fatal error, returned with cv_gpu_error() for software fallback.
    int DecodeAt(double seconds, unsigned int slot,
        double* actualSeconds, int* bits, bool strictExport=false,
        int64_t* canonicalPts=nullptr,
        void (__cdecl *pairCallback)(void*,int,double,int)=nullptr, void* pairContext=nullptr) {
        if(canonicalPts)*canonicalPts=AV_NOPTS_VALUE;
        // A scrub miss has a canonical cold-seek selection, independent
        // of the previous playback/seek cursor. Keep the viewer tolerance
        // for ordinary footage and the existing strict rule for clock FX.
        const bool canonical=canonicalPts && input->pb && input->iformat &&
            !(input->iformat->flags & AVFMT_TS_DISCONT) &&
            (input->pb->seekable & AVIO_SEEKABLE_NORMAL) &&
            stream->start_time!=AV_NOPTS_VALUE &&
            stream->time_base.num>0 && stream->time_base.den>0;
        if(canonical || canonicalCursor || pairCallback)forceSeek=true;
        canonicalCursor=canonical || pairCallback;
        inputWaitMs=0;
        if(fatal) Fail("Native decoder is no longer reusable.");
        if (!std::isfinite(seconds) || seconds < 0 || slot >= outputCount)
            Fail("Invalid native hardware decode request.");
        // The compositor consumes exactly one output synchronously. Repeat
        // requests (live parameter changes, scrubs, or a busy later layer)
        // may hand off the previous converted texture without advancing PTS.
        const double timebase=av_q2d(stream->time_base);
        // Delivery must never use the viewer's +/-10ms nearest-frame
        // tolerance or synthesize timestamps. Reject a different stream,
        // origin or pixel aspect ratio rather than silently shift frames.
        if(strictExport) {
            int firstVideo=-1;
            for(unsigned i=0;i<input->nb_streams;++i) {
                if(input->streams[i]->codecpar->codec_type==AVMEDIA_TYPE_VIDEO) {
                    if(firstVideo>=0) Fail("Native export requires one video stream.");
                    firstVideo=static_cast<int>(i);
                }
            }
            if(firstVideo!=streamIndex || (stream->disposition & AV_DISPOSITION_ATTACHED_PIC))
                Fail("Native export video stream does not match FFmpeg.");
            if(stream->start_time==AV_NOPTS_VALUE || input->start_time==AV_NOPTS_VALUE ||
                std::abs(stream->start_time*timebase -
                    input->start_time/static_cast<double>(AV_TIME_BASE))>.001)
                Fail("Native export requires matching known stream and container origins.");
            const auto sar=stream->sample_aspect_ratio;
            const auto codecSar=stream->codecpar->sample_aspect_ratio;
            if((sar.num>0 && sar.den>0 && sar.num!=sar.den) ||
                (codecSar.num>0 && codecSar.den>0 && codecSar.num!=codecSar.den))
                Fail("Native export requires square pixels.");
            if(!std::isfinite(timebase) || timebase<=0)
                Fail("Invalid native export timestamp timebase.");
        }
        if(pairCallback && (!input->pb || !input->iformat ||
            !(input->pb->seekable & AVIO_SEEKABLE_NORMAL) || (input->iformat->flags & AVFMT_TS_DISCONT)))
            Fail("Optical flow requires a seekable continuous timestamp stream.");
        const double tolerance=strictExport ? std::min(.002, timebase*.51+1e-6) :
            (timebase>0?timebase:.001)+.01;
        if(outputCount==1 && convertedValid && !forceSeek &&
            seconds>=lastRequest && seconds<=convertedPts+tolerance &&
            (!strictExport || std::abs(seconds-convertedPts)<=tolerance)) {
            auto& previous=output[0];
            const auto key=previous.mutex->AcquireSync(0,50);
            if(key==WAIT_TIMEOUT) return 1;
            if(key!=S_OK || previous.mutex->ReleaseSync(1)!=S_OK)
                Fail("Cannot recycle the converted compositor frame.");
            lastRequest=seconds;
            if(actualSeconds) *actualSeconds=convertedPts;
            if(bits) *bits=convertedDepth;
            return 0;
        }
        if (forceSeek || (outputCount==1 && lastRequest>=0 && seconds<lastRequest) ||
            (lastDecodedTime < 0 && seconds > 0.05) ||
            (lastDecodedTime >= 0 &&
                (seconds < lastDecodedTime - 0.035 ||
                 seconds > lastDecodedTime + kSeekingThresholdSeconds))) {
            const AVRational base = stream->time_base;
            if (base.num <= 0 || base.den <= 0)
                Fail("Invalid FFmpeg stream timebase.");
            const int64_t origin = stream->start_time != AV_NOPTS_VALUE
                ? stream->start_time : 0;
            const int64_t timestamp = origin + static_cast<int64_t>(
                seconds * base.den / base.num);
            const auto seekStart=std::chrono::steady_clock::now();
            const int seekResult=api.av_seek_frame(input,streamIndex,timestamp,
                AVSEEK_FLAG_BACKWARD);
            inputWaitMs+=std::chrono::duration<double,std::milli>(
                std::chrono::steady_clock::now()-seekStart).count();
            CheckAv(seekResult,"av_seek_frame(D3D11VA)");
            api.avcodec_flush_buffers(codec);
            reachedEof = false;
            forceSeek = false;
            convertedValid=false;
            lastDecodedTime = -1;
        }
        struct HeldFrame {
            FfmpegApi& api; AVFrame* value=nullptr;
            ~HeldFrame(){if(value)api.av_frame_free(&value);}
        } lower{api};
        double lowerPts=-1;
        if(pairCallback) {lower.value=api.av_frame_alloc();if(!lower.value)Fail("Cannot retain optical flow frame.");}
        auto emitLower=[&]() {
            if(lowerPts<0)Fail("No preceding optical flow frame.");
            std::swap(frame,lower.value);
            int depth;
            try {depth=ConvertFrame(slot);} catch(...) {std::swap(frame,lower.value);throw;}
            std::swap(frame,lower.value);
            if(depth==1)Fail("Optical flow source slot busy.");
            pairCallback(pairContext,0,lowerPts,depth);
        };
        int64_t previousCanonicalPts=AV_NOPTS_VALUE;
        bool canonicalSequenceValid=true;
        for (int packetCount = 0; packetCount < kMaximumPacketsPerRequest;
            ++packetCount) {
            const int decoded = api.avcodec_receive_frame(codec, frame);
            if (decoded == 0) {
                const int64_t timestamp = frame->best_effort_timestamp;
                if(canonical || pairCallback) {
                    if(timestamp==AV_NOPTS_VALUE ||
                        (previousCanonicalPts!=AV_NOPTS_VALUE && timestamp<=previousCanonicalPts) ||
                        (frame->flags & AV_FRAME_FLAG_CORRUPT))
                        canonicalSequenceValid=false;
                    previousCanonicalPts=timestamp;
                }
                const double rate = av_q2d(stream->time_base);
                const int64_t origin = stream->start_time != AV_NOPTS_VALUE
                    ? stream->start_time : 0;
                if(strictExport && timestamp==AV_NOPTS_VALUE) {
                    api.av_frame_unref(frame);
                    Fail("Native export source frame has no presentation timestamp.");
                }
                const double pts = timestamp != AV_NOPTS_VALUE ?
                    (timestamp - origin) * rate : std::max(seconds, 0.0);
                lastDecodedTime = pts;
                if(pairCallback) {
                    if(!canonicalSequenceValid || !std::isfinite(pts) || pts<0 ||
                        frame->width!=sourceWidth || frame->height!=sourceHeight ||
                        (frame->sample_aspect_ratio.num>0 && frame->sample_aspect_ratio.den>0 &&
                         frame->sample_aspect_ratio.num!=frame->sample_aspect_ratio.den))
                        Fail("Invalid optical flow presentation sequence.");
                    const double epsilon=std::min(1e-7,timebase*.01);
                    if(pts<=seconds+epsilon) {
                        api.av_frame_unref(lower.value);
                        CheckAv(api.av_frame_ref(lower.value,frame),"Retain preceding optical flow frame");
                        lowerPts=pts;
                        api.av_frame_unref(frame);
                        if(std::abs(pts-seconds)<=epsilon) {emitLower();return 0;}
                        continue;
                    }
                    emitLower();
                    const int depth=ConvertFrame(slot);
                    api.av_frame_unref(frame);
                    if(depth==1)Fail("Optical flow source slot busy.");
                    pairCallback(pairContext,1,pts,depth);
                    return 0;
                }
                if (strictExport ? pts < seconds-tolerance :
                    pts + (rate > 0 ? rate : 0.001) < seconds - 0.01) {
                    api.av_frame_unref(frame);
                    continue;
                }
                if(strictExport && (frame->width!=sourceWidth || frame->height!=sourceHeight)) {
                    api.av_frame_unref(frame);
                    Fail("Native export source dimensions changed during delivery.");
                }
                if(strictExport && (!std::isfinite(pts) ||
                    std::abs(pts-seconds)>tolerance ||
                    (frame->sample_aspect_ratio.num>0 && frame->sample_aspect_ratio.den>0 &&
                     frame->sample_aspect_ratio.num!=frame->sample_aspect_ratio.den))) {
                    api.av_frame_unref(frame);
                    Fail("Native export source frame does not match the requested PTS or square-pixel geometry.");
                }
                const int depth = ConvertFrame(slot);
                api.av_frame_unref(frame);
                if (depth == 1) {
                    // The selected frame has already been consumed from
                    // libavcodec. Re-seek on retry instead of skipping it.
                    if(outputCount==1) {forceSeek=true;convertedValid=false;}
                    return 1;
                }
                if(outputCount==1) {
                    lastRequest=seconds;
                    convertedPts=pts;
                    convertedDepth=depth;
                    convertedValid=true;
                }
                if(canonical && canonicalSequenceValid && timestamp!=AV_NOPTS_VALUE && std::isfinite(pts))
                    *canonicalPts=timestamp;
                if (actualSeconds) *actualSeconds = pts;
                if (bits) *bits = depth;
                return 0;
            }
            if (decoded != AVERROR(EAGAIN) && decoded != AVERROR_EOF)
                CheckAv(decoded, "avcodec_receive_frame");
            if (decoded == AVERROR_EOF) {
                if(pairCallback && lowerPts>=0) {emitLower();return 0;}
                return 1;
            }
            if (reachedEof) {
                // EAGAIN after draining is not a certified EOF bracket.
                return 1;
            }
            const auto readStart=std::chrono::steady_clock::now();
            const int read = api.av_read_frame(input, packet);
            inputWaitMs+=std::chrono::duration<double,std::milli>(
                std::chrono::steady_clock::now()-readStart).count();
            if (read < 0) {
                if(pairCallback && read!=AVERROR_EOF)CheckAv(read,"Read optical flow source");
                reachedEof = true;
                api.avcodec_send_packet(codec, nullptr); // drain delayed frames
                continue;
            }
            if (packet->stream_index != streamIndex) {
                api.av_packet_unref(packet);
                continue;
            }
            const int submitted = api.avcodec_send_packet(codec, packet);
            api.av_packet_unref(packet);
            if (submitted < 0)
                CheckAv(submitted, "avcodec_send_packet");
        }
        // A corrupt or long-GOP file must not trap the UI in an infinite loop.
        return 1;
    }
};
thread_local std::wstring lastError;

} // namespace

extern "C" {
// ABI version permits managed callers to reject stale native builds.
__declspec(dllexport) unsigned int __cdecl cv_gpu_abi() noexcept { return 3; }
static int OpenDecoderWithSlots(
    const wchar_t* path, int width, int height, void** result,
    unsigned int slots,int profile=0,bool exportRaster=false,bool taggedSdr=false) noexcept {
    if (!result) return -1;
    *result = nullptr;
    try {
        if (!path) Error("No video source path provided.");
        auto instance = std::make_unique<Decoder>();
        instance->Open(path, width, height, slots,profile,exportRaster,taggedSdr);
        *result = instance.release();
        lastError.clear();
        return 0;
    } catch (const std::exception& ex) {
        lastError = Utf16(ex.what());
        return -1;
    } catch (...) {
        lastError = L"Unexpected D3D11VA decoder initialization failure.";
        return -1;
    }
}
__declspec(dllexport) int __cdecl cv_gpu_open(
    const wchar_t* path,int width,int height,void** result) noexcept {
    return OpenDecoderWithSlots(path,width,height,result,kOutputs);
}
int __cdecl cv_gpu_open_compositor(
    const wchar_t* path,int width,int height,void** result) noexcept {
    return OpenDecoderWithSlots(path,width,height,result,1);
}
int __cdecl cv_gpu_open_hdr_compositor(const wchar_t* path,int width,int height,int profile,void** result) noexcept {
    return OpenDecoderWithSlots(path,width,height,result,1,profile);
}
int __cdecl cv_gpu_open_export_compositor(const wchar_t* path,int width,int height,int profile,void** result) noexcept {
    return OpenDecoderWithSlots(path,width,height,result,1,profile,true);
}
int __cdecl cv_gpu_open_mixed_hdr_source(const wchar_t* path,int width,int height,int profile,void** result) noexcept {
    return OpenDecoderWithSlots(path,width,height,result,1,profile,true,profile==0);
}
__declspec(dllexport) int __cdecl cv_gpu_decode(
    void* handle, double seconds, int slot, double* pts, int* depth) noexcept {
    if (!handle) return -1;
    try {
        auto* decoder = reinterpret_cast<Decoder*>(handle);
        return decoder->DecodeAt(seconds, static_cast<unsigned int>(slot),
            pts, depth);
    } catch (const std::exception& ex) {
        auto* decoder = reinterpret_cast<Decoder*>(handle);
        decoder->fatal=true;
        decoder->error = Utf16(ex.what());
        return -1;
    } catch (...) {
        reinterpret_cast<Decoder*>(handle)->fatal=true;
        reinterpret_cast<Decoder*>(handle)->error =
            L"Unknown D3D11VA driver/FFmpeg decoding failure.";
        return -1;
    }
}
// Private export-only decoder entry point: preview ABI and behaviour stay unchanged.
int __cdecl cv_gpu_decode_export(
    void* handle, double seconds, int slot, double* pts, int* depth) noexcept {
    if (!handle) return -1;
    try {
        return reinterpret_cast<Decoder*>(handle)->DecodeAt(seconds,
            static_cast<unsigned int>(slot),pts,depth,true);
    } catch (const std::exception& ex) {
        auto* decoder=reinterpret_cast<Decoder*>(handle);
        decoder->fatal=true;
        decoder->error=Utf16(ex.what());
        return -1;
    } catch (...) {
        reinterpret_cast<Decoder*>(handle)->fatal=true;
        return -1;
    }
}
// Internal exact presentation bracket API. Callback synchronously consumes
// each published keyed texture before the next conversion can overwrite it.
int __cdecl cv_gpu_decode_bracket(void* handle,double seconds,
    void (__cdecl *callback)(void*,int,double,int),void* context) noexcept {
    if(!handle || !callback)return -1;
    auto* decoder=reinterpret_cast<Decoder*>(handle);
    try {return decoder->DecodeAt(seconds,0,nullptr,nullptr,true,nullptr,callback,context);}
    catch(const std::exception& e) {decoder->fatal=true;decoder->error=Utf16(e.what());return -1;}
    catch(...) {decoder->fatal=true;return -1;}
}
// Internal scrub-only API. The raw timestamp identifies the selected
// frame of this immutable stream; INT64_MIN means no certified identity.
int __cdecl cv_gpu_decode_scrub(void* handle,double seconds,int slot,double* pts,
    int* depth,int strict,int64_t* identity) noexcept {
    if(!handle || !identity)return -1;
    try {
        return reinterpret_cast<Decoder*>(handle)->DecodeAt(seconds,
            static_cast<unsigned int>(slot),pts,depth,strict!=0,identity);
    } catch(const std::exception& ex) {
        auto* decoder=reinterpret_cast<Decoder*>(handle);
        decoder->fatal=true;
        decoder->error=Utf16(ex.what());
        return -1;
    } catch(...) {
        reinterpret_cast<Decoder*>(handle)->fatal=true;
        return -1;
    }
}
__declspec(dllexport) void* __cdecl cv_gpu_shared_handle(
    void* decoder, int slot) noexcept {
    if (!decoder || slot < 0) return nullptr;
    auto* instance=reinterpret_cast<Decoder*>(decoder);
    return static_cast<unsigned int>(slot)<instance->outputCount ?
        instance->output[slot].handle : nullptr;
}
__declspec(dllexport) const wchar_t* __cdecl cv_gpu_error(void* decoder) noexcept {
    return decoder
        ? reinterpret_cast<Decoder*>(decoder)->error.c_str()
        : lastError.c_str();
}
__declspec(dllexport) int __cdecl cv_gpu_surface_count(void* decoder) noexcept {
    return decoder ? static_cast<int>(reinterpret_cast<Decoder*>(decoder)->outputCount) : 0;
}
// Internal cross-translation-unit helpers. The standalone decoder ABI and
// ownership remain unchanged; standalone presentation never enters the pool.
bool __cdecl cv_gpu_pool_info(void* handle,LUID adapter,uint64_t* estimate) noexcept {
    return handle && reinterpret_cast<Decoder*>(handle)->PoolInfo(adapter,estimate);
}
double __cdecl cv_gpu_input_wait_ms(void* handle) noexcept {
    return handle ? reinterpret_cast<Decoder*>(handle)->inputWaitMs : 0;
}
bool __cdecl cv_gpu_prepare_reuse(void* handle) noexcept {
    return handle && reinterpret_cast<Decoder*>(handle)->PrepareReuse();
}
bool __cdecl cv_gpu_prepare_handoff(void* handle) noexcept {
    return handle && reinterpret_cast<Decoder*>(handle)->PrepareReuse(true);
}
// Decode on the decoder's own device, then return its single output slot
// to key zero. No compositor device, texture import or shader is needed.
int __cdecl cv_gpu_prepare_boundary(void* handle,double seconds,int strict) noexcept {
    if(!handle)return -1;
    if(seconds<0)return 0;
    double pts{};int depth{};
    const auto status=strict?cv_gpu_decode_export(handle,seconds,0,&pts,&depth):
        cv_gpu_decode(handle,seconds,0,&pts,&depth);
    if(status!=0)return status;
    auto* decoder=reinterpret_cast<Decoder*>(handle);
    auto& slot=decoder->output[0];
    if(!slot.mutex || slot.mutex->AcquireSync(1,50)!=S_OK) {
        decoder->fatal=true;return -1;
    }
    if(slot.mutex->ReleaseSync(0)!=S_OK || (strict && depth!=8)) {
        decoder->fatal=true;return -1;
    }
    return 0;
}
bool __cdecl cv_gpu_decoder_adapter(void* handle,LUID* luid) noexcept {
    if(!handle || !luid)return false;
    auto* decoder=reinterpret_cast<Decoder*>(handle);
    ComPtr<IDXGIDevice> dxgi;ComPtr<IDXGIAdapter> adapter;
    DXGI_ADAPTER_DESC desc{};
    if(!decoder->device || FAILED(decoder->device.As(&dxgi)) ||
       FAILED(dxgi->GetAdapter(&adapter)) || FAILED(adapter->GetDesc(&desc)))return false;
    *luid=desc.AdapterLuid;return true;
}
__declspec(dllexport) void __cdecl cv_gpu_close(void* decoder) noexcept {
    delete reinterpret_cast<Decoder*>(decoder);
}
}
