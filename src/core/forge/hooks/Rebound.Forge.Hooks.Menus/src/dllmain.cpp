// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.
//
// Rebound.Forge.Hooks.Menus.dll
//
// Translates Win32 menus into WinUI menus rendered by Rebound.ServiceHost.
//
// What is intercepted (user32 exports only; the kernel's own menu loops are
// not reachable from user mode, so the entry points that START them are):
//   TrackPopupMenu / TrackPopupMenuEx  context menus, any app-driven popup
//   DefWindowProc{W,A}                 WM_CONTEXTMENU on the caption and
//                                      Alt+Space (system menu), menu-bar
//                                      clicks and Alt+<mnemonic> (drop-downs)
//   EndMenu                            so apps can still cancel a session
//
// How a session works:
//   1. The detour snapshots the HMENU tree and sends it over a duplex pipe
//      (REBOUND_MENUS) to the service, which shows a WinUI MenuFlyout.
//   2. The tracking thread then runs a *message pump* (not a blocking wait),
//      exactly like a native menu loop does: timers, paints and posted
//      messages keep flowing, mouse input aimed at the owner is swallowed.
//   3. While the menu is open the pump re-snapshots the live HMENUs every
//      kTickMs; any difference is sent as an update, so items that the app
//      changes while the menu is open change in WinUI as well.
//   4. The chosen item is resolved against the LIVE menu and delivered with
//      the same contract the real function has (return value for
//      TPM_RETURNCMD, otherwise WM_COMMAND / WM_SYSCOMMAND / WM_MENUCOMMAND).
//
// Fallback rule: if anything fails before the service confirmed the menu is
// visible (no service, wrong server process, no SHOWN within 1.5 s, REJECT),
// the detour calls the ORIGINAL function, so the user always gets a menu.
//
// Lifetime: the lifecycle/uninjection machinery below is the one from
// Rebound.Forge.Hooks.Launcher, unchanged in structure. Menu sessions add two
// rules to it:
//   * the session loop watches g_shutdownEvent and exits promptly, so a thread
//     parked in a menu can never keep the DLL from being unmapped;
//   * thread_local variables here are plain pointers/bools (trivial), because
//     a thread_local with a destructor would register a TLS destructor that
//     points into this image and crash a thread that exits after unmapping.

#include "pch.h"
#include <windows.h>
#include <windowsx.h>
#include <tlhelp32.h>
#include <string>
#include <vector>
#include <atomic>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include "MinHook.h"

static const wchar_t* REBOUND_SERVICE_HOST_EXE = L"Rebound.ServiceHost.exe";
static const wchar_t* REBOUND_DLL_INJECTION_PIPE = L"\\\\.\\pipe\\REBOUND_DLL_INJECTION";
static const wchar_t* REBOUND_MENU_PIPE = L"\\\\.\\pipe\\REBOUND_MENUS";
static const char* THIS_DLL_NAME = "Rebound.Forge.Hooks.Menus.dll";

// Left-clicking the window icon opens the system menu in a native loop that
// also implements "double-click closes". A translated menu can't do that, so
// the icon click is left native unless this is switched on.
static constexpr bool kTranslateSystemIconClick = false;

// Rewrites the enabled/default state of the six standard system-menu items
// the way the kernel does right before it shows the menu (see
// RefreshSystemMenuState). Best effort; set to false to trust GetSystemMenu.
static constexpr bool kRefreshSystemMenuState = true;

static constexpr size_t kMaxNodes = 256;
static constexpr int kMaxItems = 1024;
static constexpr DWORD kShowTimeoutMs = 1500;
static constexpr DWORD kTickMs = 100;

enum class LifecycleState
{
    Starting,
    Running,
    Stopping,
    Stopped
};

static HMODULE g_moduleHandle = nullptr;

static HANDLE g_shutdownEvent = nullptr;
static HANDLE g_initThread = nullptr;
static HANDLE g_monitorThread = nullptr;
static HANDLE g_pipeThread = nullptr;
static HANDLE g_shutdownThread = nullptr;
static HANDLE g_initMutex = nullptr;

static std::atomic<LifecycleState> g_state{
    LifecycleState::Starting
};

static std::atomic<bool> g_hooksInstalled{ false };
static bool g_ownsMinHookInitialization = false;

// Number of hook detours currently executing (including the time spent inside
// the original function they forwarded to, and inside a menu session).
static std::atomic<unsigned long> g_activeCallbacks{ 0 };

// Modules pinned with LoadLibraryW so hook targets stay mapped.
static std::vector<HMODULE> g_loadedModules;

// ---------------------------------------------------------------------------
// Hooked function signatures
// ---------------------------------------------------------------------------

using TrackPopupMenu_t = BOOL(WINAPI*)(HMENU, UINT, int, int, int, HWND, const RECT*);
using TrackPopupMenuEx_t = BOOL(WINAPI*)(HMENU, UINT, int, int, HWND, LPTPMPARAMS);
using EndMenu_t = BOOL(WINAPI*)(VOID);
using DefWindowProcW_t = LRESULT(WINAPI*)(HWND, UINT, WPARAM, LPARAM);
using DefWindowProcA_t = LRESULT(WINAPI*)(HWND, UINT, WPARAM, LPARAM);

static TrackPopupMenu_t g_originalTrackPopupMenu = nullptr;
static TrackPopupMenuEx_t g_originalTrackPopupMenuEx = nullptr;
static EndMenu_t g_originalEndMenu = nullptr;
static DefWindowProcW_t g_originalDefWindowProcW = nullptr;
static DefWindowProcA_t g_originalDefWindowProcA = nullptr;

class MenuSession;

// Trivial thread-locals only (see the lifetime note at the top).
static thread_local bool t_inSession = false;
static thread_local MenuSession* t_activeSession = nullptr;

/// <summary>
/// Counts a detour as "in flight". It is the first object constructed in
/// every hook, so the shutdown coordinator can tell when no thread is still
/// running (or about to return into) this DLL's code.
/// </summary>
class HookCallGuard
{
public:
    HookCallGuard()
    {
        g_activeCallbacks.fetch_add(1, std::memory_order_acq_rel);
    }

    ~HookCallGuard()
    {
        g_activeCallbacks.fetch_sub(1, std::memory_order_acq_rel);
    }

    HookCallGuard(const HookCallGuard&) = delete;
    HookCallGuard& operator=(const HookCallGuard&) = delete;
};

static bool IsRunning()
{
    return g_state.load(std::memory_order_acquire) ==
        LifecycleState::Running;
}

static bool ShouldIntercept()
{
    return IsRunning() && !t_inSession;
}

// ---------------------------------------------------------------------------
// Small helpers
// ---------------------------------------------------------------------------

static std::string Utf8(const std::wstring& value)
{
    if (value.empty())
        return std::string();

    const int length = WideCharToMultiByte(
        CP_UTF8, 0, value.data(), static_cast<int>(value.size()),
        nullptr, 0, nullptr, nullptr);

    if (length <= 0)
        return std::string();

    std::string result(static_cast<size_t>(length), '\0');

    WideCharToMultiByte(
        CP_UTF8, 0, value.data(), static_cast<int>(value.size()),
        result.data(), length, nullptr, nullptr);

    return result;
}

/// Appends a tab, then the value with \, TAB, CR and LF escaped, so a field
/// can never break the line/field framing of the protocol.
static void AppendField(std::string& line, const std::wstring& value)
{
    line.push_back('\t');

    for (const char c : Utf8(value))
    {
        switch (c)
        {
        case '\\': line += "\\\\"; break;
        case '\t': line += "\\t"; break;
        case '\r': line += "\\r"; break;
        case '\n': line += "\\n"; break;
        default: line.push_back(c); break;
        }
    }
}

static std::vector<std::string> Split(const std::string& text)
{
    std::vector<std::string> parts;
    size_t position = 0;

    for (;;)
    {
        const size_t tab = text.find('\t', position);

        if (tab == std::string::npos)
        {
            parts.push_back(text.substr(position));
            break;
        }

        parts.push_back(text.substr(position, tab - position));
        position = tab + 1;
    }

    return parts;
}

static long ToLong(const std::string& text, long fallback = -1)
{
    char* end = nullptr;
    const long value = strtol(text.c_str(), &end, 10);
    return end == text.c_str() ? fallback : value;
}

static POINT ToPhysical(HWND hwnd, POINT point)
{
    // A DPI-unaware caller passes virtualized coordinates; the service works
    // in physical pixels.
    if (hwnd)
        LogicalToPhysicalPointForPerMonitorDPI(hwnd, &point);

    return point;
}

