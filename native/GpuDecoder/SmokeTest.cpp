// Optional local Windows smoke test. No FFmpeg CLI filtergraph or Avalonia
// surface is required. Validates dynamic library loading, D3D11VA codec,
// GPU conversion, distinct shared texture handles and bounded pool size.
// Build with -DBUILD_GPU_SMOKE=ON and run from gpu-native beside FFmpeg DLLs.
#include <windows.h>
#include <cstdio>
#include <cwchar>
#include <cstdlib>

extern "C" {
__declspec(dllimport) unsigned int __cdecl cv_gpu_abi() noexcept;
__declspec(dllimport) int __cdecl cv_gpu_open(
    const wchar_t*, int, int, void**) noexcept;
__declspec(dllimport) int __cdecl cv_gpu_decode(
    void*, double, int, double*, int*) noexcept;
__declspec(dllimport) void* __cdecl cv_gpu_shared_handle(void*, int) noexcept;
__declspec(dllimport) int __cdecl cv_gpu_surface_count(void*) noexcept;
__declspec(dllimport) const wchar_t* __cdecl cv_gpu_error(void*) noexcept;
__declspec(dllimport) void __cdecl cv_gpu_close(void*) noexcept;
}
int wmain(int argc, wchar_t** argv) {
    if (argc != 2) {
        std::fputs("Usage: CrypticVideo.GpuDecodeSmoke.exe video.mp4\n", stderr);
        return 2;
    }
    if (cv_gpu_abi() != 3) {
        std::fputs("Native D3D11VA decoder ABI mismatch.\n", stderr);
        return 3;
    }
    void* decoder = nullptr;
    if (cv_gpu_open(argv[1], 960, 540, &decoder) != 0) {
        std::fwprintf(stderr, L"D3D11VA unavailable: %ls\n", cv_gpu_error(nullptr));
        return 4;
    }
    int result = 0;
    if (cv_gpu_surface_count(decoder) != 3) {
        std::fputs("Expected exactly three pooled GPU output surfaces.\n", stderr);
        result = 5;
    } else {
        void* handles[3]{};
        double previous = -1;
        for (int slot = 0; slot < 3; ++slot) {
            handles[slot] = cv_gpu_shared_handle(decoder, slot);
            double pts = 0;
            int depth = 0;
            if (!handles[slot] ||
                cv_gpu_decode(decoder, slot * 0.14, slot, &pts, &depth) != 0) {
                std::fwprintf(stderr, L"Hardware frame %d unavailable: %ls\n",
                    slot, cv_gpu_error(decoder));
                result = 6;
                break;
            }
            if (depth != 8 && depth != 10 || pts < previous) {
                std::fputs("Invalid decoded bit depth or timestamp ordering.\n", stderr);
                result = 7;
                break;
            }
            std::printf("GPU slot %d: pts %.3f sec, %d-bit NV12/P010 converted to BGRA8\n",
                slot, pts, depth);
            previous = pts;
        }
        if (result == 0 &&
            (handles[0] == handles[1] || handles[1] == handles[2] ||
             handles[0] == handles[2])) {
            std::fputs("Output pool aliasing detected.\n", stderr);
            result = 8;
        }
    }
    cv_gpu_close(decoder);
    if (result == 0) std::puts("GPU-native decoder smoke test PASSED.");
    return result;
}
