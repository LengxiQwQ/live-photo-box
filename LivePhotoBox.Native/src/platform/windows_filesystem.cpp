#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "platform/windows_filesystem.h"

lpb_platform_error lpb_platform_classify_error(uint32_t code) noexcept {
    switch (code) {
    case ERROR_DISK_FULL: case ERROR_HANDLE_DISK_FULL: return lpb_platform_error::disk_full;
    case ERROR_FILE_EXISTS: case ERROR_ALREADY_EXISTS: return lpb_platform_error::destination_exists;
    case ERROR_SHARING_VIOLATION: return lpb_platform_error::sharing_violation;
    case ERROR_ACCESS_DENIED: return lpb_platform_error::access_denied;
    default: return lpb_platform_error::other;
    }
}

lpb_platform_capabilities lpb_platform_query_capabilities() noexcept {
    // Replacement needs a separate exact-target authority protocol. No current
    // production caller has one, so the backend advertises it as unavailable.
    return {true, true, true, false};
}

bool lpb_platform_dispose_owned(void* owned_handle) noexcept {
    const HANDLE handle = static_cast<HANDLE>(owned_handle);
    if (handle == nullptr || handle == INVALID_HANDLE_VALUE) {
        SetLastError(ERROR_INVALID_HANDLE);
        return false;
    }
    FILE_DISPOSITION_INFO disposition{};
    disposition.DeleteFile = TRUE;
    if (SetFileInformationByHandle(handle, FileDispositionInfo,
            &disposition, sizeof(disposition)) != FALSE) return true;

    const DWORD disposition_error = GetLastError();
    if (disposition_error != ERROR_ACCESS_DENIED) return false;

    // Windows refuses to mark a read-only file for deletion. Clear that bit
    // through the retained CREATE_NEW handle, then retry disposition through
    // the same handle. Never resolve or mutate the temporary pathname here.
    FILE_BASIC_INFO basic{};
    if (!GetFileInformationByHandleEx(handle, FileBasicInfo, &basic, sizeof(basic))) return false;
    if ((basic.FileAttributes & FILE_ATTRIBUTE_READONLY) == 0) {
        SetLastError(disposition_error);
        return false;
    }
    basic.FileAttributes &= ~static_cast<DWORD>(FILE_ATTRIBUTE_READONLY);
    if (basic.FileAttributes == 0) basic.FileAttributes = FILE_ATTRIBUTE_NORMAL;
    if (!SetFileInformationByHandle(handle, FileBasicInfo, &basic, sizeof(basic))) return false;
    return SetFileInformationByHandle(handle, FileDispositionInfo,
        &disposition, sizeof(disposition)) != FALSE;
}

std::filesystem::path utf8_to_path(const char* utf8_str) noexcept
{
    if (utf8_str == nullptr || *utf8_str == '\0')
    {
        return {};
    }
    try {
        int wlen = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8_str, -1, nullptr, 0);
        if (wlen <= 1) return {};
        std::wstring wstr(wlen, 0);
        if (MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8_str, -1, wstr.data(), wlen) != wlen)
            return {};
        wstr.pop_back();
        return std::filesystem::path(wstr);
    } catch (...) { return {}; }
}

std::string path_to_utf8(const std::filesystem::path& path) noexcept
{
    try {
        const std::wstring wstr = path.wstring();
        if (wstr.empty() || wstr.size() > static_cast<size_t>(std::numeric_limits<int>::max())) return {};
        const int size = static_cast<int>(wstr.size());
        int ulen = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, wstr.data(), size,
            nullptr, 0, nullptr, nullptr);
        if (ulen <= 0) return {};
        std::string ustr(ulen, 0);
        if (WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, wstr.data(), size,
                ustr.data(), ulen, nullptr, nullptr) != ulen) return {};
        return ustr;
    } catch (...) { return {}; }
}

bool capture_file_identity_from_handle(
    void* file_handle,
    lpb_file_identity& identity,
    std::wstring& final_path) noexcept
{
    identity = {};
    final_path.clear();
    const HANDLE handle = static_cast<HANDLE>(file_handle);
    if (handle == nullptr || handle == INVALID_HANDLE_VALUE)
    {
        return false;
    }

    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(handle, &info))
    {
        return false;
    }

    identity.volume_serial = info.dwVolumeSerialNumber;
    identity.file_index = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) |
        static_cast<uint64_t>(info.nFileIndexLow);
    identity.file_size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) |
        static_cast<uint64_t>(info.nFileSizeLow);
    identity.link_count = info.nNumberOfLinks;

    try {
      std::vector<wchar_t> buffer(512);
      for (;;) {
        const DWORD length = GetFinalPathNameByHandleW(
            handle, buffer.data(), static_cast<DWORD>(buffer.size()), FILE_NAME_NORMALIZED);
        if (length == 0)
        {
            return false;
        }
        if (length < buffer.size())
        {
            final_path.assign(buffer.data(), length);
            return true;
        }
        if (buffer.size() >= 32768)
        {
            return false;
        }
        buffer.resize(buffer.size() * 2);
      }
    } catch (...) { identity = {}; final_path.clear(); return false; }
}

