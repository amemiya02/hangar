cmake_minimum_required(VERSION 3.25)
project(HangarShim LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(MSVC)
    # Static CRT linkage (/MT) with zero-bloat Win32 entry (~8-20 KB self-contained PE binaries).
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

    string(REPLACE "/O2" "" CMAKE_CXX_FLAGS_RELEASE "${CMAKE_CXX_FLAGS_RELEASE}")
    string(REPLACE "/Ob2" "" CMAKE_CXX_FLAGS_RELEASE "${CMAKE_CXX_FLAGS_RELEASE}")
    string(REPLACE "/EHsc" "" CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS}")

    add_compile_options(
        /W4
        /WX
        /permissive-
        /utf-8
        /EHs-c-
        /GR-
        /GS-
        /DUNICODE
        /D_UNICODE
        /DWIN32_LEAN_AND_MEAN
        /DNOMINMAX
        /D_HAS_EXCEPTIONS=0
        $<$<CONFIG:Release>:/O1>
        $<$<CONFIG:Release>:/Os>
        $<$<CONFIG:Release>:/Gy>
        $<$<CONFIG:Release>:/Gw>
    )

    add_link_options(
        /MANIFEST:NO
        /NODEFAULTLIB
        $<$<CONFIG:Release>:/OPT:REF>
        $<$<CONFIG:Release>:/OPT:ICF>
        $<$<CONFIG:Release>:/INCREMENTAL:NO>
        $<$<CONFIG:Release>:/DEBUG:NONE>
    )
endif()

add_executable(hangar-shim-cli
    src/shim_common.hpp
    src/shim_common.cpp
    src/shim_cli.cpp
)
target_include_directories(hangar-shim-cli PRIVATE src)
target_link_libraries(hangar-shim-cli PRIVATE kernel32)
if(MSVC)
    target_link_options(hangar-shim-cli PRIVATE /SUBSYSTEM:CONSOLE /ENTRY:hangar_cli_entry)
endif()

add_executable(hangar-shim-gui WIN32
    src/shim_common.hpp
    src/shim_common.cpp
    src/shim_gui.cpp
)
target_include_directories(hangar-shim-gui PRIVATE src)
target_link_libraries(hangar-shim-gui PRIVATE kernel32)
if(MSVC)
    target_link_options(hangar-shim-gui PRIVATE /SUBSYSTEM:WINDOWS /ENTRY:hangar_gui_entry)
endif()