static RECT ToPhysical(HWND hwnd, const RECT& rect)
{
    const POINT a = ToPhysical(hwnd, POINT{ rect.left, rect.top });
    const POINT b = ToPhysical(hwnd, POINT{ rect.right, rect.bottom });
    return RECT{ a.x, a.y, b.x, b.y };
}

static bool IsHostProcess()
{
    wchar_t path[MAX_PATH];
    const DWORD length = GetModuleFileNameW(nullptr, path, MAX_PATH);

    if (length == 0 || length >= MAX_PATH)
        return false;

    const wchar_t* name = wcsrchr(path, L'\\');
    name = name ? name + 1 : path;

    return _wcsicmp(name, REBOUND_SERVICE_HOST_EXE) == 0;
}

/// <summary>
/// The menu pipe is only trusted if its server is Rebound.ServiceHost.exe in
/// our own session; a squatter on the pipe name never sees a menu.
/// </summary>
static bool IsServiceHostProcess(DWORD processId)
{
    DWORD mySession = 0;
    DWORD theirSession = 0;

    if (!ProcessIdToSessionId(GetCurrentProcessId(), &mySession) ||
        !ProcessIdToSessionId(processId, &theirSession) ||
        mySession != theirSession)
    {
        return false;
    }

    HANDLE process = OpenProcess(
        PROCESS_QUERY_LIMITED_INFORMATION, FALSE, processId);

    if (!process)
        return false;

    wchar_t path[MAX_PATH * 2];
    DWORD size = ARRAYSIZE(path);
    const BOOL ok = QueryFullProcessImageNameW(process, 0, path, &size);
    CloseHandle(process);

    if (!ok)
        return false;

    const wchar_t* name = wcsrchr(path, L'\\');
    name = name ? name + 1 : path;

    return _wcsicmp(name, REBOUND_SERVICE_HOST_EXE) == 0;
}

// ---------------------------------------------------------------------------
// Menu reading
// ---------------------------------------------------------------------------

enum ItemFlag : unsigned
{
    ItemEnabled = 1,
    ItemChecked = 2,
    ItemRadio = 4,
    ItemDefault = 8,
    ItemOwnerDraw = 32
};

struct ItemInfo
{
    UINT id = 0;
    UINT type = 0;
    UINT state = 0;
    HMENU sub = nullptr;
    std::wstring text;
};

/// <summary>
/// Reads one item. The string is only requested for items that actually have
/// one: for owner-draw / bitmap items dwTypeData is application data, not a
/// string, and must never be dereferenced.
/// </summary>
static bool ReadItem(HMENU menu, UINT position, ItemInfo& item)
{
    item = ItemInfo();

    MENUITEMINFOW info{};
    info.cbSize = sizeof(info);
    info.fMask = MIIM_FTYPE | MIIM_STATE | MIIM_ID | MIIM_SUBMENU;

    if (!GetMenuItemInfoW(menu, position, TRUE, &info))
        return false;

    item.id = info.wID;
    item.type = info.fType;
    item.state = info.fState;
    item.sub = info.hSubMenu;

    if (info.fType & (MFT_SEPARATOR | MFT_OWNERDRAW | MFT_BITMAP))
        return true;

    MENUITEMINFOW text{};
    text.cbSize = sizeof(text);
    text.fMask = MIIM_STRING;
    text.dwTypeData = nullptr;

    if (!GetMenuItemInfoW(menu, position, TRUE, &text) ||
        text.cch == 0 || text.cch > 4096)
    {
        return true;
    }

    std::wstring buffer(static_cast<size_t>(text.cch) + 1, L'\0');
    text.dwTypeData = buffer.data();
    text.cch = static_cast<UINT>(buffer.size());

    if (GetMenuItemInfoW(menu, position, TRUE, &text))
    {
        buffer.resize(text.cch);
        item.text = std::move(buffer);
    }

    return true;
}

/// Splits "&Save\tCtrl+S" into label "Save", accelerator "Ctrl+S" and
/// mnemonic "S" ("&&" is a literal ampersand).
static void SplitLabel(
    const std::wstring& raw,
    std::wstring& label,
    std::wstring& accelerator,
    std::wstring& mnemonic)
{
    label.clear();
    accelerator.clear();
    mnemonic.clear();

    const size_t cut = raw.find_first_of(L"\t\a");
    const std::wstring head = cut == std::wstring::npos ? raw : raw.substr(0, cut);

    if (cut != std::wstring::npos)
        accelerator = raw.substr(cut + 1);

    for (size_t i = 0; i < head.size(); ++i)
    {
        if (head[i] != L'&')
        {
            label.push_back(head[i]);
            continue;
        }

        if (i + 1 >= head.size())
            continue;

        if (head[i + 1] == L'&')
        {
            label.push_back(L'&');
            ++i;
        }
        else if (mnemonic.empty())
        {
            mnemonic.assign(1, head[i + 1]);
        }
    }
}

static std::string ItemLine(
    int index, char kind, UINT command, unsigned flags, UINT subNode,
    const std::wstring& label, const std::wstring& accelerator,
    const std::wstring& mnemonic)
{
    std::string line = "ITEM\t" + std::to_string(index) + '\t' + kind + '\t' +
        std::to_string(command) + '\t' + std::to_string(flags) + '\t' +
        std::to_string(subNode);

    AppendField(line, label);
    AppendField(line, accelerator);
    AppendField(line, mnemonic);
    line.push_back('\n');
    return line;
}

/// Mirrors what the kernel does to the standard items right before it shows
/// the system menu. Runs BEFORE WM_INITMENU/WM_INITMENUPOPUP so an app's own
/// customization in those messages still wins, as with the native menu.
static void RefreshSystemMenuState(HWND hwnd, HMENU menu)
{
    if (!kRefreshSystemMenuState)
        return;

    const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    const bool maximized = (style & WS_MAXIMIZE) != 0;
    const bool minimized = (style & WS_MINIMIZE) != 0;

    auto set = [&](UINT command, bool enabled)
        {
            if (GetMenuState(menu, command, MF_BYCOMMAND) != static_cast<UINT>(-1))
            {
                EnableMenuItem(
                    menu, command,
                    MF_BYCOMMAND | (enabled ? MF_ENABLED : MF_GRAYED));
            }
        };

    set(SC_RESTORE, maximized || minimized);
    set(SC_MOVE, !maximized);
    set(SC_SIZE, (style & WS_THICKFRAME) && !maximized && !minimized);
    set(SC_MINIMIZE, (style & WS_MINIMIZEBOX) && !minimized);
    set(SC_MAXIMIZE, (style & WS_MAXIMIZEBOX) && !maximized);
    set(SC_CLOSE, !(GetClassLongPtrW(hwnd, GCL_STYLE) & CS_NOCLOSE));

    SetMenuDefaultItem(menu, minimized ? SC_RESTORE : SC_CLOSE, FALSE);
}

static bool IsSystemMenuOf(HWND owner, HMENU menu)
{
    // GetSystemMenu(…, FALSE) would create the copy for windows that have
    // none, so only ask windows that can have one.
    if (!(GetWindowLongPtrW(owner, GWL_STYLE) & WS_SYSMENU))
        return false;

    return GetSystemMenu(owner, FALSE) == menu;
}

// ---------------------------------------------------------------------------
// Pipe channel (overlapped, line oriented)
// ---------------------------------------------------------------------------

class Channel
{
public:
    HANDLE pipe = INVALID_HANDLE_VALUE;
    HANDLE readEvent = nullptr;
    HANDLE writeEvent = nullptr;
    DWORD serverPid = 0;
    bool broken = false;

    Channel() = default;
    Channel(const Channel&) = delete;
    Channel& operator=(const Channel&) = delete;

    ~Channel()
    {
        Close();
    }

    bool Open()
    {
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            pipe = CreateFileW(
                REBOUND_MENU_PIPE,
                GENERIC_READ | GENERIC_WRITE,
                0,
                nullptr,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED |
                SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                nullptr);

            if (pipe != INVALID_HANDLE_VALUE)
                break;

            const DWORD error = GetLastError();

            if (error == ERROR_PIPE_BUSY)
                WaitNamedPipeW(REBOUND_MENU_PIPE, 100);
            else if (error == ERROR_FILE_NOT_FOUND && attempt == 0)
                Sleep(20); // The server is between two pipe instances.
            else
                return false;
        }

        if (pipe == INVALID_HANDLE_VALUE)
            return false;

        if (!GetNamedPipeServerProcessId(pipe, &serverPid) ||
            !IsServiceHostProcess(serverPid))
        {
            Close();
            return false;
        }

        readEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        writeEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        if (!readEvent || !writeEvent)
        {
            Close();
            return false;
        }

