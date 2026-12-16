cmake_minimum_required(VERSION 3.24)

# The version lives in ../Directory.Build.props, shared with the .NET projects.
set(ESPMON_VERSION_FILE "${CMAKE_CURRENT_SOURCE_DIR}/../Directory.Build.props")
file(READ "${ESPMON_VERSION_FILE}" ESPMON_PROPS)
string(REGEX MATCH "<EspmonVersion>([0-9]+\\.[0-9]+\\.[0-9]+)</EspmonVersion>" _ "${ESPMON_PROPS}")
if(NOT CMAKE_MATCH_1)
    message(FATAL_ERROR "No <EspmonVersion> in ${ESPMON_VERSION_FILE}")
endif()
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${ESPMON_VERSION_FILE}")
project(libespmon VERSION ${CMAKE_MATCH_1})
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED True)
set(CMAKE_STATIC_LIBRARY_PREFIX "")
set(CMAKE_SHARED_LIBRARY_PREFIX "")

add_compile_definitions(_UNICODE UNICODE)

include(FetchContent)

FetchContent_Declare(htcw_uix
    GIT_REPOSITORY https://github.com/codewitch-honey-crisis/uix.git
    GIT_TAG 1.21.10
    GIT_SHALLOW ON
    FIND_PACKAGE_ARGS 1.21.10
)
FetchContent_MakeAvailable(htcw_uix)

if(EMSCRIPTEN)
    add_executable(libespmon src/abi.cpp)
    set_target_properties(libespmon PROPERTIES OUTPUT_NAME "libespmon" SUFFIX ".js")
    target_link_options(libespmon PRIVATE
        "-sMODULARIZE=1" "-sEXPORT_ES6=1" "-sEXPORT_NAME=createLibEspmon"
        "-sALLOW_MEMORY_GROWTH=1" "-sENVIRONMENT=web,worker,node"
        "-sEXPORTED_FUNCTIONS=_malloc,_free"
        "-sEXPORTED_RUNTIME_METHODS=HEAPU8,HEAP32,HEAPU32")
else()
    add_library(libespmon SHARED src/abi.cpp)
endif()

target_link_libraries(libespmon htcw_uix)
target_include_directories(libespmon PUBLIC
    "${PROJECT_SOURCE_DIR}"
    "${PROJECT_BINARY_DIR}"
    "${PROJECT_SOURCE_DIR}/../common"
    "${PROJECT_SOURCE_DIR}/include"
    "${PROJECT_SOURCE_DIR}/src"
)

if(WIN32)
    add_custom_command(TARGET libespmon POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy $<TARGET_FILE:libespmon> "..\\..\\EspMon\\libespmon.dll"
    )
endif()
