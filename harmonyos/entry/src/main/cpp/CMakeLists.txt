cmake_minimum_required(VERSION 3.5.0)
project(hcl_screen_spike)

set(CMAKE_CXX_STANDARD 17)

add_library(hcl_screen_spike SHARED screen_spike_napi.cpp)

target_link_libraries(hcl_screen_spike PUBLIC libace_napi.z.so libhilog_ndk.z.so libhitrace_ndk.z.so libnative_avscreen_capture.so libnative_media_venc.so libnative_media_codecbase.so libnative_media_core.so libnative_window.so)

add_library(hcl_screen SHARED screen_stream_napi.cpp)

target_link_libraries(hcl_screen PUBLIC libace_napi.z.so libhilog_ndk.z.so libhitrace_ndk.z.so libnative_avscreen_capture.so libnative_media_venc.so libnative_media_codecbase.so libnative_media_core.so libnative_window.so)