        return true;
    }

    bool Write(const std::string& data)
    {
        if (broken || pipe == INVALID_HANDLE_VALUE)
            return false;

        OVERLAPPED ov{};
        ov.hEvent = writeEvent;
        ResetEvent(writeEvent);

        DWORD written = 0;

        if (!WriteFile(pipe, data.data(), static_cast<DWORD>(data.size()), nullptr, &ov))
        {
            if (GetLastError() != ERROR_IO_PENDING)
            {
                broken = true;
                return false;
            }

            if (WaitForSingleObject(writeEvent, 2000) != WAIT_OBJECT_0)
            {
                // A stuck server must not freeze the app: abandon the session.
                CancelIoEx(pipe, &ov);
                GetOverlappedResult(pipe, &ov, &written, TRUE);
                broken = true;
                return false;
            }
        }

        if (!GetOverlappedResult(pipe, &ov, &written, FALSE) ||
            written != data.size())
        {
            broken = true;
            return false;
        }

        return true;
    }

    void BeginRead()
    {
        if (readPending || broken || pipe == INVALID_HANDLE_VALUE)
            return;

        ResetEvent(readEvent);
        readOv = {};
        readOv.hEvent = readEvent;

        if (!ReadFile(pipe, readBuffer, sizeof(readBuffer), nullptr, &readOv) &&
            GetLastError() != ERROR_IO_PENDING)
        {
            broken = true;
            return;
        }

        readPending = true;
    }

    void Harvest()
    {
        if (!readPending ||
            WaitForSingleObject(readEvent, 0) != WAIT_OBJECT_0)
        {
            return;
        }

        DWORD bytes = 0;
        readPending = false;

        if (!GetOverlappedResult(pipe, &readOv, &bytes, FALSE) || bytes == 0)
        {
            broken = true;
            return;
        }

        inbox.append(readBuffer, bytes);
    }

    bool NextLine(std::string& line)
    {
        const size_t end = inbox.find('\n');

        if (end == std::string::npos)
        {
            // A line that never ends is a misbehaving peer.
            if (inbox.size() > 65536)
                broken = true;

            return false;
        }

        line = inbox.substr(0, end);
        inbox.erase(0, end + 1);

        if (!line.empty() && line.back() == '\r')
            line.pop_back();

        return true;
    }

    void Close()
    {
        if (readPending)
        {
            // Cancel and wait until the kernel is done with the buffer and
            // OVERLAPPED before they go out of scope.
            DWORD bytes = 0;
            CancelIoEx(pipe, &readOv);
            GetOverlappedResult(pipe, &readOv, &bytes, TRUE);
            readPending = false;
        }

        if (pipe != INVALID_HANDLE_VALUE)
        {
            CloseHandle(pipe);
            pipe = INVALID_HANDLE_VALUE;
        }

        if (readEvent)
        {
            CloseHandle(readEvent);
            readEvent = nullptr;
        }

        if (writeEvent)
        {
            CloseHandle(writeEvent);
            writeEvent = nullptr;
        }
    }

private:
    OVERLAPPED readOv{};
    char readBuffer[1024]{};
    bool readPending = false;
    std::string inbox;
};

// ---------------------------------------------------------------------------
// Menu session
// ---------------------------------------------------------------------------

enum class SessionKind
{
    Popup,
    System,
    Bar
};

struct SessionRequest
{
    SessionKind kind = SessionKind::Popup;
    HWND owner = nullptr;
    HMENU menu = nullptr;      // Popup/System: the menu. Bar: the menu bar.
    int barIndex = -1;         // Bar only: which drop-down.
    UINT tpmFlags = 0;
    POINT point{};             // Physical pixels.
    RECT rect{};               // Physical pixels; exclusion rect / bar item.
    bool hasRect = false;
    bool isSystemMenu = false;
    bool notify = true;        // False for TPM_NONOTIFY.
};

enum class Outcome
{
    Fallback,  // Nothing was shown; call the original function.
    Cancelled, // Shown and dismissed.
    Picked
};

struct SessionResult
{
    Outcome outcome = Outcome::Fallback;
    UINT command = 0;
    HMENU menu = nullptr;
    int index = -1;
    bool keyboard = false;
};

struct MenuNode
{
    UINT id = 0;
    HMENU menu = nullptr;
    UINT parentId = 0;
    int parentIndex = -1;
    bool initialized = false;
    std::string last;
};

enum class LineAction
{
    Continue,
    Cancel,
    Fallback,
    Pick
};

class MenuSession
{
public:
    explicit MenuSession(const SessionRequest& request) : req(request) {}

    SessionResult Run()
    {
        SessionResult result; // Fallback until proven otherwise.

        if (!ch.Open())
            return result;

        // Lets the service take focus for keyboard navigation of its flyout.
        AllowSetForegroundWindow(ch.serverPid);

        struct Scope
        {
            explicit Scope(MenuSession* session)
            {
                t_activeSession = session;
                t_inSession = true;
            }

            ~Scope()
            {
                t_activeSession = nullptr;
                t_inSession = false;
            }
        } scope(this);

        if (StartRoot())
            result = Loop();

        Finish();
        return result;
    }

    /// Called by the EndMenu hook on the tracking thread.
    void RequestEnd()
    {
        endRequested = true;
    }

private:
    SessionRequest req;
    Channel ch;
    std::vector<MenuNode> nodes;
    UINT nextNodeId = 1;
    bool entered = false;
    bool shown = false;
    bool endRequested = false;
    bool quit = false;
    int quitCode = 0;

    int FindNodeIndex(UINT id) const
    {
        for (size_t i = 0; i < nodes.size(); ++i)
        {
            if (nodes[i].id == id)
                return static_cast<int>(i);
        }

        return -1;
    }

    UINT EnsureChild(size_t parentIndex, HMENU sub, int index)
    {
        const UINT parentId = nodes[parentIndex].id;

        for (const MenuNode& node : nodes)
        {
            if (node.menu == sub &&
                node.parentId == parentId &&
                node.parentIndex == index)
            {
                return node.id;
            }
        }

        if (nodes.size() >= kMaxNodes)
            return 0;

        // A menu that (indirectly) contains itself must not recurse.
        for (UINT current = parentId; current != 0;)
        {
            const int ancestor = FindNodeIndex(current);

            if (ancestor < 0)
                break;

            if (nodes[ancestor].menu == sub)
                return 0;

            current = nodes[ancestor].parentId;
        }

        MenuNode node;
        node.id = nextNodeId++;
        node.menu = sub;
        node.parentId = parentId;
        node.parentIndex = index;
        nodes.push_back(std::move(node));
        return nodes.back().id;
    }

    /// Serializes one menu level. Sub-menus are only referenced (by node id);
    /// they are read when the service asks to open them, which is also when a
    /// native menu would send WM_INITMENUPOPUP for them.
    std::string Serialize(size_t nodeIndex)
    {
        const HMENU menu = nodes[nodeIndex].menu;
        const UINT nodeId = nodes[nodeIndex].id;
        const UINT parentId = nodes[nodeIndex].parentId;
        const int parentIndex = nodes[nodeIndex].parentIndex;

        int count = GetMenuItemCount(menu);

        if (count < 0)
            count = 0;

        if (count > kMaxItems)
            count = kMaxItems;

        std::string out = "MENU\t" + std::to_string(nodeId) + '\t' +
            std::to_string(parentId) + '\t' + std::to_string(parentIndex) +
            '\t' + std::to_string(count) + '\n';

        for (int i = 0; i < count; ++i)
        {
            ItemInfo item;

            if (!ReadItem(menu, i, item))
            {
                // Keep indices aligned with the live menu.
                out += ItemLine(i, 'T', 0, 0, 0, L"", L"", L"");
                continue;
            }

            if (item.type & MFT_SEPARATOR)
            {
                out += ItemLine(i, 'S', 0, 0, 0, L"", L"", L"");
                continue;
            }

            unsigned flags = 0;
            char kind = 'T';
            UINT subNode = 0;
            std::wstring label, accelerator, mnemonic;

            if (!(item.state & (MFS_DISABLED | MFS_GRAYED)))
                flags |= ItemEnabled;

            if (item.state & MFS_CHECKED)
                flags |= ItemChecked;

            if (item.type & MFT_RADIOCHECK)
                flags |= ItemRadio;

            if (item.state & MFS_DEFAULT)
                flags |= ItemDefault;

            if (item.sub && IsMenu(item.sub))
            {
                subNode = EnsureChild(nodeIndex, item.sub, i);

                if (subNode != 0)
                    kind = 'P';
                else
                    flags &= ~static_cast<unsigned>(ItemEnabled);
            }

            if (item.type & MFT_OWNERDRAW)
            {
                // Can't be drawn by WinUI; keep it selectable as a stub.
                flags |= ItemOwnerDraw;
                label = L"\u2026";
            }
            else
            {
                SplitLabel(item.text, label, accelerator, mnemonic);
            }

            out += ItemLine(
                i, kind, kind == 'P' ? 0 : item.id, flags, subNode,
                label, accelerator, mnemonic);
        }

        return out;
    }

