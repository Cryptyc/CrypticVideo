#pragma once
// Optional same-adapter D3D11 -> NV12/P010 hardware export. No CPU video frames.
// This header is included by GpuCompositor.cpp; preview ABI remains 7.
#include <d3d11_1.h>
#include <filesystem>
#include <cerrno>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/opt.h>
#include <libavutil/mastering_display_metadata.h>
}

namespace cvexport {
using Microsoft::WRL::ComPtr;

inline void Hr(HRESULT hr, const char* operation) {
    if (FAILED(hr)) throw std::runtime_error(std::string(operation) +
        " (HRESULT " + std::to_string(static_cast<unsigned>(hr)) + ")");
}
inline void Av(int result, const char* operation) {
    if (result < 0) throw std::runtime_error(std::string(operation) +
        " (FFmpeg " + std::to_string(result) + ")");
}
inline std::filesystem::path ModuleDirectory() {
    HMODULE self{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
            GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&ModuleDirectory), &self))
        throw std::runtime_error("Cannot locate native export module.");
    std::wstring path(32768, L'\0');
    const DWORD count = GetModuleFileNameW(self, path.data(),
        static_cast<DWORD>(path.size()));
    if (!count || count >= path.size())
        throw std::runtime_error("Cannot locate pinned FFmpeg runtime.");
    path.resize(count);
    return std::filesystem::path(path).parent_path();
}
struct Module {
    HMODULE value{};
    explicit Module(const wchar_t* name) {
        const auto path = ModuleDirectory() / name;
        value = LoadLibraryExW(path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!value) throw std::runtime_error("Pinned FFmpeg export runtime unavailable.");
    }
    ~Module() { if (value) FreeLibrary(value); }
    Module(const Module&) = delete;
    template<class T> T Bind(const char* name) const {
        auto fn = reinterpret_cast<T>(GetProcAddress(value, name));
        if (!fn) throw std::runtime_error(std::string("Missing FFmpeg export: ") + name);
        return fn;
    }
};
struct Api {
    Module util{L"avutil-61.dll"}, codec{L"avcodec-63.dll"}, format{L"avformat-63.dll"};
#define CV_EXPORT_BIND(module, fn) decltype(&::fn) fn = module.Bind<decltype(&::fn)>(#fn)
    CV_EXPORT_BIND(util, avutil_version);
    CV_EXPORT_BIND(codec, avcodec_version);
    CV_EXPORT_BIND(format, avformat_version);
    CV_EXPORT_BIND(util, av_hwdevice_ctx_alloc);
    CV_EXPORT_BIND(util, av_hwdevice_ctx_init);
    CV_EXPORT_BIND(util, av_hwframe_ctx_alloc);
    CV_EXPORT_BIND(util, av_hwframe_ctx_init);
    CV_EXPORT_BIND(util, av_hwframe_get_buffer);
    CV_EXPORT_BIND(util, av_hwdevice_ctx_create_derived);
    CV_EXPORT_BIND(util, av_hwframe_ctx_create_derived);
    CV_EXPORT_BIND(util, av_hwframe_map);
    CV_EXPORT_BIND(util, av_frame_copy_props);
    CV_EXPORT_BIND(util, av_buffer_ref);
    CV_EXPORT_BIND(util, av_buffer_unref);
    CV_EXPORT_BIND(util, av_frame_alloc);
    CV_EXPORT_BIND(util, av_frame_unref);
    CV_EXPORT_BIND(util, av_frame_free);
    CV_EXPORT_BIND(util, av_content_light_metadata_create_side_data);
    CV_EXPORT_BIND(util, av_opt_set);
    CV_EXPORT_BIND(codec, avcodec_find_encoder_by_name);
    CV_EXPORT_BIND(codec, avcodec_alloc_context3);
    CV_EXPORT_BIND(codec, avcodec_open2);
    CV_EXPORT_BIND(codec, avcodec_free_context);
    CV_EXPORT_BIND(codec, avcodec_parameters_from_context);
    CV_EXPORT_BIND(codec, avcodec_send_frame);
    CV_EXPORT_BIND(codec, avcodec_receive_packet);
    CV_EXPORT_BIND(codec, av_packet_alloc);
    CV_EXPORT_BIND(codec, av_packet_free);
    CV_EXPORT_BIND(codec, av_packet_unref);
    CV_EXPORT_BIND(codec, av_packet_rescale_ts);
    CV_EXPORT_BIND(format, avformat_alloc_output_context2);
    CV_EXPORT_BIND(format, avformat_new_stream);
    CV_EXPORT_BIND(format, avformat_write_header);
    CV_EXPORT_BIND(format, av_interleaved_write_frame);
    CV_EXPORT_BIND(format, av_write_trailer);
    CV_EXPORT_BIND(format, avio_open);
    CV_EXPORT_BIND(format, avio_closep);
    CV_EXPORT_BIND(format, avformat_free_context);
#undef CV_EXPORT_BIND
    Api() {
        if ((avutil_version() >> 16) != 61 ||
            (avcodec_version() >> 16) != 63 || (avformat_version() >> 16) != 63)
            throw std::runtime_error("Native export requires FFmpeg 9 shared ABI.");
    }
};
inline std::string Utf8(const wchar_t* path) {
    if (!path || !*path) throw std::runtime_error("Missing native export path.");
    const int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS,
        path, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) throw std::runtime_error("Invalid native export path.");
    std::string result(n, '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS,
        path, -1, result.data(), n, nullptr, nullptr))
        throw std::runtime_error("Invalid native export path.");
    result.pop_back();
    return result;
}

