#include "shim_common.hpp"

namespace {

int run_gui_shim() noexcept {
    using namespace hangar::shim;

    WideBuffer self_exe;
    if (!get_self_exe_path(self_exe)) {
        return 126;
    }

    ShimConfig config;
    if (!load_shim_config(self_exe.view(), config)) {
        return 127;
    }

    const WideView caller_args = extract_caller_arguments(::GetCommandLineW());
    WideBuffer child_cmd;
    if (!build_child_command_line(config.target_path.view(), config.default_args.view(), caller_args, child_cmd)) {
        return 126;
    }

    STARTUPINFOW parent_si{};
    parent_si.cb = sizeof(parent_si);
    ::GetStartupInfoW(&parent_si);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    if (parent_si.dwFlags & STARTF_USESHOWWINDOW) {
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = parent_si.wShowWindow;
    }

    PROCESS_INFORMATION pi{};
    const BOOL created = ::CreateProcessW(
        config.target_path.c_str(),
        child_cmd.data(),
        nullptr,
        nullptr,
        FALSE,
        DETACHED_PROCESS,
        nullptr,
        nullptr, // Preserve expected working directory
        &si,
        &pi);

    if (!created) {
        const DWORD err = ::GetLastError();
        return static_cast<int>(err == 0 ? 126 : err);
    }

    UniqueHandle child_process(pi.hProcess);
    UniqueHandle child_thread(pi.hThread);
    return 0;
}

} // namespace

extern "C" void __stdcall hangar_gui_entry() noexcept {
    ::ExitProcess(static_cast<UINT>(run_gui_shim()));
}
