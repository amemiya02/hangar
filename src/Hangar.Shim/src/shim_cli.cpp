#include "shim_common.hpp"

namespace {

BOOL WINAPI console_ctrl_handler(DWORD ctrl_type) noexcept {
    switch (ctrl_type) {
        case CTRL_C_EVENT:
        case CTRL_BREAK_EVENT:
            // Child shares our console and receives the same Ctrl+C / Ctrl+Break signal.
            // Keep the shim alive so we wait and forward the child's exact exit code.
            return TRUE;

        case CTRL_CLOSE_EVENT:
        case CTRL_LOGOFF_EVENT:
        case CTRL_SHUTDOWN_EVENT:
            // Terminate shim so Job Object closes and kills child process tree cleanly.
            return FALSE;

        default:
            return FALSE;
    }
}

int run_cli_shim() noexcept {
    using namespace hangar::shim;

    WideBuffer self_exe;
    if (!get_self_exe_path(self_exe)) {
        write_stderr(L"hangar-shim: failed to determine executable path.\n");
        return 126;
    }

    ShimConfig config;
    if (!load_shim_config(self_exe.view(), config)) {
        write_stderr(L"hangar-shim: failed to load or parse .shim manifest.\n");
        return 127;
    }

    const WideView caller_args = extract_caller_arguments(::GetCommandLineW());
    WideBuffer child_cmd;
    if (!build_child_command_line(config.target_path.view(), config.default_args.view(), caller_args, child_cmd)) {
        write_stderr(L"hangar-shim: failed to construct child command line.\n");
        return 126;
    }

    // Bind child process tree to a Job Object with KILL_ON_JOB_CLOSE to prevent orphans.
    UniqueHandle job(::CreateJobObjectW(nullptr, nullptr));
    if (job.valid()) {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limit_info{};
        limit_info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        ::SetInformationJobObject(
            job.get(),
            JobObjectExtendedLimitInformation,
            &limit_info,
            sizeof(limit_info));
    }

    ::SetConsoleCtrlHandler(console_ctrl_handler, TRUE);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = ::GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = ::GetStdHandle(STD_OUTPUT_HANDLE);
    si.hStdError = ::GetStdHandle(STD_ERROR_HANDLE);

    PROCESS_INFORMATION pi{};
    const BOOL created = ::CreateProcessW(
        config.target_path.c_str(),
        child_cmd.data(),
        nullptr,
        nullptr,
        TRUE,
        CREATE_SUSPENDED,
        nullptr,
        nullptr,
        &si,
        &pi);

    if (!created) {
        const DWORD err = ::GetLastError();
        write_stderr(L"hangar-shim: failed to launch target executable: ");
        write_stderr(config.target_path.view());
        write_stderr(L"\n");
        return static_cast<int>(err == 0 ? 126 : err);
    }

    UniqueHandle child_process(pi.hProcess);
    UniqueHandle child_thread(pi.hThread);

    if (job.valid()) {
        ::AssignProcessToJobObject(job.get(), child_process.get());
    }

    ::ResumeThread(child_thread.get());
    child_thread.reset();

    ::WaitForSingleObject(child_process.get(), INFINITE);

    DWORD exit_code = 0;
    if (!::GetExitCodeProcess(child_process.get(), &exit_code)) {
        return 1;
    }

    return static_cast<int>(exit_code);
}

} // namespace

extern "C" void __stdcall hangar_cli_entry() noexcept {
    ::ExitProcess(static_cast<UINT>(run_cli_shim()));
}