    bool StartRoot()
    {
        const bool bar = req.kind == SessionKind::Bar;
        const HMENU root = bar ? GetSubMenu(req.menu, req.barIndex) : req.menu;

        if (!root)
            return false;

        RECT barRect{};

        if (bar)
        {
            if (!GetMenuItemRect(req.owner, req.menu, req.barIndex, &barRect))
                return false;

            req.rect = ToPhysical(req.owner, barRect);
            req.hasRect = true;
            req.point = POINT{ req.rect.left, req.rect.bottom };
        }

        if (req.notify)
        {
            // Same order the native loop uses.
            SendMessageW(
                req.owner, WM_ENTERMENULOOP,
                req.kind == SessionKind::Popup ? TRUE : FALSE, 0);
            entered = true;

            SendMessageW(
                req.owner, WM_INITMENU,
                reinterpret_cast<WPARAM>(bar ? req.menu : root), 0);

            SendMessageW(
                req.owner, WM_INITMENUPOPUP,
                reinterpret_cast<WPARAM>(root),
                MAKELPARAM(bar ? req.barIndex : 0,
                    req.kind == SessionKind::System ? 1 : 0));
        }

        MenuNode node;
        node.id = nextNodeId++;
        node.menu = root;
        node.initialized = true;
        nodes.push_back(std::move(node));

        // The app may have destroyed or emptied the menu in the messages above.
        if (!IsWindow(req.owner) || !IsMenu(root) || GetMenuItemCount(root) <= 0)
            return false;

        const bool rtl =
            (req.tpmFlags & TPM_LAYOUTRTL) ||
            (GetWindowLongPtrW(req.owner, GWL_EXSTYLE) & WS_EX_LAYOUTRTL);

        const char* kindName =
            req.kind == SessionKind::Bar ? "bar" :
            req.kind == SessionKind::System ? "system" : "popup";

        std::string message =
            "BEGIN\t1\t" + std::to_string(GetCurrentProcessId()) + '\t' +
            std::to_string(reinterpret_cast<ULONG_PTR>(req.owner)) + '\t' +
            kindName + '\t' +
            std::to_string(req.point.x) + '\t' + std::to_string(req.point.y) + '\t' +
            std::to_string(req.hasRect ? req.rect.left : 0) + '\t' +
            std::to_string(req.hasRect ? req.rect.top : 0) + '\t' +
            std::to_string(req.hasRect ? req.rect.right : 0) + '\t' +
            std::to_string(req.hasRect ? req.rect.bottom : 0) + '\t' +
            std::to_string(req.tpmFlags) + '\t' + (rtl ? "1" : "0") + '\n';

        nodes[0].last = Serialize(0);
        message += nodes[0].last;
        message += "COMMIT\n";

        return ch.Write(message);
    }

    // -- Message pump ------------------------------------------------------

