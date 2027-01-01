cmake_minimum_required(VERSION 3.28)
project(LivePhotoBoxNative LANGUAGES CXX)

if(NOT WIN32 OR NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "R3 production build requires Windows x64/MSVC")
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

# R4 codec dependency authority: vcpkg manifest -> CMake imported target.
# libjpeg-turbo owns pixels/DCT only; project code remains the JPEG structure
# and metadata/protocol authority.
find_package(JPEG REQUIRED)
find_package(libjpeg-turbo CONFIG REQUIRED)
find_package(libheif CONFIG REQUIRED)

set(LPB_NATIVE_OUTPUT_ROOT "${CMAKE_SOURCE_DIR}/artifacts/native" CACHE PATH "Native artifact root")
set(LPB_VERSION_PROPS "${CMAKE_SOURCE_DIR}/Directory.Build.props")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${LPB_VERSION_PROPS}")
file(READ "${LPB_VERSION_PROPS}" LPB_VERSION_PROPS_TEXT)
string(REGEX MATCH "<LivePhotoBoxVersion>([0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+)</LivePhotoBoxVersion>" LPB_VERSION_MATCH "${LPB_VERSION_PROPS_TEXT}")
if(NOT LPB_VERSION_MATCH)
  message(FATAL_ERROR "Unable to read LivePhotoBoxVersion from Directory.Build.props")
endif()
set(LPB_PRODUCT_VERSION "${CMAKE_MATCH_1}")
configure_file("${CMAKE_SOURCE_DIR}/LivePhotoBox.Native/src/foundation/native_version.h.in"
  "${CMAKE_CURRENT_BINARY_DIR}/generated/livephotobox_native_version.h" @ONLY)

# Explicit groups are the build authority; adding a production source requires editing this graph.
set(LPB_PORTABLE_SOURCES
  LivePhotoBox.Native/src/containers/isobmff.cpp
  LivePhotoBox.Native/src/containers/isobmff_metadata_keys.cpp
  LivePhotoBox.Native/src/containers/isobmff_track_graph.cpp
  LivePhotoBox.Native/src/containers/isobmff/isobmff_core_parse.cpp
  LivePhotoBox.Native/src/containers/isobmff/isobmff_mebx_core.cpp
  LivePhotoBox.Native/src/containers/isobmff/isobmff_static_metadata.cpp
  LivePhotoBox.Native/src/containers/isobmff/isobmff_copy_timing.cpp
  LivePhotoBox.Native/src/containers/isobmff/isobmff_track_assembly.cpp
  LivePhotoBox.Native/src/containers/isobmff_video_profile.cpp
  LivePhotoBox.Native/src/containers/heif/heif_graph_parser.cpp
  LivePhotoBox.Native/src/containers/heif/heif_auxiliary_graph.cpp
  LivePhotoBox.Native/src/containers/heif/heif_box_writer.cpp
  LivePhotoBox.Native/src/containers/heif/heif_item_metadata.cpp
  LivePhotoBox.Native/src/containers/heif/heif_item_mutators.cpp
  LivePhotoBox.Native/src/foundation/residue_fingerprint.cpp
  LivePhotoBox.Native/src/foundation/sha256_core.cpp
  LivePhotoBox.Native/src/metadata/exif.cpp
  LivePhotoBox.Native/src/metadata/exif_rewrite.cpp
  LivePhotoBox.Native/src/metadata/jpeg.cpp
  LivePhotoBox.Native/src/media/gainmap_math.cpp
  LivePhotoBox.Native/src/protocols/apple.cpp
  LivePhotoBox.Native/src/protocols/apple_mebx.cpp
  LivePhotoBox.Native/src/protocols/dual_file_target.cpp
  LivePhotoBox.Native/src/protocols/huawei.cpp
  LivePhotoBox.Native/src/protocols/samsung_sef.cpp
  LivePhotoBox.Native/src/protocols/samsung_inventory.cpp
  LivePhotoBox.Native/src/protocols/vivo_legacy.cpp
  LivePhotoBox.Native/src/protocols/target_structure.cpp)
set(LPB_PROTOCOL_METADATA_SOURCES
  LivePhotoBox.Native/src/containers/mp4_strip.cpp
  LivePhotoBox.Native/src/foundation/sha256.cpp
  LivePhotoBox.Native/src/protocols/clean/heif_cleaner.cpp
  LivePhotoBox.Native/src/protocols/clean/jpeg_structure_cleaner.cpp
  LivePhotoBox.Native/src/protocols/clean/samsung_sef_cleaner.cpp
  LivePhotoBox.Native/src/protocols/clean/xmp_cleaner.cpp
  )
set(LPB_WINDOWS_PLATFORM_SOURCES
  LivePhotoBox.Native/src/foundation/context.cpp
  LivePhotoBox.Native/src/media/video_sidecar_loader.cpp
  LivePhotoBox.Native/src/platform/windows_filesystem.cpp)
