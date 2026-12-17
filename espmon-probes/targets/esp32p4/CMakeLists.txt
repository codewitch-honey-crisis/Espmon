cmake_minimum_required(VERSION 3.16)
# The esp32p4 probe. Sources are shared in ../../main; build_probes.ps1 builds every target.
include($ENV{IDF_PATH}/tools/cmake/project.cmake)
project(espmon_probe_esp32p4)