    void Pump()
    {
        MSG msg;

        // Native menu loops consume the mouse input aimed at the owner, so a
        // click that dismisses the menu must not also click through. The
        // popup lives in another process, so the input reaches this thread's
        // queue; throw it away.
        while (PeekMessageW(&msg, nullptr, WM_MOUSEFIRST, WM_MOUSELAST,
            PM_REMOVE | PM_NOYIELD)) {
        }

        while (PeekMessageW(&msg, nullptr, WM_NCMOUSEMOVE, WM_NCXBUTTONDBLCLK,
            PM_REMOVE | PM_NOYIELD)) {
        }

        // Everything else (paint, timers, posted and sent messages) keeps
        // flowing so the app stays alive while its menu is open.
        while (PeekMessageW(&msg, nullptr, 0, 0,
            PM_REMOVE | PM_QS_PAINT | PM_QS_POSTMESSAGE | PM_QS_SENDMESSAGE))
        {
            if (msg.message == WM_QUIT)
            {
                quit = true;
                quitCode = static_cast<int>(msg.wParam);
                return;
            }

            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    // -- Loop --------------------------------------------------------------

    SessionResult Loop()
    {
        SessionResult result;
        const ULONGLONG started = GetTickCount64();
        ULONGLONG lastTick = started;

        for (;;)
        {
            if (!IsRunning() || endRequested || quit)
            {
                result.outcome = shown ? Outcome::Cancelled : Outcome::Fallback;
                return result;
            }

            if (ch.broken)
            {
                result.outcome = shown ? Outcome::Cancelled : Outcome::Fallback;
                return result;
            }

            if (!shown && GetTickCount64() - started > kShowTimeoutMs)
            {
                result.outcome = Outcome::Fallback;
                return result;
            }

            ch.BeginRead();

            // Shutdown first: a thread parked in a menu must release the DLL.
            HANDLE waits[2] = { g_shutdownEvent, ch.readEvent };

            const DWORD wake = MsgWaitForMultipleObjectsEx(
                2, waits, kTickMs,
                QS_ALLPOSTMESSAGE | QS_PAINT | QS_SENDMESSAGE | QS_TIMER | QS_MOUSE,
                MWMO_INPUTAVAILABLE);

            if (wake == WAIT_OBJECT_0)
            {
                result.outcome = shown ? Outcome::Cancelled : Outcome::Fallback;
                return result;
            }

            ch.Harvest();

            std::string line;

            while (ch.NextLine(line))
            {
                switch (HandleLine(line, result))
                {
                case LineAction::Continue:
                    break;

                case LineAction::Cancel:
                    result.outcome = Outcome::Cancelled;
                    return result;

                case LineAction::Fallback:
                    result = SessionResult();
                    return result;

                case LineAction::Pick:
                    return result;
                }
            }

            Pump();

            const ULONGLONG now = GetTickCount64();

            if (now - lastTick >= kTickMs)
            {
                lastTick = now;

                if (!Tick())
                {
                    result.outcome = shown ? Outcome::Cancelled : Outcome::Fallback;
                    return result;
                }
            }
        }
    }

    /// Detects live changes in the open menus and the menu bar hover.
    bool Tick()
    {
        if (!IsWindow(req.owner) || nodes.empty() || !IsMenu(nodes[0].menu))
            return false;

        std::string out;

        for (size_t i = 0; i < nodes.size(); ++i)
        {
            if (!nodes[i].initialized || !IsMenu(nodes[i].menu))
                continue;

            std::string block = Serialize(i);

            if (block != nodes[i].last)
            {
                nodes[i].last = block;
                out += block;
            }
        }

        if (!out.empty())
        {
            out += "COMMIT\n";
            ch.Write(out);
        }

        if (req.kind == SessionKind::Bar)
            CheckBarHover();

        return true;
    }

    // -- Service -> DLL messages ----------------------------------------------

    LineAction HandleLine(const std::string& line, SessionResult& result)
    {
        const std::vector<std::string> f = Split(line);
        const std::string& verb = f[0];

        if (verb == "SHOWN")
        {
            shown = true;
            return LineAction::Continue;
        }

        if (verb == "REJECT")
            return shown ? LineAction::Cancel : LineAction::Fallback;

        if (verb == "CANCEL")
            return LineAction::Cancel;

        if (verb == "OPEN" && f.size() >= 3)
        {
            OpenSub(static_cast<UINT>(ToLong(f[1])), static_cast<int>(ToLong(f[2])));
            return LineAction::Continue;
        }

        if (verb == "HOVER" && f.size() >= 3)
        {
            Hover(static_cast<UINT>(ToLong(f[1])), static_cast<int>(ToLong(f[2])));
            return LineAction::Continue;
        }

        if (verb == "NAV" && f.size() >= 2)
        {
            Navigate(ToLong(f[1]) < 0 ? -1 : 1);
            return LineAction::Continue;
        }

        if (verb == "PICK" && f.size() >= 5)
        {
            return ResolvePick(
                static_cast<UINT>(ToLong(f[1])),
                static_cast<int>(ToLong(f[2])),
                static_cast<UINT>(ToLong(f[3])),
                ToLong(f[4]) != 0,
                result)
                ? LineAction::Pick
                : LineAction::Cancel;
        }

        return LineAction::Continue;
    }

    void OpenSub(UINT parentId, int index)
    {
        const int parent = FindNodeIndex(parentId);

        if (parent < 0 || !IsMenu(nodes[parent].menu))
            return;

        const HMENU sub = GetSubMenu(nodes[parent].menu, index);

        if (!sub)
            return;

        const UINT childId = EnsureChild(static_cast<size_t>(parent), sub, index);
        const int child = FindNodeIndex(childId);

        if (child < 0)
            return;

        if (req.notify)
        {
            SendMessageW(
                req.owner, WM_INITMENUPOPUP,
                reinterpret_cast<WPARAM>(sub), MAKELPARAM(index, 0));
        }

        if (!IsMenu(sub))
            return;

        nodes[child].initialized = true;
        nodes[child].last = Serialize(static_cast<size_t>(child));

        ch.Write(nodes[child].last + "COMMIT\n");
    }

    void Hover(UINT nodeId, int index)
    {
        if (!req.notify)
            return;

        const int node = FindNodeIndex(nodeId);

        if (node < 0 || !IsMenu(nodes[node].menu))
            return;

        ItemInfo item;

        if (!ReadItem(nodes[node].menu, index, item))
            return;

        UINT flags = MF_HILITE;

        if (item.state & (MFS_DISABLED | MFS_GRAYED))
            flags |= MF_GRAYED | MF_DISABLED;

        if (item.state & MFS_CHECKED)
            flags |= MF_CHECKED;

        if (item.sub)
            flags |= MF_POPUP;

        if (req.isSystemMenu)
            flags |= MF_SYSMENU;

        // For pop-ups the low word is the position, otherwise the command id.
        SendMessageW(
            req.owner, WM_MENUSELECT,
            MAKEWPARAM(item.sub ? index : item.id, flags),
            reinterpret_cast<LPARAM>(nodes[node].menu));
    }

    /// The service only says WHICH item (node, position, command id). It is
    /// re-validated against the live menu, so a menu that changed under the
    /// pointer can never fire a different command than the one displayed.
    bool ResolvePick(UINT nodeId, int index, UINT command, bool keyboard, SessionResult& result)
    {
        const int node = FindNodeIndex(nodeId);

        if (node < 0 || index < 0 || !IsMenu(nodes[node].menu))
            return false;

        ItemInfo item;

        if (!ReadItem(nodes[node].menu, index, item) ||
            item.sub ||
            (item.type & MFT_SEPARATOR) ||
            (item.state & (MFS_DISABLED | MFS_GRAYED)) ||
            item.id != command)
        {
            return false;
        }

        result.outcome = Outcome::Picked;
        result.command = item.id;
        result.menu = nodes[node].menu;
        result.index = index;
        result.keyboard = keyboard;
        return true;
    }

    // -- Menu bar ----------------------------------------------------------

    void CheckBarHover()
    {
        POINT cursor{};

        if (!GetCursorPos(&cursor))
            return;

        const int hovered = MenuItemFromPoint(req.owner, req.menu, cursor);

        if (hovered < 0 || hovered == req.barIndex || !GetSubMenu(req.menu, hovered))
            return;

        SwitchBar(hovered);
    }

    void Navigate(int direction)
    {
        if (req.kind != SessionKind::Bar)
            return;

        const int count = GetMenuItemCount(req.menu);

        if (count <= 1)
            return;

        int index = req.barIndex;

        for (int step = 0; step < count; ++step)
        {
            index = (index + direction + count) % count;

            if (GetSubMenu(req.menu, index))
            {
                SwitchBar(index);
                return;
            }
        }
    }

    void SwitchBar(int index)
    {
        const HMENU root = GetSubMenu(req.menu, index);
        RECT rect{};

        if (!root || !GetMenuItemRect(req.owner, req.menu, index, &rect))
            return;

        SendClosingNotifications(false);

        nodes.clear();
        nextNodeId = 1;
        req.barIndex = index;

        if (req.notify)
        {
            SendMessageW(
                req.owner, WM_INITMENUPOPUP,
                reinterpret_cast<WPARAM>(root), MAKELPARAM(index, 0));
        }

        MenuNode node;
        node.id = nextNodeId++;
        node.menu = root;
        node.initialized = true;
        nodes.push_back(std::move(node));

        if (!IsMenu(root))
            return;

        req.rect = ToPhysical(req.owner, rect);
        req.point = POINT{ req.rect.left, req.rect.bottom };

        nodes[0].last = Serialize(0);

        ch.Write(
            "RESET\t" + std::to_string(req.point.x) + '\t' + std::to_string(req.point.y) +
            '\t' + std::to_string(req.rect.left) + '\t' + std::to_string(req.rect.top) +
            '\t' + std::to_string(req.rect.right) + '\t' + std::to_string(req.rect.bottom) +
            '\n' + nodes[0].last + "COMMIT\n");
    }

    // -- Teardown ----------------------------------------------------------

    void SendClosingNotifications(bool exitLoop)
    {
        if (!req.notify || !IsWindow(req.owner))
            return;

        // Native menus clear the status-bar help text this way.
        SendMessageW(req.owner, WM_MENUSELECT, MAKEWPARAM(0, 0xFFFF), 0);

        for (size_t i = nodes.size(); i-- > 0;)
        {
            if (!nodes[i].initialized || !IsMenu(nodes[i].menu))
                continue;

            SendMessageW(
                req.owner, WM_UNINITMENUPOPUP,
                reinterpret_cast<WPARAM>(nodes[i].menu),
                MAKELPARAM(0, (nodes[i].parentId == 0 && req.isSystemMenu) ? MF_SYSMENU : 0));
        }

        if (exitLoop && entered)
        {
            SendMessageW(
                req.owner, WM_EXITMENULOOP,
                req.kind == SessionKind::Popup ? TRUE : FALSE, 0);
        }
    }

    void Finish()
    {
        SendClosingNotifications(true);

        // Tells the service to close its window; harmless if it already has.
        ch.Write("END\n");

        // A WM_QUIT seen in the pump belongs to the app's own loop.
        if (quit)
            PostQuitMessage(quitCode);
    }
};

/// <summary>
/// Runs a session and converts any C++ exception into "not handled", so an
/// allocation failure can never unwind through the host application.
/// </summary>
static SessionResult RunSession(const SessionRequest& request)
{
    try
    {
        MenuSession session(request);
        return session.Run();
    }
    catch (...)
    {
        return SessionResult();
    }
}

// ---------------------------------------------------------------------------
// Result delivery (the contract of the real functions)
// ---------------------------------------------------------------------------

static void PostPickedCommand(const SessionRequest& request, const SessionResult& result)
{
    if (request.isSystemMenu)
    {
        POINT cursor{};
        GetCursorPos(&cursor);

        PostMessageW(
            request.owner, WM_SYSCOMMAND, result.command,
            result.keyboard ? 0 : MAKELPARAM(cursor.x, cursor.y));
        return;
    }

    MENUINFO info{};
    info.cbSize = sizeof(info);
    info.fMask = MIM_STYLE;

    if (result.menu &&
        GetMenuInfo(result.menu, &info) &&
        (info.dwStyle & MNS_NOTIFYBYPOS))
    {
        PostMessageW(
            request.owner, WM_MENUCOMMAND,
            static_cast<WPARAM>(result.index),
            reinterpret_cast<LPARAM>(result.menu));
        return;
    }

    PostMessageW(request.owner, WM_COMMAND, MAKEWPARAM(result.command, 0), 0);
}

/// Features a WinUI menu can't reproduce keep the native menu.
static bool IsMenuTranslatable(HMENU menu)
{
    if (!IsMenu(menu) || GetMenuItemCount(menu) <= 0)
        return false;

    MENUINFO info{};
    info.cbSize = sizeof(info);
    info.fMask = MIM_STYLE;

    if (GetMenuInfo(menu, &info) &&
        (info.dwStyle & (MNS_DRAGDROP | MNS_MODELESS)))
    {
        return false;
    }

    return true;
}

// ---------------------------------------------------------------------------
// TrackPopupMenu / TrackPopupMenuEx
// ---------------------------------------------------------------------------

static bool TryTrackPopup(
    HMENU menu, UINT flags, int x, int y, HWND owner,
    const TPMPARAMS* params, BOOL& result)
{
    if (!owner ||
        !IsWindow(owner) ||
        !IsMenuTranslatable(menu) ||
        (flags & TPM_RECURSE) ||
        GetWindowThreadProcessId(owner, nullptr) != GetCurrentThreadId())
    {
        return false;
    }

    SessionRequest request;
    request.kind = SessionKind::Popup;
    request.owner = owner;
    request.menu = menu;
    request.tpmFlags = flags;
    request.notify = !(flags & TPM_NONOTIFY);
    request.isSystemMenu = IsSystemMenuOf(owner, menu);
    request.point = ToPhysical(owner, POINT{ x, y });

    if (params && params->cbSize >= sizeof(TPMPARAMS))
    {
        request.rect = ToPhysical(owner, params->rcExclude);
        request.hasRect = true;
    }

    const SessionResult session = RunSession(request);

    if (session.outcome == Outcome::Fallback)
        return false;

    SetLastError(ERROR_SUCCESS);

    if (flags & TPM_RETURNCMD)
    {
        result = session.outcome == Outcome::Picked
            ? static_cast<BOOL>(session.command)
            : 0;
        return true;
    }

    if (session.outcome == Outcome::Picked && request.notify)
        PostPickedCommand(request, session);

    result = TRUE;
    return true;
}

static BOOL WINAPI TrackPopupMenuEx_Hook(
    HMENU menu, UINT flags, int x, int y, HWND owner, LPTPMPARAMS params)
{
    HookCallGuard guard;

    if (!g_originalTrackPopupMenuEx)
    {
        SetLastError(ERROR_PROC_NOT_FOUND);
        return FALSE;
    }

    BOOL result = FALSE;

    if (ShouldIntercept() &&
        TryTrackPopup(menu, flags, x, y, owner, params, result))
    {
        return result;
    }

    return g_originalTrackPopupMenuEx(menu, flags, x, y, owner, params);
}

static BOOL WINAPI TrackPopupMenu_Hook(
    HMENU menu, UINT flags, int x, int y, int reserved, HWND owner, const RECT* rect)
{
    HookCallGuard guard;

    if (!g_originalTrackPopupMenu)
    {
        SetLastError(ERROR_PROC_NOT_FOUND);
        return FALSE;
    }

    BOOL result = FALSE;

    // nReserved and prcRect are ignored by the real function as well.
    if (ShouldIntercept() &&
        TryTrackPopup(menu, flags, x, y, owner, nullptr, result))
    {
        return result;
    }

    return g_originalTrackPopupMenu(menu, flags, x, y, reserved, owner, rect);
}

static BOOL WINAPI EndMenu_Hook(VOID)
{
    HookCallGuard guard;

    // EndMenu ends the calling thread's active menu: ours, if one is open.
    if (t_activeSession)
    {
        t_activeSession->RequestEnd();
        return TRUE;
    }

    if (!g_originalEndMenu)
    {
        SetLastError(ERROR_PROC_NOT_FOUND);
        return FALSE;
    }

    return g_originalEndMenu();
}

// ---------------------------------------------------------------------------
// DefWindowProc: system menu and menu bar entry points
// ---------------------------------------------------------------------------

static bool RunSystemMenu(HWND hwnd, POINT screenPoint, bool keyboard)
{
    if (!(GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_SYSMENU))
        return false;

    const HMENU system = GetSystemMenu(hwnd, FALSE);

    if (!system || GetMenuItemCount(system) <= 0)
        return false;

    RefreshSystemMenuState(hwnd, system);

    SessionRequest request;
    request.kind = SessionKind::System;
    request.owner = hwnd;
    request.menu = system;
    request.notify = true;
    request.isSystemMenu = true;
    request.point = ToPhysical(hwnd, screenPoint);

    const SessionResult session = RunSession(request);

    if (session.outcome == Outcome::Fallback)
        return false;

    if (session.outcome == Outcome::Picked)
    {
        request.isSystemMenu = true;
        PostPickedCommand(request, session);
    }

    // The keyboard flag decides the WM_SYSCOMMAND lParam.
    (void)keyboard;
    return true;
}

static bool RunBarMenu(HWND hwnd, int index)
{
    const HMENU bar = GetMenu(hwnd);

    if (!bar ||
        (GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) ||
        index < 0 ||
        !GetSubMenu(bar, index))
    {
        return false;
    }

    SessionRequest request;
    request.kind = SessionKind::Bar;
    request.owner = hwnd;
    request.menu = bar;
    request.barIndex = index;
    request.notify = true;

    const SessionResult session = RunSession(request);

    if (session.outcome == Outcome::Fallback)
        return false;

    if (session.outcome == Outcome::Picked)
        PostPickedCommand(request, session);

    return true;
}

/// Alt+<letter>: opens the drop-down whose mnemonic matches. Ambiguous or
/// unknown letters stay native (the native loop cycles through matches).
static bool RunBarMnemonic(HWND hwnd, wchar_t character)
{
    const HMENU bar = GetMenu(hwnd);

    if (!bar || (GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD))
        return false;

    const int count = GetMenuItemCount(bar);
    int match = -1;

    for (int i = 0; i < count && i < kMaxItems; ++i)
    {
        ItemInfo item;

        if (!ReadItem(bar, i, item) || !item.sub)
            continue;

        std::wstring label, accelerator, mnemonic;
        SplitLabel(item.text, label, accelerator, mnemonic);

        if (mnemonic.size() == 1 &&
            towlower(mnemonic[0]) == towlower(character))
        {
            if (match >= 0)
                return false;

            match = i;
        }
    }

    return match >= 0 && RunBarMenu(hwnd, match);
}

static bool TryDefProcMenus(
    HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, LRESULT& result)
{
    if (!hwnd || !IsWindow(hwnd) ||
        GetWindowThreadProcessId(hwnd, nullptr) != GetCurrentThreadId())
    {
        return false;
    }

    if (message == WM_SYSCOMMAND)
    {
        const UINT command = static_cast<UINT>(wParam & 0xFFF0);

        if (command == SC_KEYMENU)
        {
            // lParam is the character: ' ' = Alt+Space (system menu),
            // 0 = Alt alone (native bar keyboard mode), else a mnemonic.
            if (lParam == L' ')
            {
                TITLEBARINFO title{};
                title.cbSize = sizeof(title);

                POINT point{};

                if (GetTitleBarInfo(hwnd, &title))
                {
                    point = POINT{ title.rcTitleBar.left, title.rcTitleBar.bottom };
                }
                else
                {
                    RECT window{};
                    GetWindowRect(hwnd, &window);
                    point = POINT{ window.left, window.top + GetSystemMetrics(SM_CYCAPTION) };
                }

                if (!RunSystemMenu(hwnd, point, true))
                    return false;

                result = 0;
                return true;
            }

            if (lParam > 0 && RunBarMnemonic(hwnd, static_cast<wchar_t>(lParam)))
            {
                result = 0;
                return true;
            }

            return false;
        }

        if (command == SC_MOUSEMENU)
        {
            // The low nibble of wParam carries the hit-test code.
            const UINT hit = static_cast<UINT>(wParam & 0xF);
            const POINT point{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };

            if (hit == HTMENU)
            {
                const HMENU bar = GetMenu(hwnd);

                if (bar && RunBarMenu(hwnd, MenuItemFromPoint(hwnd, bar, point)))
                {
                    result = 0;
                    return true;
                }

                return false;
            }

            if (hit == HTSYSMENU && kTranslateSystemIconClick &&
                RunSystemMenu(hwnd, point, false))
            {
                result = 0;
                return true;
            }
        }

        return false;
    }

    if (message == WM_CONTEXTMENU)
    {
        // Only a right-click on this window's own caption; a context menu
        // request forwarded from a child (wParam != hwnd) or a keyboard
        // request (lParam == -1) is not ours.
        if (reinterpret_cast<HWND>(wParam) != hwnd || lParam == static_cast<LPARAM>(-1))
            return false;

        const POINT point{ GET_X_LPARAM(lParam), GET_Y_LPARAM(lParam) };
        const LRESULT hit = SendMessageW(hwnd, WM_NCHITTEST, 0, lParam);

        if ((hit == HTCAPTION || hit == HTSYSMENU) &&
            RunSystemMenu(hwnd, point, false))
        {
            result = 0;
            return true;
        }
    }

    return false;
}

// The detour sits on the hottest path in user32, so everything but the two
// messages of interest returns straight to the original.
static LRESULT WINAPI DefWindowProcW_Hook(
    HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam)
{
    HookCallGuard guard;

    if (!g_originalDefWindowProcW)
        return 0;

    if ((message == WM_SYSCOMMAND || message == WM_CONTEXTMENU) && ShouldIntercept())
    {
        LRESULT result = 0;

        if (TryDefProcMenus(hwnd, message, wParam, lParam, result))
            return result;
    }

    return g_originalDefWindowProcW(hwnd, message, wParam, lParam);
}

static LRESULT WINAPI DefWindowProcA_Hook(
    HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam)
{
    HookCallGuard guard;

    if (!g_originalDefWindowProcA)
        return 0;

    if ((message == WM_SYSCOMMAND || message == WM_CONTEXTMENU) && ShouldIntercept())
    {
        LRESULT result = 0;

        if (TryDefProcMenus(hwnd, message, wParam, lParam, result))
            return result;
    }

    return g_originalDefWindowProcA(hwnd, message, wParam, lParam);
}

// ---------------------------------------------------------------------------
// Lifecycle
// ---------------------------------------------------------------------------

static void RequestShutdown()
{
    LifecycleState state = g_state.load(std::memory_order_acquire);

    while (state != LifecycleState::Stopping &&
        state != LifecycleState::Stopped)
    {
        if (g_state.compare_exchange_weak(
            state,
            LifecycleState::Stopping,
            std::memory_order_acq_rel,
            std::memory_order_acquire))
        {
            break;
        }
    }

    if (state != LifecycleState::Stopped && g_shutdownEvent)
        SetEvent(g_shutdownEvent);
}

enum class ProcessPresence
{
    Present,
    Absent,
    Unknown
};

/// <summary>
/// Finds a process by name. A failed snapshot is reported as Unknown so a
/// transient error is never mistaken for "the process is gone".
/// </summary>
static ProcessPresence FindProcessByName(const wchar_t* processName)
{
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);

    if (snapshot == INVALID_HANDLE_VALUE)
        return ProcessPresence::Unknown;

    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(PROCESSENTRY32W);

    if (!Process32FirstW(snapshot, &entry))
    {
        CloseHandle(snapshot);
        return ProcessPresence::Unknown;
    }

    ProcessPresence presence = ProcessPresence::Absent;

    do
    {
        if (_wcsicmp(processName, entry.szExeFile) == 0)
        {
            presence = ProcessPresence::Present;
            break;
        }
    } while (Process32NextW(snapshot, &entry));

    CloseHandle(snapshot);
    return presence;
}

/// <summary>
/// Continuously check if Rebound Service Host is alive.
/// </summary>
static DWORD WINAPI MonitorInjectorThread(LPVOID)
{
    constexpr int checkIntervalMs = 1000;
    constexpr int missingThreshold = 3;

    int missingCount = 0;

    while (WaitForSingleObject(g_shutdownEvent, checkIntervalMs)
        == WAIT_TIMEOUT)
    {
        const ProcessPresence presence =
            FindProcessByName(REBOUND_SERVICE_HOST_EXE);

        if (presence == ProcessPresence::Present)
        {
            missingCount = 0;
        }
        else if (presence == ProcessPresence::Absent &&
            ++missingCount >= missingThreshold)
        {
            RequestShutdown();
            break;
        }
    }

    return 0;
}

// ---------------------------------------------------------------------------
// Hook table
// ---------------------------------------------------------------------------

struct HookEntry
{
    const wchar_t* module;
    const char* name;
    void* detour;
    void** original;
    bool required;

