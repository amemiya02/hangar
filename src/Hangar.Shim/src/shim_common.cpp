#include "shim_common.hpp"

#ifdef _MSC_VER
#pragma function(memset)
extern "C" void* __cdecl memset(void* dst, int val, std::size_t count) {
    auto* p = static_cast<unsigned char*>(dst);
    const auto byte = static_cast<unsigned char>(val);
    for (std::size_t i = 0; i < count; ++i) {
        p[i] = byte;
    }
    return dst;
}
#endif

namespace hangar::shim {

namespace {

[[nodiscard]] WideView trim(WideView text) noexcept {
    constexpr WideView kWs{L" \t\r\n", 4};
    const auto first = text.find_first_not_of(kWs);
    if (first == kNpos) {
        return {};
    }
    const auto last = text.find_last_not_of(kWs);
    return text.substr(first, last - first + 1);
}

[[nodiscard]] WideView strip_outer_quotes(WideView text) noexcept {
    if (text.size() >= 2 &&
        ((text.front() == L'"' && text.back() == L'"') ||
         (text.front() == L'\'' && text.back() == L'\''))) {
        return text.substr(1, text.size() - 2);
    }
    return text;
}

[[nodiscard]] bool iequals_ascii(WideView a, WideView b) noexcept {
    if (a.size() != b.size()) {
        return false;
    }
    for (std::size_t i = 0; i < a.size(); ++i) {
        wchar_t ca = a[i];
        wchar_t cb = b[i];
        if (ca >= L'A' && ca <= L'Z') ca = static_cast<wchar_t>(ca + (L'a' - L'A'));
        if (cb >= L'A' && cb <= L'Z') cb = static_cast<wchar_t>(cb + (L'a' - L'A'));
        if (ca != cb) {
            return false;
        }
    }
    return true;
}

[[nodiscard]] bool read_utf8_file(const wchar_t* path, WideBuffer& out_text) noexcept {
    UniqueHandle file(::CreateFileW(
        path,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr));
    if (!file.valid()) {
        return false;
    }

    LARGE_INTEGER size{};
    if (!::GetFileSizeEx(file.get(), &size) || size.QuadPart < 0 || size.QuadPart > 1024 * 1024) {
        return false;
    }

    if (size.QuadPart == 0) {
        return out_text.resize(0);
    }

    const auto byte_count = static_cast<DWORD>(size.QuadPart);
    auto* bytes = static_cast<char*>(::HeapAlloc(::GetProcessHeap(), 0, byte_count));
    if (bytes == nullptr) {
        return false;
    }

    DWORD total_read = 0;
    bool ok = true;
    while (total_read < byte_count) {
        DWORD chunk = 0;
        if (!::ReadFile(file.get(), bytes + total_read, byte_count - total_read, &chunk, nullptr)) {
            ok = false;
            break;
        }
        if (chunk == 0) {
            break;
        }
        total_read += chunk;
    }

    if (ok) {
        DWORD offset = 0;
        if (total_read >= 3 &&
            static_cast<unsigned char>(bytes[0]) == 0xEF &&
            static_cast<unsigned char>(bytes[1]) == 0xBB &&
            static_cast<unsigned char>(bytes[2]) == 0xBF) {
            offset = 3;
        }

        const int utf8_len = static_cast<int>(total_read - offset);
        if (utf8_len <= 0) {
            ok = out_text.resize(0);
        } else {
            const int wide_len = ::MultiByteToWideChar(
                CP_UTF8, MB_ERR_INVALID_CHARS, bytes + offset, utf8_len, nullptr, 0);
            if (wide_len <= 0 || !out_text.resize(static_cast<std::size_t>(wide_len))) {
                ok = false;
            } else if (::MultiByteToWideChar(
                           CP_UTF8, MB_ERR_INVALID_CHARS, bytes + offset, utf8_len, out_text.data(), wide_len) <= 0) {
                ok = false;
            }
        }
    }

    ::HeapFree(::GetProcessHeap(), 0, bytes);
    return ok;
}

[[nodiscard]] bool is_absolute_windows_path(WideView path) noexcept {
    if (path.size() >= 2 && path[1] == L':') {
        return true;
    }
    if (path.size() >= 2 &&
        (path[0] == L'\\' || path[0] == L'/') &&
        (path[1] == L'\\' || path[1] == L'/')) {
        return true;
    }
    return false;
}

[[nodiscard]] bool resolve_path(
    WideView base_dir,
    WideView raw_target,
    WideBuffer& out_resolved) noexcept {
    WideBuffer combined;
    if (is_absolute_windows_path(raw_target)) {
        if (!combined.assign(raw_target)) return false;
    } else {
        if (!combined.assign(base_dir)) return false;
        if (!combined.empty()) {
            const wchar_t last = combined.view().back();
            if (last != L'\\' && last != L'/') {
                if (!combined.push_back(L'\\')) return false;
            }
        }
        if (!combined.append(raw_target)) return false;
    }

    for (std::size_t i = 0; i < combined.size(); ++i) {
        if (combined.data()[i] == L'/') {
            combined.data()[i] = L'\\';
        }
    }

    const DWORD needed = ::GetFullPathNameW(combined.c_str(), 0, nullptr, nullptr);
    if (needed == 0) {
        out_resolved = static_cast<WideBuffer&&>(combined);
        return true;
    }

    if (!out_resolved.resize(static_cast<std::size_t>(needed))) {
        return false;
    }

    const DWORD written = ::GetFullPathNameW(combined.c_str(), needed, out_resolved.data(), nullptr);
    if (written == 0 || written >= needed) {
        out_resolved = static_cast<WideBuffer&&>(combined);
        return true;
    }

    return out_resolved.resize(static_cast<std::size_t>(written));
}

} // namespace

bool get_self_exe_path(WideBuffer& out_path) noexcept {
    std::size_t cap = MAX_PATH;
    for (;;) {
        if (!out_path.resize(cap)) {
            return false;
        }
        const DWORD len = ::GetModuleFileNameW(nullptr, out_path.data(), static_cast<DWORD>(cap));
        if (len == 0) {
            return false;
        }
        if (len < cap - 1) {
            return out_path.resize(static_cast<std::size_t>(len));
        }
        if (cap >= 32768) {
            return false;
        }
        cap *= 2;
    }
}

bool load_shim_config(WideView exe_path, ShimConfig& out_config) noexcept {
    constexpr WideView kSeps{L"\\/", 2};
    const auto slash = exe_path.find_last_of(kSeps);
    const auto dot = exe_path.find_last_of(L'.');

    WideBuffer manifest_path;
    if (dot != kNpos && (slash == kNpos || dot > slash)) {
        if (!manifest_path.assign(exe_path.substr(0, dot))) return false;
    } else {
        if (!manifest_path.assign(exe_path)) return false;
    }
    if (!manifest_path.append(L".shim")) return false;

    WideBuffer content;
    if (!read_utf8_file(manifest_path.c_str(), content)) {
        return false;
    }

    const WideView base_dir = (slash != kNpos) ? exe_path.substr(0, slash) : WideView{};

    const WideView text = content.view();
    std::size_t pos = 0;
    while (pos < text.size()) {
        auto end = text.find(L'\n', pos);
        if (end == kNpos) {
            end = text.size();
        }
        const WideView line = trim(text.substr(pos, end - pos));
        pos = (end < text.size()) ? (end + 1) : text.size();

        if (line.empty() || line.front() == L'#' || line.front() == L';') {
            continue;
        }

        const auto eq = line.find(L'=');
        if (eq == kNpos) {
            continue;
        }

        const WideView key = trim(line.substr(0, eq));
        const WideView val = trim(line.substr(eq + 1));

        if (iequals_ascii(key, L"path")) {
            const WideView unquoted = strip_outer_quotes(val);
            if (!unquoted.empty() && !resolve_path(base_dir, unquoted, out_config.target_path)) {
                return false;
            }
        } else if (iequals_ascii(key, L"args")) {
            if (!out_config.default_args.assign(val)) {
                return false;
            }
        }
    }

    return !out_config.target_path.empty();
}

WideView extract_caller_arguments(WideView raw_command_line) noexcept {
    std::size_t i = 0;
    while (i < raw_command_line.size() && (raw_command_line[i] == L' ' || raw_command_line[i] == L'\t')) {
        ++i;
    }

    bool in_quotes = false;
    while (i < raw_command_line.size()) {
        const wchar_t ch = raw_command_line[i];
        if (ch == L'"') {
            in_quotes = !in_quotes;
        } else if (!in_quotes && (ch == L' ' || ch == L'\t')) {
            break;
        }
        ++i;
    }

    while (i < raw_command_line.size() && (raw_command_line[i] == L' ' || raw_command_line[i] == L'\t')) {
        ++i;
    }

    return raw_command_line.substr(i);
}

bool build_child_command_line(
    WideView target_exe,
    WideView default_args,
    WideView caller_args,
    WideBuffer& out_cmd) noexcept {
    out_cmd.clear();
    if (!out_cmd.reserve(target_exe.size() + default_args.size() + caller_args.size() + 6)) {
        return false;
    }
    if (!out_cmd.push_back(L'"')) return false;
    if (!out_cmd.append(target_exe)) return false;
    if (!out_cmd.push_back(L'"')) return false;

    if (!default_args.empty()) {
        if (!out_cmd.push_back(L' ')) return false;
        if (!out_cmd.append(default_args)) return false;
    }

    if (!caller_args.empty()) {
        if (!out_cmd.push_back(L' ')) return false;
        if (!out_cmd.append(caller_args)) return false;
    }

    return true;
}

void write_stderr(WideView message) noexcept {
    HANDLE err = ::GetStdHandle(STD_ERROR_HANDLE);
    if (err == nullptr || err == INVALID_HANDLE_VALUE) {
        return;
    }

    DWORD mode = 0;
    if (::GetConsoleMode(err, &mode)) {
        DWORD written = 0;
        ::WriteConsoleW(err, message.data(), static_cast<DWORD>(message.size()), &written, nullptr);
        return;
    }

    const int utf8_len = ::WideCharToMultiByte(
        CP_UTF8, 0, message.data(), static_cast<int>(message.size()), nullptr, 0, nullptr, nullptr);
    if (utf8_len <= 0) {
        return;
    }

    auto* utf8 = static_cast<char*>(::HeapAlloc(::GetProcessHeap(), 0, static_cast<SIZE_T>(utf8_len)));
    if (utf8 == nullptr) {
        return;
    }

    ::WideCharToMultiByte(
        CP_UTF8, 0, message.data(), static_cast<int>(message.size()), utf8, utf8_len, nullptr, nullptr);

    DWORD written = 0;
    ::WriteFile(err, utf8, static_cast<DWORD>(utf8_len), &written, nullptr);
    ::HeapFree(::GetProcessHeap(), 0, utf8);
}

} // namespace hangar::shim