set(LPB_MEDIA_SOURCES
  LivePhotoBox.Native/src/media/heic_backend.cpp
  LivePhotoBox.Native/src/media/hdr_gainmap_conversion.cpp
  LivePhotoBox.Native/src/media/jpeg_backend.cpp
  LivePhotoBox.Native/src/media/samsung_repair.cpp
  LivePhotoBox.Native/src/media/huawei_repair.cpp
  LivePhotoBox.Native/src/media/image_converter.cpp
  LivePhotoBox.Native/src/media/image_converter_v2.cpp
  LivePhotoBox.Native/src/media/media_api.cpp
  LivePhotoBox.Native/src/media/media_cleaner.cpp
  LivePhotoBox.Native/src/media/media_extractor.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_xmp.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_io_and_facts.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_apple.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_samsung.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_huawei.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_google_xiaomi.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_oppo_vivo.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_gainmap.cpp
  LivePhotoBox.Native/src/media/inspector/inspector_dispatch.cpp
  LivePhotoBox.Native/src/media/target_xmp_observation.cpp
  LivePhotoBox.Native/src/media/target_xmp_rewrite.cpp
  LivePhotoBox.Native/src/media/preservation/preservation_tiff_xmp.cpp
  LivePhotoBox.Native/src/media/preservation/preservation_orientation.cpp
  LivePhotoBox.Native/src/media/preservation/preservation_heic.cpp
  LivePhotoBox.Native/src/media/preservation/preservation_verify.cpp
  LivePhotoBox.Native/src/media/neutral_timing.cpp
  LivePhotoBox.Native/src/media/target_writer.cpp
  LivePhotoBox.Native/src/media/target_validator.cpp
  LivePhotoBox.Native/src/media/target_validator_v2.cpp
  LivePhotoBox.Native/src/media/target_primary_observation.cpp
  LivePhotoBox.Native/src/media/target_video_observation.cpp
  LivePhotoBox.Native/src/protocols/huawei_target.cpp
  LivePhotoBox.Native/src/protocols/samsung_target.cpp
  LivePhotoBox.Native/src/media/huawei_conformance.cpp
  LivePhotoBox.Native/src/media/compound_primary.cpp
  LivePhotoBox.Native/src/media/jpeg_observation.cpp
  LivePhotoBox.Native/src/metadata/target_exif.cpp
  LivePhotoBox.Native/src/protocols/google_v2_writer.cpp
  LivePhotoBox.Native/src/media/video_sidecar_bridge.cpp
  LivePhotoBox.Native/src/media/video/video_diagnostics.cpp
  LivePhotoBox.Native/src/media/video/video_probe.cpp
  LivePhotoBox.Native/src/media/video/video_remux.cpp
  LivePhotoBox.Native/src/media/video/video_mf_probe.cpp
  LivePhotoBox.Native/src/media/video/video_mf_mft.cpp
  LivePhotoBox.Native/src/media/video/video_mf_mux.cpp
  LivePhotoBox.Native/src/media/video/video_frame_extract.cpp
  LivePhotoBox.Native/src/media/video/video_transcode_dispatch.cpp
  LivePhotoBox.Native/src/media/gif_encoder.cpp)
source_group("Portable core" FILES ${LPB_PORTABLE_SOURCES})
source_group("Windows transaction and hash adapters" FILES ${LPB_PROTOCOL_METADATA_SOURCES})
source_group("Windows platform" FILES ${LPB_WINDOWS_PLATFORM_SOURCES})
source_group("Media backend" FILES ${LPB_MEDIA_SOURCES})