    FARPROC target;
    bool created;
};

static LPVOID TargetOf(const HookEntry& hook)
{
    return reinterpret_cast<LPVOID>(hook.target);
}

// Required hooks abort and shut the DLL down cleanly on failure; optional
// ones are skipped when the export is missing or can't be hooked.
// TrackPopupMenu is optional because on current builds it is a thin wrapper
// over the same kernel call as TrackPopupMenuEx; hooking both covers apps
// that call either one.
static HookEntry g_hooks[] =
{
    { L"user32.dll", "TrackPopupMenuEx", reinterpret_cast<void*>(&TrackPopupMenuEx_Hook), reinterpret_cast<void**>(&g_originalTrackPopupMenuEx), true, nullptr, false },
    { L"user32.dll", "TrackPopupMenu",   reinterpret_cast<void*>(&TrackPopupMenu_Hook),   reinterpret_cast<void**>(&g_originalTrackPopupMenu),   false, nullptr, false },
    { L"user32.dll", "EndMenu",          reinterpret_cast<void*>(&EndMenu_Hook),          reinterpret_cast<void**>(&g_originalEndMenu),          false, nullptr, false },
    { L"user32.dll", "DefWindowProcW",   reinterpret_cast<void*>(&DefWindowProcW_Hook),   reinterpret_cast<void**>(&g_originalDefWindowProcW),   true,  nullptr, false },
    { L"user32.dll", "DefWindowProcA",   reinterpret_cast<void*>(&DefWindowProcA_Hook),   reinterpret_cast<void**>(&g_originalDefWindowProcA),   false, nullptr, false },
};

static bool InstallMenuHooks()
{
    // Mark early: if installation fails half-way, the shutdown coordinator
    // must still disable and remove whatever was already created.
    g_hooksInstalled.store(true, std::memory_order_release);

    for (HookEntry& hook : g_hooks)
    {
        HMODULE module = LoadLibraryW(hook.module);

        if (!module)
        {
            if (hook.required)
                return false;
            continue;
        }

        g_loadedModules.push_back(module);

        hook.target = GetProcAddress(module, hook.name);

        if (!hook.target)
        {
            if (hook.required)
                return false;
            continue;
        }

        // Forwarded exports can resolve to a target another entry already
        // owns. Hook each address once.
        bool duplicate = false;

        for (const HookEntry& other : g_hooks)
        {
            if (&other == &hook)
                break;

            if (other.created && other.target == hook.target)
            {
                duplicate = true;
                break;
            }
        }

        if (duplicate)
        {
            hook.target = nullptr;
            continue;
        }

        if (MH_CreateHook(TargetOf(hook), hook.detour, hook.original) != MH_OK)
        {
            hook.target = nullptr;

            if (hook.required)
                return false;
            continue;
        }

        hook.created = true;
    }

    // Enable everything in one batch: threads are frozen once, and either
    // all hooks go live or none does.
    for (const HookEntry& hook : g_hooks)
    {
        if (hook.created &&
            MH_QueueEnableHook(TargetOf(hook)) != MH_OK)
        {
            return false;
        }
    }

    return MH_ApplyQueued() == MH_OK;
}

/// <summary>
/// Initialize API hooking in a separate thread.
/// </summary>
static DWORD WINAPI DeferredInitThread(LPVOID)
{
    if (g_state.load(std::memory_order_acquire) != LifecycleState::Starting)
        return 0;

    const MH_STATUS status = MH_Initialize();

    if (status == MH_OK)
    {
        g_ownsMinHookInitialization = true;
    }
    else if (status != MH_ERROR_ALREADY_INITIALIZED)
    {
        RequestShutdown();
        return 1;
    }

    // Shutdown may have been requested while initialization was running.
    if (g_state.load(std::memory_order_acquire) != LifecycleState::Starting)
        return 0;

    if (!InstallMenuHooks())
    {
        RequestShutdown();
        return 1;
    }

    LifecycleState expected = LifecycleState::Starting;

    // If shutdown already started, leave cleanup to the coordinator.
    g_state.compare_exchange_strong(
        expected,
        LifecycleState::Running,
        std::memory_order_release,
        std::memory_order_relaxed);

    return 0;
}

/// <summary>
/// Listens to the Rebound DLL injection named pipe for an uninject
/// command and uninjects the DLL on trigger.
/// </summary>
static DWORD WINAPI PipeListenerThread(LPVOID)
{
    while (WaitForSingleObject(g_shutdownEvent, 0) == WAIT_TIMEOUT)
    {
        HANDLE pipe = CreateFileW(
            REBOUND_DLL_INJECTION_PIPE,
            GENERIC_READ,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            nullptr);

        if (pipe == INVALID_HANDLE_VALUE)
        {
            if (GetLastError() == ERROR_PIPE_BUSY)
                WaitNamedPipeW(REBOUND_DLL_INJECTION_PIPE, 250);
            else
                WaitForSingleObject(g_shutdownEvent, 250);

            continue;
        }

        HANDLE readEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        if (!readEvent)
        {
            CloseHandle(pipe);
            WaitForSingleObject(g_shutdownEvent, 250);
            continue;
        }

        char buffer[512];

        while (WaitForSingleObject(g_shutdownEvent, 0) == WAIT_TIMEOUT)
        {
            DWORD bytesRead = 0;

            OVERLAPPED ov{};
            ov.hEvent = readEvent;

            ResetEvent(readEvent);

            const BOOL immediate = ReadFile(
                pipe, buffer, sizeof(buffer) - 1, nullptr, &ov);

            if (!immediate)
            {
                if (GetLastError() != ERROR_IO_PENDING)
                    break;

                HANDLE waits[] = { g_shutdownEvent, readEvent };

                const DWORD result = WaitForMultipleObjects(
                    2, waits, FALSE, INFINITE);

                if (result != WAIT_OBJECT_0 + 1)
                {
                    // Shutdown (or a wait failure) with the read still
                    // pending: cancel it and wait until the kernel is done
                    // with the buffer and OVERLAPPED before leaving scope.
                    CancelIoEx(pipe, &ov);
                    GetOverlappedResult(pipe, &ov, &bytesRead, TRUE);
                    break;
                }
            }

            if (!GetOverlappedResult(pipe, &ov, &bytesRead, FALSE) ||
                bytesRead == 0)
            {
                break;
            }

            buffer[bytesRead] = '\0';
            std::string msg(buffer);

            const size_t lastNonWs =
                msg.find_last_not_of("\r\n \t");

            if (lastNonWs == std::string::npos)
                msg.clear();
            else
                msg.erase(lastNonWs + 1);

            if (msg.find("UNINJECT") != std::string::npos &&
                msg.find(THIS_DLL_NAME) != std::string::npos)
            {
                RequestShutdown();
                break;
            }
        }

        CloseHandle(readEvent);
        CloseHandle(pipe);
    }

    return 0;
}

static void WaitAndCloseThread(HANDLE& thread)
{
    if (!thread)
        return;

    WaitForSingleObject(thread, INFINITE);
    CloseHandle(thread);
    thread = nullptr;
}

/// <summary>
/// True if any other thread's instruction pointer is inside this DLL's image.
/// Used after the hooks are disabled to catch a thread that has just entered
/// a detour (before it counted itself) or is executing a detour's epilogue
/// (after it stopped counting itself). Nothing allocates while a thread is
/// suspended, so a suspended thread can never be holding a lock we need.
/// </summary>
static bool IsAnyThreadExecutingInModule()
{
    const ULONG_PTR base = reinterpret_cast<ULONG_PTR>(g_moduleHandle);

    const IMAGE_DOS_HEADER* dos =
        reinterpret_cast<const IMAGE_DOS_HEADER*>(g_moduleHandle);

    const IMAGE_NT_HEADERS* nt =
        reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);

