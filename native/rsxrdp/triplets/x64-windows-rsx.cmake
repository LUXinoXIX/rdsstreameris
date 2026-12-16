# Triplet pre RSX: ako x64-windows, ale FreeRDP s vlastnou RC4 a MD4.
# OpenSSL 3 má RC4/MD4 len v module "legacy" – bez neho zlyhá RDS licencovanie (RC4) a NTLM (MD4).
set(VCPKG_TARGET_ARCHITECTURE x64)
set(VCPKG_CRT_LINKAGE dynamic)
set(VCPKG_LIBRARY_LINKAGE dynamic)

if(PORT STREQUAL "freerdp")
    set(VCPKG_CMAKE_CONFIGURE_OPTIONS -DWITH_INTERNAL_RC4=ON -DWITH_INTERNAL_MD4=ON)
endif()
