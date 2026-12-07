# SoundSocket mic plug-in (Windows only). Built by GitHub Actions on Windows:
#   cmake -S micplugin -B micplugin/build -A x64
#   cmake --build micplugin/build --config Release
cmake_minimum_required(VERSION 3.20)
project(SoundSocketMic LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# Static C++ runtime, so the audio engine doesn't need any extra runtime installed.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_library(SoundSocketMic SHARED src/SoundSocketMic.cpp src/SoundSocketMic.def)
target_compile_definitions(SoundSocketMic PRIVATE UNICODE _UNICODE NOMINMAX)
target_compile_options(SoundSocketMic PRIVATE /W4 /permissive-)
target_link_libraries(SoundSocketMic PRIVATE ole32 advapi32 uuid)