    const ULONG_PTR end = base + nt->OptionalHeader.SizeOfImage;

    const DWORD processId = GetCurrentProcessId();
    const DWORD currentThreadId = GetCurrentThreadId();

    std::vector<DWORD> threadIds;

    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);

    if (snapshot == INVALID_HANDLE_VALUE)
        return false;

    THREADENTRY32 entry{};
    entry.dwSize = sizeof(entry);

    if (Thread32First(snapshot, &entry))
    {
        do
        {
            if (entry.th32OwnerProcessID == processId &&
                entry.th32ThreadID != currentThreadId)
            {
                threadIds.push_back(entry.th32ThreadID);
            }
        } while (Thread32Next(snapshot, &entry));
    }

    CloseHandle(snapshot);

    for (const DWORD threadId : threadIds)
    {
        HANDLE thread = OpenThread(
            THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT, FALSE, threadId);

        if (!thread)
            continue;

        bool inside = false;

        CONTEXT context;
        ZeroMemory(&context, sizeof(context));
        context.ContextFlags = CONTEXT_CONTROL;

        if (SuspendThread(thread) != static_cast<DWORD>(-1))
        {
            if (GetThreadContext(thread, &context))
            {
#if defined(_M_X64)
                const ULONG_PTR ip = static_cast<ULONG_PTR>(context.Rip);
#elif defined(_M_IX86)
                const ULONG_PTR ip = static_cast<ULONG_PTR>(context.Eip);
#elif defined(_M_ARM64)
                const ULONG_PTR ip = static_cast<ULONG_PTR>(context.Pc);
#else
#error Unsupported architecture
#endif
                inside = ip >= base && ip < end;
            }

            ResumeThread(thread);
        }

        CloseHandle(thread);

        if (inside)
            return true;
    }

    return false;
}