class Encoder {
    Api api;
    AVBufferRef* hwDevice{};
    AVBufferRef* hwFrames{};
    AVBufferRef* qsvDevice{};
    AVBufferRef* qsvFrames{};
    AVFrame* mapped{};
    bool qsv{}, amf{};
    AVCodecContext* codec{};
    AVFormatContext* mux{};
    AVStream* stream{};
    AVFrame* frame{};
    AVPacket* packet{};
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext1> context;
    ComPtr<ID3D11VideoProcessorEnumerator> enumerator;
    ComPtr<ID3D11VideoProcessor> processor;
    int width{}, height{}, profile{}, maxCll{}, maxFall{};
    int64_t submitted{}, written{};
    bool finished{};
    void Release() noexcept {
        if (mapped) api.av_frame_free(&mapped);
        if (frame) api.av_frame_free(&frame);
        if (packet) api.av_packet_free(&packet);
        if (codec) api.avcodec_free_context(&codec);
        if (qsvFrames) api.av_buffer_unref(&qsvFrames);
        if (qsvDevice) api.av_buffer_unref(&qsvDevice);
        if (hwFrames) api.av_buffer_unref(&hwFrames);
        if (hwDevice) api.av_buffer_unref(&hwDevice);
        if (mux) {
            if (mux->pb) api.avio_closep(&mux->pb);
            api.avformat_free_context(mux);
            mux = nullptr;
        }
    }
    void Drain(bool flushing) {
        for (;;) {
            const int status = api.avcodec_receive_packet(codec, packet);
            if (status == AVERROR_EOF) {
                if (!flushing) throw std::runtime_error("Unexpected native encoder EOF.");
                return;
            }
            if (status == AVERROR(EAGAIN)) {
                if (flushing) throw std::runtime_error("Native encoder flush did not drain.");
                return;
            }
            Av(status, "Receive hardware packet");
            // With B-frames disabled, every submitted frame must produce
            // exactly one packet at the requested integer PTS. Merely
            // counting packets cannot detect duplicate or missing timestamps.
            if (packet->pts != written || packet->dts != written ||
                written >= submitted) {
                api.av_packet_unref(packet);
                throw std::runtime_error("Native hardware packet timestamps are not contiguous.");
            }
            packet->duration = 1;
            api.av_packet_rescale_ts(packet, codec->time_base, stream->time_base);
            packet->stream_index = stream->index;
            const int result = api.av_interleaved_write_frame(mux, packet);
            api.av_packet_unref(packet);
            Av(result, "Write native video packet");
            ++written;
        }
    }
public:
    Encoder(ID3D11Device* device, ID3D11DeviceContext* immediate,
        int w, int h, const wchar_t* path, int codecKind, int rateNum, int rateDen, int kbps,
        int hdrProfile=0,int cll=0,int fall=0)
        : width(w), height(h), profile(hdrProfile), maxCll(cll), maxFall(fall) {
        try {
            if (rateNum <= 0 || rateDen <= 0 || kbps <= 0 || (codecKind < 0 || codecKind > 2) ||
                profile<0 || profile>2 || (profile && codecKind != 1) || cll<0 || cll>10000 || fall<0 || fall>cll)
                throw std::runtime_error("Invalid native export settings.");
            // Match the actual compositor device, never the system default
            // adapter or a CPU-uploaded frame. Unknown adapters fail closed.
            ComPtr<IDXGIDevice> dxgi;
            ComPtr<IDXGIAdapter> adapter;
            DXGI_ADAPTER_DESC identity{};
            Hr(device->QueryInterface(IID_PPV_ARGS(&dxgi)), "Query export DXGI device");
            Hr(dxgi->GetAdapter(&adapter), "Get export adapter");
            Hr(adapter->GetDesc(&identity), "Identify export adapter");
            qsv = identity.VendorId == 0x8086;
            amf = identity.VendorId == 0x1002;
            if (!qsv && !amf && identity.VendorId != 0x10de)
                throw std::runtime_error("No native encoder for this GPU adapter.");
            // The video processor explicitly converts full-range RGB Rec.709
            // to limited-range NV12 Rec.709. No staging texture or Map.
            Hr(device->QueryInterface(IID_PPV_ARGS(&video)), "D3D11 video device");
            Hr(immediate->QueryInterface(IID_PPV_ARGS(&context)), "D3D11 video context 1");
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
            desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            desc.InputFrameRate = {static_cast<UINT>(rateNum), static_cast<UINT>(rateDen)};
            desc.OutputFrameRate = desc.InputFrameRate;
            desc.InputWidth = desc.OutputWidth = static_cast<UINT>(w);
            desc.InputHeight = desc.OutputHeight = static_cast<UINT>(h);
            desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
            Hr(video->CreateVideoProcessorEnumerator(&desc, &enumerator),
                "Create export video processor enumerator");
            ComPtr<ID3D11VideoProcessorEnumerator1> colour;
            Hr(enumerator.As(&colour), "Query explicit colour conversion support");
            BOOL supported = FALSE;
            const auto rgbFormat=profile?DXGI_FORMAT_R10G10B10A2_UNORM:DXGI_FORMAT_B8G8R8A8_UNORM;
            const auto yuvFormat=profile?DXGI_FORMAT_P010:DXGI_FORMAT_NV12;
            const auto rgbSpace=profile?DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020:DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709;
            // The export compositor holds original transfer-encoded RGB.
            // HLG uses a PQ-labelled matrix carrier with matching transfer
            // on the decoder and encoder VPs, not a driver HLG/PQ transform.
            // Codec and container metadata below remain genuine HLG.
            const auto yuvSpace=profile==2?DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_TOPLEFT_P2020:
                profile==1?DXGI_COLOR_SPACE_YCBCR_STUDIO_G2084_LEFT_P2020:DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709;
            Hr(colour->CheckVideoProcessorFormatConversion(rgbFormat,rgbSpace,yuvFormat,yuvSpace,
                &supported), "Check explicit export colour conversion");
            if (!supported) throw std::runtime_error("GPU cannot convert to requested export YUV format/colour space.");
            Hr(video->CreateVideoProcessor(enumerator.Get(), 0, &processor),
                "Create export video processor");
            context->VideoProcessorSetStreamFrameFormat(processor.Get(), 0,
                D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
            context->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
            context->VideoProcessorSetStreamColorSpace1(processor.Get(), 0,
                rgbSpace);
            context->VideoProcessorSetOutputColorSpace1(processor.Get(),yuvSpace);
            const RECT rect{0, 0, w, h};
            context->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &rect);
            context->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &rect);
            context->VideoProcessorSetOutputTargetRect(processor.Get(), TRUE, &rect);

            // FFmpeg and the hardware encoder receive the compositor's actual device, not
            // a separately selected adapter or a CPU-uploaded AVFrame.
            hwDevice = api.av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
            if (!hwDevice) throw std::runtime_error("Cannot allocate D3D11 export device context.");
            auto* deviceCtx = reinterpret_cast<AVHWDeviceContext*>(hwDevice->data);
            auto* d3d = static_cast<AVD3D11VADeviceContext*>(deviceCtx->hwctx);
            device->AddRef();
            d3d->device = device;
            Av(api.av_hwdevice_ctx_init(hwDevice), "Initialise D3D11 export device");
            hwFrames = api.av_hwframe_ctx_alloc(hwDevice);
            if (!hwFrames) throw std::runtime_error("Cannot allocate D3D11 encoder frame context.");
            auto* frames = reinterpret_cast<AVHWFramesContext*>(hwFrames->data);
            frames->format = AV_PIX_FMT_D3D11;
            frames->sw_format = profile?AV_PIX_FMT_P010LE:AV_PIX_FMT_NV12;
            // QSV surface allocation requires aligned coded dimensions;
            // the video processor target rect and codec crop remain w x h.
            frames->width = qsv ? (w + 31) & ~31 : w;
            frames->height = qsv ? (h + 31) & ~31 : h;
            // Independent encoder surfaces: encoders can retain references until
            // packets drain without preventing the compositor slot recycling.
            frames->initial_pool_size = 0;
            auto* d3dFrames = static_cast<AVD3D11VAFramesContext*>(frames->hwctx);
            d3dFrames->BindFlags = D3D11_BIND_RENDER_TARGET;
            Av(api.av_hwframe_ctx_init(hwFrames), "Initialise NV12 encoder surfaces");

            if (qsv) {
                // Derive Quick Sync from the compositor device and map the
                // converted D3D11 texture directly; no staging/upload path.
                Av(api.av_hwdevice_ctx_create_derived(&qsvDevice, AV_HWDEVICE_TYPE_QSV,
                    hwDevice, 0), "Derive same-adapter Quick Sync device");
                Av(api.av_hwframe_ctx_create_derived(&qsvFrames, AV_PIX_FMT_QSV,
                    qsvDevice, hwFrames, AV_HWFRAME_MAP_READ | AV_HWFRAME_MAP_DIRECT),
                    "Derive direct Quick Sync frame context");
            }
            const std::string name = std::string(codecKind == 2 ? "av1" : codecKind == 1 ? "hevc" : "h264") +
                (qsv ? "_qsv" : amf ? "_amf" : "_nvenc");
            const auto* implementation = api.avcodec_find_encoder_by_name(name.c_str());
            if (!implementation) throw std::runtime_error("Pinned FFmpeg has no encoder: " + name);
            codec = api.avcodec_alloc_context3(implementation);
            if (!codec) throw std::runtime_error("Cannot allocate hardware encoder context.");
            const auto filename = Utf8(path);
            Av(api.avformat_alloc_output_context2(&mux, nullptr, "mp4", filename.c_str()),
                "Allocate native MP4 muxer");
            if (!mux) throw std::runtime_error("Cannot allocate native MP4 muxer.");
            codec->width = w; codec->height = h;
            codec->time_base = {rateDen, rateNum};
            codec->framerate = {rateNum, rateDen};
            codec->sample_aspect_ratio = {1, 1};
            codec->pix_fmt = qsv ? AV_PIX_FMT_QSV : AV_PIX_FMT_D3D11;
            codec->hw_frames_ctx = api.av_buffer_ref(qsv ? qsvFrames : hwFrames);
            if (!codec->hw_frames_ctx) throw std::runtime_error("Cannot retain encoder frame context.");
            codec->bit_rate = static_cast<int64_t>(kbps) * 1000;
            codec->gop_size = (std::max)(1, static_cast<int>(std::lround(
                2.0 * rateNum / rateDen)));
            codec->max_b_frames = 0;
            codec->color_primaries = profile?AVCOL_PRI_BT2020:AVCOL_PRI_BT709;
            codec->color_trc = profile==2?AVCOL_TRC_ARIB_STD_B67:profile==1?AVCOL_TRC_SMPTE2084:AVCOL_TRC_BT709;
            codec->colorspace = profile?AVCOL_SPC_BT2020_NCL:AVCOL_SPC_BT709;
            codec->color_range = AVCOL_RANGE_MPEG;
            codec->chroma_sample_location = profile==2?AVCHROMA_LOC_TOPLEFT:AVCHROMA_LOC_LEFT;
            if(profile) Av(api.av_opt_set(codec->priv_data,"profile","main10",0),"Select HEVC Main10");
            if (mux->oformat->flags & AVFMT_GLOBALHEADER) codec->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
            if (qsv) {
                Av(api.av_opt_set(codec->priv_data, "async_depth", "1", 0), "Bound Quick Sync queue");
            } else if (!amf) {
                Av(api.av_opt_set(codec->priv_data, "surfaces", "8", 0), "Bound NVENC surfaces");
                Av(api.av_opt_set(codec->priv_data, "rc-lookahead", "0", 0), "Disable NVENC lookahead");
            }
            Av(api.avcodec_open2(codec, implementation, nullptr), "Open same-adapter hardware encoder");
            stream = api.avformat_new_stream(mux, nullptr);
            if (!stream) throw std::runtime_error("Cannot create native MP4 stream.");
            stream->time_base = codec->time_base;
            stream->avg_frame_rate = codec->framerate;
            Av(api.avcodec_parameters_from_context(stream->codecpar, codec), "Copy hardware encoder parameters");
            if (codecKind == 1) stream->codecpar->codec_tag = MKTAG('h','v','c','1');
            if (codecKind == 2) stream->codecpar->codec_tag = MKTAG('a','v','0','1');
            Av(api.avio_open(&mux->pb, filename.c_str(), AVIO_FLAG_WRITE), "Open native MP4");
            Av(api.avformat_write_header(mux, nullptr), "Write native MP4 header");
            frame = api.av_frame_alloc();
            packet = api.av_packet_alloc();
            if (qsv) mapped = api.av_frame_alloc();
            if (!frame || !packet || (qsv && !mapped))
                throw std::runtime_error("Cannot allocate export frame or packet.");
        } catch (...) { Release(); throw; }
    }
    ~Encoder() { Release(); }
    Encoder(const Encoder&) = delete;

    // Called while the compositor owns key 1. Caller fences the conversion
    // before releasing that key, then submits the independent NV12 frame.
    void Convert(ID3D11Texture2D* source) {
        if (finished) throw std::runtime_error("Native encoder already finished.");
        // All backends must make progress within a bounded number of
        // outstanding frames. Fail rather than grow an unbounded GPU pool.
        if (submitted - written >= 16)
            throw std::runtime_error("Native encoder exceeded its in-flight frame budget.");
        api.av_frame_unref(frame);
        Av(api.av_hwframe_get_buffer(hwFrames, frame, 0), "Allocate GPU encoder frame");
        auto* target = reinterpret_cast<ID3D11Texture2D*>(frame->data[0]);
        if (!target || frame->data[1])
            throw std::runtime_error("Unexpected NV12 encoder texture layout.");
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inputDesc{};
        inputDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorInputView> input;
        Hr(video->CreateVideoProcessorInputView(source, enumerator.Get(), &inputDesc, &input),
            "Create BGRA video processor input");
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outputDesc{};
        outputDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> output;
        Hr(video->CreateVideoProcessorOutputView(target, enumerator.Get(), &outputDesc, &output),
            "Create NV12 video processor output");
        D3D11_VIDEO_PROCESSOR_STREAM streamInput{};
        streamInput.Enable = TRUE;
        streamInput.pInputSurface = input.Get();
        Hr(context->VideoProcessorBlt(processor.Get(), output.Get(), 0, 1, &streamInput),
            "Convert GPU frame to NV12");
    }
    void Submit(int64_t index) {
        if (finished || index != submitted)
            throw std::runtime_error("Non-contiguous native export frame index.");
        frame->width = width;
        frame->height = height;
        frame->pts = index;
        frame->duration = 1;
        frame->color_range = AVCOL_RANGE_MPEG;
        frame->color_primaries = codec->color_primaries;
        frame->color_trc = codec->color_trc;
        frame->colorspace = codec->colorspace;
        frame->chroma_location = codec->chroma_sample_location;
        if(profile==1 && (maxCll || maxFall)) {
            auto* light=api.av_content_light_metadata_create_side_data(frame);
            if(!light) throw std::runtime_error("Cannot attach HDR10 content light metadata.");
            light->MaxCLL=static_cast<unsigned>(maxCll);
            light->MaxFALL=static_cast<unsigned>(maxFall);
        }
        AVFrame* input = frame;
        if (qsv) {
            api.av_frame_unref(mapped);
            mapped->format = AV_PIX_FMT_QSV;
            mapped->hw_frames_ctx = api.av_buffer_ref(qsvFrames);
            if (!mapped->hw_frames_ctx) throw std::runtime_error("Cannot retain Quick Sync frame context.");
            Av(api.av_hwframe_map(mapped, frame, AV_HWFRAME_MAP_READ | AV_HWFRAME_MAP_DIRECT),
                "Map D3D11 texture directly to Quick Sync");
            Av(api.av_frame_copy_props(mapped, frame), "Copy mapped frame timing and colour");
            input = mapped;
        }
        Av(api.avcodec_send_frame(codec, input), "Submit hardware video frame");
        if (mapped) api.av_frame_unref(mapped);
        api.av_frame_unref(frame);
        ++submitted;
        Drain(false);
    }
    void Finish(int64_t expected) {
        if (finished || submitted != expected || expected <= 0)
            throw std::runtime_error("Native export submitted wrong number of frames.");
        Av(api.avcodec_send_frame(codec, nullptr), "Flush hardware encoder");
        Drain(true);
        if (written != expected)
            throw std::runtime_error("Native export encoded wrong number of frames.");
        Av(api.av_write_trailer(mux), "Write native MP4 trailer");
        Av(api.avio_closep(&mux->pb), "Close native MP4");
        finished = true;
    }
};
} // namespace cvexport
