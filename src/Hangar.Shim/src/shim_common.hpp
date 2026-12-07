#pragma once

#include <windows.h>

#include <cstddef>
#include <cstdint>

namespace hangar::shim {

inline constexpr std::size_t kNpos = static_cast<std::size_t>(-1);

/// Lightweight zero-exception C++23 wide string view (avoids STL throw/locale tables).
struct WideView {
    const wchar_t* ptr = L"";
    std::size_t len = 0;

    constexpr WideView() noexcept = default;
    constexpr WideView(const wchar_t* p, std::size_t n) noexcept : ptr(p ? p : L""), len(p ? n : 0) {}
    constexpr WideView(const wchar_t* p) noexcept : ptr(p ? p : L""), len(0) {
        if (p != nullptr) {
            while (p[len] != L'\0') {
                ++len;
            }
        }
    }

    [[nodiscard]] constexpr const wchar_t* data() const noexcept { return ptr; }
    [[nodiscard]] constexpr std::size_t size() const noexcept { return len; }
    [[nodiscard]] constexpr bool empty() const noexcept { return len == 0; }
    [[nodiscard]] constexpr wchar_t operator[](std::size_t i) const noexcept { return ptr[i]; }
    [[nodiscard]] constexpr wchar_t front() const noexcept { return ptr[0]; }
    [[nodiscard]] constexpr wchar_t back() const noexcept { return ptr[len - 1]; }

    [[nodiscard]] constexpr WideView substr(std::size_t pos, std::size_t count = kNpos) const noexcept {
        if (pos >= len) {
            return {};
        }
        const std::size_t avail = len - pos;
        return {ptr + pos, count < avail ? count : avail};
    }

    [[nodiscard]] constexpr std::size_t find(wchar_t ch, std::size_t pos = 0) const noexcept {
        for (std::size_t i = pos; i < len; ++i) {
            if (ptr[i] == ch) {
                return i;
            }
        }
        return kNpos;
    }

    [[nodiscard]] constexpr std::size_t find_last_of(WideView chars) const noexcept {
        for (std::size_t i = len; i > 0; --i) {
            const wchar_t c = ptr[i - 1];
            for (std::size_t j = 0; j < chars.len; ++j) {
                if (c == chars[j]) {
                    return i - 1;
                }
            }
        }
        return kNpos;
    }

    [[nodiscard]] constexpr std::size_t find_last_of(wchar_t ch) const noexcept {
        for (std::size_t i = len; i > 0; --i) {
            if (ptr[i - 1] == ch) {
                return i - 1;
            }
        }
        return kNpos;
    }

    [[nodiscard]] constexpr std::size_t find_first_not_of(WideView chars) const noexcept {
        for (std::size_t i = 0; i < len; ++i) {
            bool match = false;
            for (std::size_t j = 0; j < chars.len; ++j) {
                if (ptr[i] == chars[j]) {
                    match = true;
                    break;
                }
            }
            if (!match) {
                return i;
            }
        }
        return kNpos;
    }

    [[nodiscard]] constexpr std::size_t find_last_not_of(WideView chars) const noexcept {
        for (std::size_t i = len; i > 0; --i) {
            bool match = false;
            for (std::size_t j = 0; j < chars.len; ++j) {
                if (ptr[i - 1] == chars[j]) {
                    match = true;
                    break;
                }
            }
            if (!match) {
                return i - 1;
            }
        }
        return kNpos;
    }
};

struct UniqueHandle {
    HANDLE value = nullptr;

    UniqueHandle() = default;
    explicit UniqueHandle(HANDLE h) noexcept : value(h) {}
    ~UniqueHandle() noexcept { reset(); }

    UniqueHandle(const UniqueHandle&) = delete;
    UniqueHandle& operator=(const UniqueHandle&) = delete;

    void reset(HANDLE new_handle = nullptr) noexcept {
        if (value != nullptr && value != INVALID_HANDLE_VALUE) {
            ::CloseHandle(value);
        }
        value = new_handle;
    }

