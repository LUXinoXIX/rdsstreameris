cmake_minimum_required(VERSION 3.20)
project(rsxrdp C)

# FreeRDP 3 (Linux: balíky freerdp3-dev; Windows: vcpkg freerdp)
find_package(FreeRDP 3 REQUIRED)
find_package(FreeRDP-Client 3 REQUIRED)
find_package(WinPR 3 REQUIRED)

add_library(rsxrdp SHARED rsxrdp.c)
set_target_properties(rsxrdp PROPERTIES C_STANDARD 11 C_VISIBILITY_PRESET hidden)
target_link_libraries(rsxrdp PRIVATE freerdp-client freerdp winpr)
install(TARGETS rsxrdp RUNTIME DESTINATION bin LIBRARY DESTINATION lib)