bool capture_file_identity(
    const char* utf8_path,
    lpb_file_identity& identity,
    std::wstring& final_path) noexcept
{
    identity = {};
    final_path.clear();
    const auto path = utf8_to_path(utf8_path);
    if (path.empty())
    {
        return false;
    }

    const HANDLE handle = CreateFileW(
        path.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (handle == INVALID_HANDLE_VALUE)
    {
        return false;
    }

    const bool result = capture_file_identity_from_handle(handle, identity, final_path);
    CloseHandle(handle);
    return result;
}

bool paths_alias(const char* first, const char* second) noexcept
{
    try
    {
        const auto left = utf8_to_path(first);
        const auto right = utf8_to_path(second);
        if (left.empty() || right.empty()) return false;

        std::error_code left_ec;
        std::error_code right_ec;
        auto left_absolute = std::filesystem::absolute(left, left_ec);
        auto right_absolute = std::filesystem::absolute(right, right_ec);
        if (left_ec) left_absolute = left;
        if (right_ec) right_absolute = right;
        const auto expand_long = [](const std::filesystem::path& p) -> std::wstring {
            std::wstring value = p.lexically_normal().make_preferred().wstring();
            if (value.find(L'~') != std::wstring::npos) {
                const DWORD needed = GetLongPathNameW(value.c_str(), nullptr, 0);
                if (needed > 0) {
                    std::wstring expanded(needed, L'\0');
                    const DWORD written = GetLongPathNameW(value.c_str(), expanded.data(), needed);
                    if (written > 0 && written < needed) {
                        expanded.resize(written);
                        return expanded;
                    }
                }
                const auto parent = p.parent_path();
                if (!parent.empty() && parent != p) {
                    const std::wstring parent_str = parent.lexically_normal().make_preferred().wstring();
                    const DWORD pneeded = GetLongPathNameW(parent_str.c_str(), nullptr, 0);
                    if (pneeded > 0) {
                        std::wstring pexpanded(pneeded, L'\0');
                        const DWORD pwritten = GetLongPathNameW(parent_str.c_str(), pexpanded.data(), pneeded);
                        if (pwritten > 0 && pwritten < pneeded) {
                            pexpanded.resize(pwritten);
                            return (std::filesystem::path(pexpanded) / p.filename()).lexically_normal().make_preferred().wstring();
                        }
                    }
                }
            }
            return value;
        };
        std::wstring left_norm = expand_long(left_absolute);
        std::wstring right_norm = expand_long(right_absolute);
        if (_wcsicmp(left_norm.c_str(), right_norm.c_str()) == 0) return true;

        std::error_code equivalent_ec;
        return std::filesystem::equivalent(left, right, equivalent_ec) && !equivalent_ec;
    }
    catch (...)
    {
        return true; // Fail closed: cannot prove paths are distinct
    }
}



bool lpb_platform_publish_owned_no_replace(
    void* owned_handle, const std::filesystem::path& destination) noexcept
{
    const HANDLE handle = static_cast<HANDLE>(owned_handle);
    if (handle == nullptr || handle == INVALID_HANDLE_VALUE || destination.empty()) {
        SetLastError(ERROR_INVALID_PARAMETER);
        return false;
    }
    try {
        const std::wstring name = destination.native();
        if (name.size() > (std::numeric_limits<DWORD>::max() / sizeof(wchar_t))) {
            SetLastError(ERROR_INVALID_PARAMETER);
            return false;
        }
        std::vector<uint8_t> buffer(sizeof(FILE_RENAME_INFO) + name.size() * sizeof(wchar_t));
        auto* rename = reinterpret_cast<FILE_RENAME_INFO*>(buffer.data());
        std::memset(rename, 0, buffer.size());
        rename->ReplaceIfExists = FALSE;
        rename->RootDirectory = nullptr;
        rename->FileNameLength = static_cast<DWORD>(name.size() * sizeof(wchar_t));
        std::memcpy(rename->FileName, name.data(), rename->FileNameLength);
        return SetFileInformationByHandle(handle, FileRenameInfo, rename,
            static_cast<DWORD>(buffer.size())) != FALSE;
    } catch (...) {
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return false;
    }
}

// Win32 exact-object ownership and publish backend. This file initially keeps
// the proven P1–P3 behavior while the callers are routed through this boundary.

// Creates a unique temporary file with CREATE_NEW so the returned handle is
// provably the FIRST creation of that filesystem object: the kernel atomically
// fails with ERROR_FILE_EXISTS if any other object (including a pre-seeded
// foreign file) already owns the candidate name, and the caller holds the
// creating handle from the very first moment of the object's existence.  This
// is the ownership anchor for the whole Cleaner publish chain: unlike
// GetTempFileNameW (which creates an empty file, closes its handle, and
// returns a pathname that can be raced), no code path ever re-opens a pathname
// to re-establish ownership.  A name collision simply retries with a fresh
// random name.
HANDLE lpb_create_unique_temp_file(const std::filesystem::path& dir,
    const wchar_t* prefix, std::filesystem::path& out_path,
    const wchar_t* suffix, bool deny_foreign_writes) noexcept
{
    try
    {
        std::random_device rd;
        for (int attempt = 0; attempt < 16; ++attempt)
        {
            const unsigned long r1 = rd();
            const unsigned long r2 = rd();
            std::wstring name = std::wstring(prefix) + L"-"
                + std::to_wstring(static_cast<unsigned long>(GetCurrentProcessId())) + L"-"
                + std::to_wstring(static_cast<unsigned long>(GetTickCount64() & 0xFFFFFFFFull)) + L"-"
                + std::to_wstring(r1) + L"-" + std::to_wstring(r2) + suffix;
            const std::filesystem::path candidate = dir / name;
            HANDLE h = CreateFileW(candidate.c_str(), GENERIC_READ | GENERIC_WRITE | DELETE,
                deny_foreign_writes ? (FILE_SHARE_READ | FILE_SHARE_DELETE)
                                    : (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE), nullptr,
                CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (h != INVALID_HANDLE_VALUE)
            {
                out_path = candidate;
                return h;
            }
            const DWORD err = GetLastError();
            if (err != ERROR_FILE_EXISTS && err != ERROR_ALREADY_EXISTS)
            {
                return INVALID_HANDLE_VALUE;
            }
            // Name collision: retry with a fresh random name.
        }
        SetLastError(ERROR_FILE_EXISTS);
        return INVALID_HANDLE_VALUE;
    }
    catch (...)
    {
        // Any random-device / allocation / conversion failure must surface as
        // a clean failure, never terminate through noexcept.
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return INVALID_HANDLE_VALUE;
    }
}

// Unified handle-based no-overwrite publication for Cleaner-owned outputs.
//
// The SOURCE object is the one `handle` was created for (CREATE_NEW first
// creation).  It is renamed to `dest` THROUGH THE HANDLE itself
// (SetFileInformationByHandle / FileRenameInfo with ReplaceIfExists = FALSE),
// never through MoveFileExW(sourcePathname, ...): a foreign object that takes
// over the source pathname after creation must not be able to redirect the
// publish.  Identity is captured from the same handle
// (GetFileInformationByHandle) and registered in the transaction's staged
// output registry; the caller then closes the handle.  `temp_source` is the
// pathname the object was created at and is used ONLY by the test-harness
// race seam and for naming; it never re-establishes ownership.
//
// On any failure the object is left in place (either still at `temp_source`,
// or, after a successful rename, at `dest`), and the caller must dispose of
// it through this same handle (FileDispositionInfo).  This function never
// deletes by pathname and never touches a foreign object.  A destination that
// already exists (including a foreign object placed there mid-flight) fails
// closed and the owned object is deleted through the handle.
bool lpb_publish_cleaner_output_handle(
    lpb_context* context,
    int32_t artifact_role,
    HANDLE handle,
    const std::filesystem::path& temp_source,
    const std::filesystem::path& dest,
    const std::string& dest_path) noexcept
{
    // temp_source is consumed only by the test-harness race seam below; in
    // production builds it is intentionally unused (never re-establishes
    // ownership) and is referenced purely to keep the parameter meaningful.
    static_cast<void>(temp_source);
#if defined(LPB_NATIVE_TEST_HARNESS)
    if (context != nullptr && context->cleaner_hook.swap_temp_source_before_publish != 0)
    {
        // Role-targeted seam: only a publish whose artifact_role equals the
        // armed target (or the ANY sentinel) consumes the one-shot fault.
        // Publishes for any other role run normally and leave the seam armed,
        // so a test can prove the fault fired on exactly the intended sink.
        const int32_t target = context->cleaner_hook.target_artifact_role;
        const bool role_matches =
            target == LPB_CLEANER_TEST_HOOK_TARGET_ANY || target == artifact_role;
        if (role_matches)
        {
            context->cleaner_hook.swap_temp_source_before_publish = 0;
            context->cleaner_hook.last_triggered_artifact_role = artifact_role;
            context->cleaner_hook.trigger_count += 1;
            try
            {
            // Stage the race: move the owned object (by THIS handle) to a side
            // pathname, then create a foreign object at the original temp
            // pathname.  The publish below must still move the ORIGINAL object
            // and must leave the foreign object untouched.
            std::filesystem::path side = temp_source;
            side += L".lpb-race-side";
            const std::wstring side_w = side.native();
            std::vector<uint8_t> side_buf(sizeof(FILE_RENAME_INFO) + side_w.size() * sizeof(wchar_t));
            auto* side_info = reinterpret_cast<FILE_RENAME_INFO*>(side_buf.data());
            std::memset(side_info, 0, side_buf.size());
            side_info->ReplaceIfExists = FALSE;
            side_info->RootDirectory = nullptr;
            side_info->FileNameLength = static_cast<DWORD>(side_w.size() * sizeof(wchar_t));
            std::memcpy(side_info->FileName, side_w.c_str(), side_info->FileNameLength);
            if (!SetFileInformationByHandle(handle, FileRenameInfo, side_info, static_cast<DWORD>(side_buf.size())))
            {
                // Could not stage the takeover; fail closed rather than run a
                // publish the test cannot distinguish from a benign path.
                return false;
            }
            HANDLE foreign = CreateFileW(temp_source.c_str(), GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (foreign == INVALID_HANDLE_VALUE)
            {
                return false;
            }
            const char marker[] = "LPB-FOREIGN-RACE-MARKER";
            DWORD written = 0;
            static_cast<void>(WriteFile(foreign, marker, static_cast<DWORD>(sizeof(marker) - 1), &written, nullptr));
            CloseHandle(foreign);
        }
            catch (...)
            {
                return false;
            }
        }
    }
#endif
    try
    {
        if (!lpb_platform_publish_owned_no_replace(handle, dest))
        {
            return false;
        }
        BY_HANDLE_FILE_INFORMATION finfo{};
        if (!GetFileInformationByHandle(handle, &finfo))
        {
            return false;
        }
        lpb_file_identity identity{};
        identity.volume_serial = finfo.dwVolumeSerialNumber;
        identity.file_index = (static_cast<uint64_t>(finfo.nFileIndexHigh) << 32) | finfo.nFileIndexLow;
        identity.file_size = (static_cast<uint64_t>(finfo.nFileSizeHigh) << 32) | finfo.nFileSizeLow;
        identity.link_count = finfo.nNumberOfLinks;
        record_cleaner_staged_output(context, artifact_role, dest_path, identity);
        return true;
    }
    catch (...)
    {
        return false;
    }
}

namespace {
std::wstring normalized_path(const std::filesystem::path& path) {
    const auto abs = std::filesystem::absolute(path);
    auto value = abs.lexically_normal().make_preferred().wstring();
    if (value.find(L'~') != std::wstring::npos) {
        const DWORD needed = GetLongPathNameW(value.c_str(), nullptr, 0);
        if (needed > 0) {
            std::wstring expanded(needed, L'\0');
            const DWORD written = GetLongPathNameW(value.c_str(), expanded.data(), needed);
            if (written > 0 && written < needed) {
                expanded.resize(written);
                value = std::move(expanded);
            }
        } else {
            const auto parent = abs.parent_path();
            if (!parent.empty() && parent != abs) {
                const std::wstring parent_str = parent.lexically_normal().make_preferred().wstring();
                const DWORD pneeded = GetLongPathNameW(parent_str.c_str(), nullptr, 0);
                if (pneeded > 0) {
                    std::wstring pexpanded(pneeded, L'\0');
                    const DWORD pwritten = GetLongPathNameW(parent_str.c_str(), pexpanded.data(), pneeded);
                    if (pwritten > 0 && pwritten < pneeded) {
                        pexpanded.resize(pwritten);
                        value = (std::filesystem::path(pexpanded) / abs.filename()).lexically_normal().make_preferred().wstring();
                    }
                }
            }
        }
    }
    if (value.compare(0, 8, L"\\\\?\\UNC\\") == 0) value = L"\\\\" + value.substr(8);
    else if (value.compare(0, 4, L"\\\\?\\") == 0) value.erase(0, 4);
    while (value.size() > 3 && value.back() == L'\\') value.pop_back();
    return value;
}

bool exact_owned_path(HANDLE handle, const std::filesystem::path& path) noexcept {
    try {
        lpb_file_identity owned{}, named{};
        std::wstring owned_path, named_path;
        if (!capture_file_identity_from_handle(handle, owned, owned_path)) return false;
        HANDLE named_handle = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (named_handle == INVALID_HANDLE_VALUE) return false;
        FILE_ATTRIBUTE_TAG_INFO tag{};
        const bool valid = GetFileInformationByHandleEx(named_handle, FileAttributeTagInfo,
            &tag, sizeof(tag)) != FALSE &&
            (tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0 &&
            capture_file_identity_from_handle(named_handle, named, named_path);
        CloseHandle(named_handle);
        return valid && owned.volume_serial == named.volume_serial &&
            owned.file_index == named.file_index && owned.link_count == 1 &&
            named.link_count == 1 &&
            lpb_platform_same_named_path(path, owned_path);
    } catch (...) {
        return false;
    }
}

bool owned_handle_read_at(void* user, uint64_t offset, std::span<uint8_t> bytes) noexcept {
    const HANDLE file = static_cast<HANDLE>(user);
    if (file == nullptr || file == INVALID_HANDLE_VALUE ||
        offset > static_cast<uint64_t>(std::numeric_limits<LONGLONG>::max())) return false;
    LARGE_INTEGER seek{};
    seek.QuadPart = static_cast<LONGLONG>(offset);
    if (!SetFilePointerEx(file, seek, nullptr, FILE_BEGIN)) return false;
    while (!bytes.empty()) {
        const DWORD count = static_cast<DWORD>(std::min<size_t>(bytes.size(), 1024 * 1024));
        DWORD read = 0;
        if (!ReadFile(file, bytes.data(), count, &read, nullptr) || read == 0 || read > count)
            return false;
        bytes = bytes.subspan(read);
    }
    return true;
}
}

bool lpb_platform_same_named_path(const std::filesystem::path& expected, const std::filesystem::path& actual) noexcept {
    try {
        return !expected.empty() && !actual.empty() &&
            _wcsicmp(normalized_path(expected).c_str(), normalized_path(actual).c_str()) == 0;
    } catch (...) { return false; }
}

bool lpb_platform_path_is_reparse_point(const std::filesystem::path& path) noexcept {
    if (path.empty()) return false;
    HANDLE handle = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
        OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    FILE_ATTRIBUTE_TAG_INFO tag{};
    const bool result = GetFileInformationByHandleEx(handle, FileAttributeTagInfo,
        &tag, sizeof(tag)) != FALSE &&
        ((tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || tag.ReparseTag != 0);
    CloseHandle(handle);
    return result;
}

bool lpb_platform_pin_directory(const std::filesystem::path& directory,
    void*& owned_handle) noexcept
{
    owned_handle = nullptr;
    if (directory.empty() || lpb_platform_path_is_reparse_point(directory)) return false;
    HANDLE handle = CreateFileW(directory.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES,
        // Pin the exact directory object against rename-away until commit.
        FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    try {
        lpb_file_identity identity{};
        std::wstring actual;
        if (!capture_file_identity_from_handle(handle, identity, actual) ||
            !lpb_platform_same_named_path(directory, actual)) {
            CloseHandle(handle);
            SetLastError(ERROR_INVALID_NAME);
            return false;
        }
        owned_handle = handle;
        return true;
    } catch (...) {
        CloseHandle(handle);
        SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return false;
    }
}

windows_readonly_source::~windows_readonly_source() noexcept { close(); }

void windows_readonly_source::close() noexcept {
    HANDLE file = static_cast<HANDLE>(file_);
    if (file != nullptr && file != INVALID_HANDLE_VALUE) {
        CloseHandle(file);
    }
    file_ = nullptr;
    file_size_ = 0;
    volume_serial_ = 0;
    file_index_ = 0;
    for (auto it = directories_.rbegin(); it != directories_.rend(); ++it) {
        HANDLE dir = static_cast<HANDLE>(*it);
        if (dir != nullptr && dir != INVALID_HANDLE_VALUE) {
            CloseHandle(dir);
        }
    }
    directories_.clear();
}

bool windows_readonly_source::capture_identity(lpb_file_identity& identity) const noexcept {
    identity = {};
    BY_HANDLE_FILE_INFORMATION info{};
    if (!file_ || !GetFileInformationByHandle(file_, &info)) return false;
    identity.volume_serial = info.dwVolumeSerialNumber;
    identity.file_index = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
    identity.file_size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    identity.link_count = info.nNumberOfLinks;
    return true;
}

bool windows_readonly_source::open(const std::filesystem::path& source, bool pin_ancestors) noexcept {
    close();
    if (source.empty()) return false;
    try {
        const auto absolute = std::filesystem::absolute(source).lexically_normal();
        if (pin_ancestors) {
            std::vector<std::filesystem::path> parents;
            for (auto p = absolute.parent_path(); !p.empty() && p != p.root_path(); p = p.parent_path()) {
                parents.push_back(p);
            }
            directories_.reserve(parents.size());
            for (auto it = parents.rbegin(); it != parents.rend(); ++it) {
                HANDLE dir_handle = CreateFileW(it->c_str(), FILE_READ_ATTRIBUTES,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
                if (dir_handle == INVALID_HANDLE_VALUE) {
                    close();
                    return false;
                }
                directories_.push_back(dir_handle);
                FILE_ATTRIBUTE_TAG_INFO directory_tag{};
                const auto is_benign_cloud_tag = [](ULONG reparse_tag) noexcept {
                    return (reparse_tag & 0xFFFF0FFFUL) == 0x9000001AUL || reparse_tag == 0x80000021UL;
                };
                if (!GetFileInformationByHandleEx(dir_handle, FileAttributeTagInfo, &directory_tag, sizeof(directory_tag)) ||
                    ((directory_tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                     !is_benign_cloud_tag(directory_tag.ReparseTag)) ||
                    (directory_tag.ReparseTag != 0 && !is_benign_cloud_tag(directory_tag.ReparseTag)) ||
                    (directory_tag.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) {
                    close();
                    return false;
                }
            }
        }
        const auto is_benign_cloud_tag = [](ULONG reparse_tag) noexcept {
            // Strictly IO_REPARSE_TAG_CLOUD..IO_REPARSE_TAG_CLOUD_F (0x9000x01A) and IO_REPARSE_TAG_ONEDRIVE (0x80000021).
            return (reparse_tag & 0xFFFF0FFFUL) == 0x9000001AUL || reparse_tag == 0x80000021UL;
        };
        constexpr DWORD kReadShare = FILE_SHARE_READ;
        HANDLE file_handle = CreateFileW(absolute.c_str(), GENERIC_READ, kReadShare, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (file_handle == INVALID_HANDLE_VALUE) {
            close();
            return false;
        }
        file_ = file_handle;
        FILE_ATTRIBUTE_TAG_INFO tag{};
        if (!GetFileInformationByHandleEx(file_handle, FileAttributeTagInfo, &tag, sizeof(tag)) ||
            (tag.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
            close();
            return false;
        }
        const bool is_cloud_placeholder = (tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
            is_benign_cloud_tag(tag.ReparseTag);
        if (((tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 && !is_cloud_placeholder) ||
            (tag.ReparseTag != 0 && !is_cloud_placeholder)) {
            close();
            return false;
        }
        lpb_file_identity initial_identity{};
        std::wstring initial_final_path;
        if (!capture_file_identity_from_handle(file_handle, initial_identity, initial_final_path)) {
            close();
            return false;
        }
        if (is_cloud_placeholder) {
            // Reopen without FILE_FLAG_OPEN_REPARSE_POINT so Windows Cloud Filter hydrates OneDrive/iCloud files on read,
            // while holding file_handle open and verifying identical object identity and non-redirecting tag.
            HANDLE hydrated = CreateFileW(absolute.c_str(), GENERIC_READ, kReadShare, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hydrated == INVALID_HANDLE_VALUE) {
                close();
                return false;
            }
            FILE_ATTRIBUTE_TAG_INFO hydrated_tag{};
            lpb_file_identity hydrated_identity{};
            std::wstring hydrated_final_path;
            const bool hydrated_tag_ok = GetFileInformationByHandleEx(hydrated, FileAttributeTagInfo, &hydrated_tag, sizeof(hydrated_tag)) != FALSE &&
                (hydrated_tag.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 &&
                (((hydrated_tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0 && hydrated_tag.ReparseTag == 0) ||
                 is_benign_cloud_tag(hydrated_tag.ReparseTag));
            const bool hydrated_id_ok = hydrated_tag_ok &&
                capture_file_identity_from_handle(hydrated, hydrated_identity, hydrated_final_path) &&
                hydrated_identity.volume_serial == initial_identity.volume_serial &&
                hydrated_identity.file_index == initial_identity.file_index;
            if (!hydrated_id_ok) {
                CloseHandle(hydrated);
                close();
                return false;
            }
            CloseHandle(file_handle);
            file_handle = hydrated;
            file_ = file_handle;
            initial_identity = hydrated_identity;
        }
        file_size_ = initial_identity.file_size;
        volume_serial_ = initial_identity.volume_serial;
        file_index_ = initial_identity.file_index;
        return true;
    } catch (...) {
        close();
        return false;
    }
}

bool windows_readonly_source::read_at(uint64_t offset, std::span<uint8_t> bytes) const noexcept {
    if (file_ == nullptr || file_ == INVALID_HANDLE_VALUE ||
        offset > file_size_ || bytes.size() > file_size_ - offset) {
        return false;
    }
    if (bytes.empty()) return true;
    return owned_handle_read_at(file_, offset, bytes);
}

bool windows_readonly_source::read_all_bounded(uint64_t min_bytes, uint64_t max_bytes,
    std::vector<uint8_t>& out_bytes) const noexcept {
    out_bytes.clear();
    if (file_ == nullptr || file_ == INVALID_HANDLE_VALUE ||
        file_size_ < min_bytes || file_size_ > max_bytes ||
        file_size_ > std::numeric_limits<size_t>::max()) {
        return false;
    }
    try {
        out_bytes.resize(static_cast<size_t>(file_size_));
    } catch (...) {
        out_bytes.clear();
        return false;
    }
    if (out_bytes.empty()) return true;
    if (!read_at(0, std::span<uint8_t>(out_bytes.data(), out_bytes.size()))) {
        out_bytes.clear();
        return false;
    }
    return true;
}

lpb::random_access_reader windows_readonly_source::reader() const noexcept {
    if (file_ == nullptr || file_ == INVALID_HANDLE_VALUE) return {};
    return {file_size_, file_, owned_handle_read_at};
}

bool windows_readonly_source::verify_same_identity(const std::filesystem::path& source) const noexcept {
    if (file_ == nullptr || file_ == INVALID_HANDLE_VALUE || source.empty()) return false;
    try {
        HANDLE check_handle = CreateFileW(source.c_str(), FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (check_handle == INVALID_HANDLE_VALUE) return false;
        FILE_ATTRIBUTE_TAG_INFO tag{};
        lpb_file_identity current{};
        std::wstring current_path;
        const auto is_benign_cloud_tag = [](ULONG reparse_tag) noexcept {
            // Strictly IO_REPARSE_TAG_CLOUD..IO_REPARSE_TAG_CLOUD_F (0x9000x01A) and IO_REPARSE_TAG_ONEDRIVE (0x80000021).
            return (reparse_tag & 0xFFFF0FFFUL) == 0x9000001AUL || reparse_tag == 0x80000021UL;
        };
        const bool tag_ok = GetFileInformationByHandleEx(check_handle, FileAttributeTagInfo, &tag, sizeof(tag)) != FALSE &&
            (tag.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 &&
            (((tag.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0 && tag.ReparseTag == 0) ||
             is_benign_cloud_tag(tag.ReparseTag));
        const bool ok = tag_ok &&
            capture_file_identity_from_handle(check_handle, current, current_path) &&
            current.volume_serial == volume_serial_ &&
            current.file_index == file_index_ &&
            current.file_size == file_size_;
        CloseHandle(check_handle);
        return ok;
    } catch (...) {
        return false;
    }
}

windows_owned_output::~windows_owned_output() noexcept { abort(); }

bool windows_owned_output::create(const std::filesystem::path& destination,
    const wchar_t* prefix, const wchar_t* suffix, bool deny_foreign_writes) noexcept
{
    if (handle_ != nullptr || destination.empty() || prefix == nullptr || suffix == nullptr) return false;
    try {
        const auto directory = destination.parent_path();
        if (directory.empty()) return false;
        if (!lpb_platform_pin_directory(directory, directory_handle_)) return false;
        HANDLE file = lpb_create_unique_temp_file(directory, prefix, temp_path_, suffix, deny_foreign_writes);
        if (file == INVALID_HANDLE_VALUE) {
            CloseHandle(static_cast<HANDLE>(directory_handle_));
            directory_handle_ = nullptr;
            return false;
        }
        handle_ = file;
        if (!exact_owned_path(file, temp_path_)) {
            abort();
            return false;
        }
        return true;
    } catch (...) {
        abort();
        return false;
    }
}

bool windows_owned_output::write_all(std::span<const uint8_t> bytes) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    if (file == nullptr || file == INVALID_HANDLE_VALUE) return false;
    while (!bytes.empty()) {
        const DWORD count = static_cast<DWORD>(std::min<size_t>(bytes.size(), 1024 * 1024));
        DWORD written = 0;
        if (!WriteFile(file, bytes.data(), count, &written, nullptr) || written == 0 || written > count)
            return false;
        bytes = bytes.subspan(written);
    }
    return true;
}

bool windows_owned_output::copy_from_readonly(const std::filesystem::path& source) noexcept {
    windows_readonly_source input;
    if (!input.open(source)) return false;
    uint64_t remaining = input.size();
    uint64_t offset = 0;
    uint8_t buffer[64 * 1024];
    while (remaining > 0) {
        const size_t chunk = static_cast<size_t>(std::min<uint64_t>(remaining, sizeof(buffer)));
        if (!input.read_at(offset, std::span<uint8_t>(buffer, chunk)) ||
            !write_all(std::span<const uint8_t>(buffer, chunk))) {
            return false;
        }
        offset += chunk;
        remaining -= chunk;
    }
    return true;
}

bool windows_owned_output::compute_sha256(uint8_t out_hash[32]) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    return out_hash && file != nullptr && file != INVALID_HANDLE_VALUE &&
        lpb::crypto::sha256_file(file, out_hash);
}

bool windows_owned_output::flush() noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    return file != nullptr && file != INVALID_HANDLE_VALUE && FlushFileBuffers(file) != FALSE;
}

bool windows_owned_output::ready_to_consume() noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    lpb_file_identity staged{};
    std::wstring staged_path;
    return file != nullptr && file != INVALID_HANDLE_VALUE &&
        exact_owned_path(file, temp_path_) && flush() &&
        capture_file_identity_from_handle(file, staged, staged_path) &&
        staged.file_size > 0 && staged.link_count == 1;
}

lpb::random_access_reader windows_owned_output::reader() noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    lpb_file_identity identity{};
    std::wstring path;
    if (file == nullptr || file == INVALID_HANDLE_VALUE ||
        !capture_file_identity_from_handle(file, identity, path)) return {};
    return {identity.file_size, file, owned_handle_read_at};
}

bool windows_owned_output::capture_identity(lpb_file_identity& identity) noexcept {
    identity={};std::wstring path;
    return handle_ && exact_owned_path(static_cast<HANDLE>(handle_),temp_path_) &&
        capture_file_identity_from_handle(static_cast<HANDLE>(handle_),identity,path);
}

bool windows_owned_output::publish_no_replace(const std::filesystem::path& destination,
    const lpb_file_identity* expected_identity) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    if (file == nullptr || file == INVALID_HANDLE_VALUE || destination.empty() ||
        destination.parent_path() != temp_path_.parent_path() ||
        !ready_to_consume()) return false;
    lpb_file_identity staged{};
    std::wstring staged_path;
    if (!capture_file_identity_from_handle(file, staged, staged_path) ||
        staged.file_size == 0 || staged.link_count != 1) return false;
    if (GetFileAttributesW(destination.c_str()) != INVALID_FILE_ATTRIBUTES ||
        GetLastError() != ERROR_FILE_NOT_FOUND) return false;
    if (!lpb_platform_publish_owned_no_replace(file, destination)) return false;
    lpb_file_identity published{};
    std::wstring published_path;
    if (!capture_file_identity_from_handle(file, published, published_path) ||
        published.volume_serial != staged.volume_serial ||
        published.file_index != staged.file_index ||
        published.file_size != staged.file_size ||
        published.link_count != staged.link_count ||
        (expected_identity != nullptr &&
            (published.volume_serial != expected_identity->volume_serial ||
                published.file_index != expected_identity->file_index ||
                published.file_size != expected_identity->file_size ||
                published.link_count != expected_identity->link_count)) ||
        !exact_owned_path(file, destination)) return false;
    CloseHandle(file);
    CloseHandle(static_cast<HANDLE>(directory_handle_));
    handle_ = nullptr;
    directory_handle_ = nullptr;
    temp_path_.clear();
    return true;
}

bool windows_owned_output::publish_registered_no_replace(lpb_context* context,
    int32_t artifact_role, const std::filesystem::path& destination) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    if (context == nullptr || file == nullptr || file == INVALID_HANDLE_VALUE ||
        destination.empty() || destination.parent_path() != temp_path_.parent_path() ||
        !ready_to_consume()) return false;

    lpb_file_identity created{};
    std::wstring created_path;
    if (!capture_file_identity_from_handle(file, created, created_path) ||
        created.file_size == 0 || created.link_count != 1) return false;

    try {
        const std::string final_path = path_to_utf8(destination);
        if (final_path.empty()) return false;
        record_cleaner_staged_output(context, artifact_role, final_path, created);
        if (!has_unique_staged_output_registration(context, artifact_role, destination, created))
            return false;
    } catch (...) {
        return false;
    }

    // publish_no_replace verifies the same still-open handle and fails closed
    // on a destination collision. The registered identity was taken before
    // this rename from the CREATE_NEW handle, never re-opened by pathname.
    return publish_no_replace(destination, &created);
}

bool windows_owned_output::capture_cleanup_identity(lpb_file_identity& identity,
    std::string& original_staging_path, std::string& actual_owned_handle_path) noexcept {
    identity = {};
    original_staging_path.clear();
    actual_owned_handle_path.clear();
    try { original_staging_path = path_to_utf8(temp_path_); }
    catch (...) { original_staging_path.clear(); }

    HANDLE file = static_cast<HANDLE>(handle_);
    if (file == nullptr || file == INVALID_HANDLE_VALUE) return false;
    std::wstring final_path;
    if (!capture_file_identity_from_handle(file, identity, final_path)) return false;
    try { actual_owned_handle_path = path_to_utf8(std::filesystem::path(final_path)); }
    catch (...) { actual_owned_handle_path.clear(); }
    return true;
}

void windows_owned_output::abort() noexcept {
    static_cast<void>(abort_and_confirm());
}

bool windows_owned_output::abort_and_confirm() noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    bool disposed = true;
    DWORD cleanup_error = ERROR_SUCCESS;
    if (file != nullptr && file != INVALID_HANDLE_VALUE) {
        disposed = lpb_platform_dispose_owned(file);
        if (!disposed) cleanup_error = GetLastError();
        if (!CloseHandle(file)) {
            if (cleanup_error == ERROR_SUCCESS) cleanup_error = GetLastError();
            disposed = false;
        }
    }
    HANDLE directory = static_cast<HANDLE>(directory_handle_);
    if (directory != nullptr && directory != INVALID_HANDLE_VALUE && !CloseHandle(directory)) {
        if (cleanup_error == ERROR_SUCCESS) cleanup_error = GetLastError();
        disposed = false;
    }
    handle_ = nullptr;
    directory_handle_ = nullptr;
    temp_path_.clear();
    SetLastError(disposed ? ERROR_SUCCESS : cleanup_error);
    return disposed;
}

bool abort_owned_output_and_report(lpb_context* context, windows_owned_output& output,
    const char* original_failure, bool report_original_on_success) noexcept {
    std::string original_message;
    std::string original_staging_path;
    std::string actual_owned_handle_path;
    lpb_file_identity owned_identity{};
    const bool identity_captured = output.capture_cleanup_identity(
        owned_identity, original_staging_path, actual_owned_handle_path);
    try {
        if (original_failure != nullptr) {
            original_message = original_failure;
        } else if (context != nullptr) {
            std::scoped_lock lock(context->error_mutex);
            original_message = context->last_error;
        }
    } catch (...) { }

    const bool cleanup_confirmed = output.abort_and_confirm();
    if (cleanup_confirmed) {
        if (report_original_on_success && original_failure != nullptr) set_error(context, original_failure);
        return true;
    }

    const DWORD cleanup_error = GetLastError();
    try {
        std::string message = "[CleanupFailed] Original failure: ";
        message += original_message.empty() ? "Native operation failed." : original_message;
        message += "; Native could not dispose of the exact owned staging object (Win32 error: ";
        message += std::to_string(cleanup_error);
        message += "; originalStagingPath=";
        message += original_staging_path.empty() ? "<unavailable>" : original_staging_path;
        if (identity_captured) {
            message += "; ownedHandleIdentity.volumeSerial=";
            message += std::to_string(owned_identity.volume_serial);
            message += "; ownedHandleIdentity.fileIndex=";
            message += std::to_string(owned_identity.file_index);
            message += "; actualFinalPathFromOwnedHandle=";
            message += actual_owned_handle_path.empty() ? "<unavailable>" : actual_owned_handle_path;
        } else {
            message += "; ownedHandleIdentity=<unavailable>";
        }
        message += "; identity and actual path were captured from the retained owned handle, without re-resolving the staging pathname).";
        set_error(context, message.c_str());
    } catch (...) {
        set_error(context, "[CleanupFailed] Native could not dispose of the exact owned staging object.");
    }
    return false;
}

bool windows_owned_output::write_at(uint64_t offset, std::span<const uint8_t> bytes) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    if (file == nullptr || file == INVALID_HANDLE_VALUE ||
        offset > static_cast<uint64_t>((std::numeric_limits<LONGLONG>::max)()) ||
        bytes.size() > static_cast<size_t>((std::numeric_limits<LONGLONG>::max)() - static_cast<LONGLONG>(offset)) ||
        !exact_owned_path(file, temp_path_)) return false;

    LARGE_INTEGER current_size{};
    if (!GetFileSizeEx(file, &current_size) || current_size.QuadPart < 0) return false;
    const uint64_t file_size = static_cast<uint64_t>(current_size.QuadPart);
    if (offset > file_size || (bytes.size() > file_size - offset && offset != file_size)) return false;
    if (bytes.empty()) return true;

    LARGE_INTEGER original_position{};
    LARGE_INTEGER start{};
    start.QuadPart = static_cast<LONGLONG>(offset);
    if (!SetFilePointerEx(file, {}, &original_position, FILE_CURRENT) ||
        !SetFilePointerEx(file, start, nullptr, FILE_BEGIN)) return false;

    bool okay = true;
    auto remaining = bytes;
    while (!remaining.empty()) {
        const DWORD count = static_cast<DWORD>(std::min<size_t>(remaining.size(), 1024 * 1024));
        DWORD written = 0;
        if (!WriteFile(file, remaining.data(), count, &written, nullptr) || written == 0 || written > count) {
            okay = false;
            break;
        }
        remaining = remaining.subspan(written);
    }

    const DWORD write_error = okay ? ERROR_SUCCESS : GetLastError();
    const bool restored = SetFilePointerEx(file, original_position, nullptr, FILE_BEGIN) != FALSE;
    if (!okay) SetLastError(write_error);
    return okay && restored && exact_owned_path(file, temp_path_);
}

bool windows_owned_output::size(uint64_t& out_size) noexcept {
    HANDLE file = static_cast<HANDLE>(handle_);
    LARGE_INTEGER current_size{};
    if (file == nullptr || file == INVALID_HANDLE_VALUE || !exact_owned_path(file, temp_path_) ||
        !GetFileSizeEx(file, &current_size) || current_size.QuadPart < 0) return false;
    out_size = static_cast<uint64_t>(current_size.QuadPart);
    return true;
}
