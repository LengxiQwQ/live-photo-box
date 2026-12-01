#include <algorithm>
#include <array>
#include <charconv>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace fs = std::filesystem;

namespace {

void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

void reset_directory(const fs::path& dir) {
    std::error_code ec;
    fs::remove_all(dir, ec);
    fs::create_directories(dir);
}

void copy_fixture(const fs::path& src, const fs::path& dst) {
    require(fs::is_regular_file(src), "Required synthetic fixture file is missing.");
    fs::copy_file(src, dst, fs::copy_options::overwrite_existing);
}

void extract_huawei_motion_mp4(const fs::path& huawei_jpeg, const fs::path& output_mp4) {
    std::ifstream in(huawei_jpeg, std::ios::binary | std::ios::ate);
    require(in.is_open(), "Required Huawei RealSample (华为-Mate80.jpg) is missing.");
    const auto file_size = static_cast<uint64_t>(in.tellg());
    require(file_size > 60, "Huawei RealSample is too small to contain LIVE_ footer.");

    std::array<char, 60> footer{};
    in.seekg(static_cast<std::streamoff>(file_size - 60), std::ios::beg);
    in.read(footer.data(), static_cast<std::streamsize>(footer.size()));
    require(in.gcount() == 60, "Failed to read Huawei LIVE_ footer.");

    const std::string_view tail(footer.data() + 40, 20);
    require(tail.starts_with("LIVE_"), "Huawei RealSample footer does not start with LIVE_.");

    size_t digits_end = 5;
    while (digits_end < tail.size() && tail[digits_end] >= '0' && tail[digits_end] <= '9') {
        ++digits_end;
    }
    require(digits_end > 5, "Huawei LIVE_ footer has no declared byte length.");

    uint64_t declared_length = 0;
    const auto parsed = std::from_chars(tail.data() + 5, tail.data() + digits_end, declared_length);
    require(parsed.ec == std::errc{} && declared_length > 20, "Invalid Huawei LIVE_ declared byte length.");

    const uint64_t video_length = declared_length - 20;
    require(video_length + 60 < file_size, "Huawei embedded MP4 length exceeds source file size.");
    const uint64_t video_offset = file_size - 60 - video_length;

    in.seekg(static_cast<std::streamoff>(video_offset), std::ios::beg);
    std::ofstream out(output_mp4, std::ios::binary | std::ios::trunc);
    require(out.is_open(), "Failed to create extracted huawei-motion.mp4 fixture.");

    std::array<char, 65536> buffer{};
    uint64_t remaining = video_length;
    while (remaining > 0) {
        const size_t chunk = static_cast<size_t>(std::min<uint64_t>(buffer.size(), remaining));
        in.read(buffer.data(), static_cast<std::streamsize>(chunk));
        require(static_cast<size_t>(in.gcount()) == chunk, "Short read while extracting Huawei MP4.");
        out.write(buffer.data(), static_cast<std::streamsize>(chunk));
        require(out.good(), "Write error while writing huawei-motion.mp4.");
        remaining -= chunk;
    }
}

int run(const fs::path& synthetic_dir, const fs::path& samples_dir, const fs::path& output_root) {
    const fs::path neutral_jpg = synthetic_dir / L"neutral.jpg";
    const fs::path neutral_mp4 = synthetic_dir / L"neutral.mp4";
    const fs::path neutral_audio_mp4 = synthetic_dir / L"neutral-audio.mp4";

    fs::create_directories(output_root);

    const fs::path p9_neutral = output_root / L"p9-neutral";
    reset_directory(p9_neutral);
    copy_fixture(neutral_jpg, p9_neutral / L"neutral.jpg");
    copy_fixture(neutral_mp4, p9_neutral / L"neutral.mp4");
    copy_fixture(neutral_audio_mp4, p9_neutral / L"neutral-audio.mp4");

    const fs::path p9_r2 = output_root / L"p9-r2-validator";
    reset_directory(p9_r2);
    copy_fixture(neutral_jpg, p9_r2 / L"neutral.jpg");
    copy_fixture(neutral_mp4, p9_r2 / L"neutral.mp4");
    copy_fixture(neutral_audio_mp4, p9_r2 / L"neutral-audio.mp4");

    const fs::path abi20 = output_root / L"abi20-candidate";
    reset_directory(abi20);
    copy_fixture(neutral_jpg, abi20 / L"neutral.jpg");
    copy_fixture(neutral_mp4, abi20 / L"neutral.mp4");

    const fs::path p9_r1 = output_root / L"p9-r1-foundation";
    reset_directory(p9_r1);
    copy_fixture(neutral_jpg, p9_r1 / L"neutral.jpg");
    copy_fixture(neutral_mp4, p9_r1 / L"neutral.mp4");

    const fs::path huawei_source = samples_dir / fs::path(u8"华为-Mate80.jpg");
    const fs::path huawei_motion = output_root / L"huawei-motion.mp4";
    if (fs::is_regular_file(huawei_source)) {
        extract_huawei_motion_mp4(huawei_source, huawei_motion);
    }

    std::cout << "CTestFixtures_Setup: prepared neutral and Huawei CTest fixtures.\n";
    return 0;
}

} // namespace

#if defined(_WIN32)
int wmain(int argc, wchar_t** argv) {
    try {
        require(argc == 4, "Usage: lpb_prepare_ctest_fixtures <synthetic_dir> <samples_dir> <output_root>");
        return run(fs::path(argv[1]), fs::path(argv[2]), fs::path(argv[3]));
    } catch (const std::exception& ex) {
        std::cerr << "CTestFixtures_Setup failed: " << ex.what() << '\n';
        return 1;
    }
}
#else
int main(int argc, char** argv) {
    try {
        require(argc == 4, "Usage: lpb_prepare_ctest_fixtures <synthetic_dir> <samples_dir> <output_root>");
        return run(fs::path(argv[1]), fs::path(argv[2]), fs::path(argv[3]));
    } catch (const std::exception& ex) {
        std::cerr << "CTestFixtures_Setup failed: " << ex.what() << '\n';
        return 1;
    }
}
#endif
