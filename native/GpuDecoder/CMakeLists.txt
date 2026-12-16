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

add_library(CrypticVideoGpuDecode SHARED GpuDecoder.cpp GpuCompositor.cpp GpuOpticalFlow.cpp)
target_compile_features(CrypticVideoGpuDecode PRIVATE cxx_std_20)
target_compile_definitions(CrypticVideoGpuDecode PRIVATE
    WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
# SYSTEM: FFmpeg's own headers (e.g. libavutil/common.h C4244) are third-party
# code; MSVC compiles them with /external:W0 so only our warnings are reported.
target_include_directories(CrypticVideoGpuDecode SYSTEM PRIVATE "${FFMPEG_INCLUDE_DIR}")
target_link_libraries(CrypticVideoGpuDecode PRIVATE d3d11 dxgi d3dcompiler windowscodecs ole32 bcrypt d2d1 dxguid)
set_target_properties(CrypticVideoGpuDecode PROPERTIES
    OUTPUT_NAME "CrypticVideo.GpuDecode"
    WINDOWS_EXPORT_ALL_SYMBOLS OFF)
if(MSVC)
    target_compile_options(CrypticVideoGpuDecode PRIVATE /W4 /EHsc /permissive-)
endif()


option(BUILD_GPU_SMOKE "Build the optional native D3D11VA smoke-test executable" OFF)
if(BUILD_GPU_SMOKE)
    add_executable(ShaderCompileSmoke ShaderCompileSmoke.cpp)
    target_compile_features(ShaderCompileSmoke PRIVATE cxx_std_20)
    target_compile_definitions(ShaderCompileSmoke PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    target_link_libraries(ShaderCompileSmoke PRIVATE d3dcompiler)
    set_target_properties(ShaderCompileSmoke PROPERTIES OUTPUT_NAME "CrypticVideo.ShaderCompileSmoke")

    add_executable(OpticalFlowSmoke OpticalFlowSmoke.cpp GpuOpticalFlow.cpp)
    target_compile_features(OpticalFlowSmoke PRIVATE cxx_std_20)
    target_compile_definitions(OpticalFlowSmoke PRIVATE WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    target_link_libraries(OpticalFlowSmoke PRIVATE d3d11 d3dcompiler dxgi)
    set_target_properties(OpticalFlowSmoke PROPERTIES OUTPUT_NAME "CrypticVideo.OpticalFlowSmoke")

    add_executable(GpuCompositeSmoke CompositorSmokeTest.cpp)
    target_compile_features(GpuCompositeSmoke PRIVATE cxx_std_20)
    target_compile_definitions(GpuCompositeSmoke PRIVATE
        WIN32_LEAN_AND_MEAN NOMINMAX UNICODE _UNICODE)
    target_link_libraries(GpuCompositeSmoke PRIVATE CrypticVideoGpuDecode d3d11 dxgi windowscodecs ole32)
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

# Optional deployment into the editor's output folder. Unset by default (and by
# scripts/Build-GpuDecoder.ps1, which copies the DLL itself); the Visual Studio
# solution from scripts/New-VisualStudioSolution.ps1 sets it so one Build in
# Visual Studio leaves a complete gpu-native folder beside CrypticVideo.exe.
# The deploy target has no outputs, so it runs on every build and restores the
# folder even when bin\ was deleted while the DLL itself was up to date.
set(CRYPTICVIDEO_GPU_DEPLOY_DIR "" CACHE STRING
    "Folder to copy the native GPU module into after each build; may use generator expressions such as $<CONFIG>")
set(CRYPTICVIDEO_GPU_RUNTIME_DIR "" CACHE PATH
    "Staged pinned FFmpeg shared runtime (DLLs, version stamp, notices) deployed beside the module")
if(CRYPTICVIDEO_GPU_DEPLOY_DIR)
    set(_deploy_targets CrypticVideoGpuDecode)
    if(BUILD_GPU_SMOKE)
        list(APPEND _deploy_targets GpuCompositeSmoke GpuDecodeSmoke)
    endif()
    set(_deploy_files)
    foreach(_target IN LISTS _deploy_targets)
        list(APPEND _deploy_files "$<TARGET_FILE:${_target}>")
    endforeach()
    set(_runtime_copy)
    if(CRYPTICVIDEO_GPU_RUNTIME_DIR)
        if(CMAKE_VERSION VERSION_LESS 3.26)
            set(_copy_directory copy_directory)
        else()
            set(_copy_directory copy_directory_if_different)
        endif()
        set(_runtime_copy COMMAND "${CMAKE_COMMAND}" -E ${_copy_directory}
            "${CRYPTICVIDEO_GPU_RUNTIME_DIR}" "${CRYPTICVIDEO_GPU_DEPLOY_DIR}")
    endif()
    add_custom_target(CrypticVideoGpuDeploy ALL
        COMMAND "${CMAKE_COMMAND}" -E make_directory "${CRYPTICVIDEO_GPU_DEPLOY_DIR}"
        ${_runtime_copy}
        COMMAND "${CMAKE_COMMAND}" -E copy_if_different ${_deploy_files} "${CRYPTICVIDEO_GPU_DEPLOY_DIR}"
        COMMENT "Deploying native GPU module to the editor's gpu-native folder"
        VERBATIM)
    add_dependencies(CrypticVideoGpuDeploy ${_deploy_targets})
endif()
