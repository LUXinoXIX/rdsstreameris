cmake_minimum_required(VERSION 3.20)
project(rsxrdp C)

# FreeRDP 3 (Linux: balíky freerdp3-dev; Windows: vcpkg freerdp)
find_package(FreeRDP 3 REQUIRED)
find_package(FreeRDP-Client 3 REQUIRED)
find_package(WinPR 3 REQUIRED)

add_library(rsxrdp SHARED rsxrdp.c)
set_target_properties(rsxrdp PROPERTIES C_STANDARD 11 C_VISIBILITY_PRESET hidden)
target_link_libraries(rsxrdp PRIVATE freerdp-client freerdp winpr)
if(MSVC)
  target_compile_options(rsxrdp PRIVATE /utf-8)
endif()
install(TARGETS rsxrdp RUNTIME DESTINATION bin LIBRARY DESTINATION lib)

# Náhradná WinSCard knižnica pre presmerovanie čipovej karty cez agenta (FreeRDP_WinSCardModule).
# Nezávisí od FreeRDP; volá len kernel32. Len Windows.
if(WIN32)
  add_library(rsxscard SHARED rsxscard.c)
  set_target_properties(rsxscard PROPERTIES C_STANDARD 11)
  if(MSVC)
    target_compile_options(rsxscard PRIVATE /utf-8)
  endif()
  install(TARGETS rsxscard RUNTIME DESTINATION bin)
endif()
