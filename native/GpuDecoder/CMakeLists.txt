cmake_minimum_required(VERSION 3.24)
project(CrypticVideoGpuDecode LANGUAGES CXX)

# The decoder uses FFmpeg 9 shared headers, but resolves library symbols
# dynamically to avoid depending on MinGW import libraries in MSVC builds.
# This is an OPTIONAL Windows-only native module, built separately from the
# existing .NET/FFmpeg-executable editor. No CI or build checks are added.
if(NOT WIN32)
    message(FATAL_ERROR "Phase 3 native GPU decoding requires Windows/D3D11.")
endif()
if(NOT DEFINED FFMPEG_INCLUDE_DIR OR
   NOT EXISTS "${FFMPEG_INCLUDE_DIR}/libavcodec/avcodec.h")
    message(FATAL_ERROR "Set FFMPEG_INCLUDE_DIR to FFmpeg 9 shared-build include folder.")
endif()

add_library(CrypticVideoGpuDecode SHARED GpuDecoder.cpp GpuCompositor.cpp)
target_compile_features(CrypticVideoGpuDecode PRIVATE cxx_std_20)
target_compile_definitions(CrypticVideoGpuDecode PRIVATE
    WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
target_include_directories(CrypticVideoGpuDecode PRIVATE "${FFMPEG_INCLUDE_DIR}")
target_link_libraries(CrypticVideoGpuDecode PRIVATE d3d11 dxgi d3dcompiler windowscodecs ole32)
set_target_properties(CrypticVideoGpuDecode PROPERTIES
    OUTPUT_NAME "CrypticVideo.GpuDecode"
    WINDOWS_EXPORT_ALL_SYMBOLS OFF)
if(MSVC)
    target_compile_options(CrypticVideoGpuDecode PRIVATE /W4 /EHsc /permissive-)
endif()


option(BUILD_GPU_SMOKE "Build the optional native D3D11VA smoke-test executable" OFF)
if(BUILD_GPU_SMOKE)
    add_executable(GpuCompositeSmoke CompositorSmokeTest.cpp)
    target_compile_features(GpuCompositeSmoke PRIVATE cxx_std_20)
    target_compile_definitions(GpuCompositeSmoke PRIVATE
        WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    target_link_libraries(GpuCompositeSmoke PRIVATE CrypticVideoGpuDecode d3d11 dxgi)
    set_target_properties(GpuCompositeSmoke PROPERTIES
        OUTPUT_NAME "CrypticVideo.GpuCompositeSmoke")

    add_executable(GpuDecodeSmoke SmokeTest.cpp)
    target_compile_features(GpuDecodeSmoke PRIVATE cxx_std_20)
    target_compile_definitions(GpuDecodeSmoke PRIVATE
        WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    target_link_libraries(GpuDecodeSmoke PRIVATE CrypticVideoGpuDecode)
    set_target_properties(GpuDecodeSmoke PROPERTIES
        OUTPUT_NAME "CrypticVideo.GpuDecodeSmoke")
endif()