    [[nodiscard]] bool valid() const noexcept {
        return value != nullptr && value != INVALID_HANDLE_VALUE;
    }

    [[nodiscard]] HANDLE get() const noexcept { return value; }
};

class WideBuffer {
public:
    WideBuffer() noexcept = default;
    ~WideBuffer() noexcept { clear(); }

    WideBuffer(const WideBuffer&) = delete;
    WideBuffer& operator=(const WideBuffer&) = delete;

    WideBuffer(WideBuffer&& other) noexcept
        : data_(other.data_), length_(other.length_), capacity_(other.capacity_) {
        other.data_ = nullptr;
        other.length_ = 0;
        other.capacity_ = 0;
    }

    WideBuffer& operator=(WideBuffer&& other) noexcept {
        if (this != &other) {
            clear();
            data_ = other.data_;
            length_ = other.length_;
            capacity_ = other.capacity_;
            other.data_ = nullptr;
            other.length_ = 0;
            other.capacity_ = 0;
        }
        return *this;
    }

    void clear() noexcept {
        if (data_ != nullptr) {
            ::HeapFree(::GetProcessHeap(), 0, data_);
            data_ = nullptr;
        }
        length_ = 0;
        capacity_ = 0;
    }

    [[nodiscard]] bool reserve(std::size_t new_cap) noexcept {
        if (new_cap + 1 <= capacity_) {
            return true;
        }
        const std::size_t alloc_chars = new_cap + 1;
        const std::size_t alloc_bytes = alloc_chars * sizeof(wchar_t);
        auto* next = static_cast<wchar_t*>(
            data_ == nullptr
                ? ::HeapAlloc(::GetProcessHeap(), 0, alloc_bytes)
                : ::HeapReAlloc(::GetProcessHeap(), 0, data_, alloc_bytes));
        if (next == nullptr) {
            return false;
        }
        data_ = next;
        capacity_ = alloc_chars;
        data_[length_] = L'\0';
        return true;
    }

    [[nodiscard]] bool resize(std::size_t new_len) noexcept {
        if (!reserve(new_len)) {
            return false;
        }
        length_ = new_len;
        data_[length_] = L'\0';
        return true;
    }

    [[nodiscard]] bool assign(WideView text) noexcept {
        length_ = 0;
        return append(text);
    }

    [[nodiscard]] bool append(WideView text) noexcept {
        if (text.empty()) {
            return reserve(length_);
        }
        if (!reserve(length_ + text.size())) {
            return false;
        }
        for (std::size_t i = 0; i < text.size(); ++i) {
            data_[length_ + i] = text[i];
        }
        length_ += text.size();
        data_[length_] = L'\0';
        return true;
    }

    [[nodiscard]] bool push_back(wchar_t ch) noexcept {
        if (!reserve(length_ + 1)) {
            return false;
        }
        data_[length_++] = ch;
        data_[length_] = L'\0';
        return true;
    }

    [[nodiscard]] wchar_t* data() noexcept { return data_; }
    [[nodiscard]] const wchar_t* c_str() const noexcept { return data_ ? data_ : L""; }
    [[nodiscard]] std::size_t size() const noexcept { return length_; }
    [[nodiscard]] bool empty() const noexcept { return length_ == 0; }
    [[nodiscard]] WideView view() const noexcept { return {c_str(), length_}; }

private:
    wchar_t* data_ = nullptr;
    std::size_t length_ = 0;
    std::size_t capacity_ = 0;
};

struct ShimConfig {
    WideBuffer target_path;
    WideBuffer default_args;
};

[[nodiscard]] bool get_self_exe_path(WideBuffer& out_path) noexcept;
[[nodiscard]] bool load_shim_config(WideView exe_path, ShimConfig& out_config) noexcept;
[[nodiscard]] WideView extract_caller_arguments(WideView raw_command_line) noexcept;
[[nodiscard]] bool build_child_command_line(
    WideView target_exe,
    WideView default_args,
    WideView caller_args,
    WideBuffer& out_cmd) noexcept;

void write_stderr(WideView message) noexcept;

} // namespace hangar::shim
