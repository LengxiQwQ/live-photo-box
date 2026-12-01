#include "media/video/video_internal.h"

namespace lpb::media {
using namespace video_detail;

mf_deployment_state classify_mf_component_open_error(uint32_t error) noexcept {
    return error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND
        ? mf_deployment_state::component_missing : mf_deployment_state::probe_failure;
}

namespace {
// Success modules and their exact system files remain pinned for process lifetime.
// Failed queries are not cached, so a later installation can be discovered.
struct mf_system_modules {
    std::mutex mutex;
    HMODULE modules[2]{};
    HANDLE files[2]{INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE};
};

} // namespace

namespace video_detail {
mf_deployment_probe preflight_mf_modules() noexcept {
    static mf_system_modules pinned;
    try {
        std::scoped_lock lock(pinned.mutex);
        constexpr const wchar_t* names[]{L"MFPlat.DLL", L"MFReadWrite.dll"};
        if (pinned.modules[0] != nullptr && pinned.modules[1] != nullptr) {
            for (size_t index = 0; index < 2U; ++index) {
                HMODULE by_name = nullptr;
                const bool trusted = GetModuleHandleExW(0U, names[index], &by_name) && by_name == pinned.modules[index];
                if (by_name != nullptr) FreeLibrary(by_name);
                if (!trusted) return {mf_deployment_state::probe_failure, ERROR_INVALID_DLL,
                    "MFProbeFailure: delay-import basename no longer matches pinned System32 module."};
            }
            return {mf_deployment_state::available, 0U, "MFAvailable: System32 modules pinned."};
        }
        wchar_t system_directory[32768]{};
        const UINT length = GetSystemDirectoryW(system_directory, static_cast<UINT>(std::size(system_directory)));
        if (length == 0U || length >= std::size(system_directory))
            return {mf_deployment_state::probe_failure, GetLastError(), "MFProbeFailure: System32 path query failed."};
        const std::wstring paths[]{(fs::path(system_directory) / names[0]).wstring(),
            (fs::path(system_directory) / names[1]).wstring()};
        HMODULE modules[2]{};
        HANDLE files[2]{INVALID_HANDLE_VALUE, INVALID_HANDLE_VALUE};
        const auto release = [&]() noexcept {
            for (size_t index = 0; index < 2U; ++index) {
                if (modules[index] != nullptr) FreeLibrary(modules[index]);
                if (files[index] != INVALID_HANDLE_VALUE) CloseHandle(files[index]);
            }
        };
        for (size_t index = 0; index < 2U; ++index) {
            const std::wstring& path = paths[index];
            files[index] = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ,
                nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (files[index] == INVALID_HANDLE_VALUE) {
                const DWORD error = GetLastError();
                release();
                const bool missing = classify_mf_component_open_error(error) == mf_deployment_state::component_missing;
                return {missing ? mf_deployment_state::component_missing : mf_deployment_state::probe_failure,
                    error, missing ? "MFComponentMissing: required System32 MF DLL absent." :
                    "MFProbeFailure: required System32 MF file cannot be pinned."};
            }
            BY_HANDLE_FILE_INFORMATION expected_file{};
            if (!GetFileInformationByHandle(files[index], &expected_file) ||
                (expected_file.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0U) {
                release();
                return {mf_deployment_state::probe_failure, ERROR_INVALID_DLL,
                    "MFProbeFailure: expected System32 MF file is not a regular non-reparse file."};
            }
            HMODULE existing = nullptr;
            if (GetModuleHandleExW(0U, names[index], &existing)) {
                wchar_t existing_path[32768]{};
                const DWORD existing_length = GetModuleFileNameW(existing, existing_path,
                    static_cast<DWORD>(std::size(existing_path)));
                const bool trusted_existing = existing_length > 0U && existing_length < std::size(existing_path) &&
                    _wcsicmp(path.c_str(), existing_path) == 0;
                FreeLibrary(existing);
                if (!trusted_existing) {
                    release();
                    return {mf_deployment_state::probe_failure, ERROR_INVALID_DLL,
                        "MFProbeFailure: same-name MF module already loaded outside System32."};
                }
            }
            modules[index] = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (modules[index] == nullptr) {
                const DWORD error = GetLastError(); release();
                return {mf_deployment_state::probe_failure, error, "MFProbeFailure: present System32 MF DLL cannot load."};
            }
            wchar_t module_path[32768]{};
            const DWORD module_length = GetModuleFileNameW(modules[index], module_path,
                static_cast<DWORD>(std::size(module_path)));
            HANDLE loaded_file = module_length > 0U && module_length < std::size(module_path)
                ? CreateFileW(module_path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ, nullptr,
                    OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr) : INVALID_HANDLE_VALUE;
            BY_HANDLE_FILE_INFORMATION expected{}, actual{};
            const bool same = loaded_file != INVALID_HANDLE_VALUE &&
                _wcsicmp(path.c_str(), module_path) == 0 &&
                GetFileInformationByHandle(files[index], &expected) &&
                GetFileInformationByHandle(loaded_file, &actual) &&
                expected.dwVolumeSerialNumber == actual.dwVolumeSerialNumber &&
                expected.nFileIndexHigh == actual.nFileIndexHigh && expected.nFileIndexLow == actual.nFileIndexLow &&
                (expected.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) == 0U;
            if (loaded_file != INVALID_HANDLE_VALUE) CloseHandle(loaded_file);
            if (!same) {
                release();
                return {mf_deployment_state::probe_failure, ERROR_INVALID_DLL, "MFProbeFailure: loaded MF module identity differs from System32."};
            }
            HMODULE by_name = nullptr;
            const bool delay_name_trusted = GetModuleHandleExW(0U, names[index], &by_name) && by_name == modules[index];
            if (by_name != nullptr) FreeLibrary(by_name);
            if (!delay_name_trusted) {
                release();
                return {mf_deployment_state::probe_failure, ERROR_INVALID_DLL,
                    "MFProbeFailure: delay-import basename does not resolve to pinned System32 module."};
            }
        }
        constexpr const char* platform_exports[]{"MFStartup", "MFShutdown", "MFTEnumEx", "MFCreateMediaType",
            "MFCreateSample", "MFCreateMemoryBuffer", "MFCreateAttributes", "MFCreateFile"};
        constexpr const char* readwrite_exports[]{"MFCreateSourceReaderFromURL", "MFCreateSinkWriterFromURL"};
        for (const char* name : platform_exports) {
            if (GetProcAddress(modules[0], name) == nullptr) {
                release(); return {mf_deployment_state::probe_failure, ERROR_PROC_NOT_FOUND, "MFProbeFailure: required MFPlat export absent."};
            }
        }
        for (const char* name : readwrite_exports) {
            if (GetProcAddress(modules[1], name) == nullptr) {
                release(); return {mf_deployment_state::probe_failure, ERROR_PROC_NOT_FOUND, "MFProbeFailure: required MFReadWrite export absent."};
            }
        }
        for (size_t index = 0; index < 2U; ++index) {
            pinned.modules[index] = modules[index]; pinned.files[index] = files[index];
        }
        return {mf_deployment_state::available, 0U, "MFAvailable: System32 modules pinned."};
    } catch (...) {
        return {mf_deployment_state::probe_failure, ERROR_NOT_ENOUGH_MEMORY, "MFProbeFailure: module preflight failed."};
    }
}

} // namespace video_detail

namespace {
#if defined(LPB_P8_MF_TEST_SEAM)
thread_local bool synthetic_probe_enabled = false;
thread_local mf_deployment_state synthetic_probe_state = mf_deployment_state::available;
#endif
} // namespace

#if defined(LPB_P8_MF_TEST_SEAM)
void set_synthetic_mf_probe(mf_deployment_state state) noexcept {
    synthetic_probe_state = state; synthetic_probe_enabled = true;
}
void clear_synthetic_mf_probe() noexcept { synthetic_probe_enabled = false; }
#endif

mf_deployment_probe probe_software_video_encoder(lpb_context* context, lpb_video_codec codec) noexcept {
#if defined(LPB_P8_MF_TEST_SEAM)
    if (synthetic_probe_enabled) {
        const mf_deployment_probe result{synthetic_probe_state, 0U,
            synthetic_probe_state == mf_deployment_state::component_missing ? "MFComponentMissing: Synthetic System32 DLL absence." :
            synthetic_probe_state == mf_deployment_state::encoder_absent ? "MFH264EncoderAbsent: Synthetic successful zero enumeration." :
            synthetic_probe_state == mf_deployment_state::available ? "MFAvailable: Synthetic deployment result." :
            "MFProbeFailure: Synthetic startup/enumeration failure; no retry."};
        return result;
    }
#endif
    if (codec != LPB_VIDEO_CODEC_H264 && codec != LPB_VIDEO_CODEC_HEVC)
        return {mf_deployment_state::probe_failure, ERROR_INVALID_PARAMETER, "MFProbeFailure: unsupported codec query."};
    mf_runtime_guard runtime;
    if (!runtime.start(context)) return runtime.probe();
    MFT_REGISTER_TYPE_INFO input_filter{MFMediaType_Video, MFVideoFormat_NV12};
    MFT_REGISTER_TYPE_INFO output_filter{MFMediaType_Video,
        codec == LPB_VIDEO_CODEC_HEVC ? MFVideoFormat_HEVC : MFVideoFormat_H264};
    mf_activation_list activations{};
    const HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_SYNCMFT,
        &input_filter, &output_filter, &activations.values, &activations.count);
    if (FAILED(hr) || (activations.count > 0U && activations.values == nullptr))
        return {mf_deployment_state::probe_failure, static_cast<uint32_t>(hr), "MFProbeFailure: encoder enumeration failed or malformed; no retry."};
    if (activations.count == 0U)
        return {mf_deployment_state::encoder_absent, 0U, "MFEncoderAbsent: synchronous requested encoder enumeration succeeded with zero candidates."};
    if (SUCCEEDED(hr) && activations.values != nullptr) {
        for (UINT32 index = 0U; index < activations.count; ++index) {
            mf_owned_ptr<IMFTransform> candidate;
            if (activations.values[index] == nullptr ||
                FAILED(activations.values[index]->ActivateObject(IID_PPV_ARGS(candidate.put()))) ||
                !candidate) continue;
            mf_owned_ptr<IMFAttributes> attributes;
            if (FAILED(candidate->GetAttributes(attributes.put())) || !attributes) continue;
            UINT32 asynchronous = FALSE;
            const HRESULT async_hr = attributes->GetUINT32(MF_TRANSFORM_ASYNC, &asynchronous);
            if ((SUCCEEDED(async_hr) && asynchronous == FALSE) || async_hr == MF_E_ATTRIBUTENOTFOUND)
                return {mf_deployment_state::available, 0U, "MFAvailable: synchronous software encoder activated."};
        }
    }
    return {mf_deployment_state::probe_failure, 0U, "MFProbeFailure: enumerated encoders could not activate or validate; no retry."};
}

bool software_video_encoder_available(lpb_context* context, lpb_video_codec codec) noexcept {
    const auto probe = probe_software_video_encoder(context, codec);
    if (probe.state != mf_deployment_state::available) set_error(context, probe.reason);
    return probe.state == mf_deployment_state::available;
}


} // namespace lpb::media