# This is deliberately a real target, rather than an IDE-only source group.
# Both variants compile the exact same structural sources without a Windows
# media or platform dependency.  The test-only variant exists because the
# harness needs its test-only authority semantics while exercising those same
# sources; the production DLL always links the production variant.
function(lpb_portable_core_target target_name harness)
  add_library(${target_name} STATIC ${LPB_PORTABLE_SOURCES})
  target_include_directories(${target_name} PRIVATE
    "${CMAKE_SOURCE_DIR}/LivePhotoBox.Native/include"
    "${CMAKE_SOURCE_DIR}/LivePhotoBox.Native/src")
  target_compile_definitions(${target_name} PRIVATE LPB_NATIVE_BUILD)
  if(harness)
    target_compile_definitions(${target_name} PRIVATE LPB_NATIVE_TEST_HARNESS)
  endif()
  target_compile_options(${target_name} PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
endfunction()

lpb_portable_core_target(livephotobox_portable_core FALSE)

option(LPB_BUILD_TEST_HARNESS "Build a separate test-only ABI DLL" OFF)
if(LPB_BUILD_TEST_HARNESS)
  lpb_portable_core_target(livephotobox_portable_core_test TRUE)
endif()

option(LPB_BUILD_VIDEO_SIDECAR "Build the pinned P5-R5 minimal libav sidecar" OFF)
set(LPB_P5_R5_FFMPEG_PREFIX "" CACHE PATH "Pinned minimal FFmpeg install prefix")
set(LPB_P5_R5_CODEC_PREFIX "" CACHE PATH "Pinned x264/x265 static codec prefix")
set(LPB_P5_R5_DUMPBIN_EXE "" CACHE FILEPATH "Exact MSVC dumpbin.exe used to bind the pinned video sidecar")
if(LPB_BUILD_VIDEO_SIDECAR)
  if(NOT LPB_P5_R5_FFMPEG_PREFIX OR NOT LPB_P5_R5_CODEC_PREFIX OR NOT LPB_P5_R5_DUMPBIN_EXE)
    message(FATAL_ERROR "LPB_BUILD_VIDEO_SIDECAR requires exact FFmpeg, codec, and dumpbin paths.")
  endif()
  if(NOT EXISTS "${LPB_P5_R5_DUMPBIN_EXE}")
    message(FATAL_ERROR "The exact MSVC PE import inspector is missing: ${LPB_P5_R5_DUMPBIN_EXE}")
  endif()
  foreach(_lpb_p5_archive avformat avcodec avutil swscale)
    if(NOT EXISTS "${LPB_P5_R5_FFMPEG_PREFIX}/lib/${_lpb_p5_archive}.lib")
      message(FATAL_ERROR "Pinned minimal FFmpeg archive is missing: ${LPB_P5_R5_FFMPEG_PREFIX}/lib/${_lpb_p5_archive}.lib")
    endif()
  endforeach()
  foreach(_lpb_p5_archive libx264 x265-static)
    if(NOT EXISTS "${LPB_P5_R5_CODEC_PREFIX}/lib/${_lpb_p5_archive}.lib")
      message(FATAL_ERROR "Pinned static codec archive is missing: ${LPB_P5_R5_CODEC_PREFIX}/lib/${_lpb_p5_archive}.lib")
    endif()
  endforeach()

  add_library(LivePhotoBoxVideoLibav SHARED
    LivePhotoBox.Native/src/media/video_sidecar.cpp
    LivePhotoBox.Native/src/media/video_d3d11_player.cpp)
  target_include_directories(LivePhotoBoxVideoLibav PRIVATE
    LivePhotoBox.Native/src)
  target_include_directories(LivePhotoBoxVideoLibav SYSTEM PRIVATE
    "${LPB_P5_R5_FFMPEG_PREFIX}/include"
    "${LPB_P5_R5_CODEC_PREFIX}/include")
  target_compile_definitions(LivePhotoBoxVideoLibav PRIVATE
    LPB_VIDEO_SIDECAR_BUILD_VERSION="9.0.1")
  target_compile_options(LivePhotoBoxVideoLibav PRIVATE
    /W4 /WX /permissive- /utf-8 /EHsc /external:anglebrackets /external:W0
    $<$<CONFIG:Release>:/O2> $<$<CONFIG:Release>:/Oi> $<$<CONFIG:Release>:/Gy>)
  target_link_options(LivePhotoBoxVideoLibav PRIVATE /guard:cf /DEBUG
    $<$<CONFIG:Release>:/OPT:REF> $<$<CONFIG:Release>:/OPT:ICF>)
  target_link_libraries(LivePhotoBoxVideoLibav PRIVATE
    "${LPB_P5_R5_FFMPEG_PREFIX}/lib/avformat.lib"
    "${LPB_P5_R5_FFMPEG_PREFIX}/lib/avcodec.lib"
    "${LPB_P5_R5_FFMPEG_PREFIX}/lib/swscale.lib"
    "${LPB_P5_R5_FFMPEG_PREFIX}/lib/avutil.lib"
    "${LPB_P5_R5_CODEC_PREFIX}/lib/libx264.lib"
    "${LPB_P5_R5_CODEC_PREFIX}/lib/x265-static.lib"
    secur32 ncrypt crypt32 ws2_32 advapi32 ole32 user32 bcrypt mfuuid strmiids)
  set_target_properties(LivePhotoBoxVideoLibav PROPERTIES
    # The pinned codec archives use /MT in both product configurations. The
    # sidecar owns its allocations behind C ABI, independently of Native /MTd.
    MSVC_RUNTIME_LIBRARY "MultiThreaded"
    OUTPUT_NAME "LivePhotoBox.Video.Libav"
    RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64"
    LIBRARY_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64"
    ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/import/$<CONFIG>/win-x64")

  find_program(LPB_P5_R5_POWERSHELL_EXE NAMES powershell.exe powershell REQUIRED)
  set(LPB_P5_R5_IDENTITY_SCRIPT
    "${CMAKE_SOURCE_DIR}/scripts/native/generate-p5-r5-video-sidecar-identity.ps1")
  set(LPB_P5_R5_IDENTITY_HEADER
    "${CMAKE_CURRENT_BINARY_DIR}/generated/$<CONFIG>/video_sidecar_build_identity.h")
  add_custom_command(OUTPUT "${LPB_P5_R5_IDENTITY_HEADER}"
    COMMAND "${CMAKE_COMMAND}" -E make_directory "${CMAKE_CURRENT_BINARY_DIR}/generated/$<CONFIG>"
    COMMAND "${LPB_P5_R5_POWERSHELL_EXE}" -NoProfile -ExecutionPolicy Bypass
      -File "${LPB_P5_R5_IDENTITY_SCRIPT}"
      -SidecarPath "$<TARGET_FILE:LivePhotoBoxVideoLibav>"
      -DumpbinPath "${LPB_P5_R5_DUMPBIN_EXE}"
      -HeaderPath "${LPB_P5_R5_IDENTITY_HEADER}"
    DEPENDS LivePhotoBoxVideoLibav "${LPB_P5_R5_IDENTITY_SCRIPT}"
    VERBATIM
    COMMENT "Binding the Native build to its exact minimal-libav sidecar")
  add_custom_target(lpb_p5_r5_video_sidecar_identity DEPENDS "${LPB_P5_R5_IDENTITY_HEADER}")
endif()

function(lpb_native_target target_name output_name harness)
  add_library(${target_name} SHARED
    ${LPB_PROTOCOL_METADATA_SOURCES}
    ${LPB_WINDOWS_PLATFORM_SOURCES} ${LPB_MEDIA_SOURCES})
  target_include_directories(${target_name} PRIVATE
    "${CMAKE_SOURCE_DIR}/LivePhotoBox.Native/include"
    "${CMAKE_SOURCE_DIR}/LivePhotoBox.Native/src"
    "${CMAKE_CURRENT_BINARY_DIR}/generated")
  target_compile_definitions(${target_name} PRIVATE LPB_NATIVE_BUILD _WINDOWS
    $<$<CONFIG:Debug>:_DEBUG> $<$<NOT:$<CONFIG:Debug>>:NDEBUG>)
  if(harness)
    target_compile_definitions(${target_name} PRIVATE LPB_NATIVE_TEST_HARNESS)
    target_sources(${target_name} PRIVATE
      LivePhotoBox.Native/src/foundation/test_harness_exports.cpp
      tests/native/target_primary_observation_tests.cpp
      tests/native/target_google_xmp_tests.cpp tests/native/target_jpeg_metadata_tests.cpp
      tests/native/metadata_key_inventory_tests.cpp tests/native/track_graph_tests.cpp)
    # MSVC 19.51 intermittently crashes in its shared type-server PDB for this
    # large test-only target; /Z7 retains symbols without that compiler server.
    set_property(TARGET ${target_name} PROPERTY MSVC_DEBUG_INFORMATION_FORMAT
      "$<$<CONFIG:Debug>:Embedded>")
    set(artifact_subdir "TestHarness/$<CONFIG>/win-x64")
    set(portable_core_target livephotobox_portable_core_test)
  else()
    set(artifact_subdir "$<CONFIG>/win-x64")
    set(portable_core_target livephotobox_portable_core)
  endif()
  target_compile_options(${target_name} PRIVATE /W4 /WX /sdl /permissive- /utf-8 /EHsc /guard:cf
    $<$<CONFIG:Release>:/O2> $<$<CONFIG:Release>:/Oi> $<$<CONFIG:Release>:/Gy> $<$<CONFIG:Release>:/GL>)
  target_link_options(${target_name} PRIVATE /guard:cf /DEBUG
    $<$<CONFIG:Release>:/OPT:REF> $<$<CONFIG:Release>:/OPT:ICF> $<$<CONFIG:Release>:/LTCG>)
  target_link_libraries(${target_name} PRIVATE ${portable_core_target} JPEG::JPEG heif
    $<IF:$<TARGET_EXISTS:libjpeg-turbo::turbojpeg>,libjpeg-turbo::turbojpeg,libjpeg-turbo::turbojpeg-static>
    bcrypt ole32
    mfplat mfreadwrite mfuuid)
  # These declared C ABI entries live in otherwise unreferenced archive
  # objects. Retain their guarded production implementations (and the separate
  # historical Harness variant) without pulling in the whole portable archive.
  target_link_options(${target_name} PRIVATE
    /INCLUDE:lpb_huawei_patch_heic_ftyp
    /INCLUDE:lpb_huawei_patch_mp4
    /INCLUDE:lpb_vivo_rewrite_image_metadata
    /INCLUDE:lpb_vivo_rewrite_video_metadata)
  # Names match the import libraries' actual PE descriptors (case sensitive).
  # Every MF call is preceded by the secure System32 preflight in video_converter.
  target_link_libraries(${target_name} PRIVATE delayimp)
  target_link_options(${target_name} PRIVATE /DELAYLOAD:MFPlat.DLL /DELAYLOAD:MFReadWrite.dll)
  if(NOT harness AND TARGET LivePhotoBoxVideoLibav)
    target_include_directories(${target_name} PRIVATE
      "${CMAKE_CURRENT_BINARY_DIR}/generated/$<CONFIG>")
    target_compile_definitions(${target_name} PRIVATE LPB_VIDEO_SIDECAR_BUILD_IDENTITY=1)
    add_dependencies(${target_name} LivePhotoBoxVideoLibav)
    add_dependencies(${target_name} lpb_p5_r5_video_sidecar_identity)
  endif()
  set_target_properties(${target_name} PROPERTIES
    OUTPUT_NAME "${output_name}"
    RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/${artifact_subdir}"
    LIBRARY_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/${artifact_subdir}"
    ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/import/${artifact_subdir}")
endfunction()

lpb_native_target(LivePhotoBoxNative "LivePhotoBox.Native" FALSE)
if(LPB_BUILD_TEST_HARNESS)
  lpb_native_target(LivePhotoBoxNativeTestHarness "LivePhotoBox.Native.TestHarness" TRUE)
endif()

include(CTest)
if(BUILD_TESTING)
  set(LPB_TEST_SAMPLES_DIR "${CMAKE_SOURCE_DIR}/tests/fixtures/realsamples" CACHE PATH
    "Directory containing real camera sample fixtures for Native CTests")
  set(LPB_CTEST_FIXTURE_DIR "${CMAKE_CURRENT_BINARY_DIR}/ctest-fixtures")
  add_executable(lpb_prepare_ctest_fixtures tests/native/prepare_ctest_fixtures.cpp)
  target_compile_options(lpb_prepare_ctest_fixtures PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  add_test(NAME CTestFixtures_Setup COMMAND lpb_prepare_ctest_fixtures
    "${CMAKE_SOURCE_DIR}/tests/fixtures/synthetic"
    "${LPB_TEST_SAMPLES_DIR}"
    "${LPB_CTEST_FIXTURE_DIR}")
  set_tests_properties(CTestFixtures_Setup PROPERTIES FIXTURES_SETUP lpb_ctest_fixtures)

  add_executable(lpb_media_candidate_tests tests/native/media_candidate_tests.cpp)
  target_include_directories(lpb_media_candidate_tests PRIVATE LivePhotoBox.Native/include)
  target_compile_options(lpb_media_candidate_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_media_candidate_tests PRIVATE LivePhotoBoxNative)
  add_test(NAME MediaCandidateDiscovery COMMAND lpb_media_candidate_tests)
  set_tests_properties(MediaCandidateDiscovery PROPERTIES TIMEOUT 30
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_heif_iso_compliance_tests tests/native/heif_iso_compliance_tests.cpp)
  target_include_directories(lpb_heif_iso_compliance_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_heif_iso_compliance_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_heif_iso_compliance_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME W1A_HeifIsoCompliance COMMAND lpb_heif_iso_compliance_tests)
  set_tests_properties(W1A_HeifIsoCompliance PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_huawei_honor_prefix_subcode_tests tests/native/huawei_honor_prefix_subcode_tests.cpp)
  target_include_directories(lpb_huawei_honor_prefix_subcode_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_huawei_honor_prefix_subcode_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_huawei_honor_prefix_subcode_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME W1A_HuaweiHonorPrefixSubcode COMMAND lpb_huawei_honor_prefix_subcode_tests)
  set_tests_properties(W1A_HuaweiHonorPrefixSubcode PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_google_xiaomi_micamera_tests tests/native/google_xiaomi_micamera_tests.cpp)
  target_include_directories(lpb_google_xiaomi_micamera_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_google_xiaomi_micamera_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_google_xiaomi_micamera_tests PRIVATE LivePhotoBoxNative)
  add_test(NAME W1A_GoogleXiaomiMiCamera COMMAND lpb_google_xiaomi_micamera_tests)
  set_tests_properties(W1A_GoogleXiaomiMiCamera PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_iso21496_tmap_gainmap_tests tests/native/iso21496_tmap_gainmap_tests.cpp)
  target_include_directories(lpb_iso21496_tmap_gainmap_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_iso21496_tmap_gainmap_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_iso21496_tmap_gainmap_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME W2A_Iso21496TmapGainMap COMMAND lpb_iso21496_tmap_gainmap_tests)
  set_tests_properties(W2A_Iso21496TmapGainMap PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_w3_video_hygiene_tests LivePhotoBox.Native/tests/w3_video_hygiene_tests.cpp)
  target_include_directories(lpb_w3_video_hygiene_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_w3_video_hygiene_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_w3_video_hygiene_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME W3_VideoHygiene COMMAND lpb_w3_video_hygiene_tests)
  set_tests_properties(W3_VideoHygiene PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

  add_executable(lpb_w3_xiaomi_gv2_tests LivePhotoBox.Native/tests/w3_xiaomi_gv2_tests.cpp)
  target_include_directories(lpb_w3_xiaomi_gv2_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_w3_xiaomi_gv2_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_w3_xiaomi_gv2_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME W3_XiaomiGoogleV2 COMMAND lpb_w3_xiaomi_gv2_tests)
  set_tests_properties(W3_XiaomiGoogleV2 PROPERTIES TIMEOUT 60
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")
  add_executable(lpb_vivo_modern_inventory_tests tests/native/vivo_modern_inventory_tests.cpp)
  target_include_directories(lpb_vivo_modern_inventory_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_vivo_modern_inventory_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_vivo_modern_inventory_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R7_VivoModernInventory COMMAND lpb_vivo_modern_inventory_tests)
  add_executable(lpb_samsung_inventory_tests tests/native/samsung_inventory_tests.cpp)
  target_include_directories(lpb_samsung_inventory_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_samsung_inventory_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_samsung_inventory_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R5_SamsungInventory COMMAND lpb_samsung_inventory_tests)
  add_executable(lpb_target_validator_v2_tests tests/native/target_validator_v2_tests.cpp)
  target_include_directories(lpb_target_validator_v2_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_target_validator_v2_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_validator_v2_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
  add_test(NAME P9R3_TargetValidatorV2 COMMAND lpb_target_validator_v2_tests)
  set_tests_properties(P9R3_TargetValidatorV2 PROPERTIES TIMEOUT 120
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")
  if(LPB_BUILD_TEST_HARNESS)
    add_executable(lpb_target_structural_v2_host tests/native/target_structural_v2_host.cpp)
    target_compile_options(lpb_target_structural_v2_host PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    add_dependencies(lpb_target_structural_v2_host LivePhotoBoxNativeTestHarness)
    add_test(NAME P9R3_PrimaryObservation COMMAND lpb_target_structural_v2_host
      "$<TARGET_FILE:LivePhotoBoxNativeTestHarness>" lpb_test_p9_primary_observation)
    add_test(NAME P9R3_GoogleXmpModel COMMAND lpb_target_structural_v2_host
      "$<TARGET_FILE:LivePhotoBoxNativeTestHarness>" lpb_test_p9_google_xmp)
    add_test(NAME P9R3_JpegMetadata COMMAND lpb_target_structural_v2_host
      "$<TARGET_FILE:LivePhotoBoxNativeTestHarness>" lpb_test_p9_jpeg_metadata)
    add_test(NAME P9R8_MetadataKeyOwnership COMMAND lpb_target_structural_v2_host
      "$<TARGET_FILE:LivePhotoBoxNativeTestHarness>" lpb_test_p9_metadata_keys)
    add_test(NAME P9R8_TrackGraphMedia COMMAND lpb_target_structural_v2_host
      "$<TARGET_FILE:LivePhotoBoxNativeTestHarness>" lpb_test_p9_track_graph)
    set_tests_properties(P9R8_TrackGraphMedia PROPERTIES LABELS "RequiresExternalEnv;P9R8")
  endif()
  add_executable(lpb_target_video_observation_tests tests/native/target_video_observation_tests.cpp
    LivePhotoBox.Native/src/media/target_video_observation.cpp)
  target_include_directories(lpb_target_video_observation_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_target_video_observation_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_video_observation_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R3_VideoMetadata COMMAND lpb_target_video_observation_tests)
  add_executable(lpb_stage1_timing_safety_tests tests/native/stage1_timing_safety_tests.cpp)
  target_include_directories(lpb_stage1_timing_safety_tests PRIVATE LivePhotoBox.Native/src LivePhotoBox.Native/include)
  target_compile_options(lpb_stage1_timing_safety_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_stage1_timing_safety_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R8_Stage1TimingSafety COMMAND lpb_stage1_timing_safety_tests)
  add_executable(lpb_copy_track_preservation_tests tests/native/copy_track_preservation_tests.cpp)
  add_executable(lpb_pixel_orientation_tests tests/native/pixel_orientation_tests.cpp)
  target_include_directories(lpb_pixel_orientation_tests PRIVATE LivePhotoBox.Native/src LivePhotoBox.Native/include)
  target_compile_options(lpb_pixel_orientation_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  add_test(NAME P9R8_PhysicalPixelOrientation COMMAND lpb_pixel_orientation_tests)
  add_executable(lpb_original_jpeg_metadata_tests tests/native/original_jpeg_metadata_tests.cpp)
  target_include_directories(lpb_original_jpeg_metadata_tests PRIVATE LivePhotoBox.Native/src LivePhotoBox.Native/include)
  target_compile_options(lpb_original_jpeg_metadata_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_original_jpeg_metadata_tests PRIVATE livephotobox_portable_core)
  target_include_directories(lpb_copy_track_preservation_tests PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_copy_track_preservation_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_copy_track_preservation_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R8_CopyTrackRealSamples COMMAND lpb_copy_track_preservation_tests
    "${LPB_TEST_SAMPLES_DIR}/苹果-双文件.MOV")
  set_tests_properties(P9R8_CopyTrackRealSamples PROPERTIES LABELS "RealSamples;P9R8")
  add_executable(lpb_opaque_camera_records_tests tests/native/opaque_camera_records_tests.cpp)
  target_include_directories(lpb_opaque_camera_records_tests PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_opaque_camera_records_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_opaque_camera_records_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R8_OpaqueCameraRecords COMMAND lpb_opaque_camera_records_tests
    "${LPB_TEST_SAMPLES_DIR}/一加.jpg"
    "${LPB_TEST_SAMPLES_DIR}/一加-改了封面照片.jpg"
    "${LPB_TEST_SAMPLES_DIR}/oppo.jpg")
  set_tests_properties(P9R8_OpaqueCameraRecords PROPERTIES LABELS "RealSamples;P9R8")
  add_executable(lpb_ordinary_metadata_capsule_tests tests/native/ordinary_metadata_capsule_tests.cpp)
  target_include_directories(lpb_ordinary_metadata_capsule_tests PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_ordinary_metadata_capsule_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_ordinary_metadata_capsule_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R8_OrdinaryMetadataCapsule COMMAND lpb_ordinary_metadata_capsule_tests
    "${LPB_TEST_SAMPLES_DIR}/一加.jpg"
    "${LPB_TEST_SAMPLES_DIR}/一加-改了封面照片.jpg"
    "${LPB_TEST_SAMPLES_DIR}/oppo.jpg")
  set_tests_properties(P9R8_OrdinaryMetadataCapsule PROPERTIES LABELS "RealSamples;P9R8")
  add_executable(lpb_ordinary_metadata_container_tests tests/native/ordinary_metadata_container_tests.cpp)
  target_include_directories(lpb_ordinary_metadata_container_tests PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_ordinary_metadata_container_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_ordinary_metadata_container_tests PRIVATE livephotobox_portable_core)
  add_executable(lpb_huawei_target_movie_tests tests/native/huawei_target_movie_tests.cpp
    LivePhotoBox.Native/src/protocols/huawei_target.cpp
    LivePhotoBox.Native/src/media/huawei_conformance.cpp
    LivePhotoBox.Native/src/media/target_video_observation.cpp)
  target_include_directories(lpb_huawei_target_movie_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_huawei_target_movie_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_huawei_target_movie_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R4_HuaweiMovie COMMAND lpb_huawei_target_movie_tests
    "${LPB_CTEST_FIXTURE_DIR}/p9-neutral")
  set_tests_properties(P9R4_HuaweiMovie PROPERTIES FIXTURES_REQUIRED lpb_ctest_fixtures)
  add_executable(lpb_target_heif_xmp_tests tests/native/target_heif_xmp_tests.cpp)
  target_include_directories(lpb_target_heif_xmp_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_target_heif_xmp_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_heif_xmp_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R3_HeifXmpGraph COMMAND lpb_target_heif_xmp_tests)
  add_executable(lpb_target_validator_tests tests/native/target_validator_tests.cpp)
  target_include_directories(lpb_target_validator_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_target_validator_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_validator_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core bcrypt)
  add_test(NAME P9R2_TargetValidator COMMAND lpb_target_validator_tests
    "${LPB_CTEST_FIXTURE_DIR}/p9-r2-validator")
  set_tests_properties(P9R2_TargetValidator PROPERTIES TIMEOUT 120
    FIXTURES_REQUIRED lpb_ctest_fixtures
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")
  if(LPB_BUILD_TEST_HARNESS)
    add_executable(lpb_target_writer_candidate_tests tests/native/target_writer_candidate_tests.cpp)
    target_include_directories(lpb_target_writer_candidate_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
    target_compile_options(lpb_target_writer_candidate_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    target_link_libraries(lpb_target_writer_candidate_tests PRIVATE LivePhotoBoxNativeTestHarness bcrypt)
    add_test(NAME ABI20_TargetWriterCandidate COMMAND lpb_target_writer_candidate_tests
      "${LPB_CTEST_FIXTURE_DIR}/abi20-candidate")
    set_tests_properties(ABI20_TargetWriterCandidate PROPERTIES TIMEOUT 90
      FIXTURES_REQUIRED lpb_ctest_fixtures
      ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNativeTestHarness>")
  endif()
  add_executable(lpb_target_writer_foundation_tests tests/native/target_writer_foundation_tests.cpp)
  target_include_directories(lpb_target_writer_foundation_tests PRIVATE LivePhotoBox.Native/include LivePhotoBox.Native/src)
  target_compile_options(lpb_target_writer_foundation_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_writer_foundation_tests PRIVATE LivePhotoBoxNative bcrypt)
  add_test(NAME P9R1_TargetWriterFoundation COMMAND lpb_target_writer_foundation_tests
    "${LPB_CTEST_FIXTURE_DIR}/p9-r1-foundation")
  set_tests_properties(P9R1_TargetWriterFoundation PROPERTIES TIMEOUT 90
    FIXTURES_REQUIRED lpb_ctest_fixtures
    ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")
  add_executable(lpb_target_structure_tests tests/native/target_structure_tests.cpp)
  target_include_directories(lpb_target_structure_tests PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_target_structure_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_target_structure_tests PRIVATE livephotobox_portable_core)
  add_test(NAME P9R1_TargetStructure COMMAND lpb_target_structure_tests)
  add_executable(lpb_portable_io_smoke tests/native/portable_io_smoke.cpp)
  target_include_directories(lpb_portable_io_smoke PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_portable_io_smoke PRIVATE /W4 /WX /utf-8 /EHsc)
  target_link_libraries(lpb_portable_io_smoke PRIVATE livephotobox_portable_core)
  add_test(NAME portable_io_smoke COMMAND lpb_portable_io_smoke
    "${CMAKE_CURRENT_BINARY_DIR}/portable-io-fixture.bin")
  add_executable(lpb_video_profile_smoke tests/native/video_profile_smoke.cpp)
  target_include_directories(lpb_video_profile_smoke PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_video_profile_smoke PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_video_profile_smoke PRIVATE livephotobox_portable_core)
  add_test(NAME P5R5_VideoProfileRealSamples COMMAND lpb_video_profile_smoke
    "${LPB_TEST_SAMPLES_DIR}/苹果双文件.MOV"
    "${LPB_TEST_SAMPLES_DIR}/vivo双文件.mp4"
    "${LPB_CTEST_FIXTURE_DIR}/huawei-motion.mp4")
  set_tests_properties(P5R5_VideoProfileRealSamples PROPERTIES LABELS "RealSamples;P5R5"
    FIXTURES_REQUIRED lpb_ctest_fixtures)
  add_executable(lpb_mf_vfr_encoder_smoke tests/native/mf_vfr_encoder_smoke.cpp)
  target_include_directories(lpb_mf_vfr_encoder_smoke PRIVATE LivePhotoBox.Native/src)
  target_compile_options(lpb_mf_vfr_encoder_smoke PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
  target_link_libraries(lpb_mf_vfr_encoder_smoke PRIVATE livephotobox_portable_core mfplat mfreadwrite mfuuid)
  # The smoke allocates a fresh numbered attempt directory under this fixed root.
  set(LPB_P5R5_VFR_OUTPUT_DIR "${CMAKE_CURRENT_BINARY_DIR}/p5r5-vfr-ctest")
  file(MAKE_DIRECTORY "${LPB_P5R5_VFR_OUTPUT_DIR}")
  add_test(NAME P5R5_MediaFoundationSoftwareVfrEncoderProof COMMAND lpb_mf_vfr_encoder_smoke
    "${LPB_TEST_SAMPLES_DIR}/苹果双文件.MOV"
    "${LPB_P5R5_VFR_OUTPUT_DIR}")
  set_tests_properties(P5R5_MediaFoundationSoftwareVfrEncoderProof PROPERTIES LABELS "RealSamples;P5R5")
  if(LPB_BUILD_VIDEO_SIDECAR)
    # Synthetic deployment-state override exists ONLY inside this standalone
    # executable. It exercises the real conversion/staging/sidecar code without
    # modifying a system DLL, adding an exported ABI, or adding a runtime switch.
    add_executable(lpb_p8_mf_controlled_smoke
      tests/native/p8_mf_controlled_smoke.cpp
      ${LPB_PROTOCOL_METADATA_SOURCES} ${LPB_WINDOWS_PLATFORM_SOURCES} ${LPB_MEDIA_SOURCES})
    target_include_directories(lpb_p8_mf_controlled_smoke PRIVATE
      LivePhotoBox.Native/include LivePhotoBox.Native/src
      "${CMAKE_CURRENT_BINARY_DIR}/generated" "${CMAKE_CURRENT_BINARY_DIR}/generated/$<CONFIG>")
    target_compile_definitions(lpb_p8_mf_controlled_smoke PRIVATE
      LPB_NATIVE_BUILD _WINDOWS LPB_P8_MF_TEST_SEAM=1 LPB_VIDEO_SIDECAR_BUILD_IDENTITY=1
      $<$<CONFIG:Debug>:_DEBUG> $<$<NOT:$<CONFIG:Debug>>:NDEBUG>)
    target_compile_options(lpb_p8_mf_controlled_smoke PRIVATE /W4 /WX /permissive- /utf-8 /EHsc /guard:cf)
    target_link_libraries(lpb_p8_mf_controlled_smoke PRIVATE livephotobox_portable_core JPEG::JPEG heif
      $<IF:$<TARGET_EXISTS:libjpeg-turbo::turbojpeg>,libjpeg-turbo::turbojpeg,libjpeg-turbo::turbojpeg-static>
      bcrypt ole32 mfplat mfreadwrite mfuuid delayimp)
    target_link_options(lpb_p8_mf_controlled_smoke PRIVATE /guard:cf
      /DELAYLOAD:MFPlat.DLL /DELAYLOAD:MFReadWrite.dll)
    add_dependencies(lpb_p8_mf_controlled_smoke LivePhotoBoxVideoLibav lpb_p5_r5_video_sidecar_identity)
    set_target_properties(lpb_p8_mf_controlled_smoke PROPERTIES
      RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64")

    add_executable(lpb_video_sidecar_runtime_smoke tests/native/video_sidecar_runtime_smoke.cpp)
    target_include_directories(lpb_video_sidecar_runtime_smoke PRIVATE
      LivePhotoBox.Native/include LivePhotoBox.Native/src)
    target_compile_options(lpb_video_sidecar_runtime_smoke PRIVATE /W4 /WX /permissive- /utf-8)
    target_link_libraries(lpb_video_sidecar_runtime_smoke PRIVATE LivePhotoBoxNative)
    set_target_properties(lpb_video_sidecar_runtime_smoke PROPERTIES
      RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64")
    add_test(NAME P5R5_VideoSidecarRuntimeSiblingPositive
      COMMAND lpb_video_sidecar_runtime_smoke 1)

    add_executable(lpb_video_sidecar_conversion_smoke tests/native/video_sidecar_conversion_smoke.cpp)
    target_include_directories(lpb_video_sidecar_conversion_smoke PRIVATE
      LivePhotoBox.Native/include LivePhotoBox.Native/src)
    target_compile_options(lpb_video_sidecar_conversion_smoke PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    target_link_libraries(lpb_video_sidecar_conversion_smoke PRIVATE LivePhotoBoxNative livephotobox_portable_core)
    set_target_properties(lpb_video_sidecar_conversion_smoke PROPERTIES
      RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64")

    add_executable(lpb_video_frame_extract_tests tests/native/video_frame_extract_tests.cpp)
    target_include_directories(lpb_video_frame_extract_tests PRIVATE
      LivePhotoBox.Native/include LivePhotoBox.Native/src)
    target_compile_options(lpb_video_frame_extract_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    target_link_libraries(lpb_video_frame_extract_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core)
    set_target_properties(lpb_video_frame_extract_tests PROPERTIES
      RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64")
    add_test(NAME FRZ03_VideoFrameExtract COMMAND lpb_video_frame_extract_tests
      "${LPB_CTEST_FIXTURE_DIR}/p9-neutral")
    set_tests_properties(FRZ03_VideoFrameExtract PROPERTIES TIMEOUT 120
      FIXTURES_REQUIRED lpb_ctest_fixtures
      ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")

    add_executable(lpb_gif_encoder_tests tests/native/gif_encoder_tests.cpp)
    target_include_directories(lpb_gif_encoder_tests PRIVATE
      LivePhotoBox.Native/include LivePhotoBox.Native/src)
    target_compile_options(lpb_gif_encoder_tests PRIVATE /W4 /WX /permissive- /utf-8 /EHsc)
    target_link_libraries(lpb_gif_encoder_tests PRIVATE LivePhotoBoxNative livephotobox_portable_core ole32 windowscodecs)
    set_target_properties(lpb_gif_encoder_tests PROPERTIES
      RUNTIME_OUTPUT_DIRECTORY "${LPB_NATIVE_OUTPUT_ROOT}/$<CONFIG>/win-x64")
    add_test(NAME FRZ04_GifEncoder COMMAND lpb_gif_encoder_tests)
    set_tests_properties(FRZ04_GifEncoder PROPERTIES TIMEOUT 60
      ENVIRONMENT_MODIFICATION "PATH=path_list_prepend:$<TARGET_FILE_DIR:LivePhotoBoxNative>")
  endif()
endif()