/// <summary>
/// Blocks until no detour is in flight and no thread is executing this DLL,
/// and that has held for several consecutive checks. Never gives up: a thread
/// that is still inside our code means the DLL must not be unmapped. Menu
/// sessions end promptly because their loop waits on g_shutdownEvent.
/// </summary>
static void WaitForQuiescence()
{
    int stableRounds = 0;

    while (stableRounds < 3)
    {
        if (g_activeCallbacks.load(std::memory_order_acquire) == 0 &&
            !IsAnyThreadExecutingInModule())
        {
            ++stableRounds;
        }
        else
        {
            stableRounds = 0;
        }

        Sleep(10);
    }
}

static DWORD WINAPI ShutdownCoordinatorThread(LPVOID)
{
    g_initThread = CreateThread(
        nullptr, 0, DeferredInitThread, nullptr, 0, nullptr);

    g_monitorThread = CreateThread(
        nullptr, 0, MonitorInjectorThread, nullptr, 0, nullptr);

    g_pipeThread = CreateThread(
        nullptr, 0, PipeListenerThread, nullptr, 0, nullptr);

    if (!g_initThread || !g_monitorThread || !g_pipeThread)
        RequestShutdown();

    WaitForSingleObject(g_shutdownEvent, INFINITE);

    // From here on every detour only forwards to the original function
    // (ShouldIntercept is false) and open menu sessions unwind.
    // Stop and join every worker before touching the hooks.
    WaitAndCloseThread(g_initThread);
    WaitAndCloseThread(g_monitorThread);
    WaitAndCloseThread(g_pipeThread);

    if (g_hooksInstalled.load(std::memory_order_acquire))
    {
        // 1. Unpatch every hook in one batch (threads are frozen once and
        //    any thread caught inside a trampoline is moved back).
        for (const HookEntry& hook : g_hooks)
        {
            if (hook.created)
                MH_QueueDisableHook(TargetOf(hook));
        }

        if (MH_ApplyQueued() != MH_OK)
        {
            // Hooks are still patched. Detours stay valid and forward
            // calls, so keep the DLL mapped rather than risk a crash.
            OutputDebugStringW(
                L"Menus hook: failed to disable; retaining DLL.\n");
            return 1;
        }

        // 2. Wait until nobody can still be in, or on the way into or out
        //    of, a detour or a trampoline.
        WaitForQuiescence();

        // 3. Only now free the trampolines.
        for (HookEntry& hook : g_hooks)
        {
            if (!hook.created)
                continue;

            if (MH_RemoveHook(TargetOf(hook)) != MH_OK)
            {
                OutputDebugStringW(
                    L"Menus hook: failed to remove; retaining DLL.\n");
                return 1;
            }

            hook.created = false;
        }

        // 4. Release MinHook's heap and trampoline memory.
        if (g_ownsMinHookInitialization)
        {
            if (MH_Uninitialize() != MH_OK)
            {
                OutputDebugStringW(
                    L"Menus hook: failed to uninitialize; retaining DLL.\n");
                return 1;
            }

            g_ownsMinHookInitialization = false;
        }

        g_hooksInstalled.store(false, std::memory_order_release);

        for (HookEntry& hook : g_hooks)
        {
            if (hook.original)
                *hook.original = nullptr;

            hook.target = nullptr;
        }
    }

    // Release the references InstallMenuHooks took on the hooked modules.
    for (HMODULE module : g_loadedModules)
        FreeLibrary(module);

    g_loadedModules.clear();

    g_state.store(LifecycleState::Stopped, std::memory_order_release);

    CloseHandle(g_shutdownEvent);
    g_shutdownEvent = nullptr;

    if (g_shutdownThread)
    {
        CloseHandle(g_shutdownThread);
        g_shutdownThread = nullptr;
    }

    // Release the single-instance mutex last, right before the module goes.
    if (g_initMutex)
    {
        CloseHandle(g_initMutex);
        g_initMutex = nullptr;
    }

    // Drops the reference the injector took and ends this thread without
    // ever returning into code that is about to be unmapped.
    FreeLibraryAndExitThread(g_moduleHandle, 0);
}

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD reason, LPVOID)
{
    if (reason != DLL_PROCESS_ATTACH)
        return TRUE;

    // The service host renders the WinUI menus; hooking it would route its
    // own windows' menus back into itself.
    if (IsHostProcess())
        return FALSE;

    DisableThreadLibraryCalls(hinstDLL);
    g_moduleHandle = hinstDLL;

    wchar_t mutexName[256]{};
    swprintf_s(
        mutexName,
        L"Rebound.Menus_TrackHook_%lu",
        GetCurrentProcessId());

    SetLastError(ERROR_SUCCESS);
    g_initMutex = CreateMutexW(nullptr, FALSE, mutexName);
    DWORD mutexError = GetLastError();

    if (!g_initMutex)
        return FALSE;

    if (mutexError == ERROR_ALREADY_EXISTS)
    {
        CloseHandle(g_initMutex);
        g_initMutex = nullptr;
        return FALSE;
    }

    g_shutdownEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

    if (!g_shutdownEvent)
    {
        CloseHandle(g_initMutex);
        g_initMutex = nullptr;
        return FALSE;
    }

    g_shutdownThread = CreateThread(
        nullptr, 0, ShutdownCoordinatorThread, nullptr, 0, nullptr);

    if (!g_shutdownThread)
    {
        CloseHandle(g_shutdownEvent);
        CloseHandle(g_initMutex);

        g_shutdownEvent = nullptr;
        g_initMutex = nullptr;
        return FALSE;
    }

    return TRUE;
}