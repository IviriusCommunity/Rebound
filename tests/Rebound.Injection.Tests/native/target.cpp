#include <windows.h>
#include <shellapi.h>
#include <string>

static std::wstring Wide(const std::string& value) {
    int count = MultiByteToWideChar(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), nullptr, 0);
    std::wstring result(count, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), result.data(), count);
    return result;
}

// The injector writes its UTF-16 path at the start of a private VirtualAlloc page.
// Inspect only those pages, not arbitrary heap strings created by this test RPC.
static int PathBuffers(const std::wstring& filename) {
    int count = 0;
    MEMORY_BASIC_INFORMATION info{};
    auto address = static_cast<unsigned char*>(nullptr);
    while (VirtualQuery(address, &info, sizeof(info))) {
        if (info.State == MEM_COMMIT && info.Type == MEM_PRIVATE && info.Protect == PAGE_READWRITE &&
            info.RegionSize == 4096 && info.BaseAddress == info.AllocationBase) {
            __try {
                auto text = static_cast<const wchar_t*>(info.BaseAddress);
                size_t length = wcsnlen_s(text, 2048);
                if (length < 2048 && length > 3 && text[1] == L':' &&
                    wcsstr(text, filename.c_str())) ++count;
            } __except(EXCEPTION_EXECUTE_HANDLER) { }
        }
        auto next = static_cast<unsigned char*>(info.BaseAddress) + info.RegionSize;
        if (next <= address) break;
        address = next;
    }
    return count;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv || argc != 2) return 2;
    std::wstring name = L"\\\\.\\pipe\\" + std::wstring(argv[1]);
    LocalFree(argv);
    if (!WaitNamedPipeW(name.c_str(), 10000)) return 1000 + GetLastError();
    HANDLE pipe = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE) return 2000 + GetLastError();
    std::string command;
    char c;
    DWORD bytes;
    while (ReadFile(pipe, &c, 1, &bytes, nullptr) && bytes) {
        if (c != '\n') { command += c; continue; }
        if (!command.empty() && command.back() == '\r') command.pop_back();
        auto split = command.find(' ');
        auto verb = command.substr(0, split);
        auto argument = split == std::string::npos ? std::wstring() : Wide(command.substr(split + 1));
        std::string response = "ok";
        if (verb == "exit") break;
        if (verb == "visible") {
            struct WindowState { DWORD pid; bool visible; } state{static_cast<DWORD>(_wtoi(argument.c_str())), false};
            EnumWindows([](HWND window, LPARAM context) -> BOOL {
                auto state = reinterpret_cast<WindowState*>(context);
                DWORD pid = 0; GetWindowThreadProcessId(window, &pid);
                if (pid == state->pid && IsWindowVisible(window)) state->visible = true;
                return TRUE;
            }, reinterpret_cast<LPARAM>(&state));
            response = state.visible ? "1" : "0";
        } else if (verb == "pipe") {
            auto fullName = L"\\\\.\\pipe\\" + argument;
            response = WaitNamedPipeW(fullName.c_str(), 100) ? "ready" : "missing";
        } else if (verb == "buffers") {
            response = std::to_string(PathBuffers(argument));
        } else if (verb == "release") {
            // Consume a known loader reference owned by the test, after all probe DLLs are gone.
            auto module = GetModuleHandleW(argument.c_str());
            response = module && FreeLibrary(module) ? "released" : "missing";
        } else if (verb == "has" || verb == "state") {
            HMODULE module = nullptr;
            if (!GetModuleHandleExW(0, argument.c_str(), &module)) response = "missing";
            else {
                response = "loaded";
                if (verb == "state") {
                    auto state = reinterpret_cast<int(*)()>(GetProcAddress(module, "ReboundProbeState"));
                    if (!state) state = reinterpret_cast<int(*)()>(GetProcAddress(module, "ReboundGetState"));
                    response = state ? std::to_string(state()) : "no-export";
                }
                FreeLibrary(module);
            }
        } else if (verb == "load") {
            response = LoadLibraryW(argument.c_str()) ? "loaded" : "failed";
        } else if (verb == "about") {
            ShellAboutW(nullptr, L"Rebound injection test", nullptr, nullptr);
        } else if (verb == "run") {
            auto shell = LoadLibraryW(L"shell32.dll");
            auto run = reinterpret_cast<int(WINAPI*)(HWND,HICON,PCWSTR,PCWSTR,PCWSTR,UINT)>(GetProcAddress(shell, MAKEINTRESOURCEA(61)));
            if (run) run(nullptr, nullptr, nullptr, L"Rebound injection test", nullptr, 0);
        } else if (verb == "execute") {
            SHELLEXECUTEINFOW info{sizeof(info)};
            info.fMask = SEE_MASK_NOCLOSEPROCESS;
            info.lpFile = argument.c_str();
            info.nShow = SW_SHOWNORMAL;
            response = ShellExecuteExW(&info) ? "ok" : "failed";
            if (info.hProcess) CloseHandle(info.hProcess);
        }
        response += '\n';
        WriteFile(pipe, response.data(), static_cast<DWORD>(response.size()), &bytes, nullptr);
        command.clear();
    }
    CloseHandle(pipe);
    return 0;
}
