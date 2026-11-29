// Copyright (C) Ivirius(TM) Community 2020 - 2026. All Rights Reserved.
// Licensed under the MIT License.

using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.Win32;

using WinRT.Interop;

using WinUIEx;

using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;

namespace Rebound.ServiceHost.Modules.Menus;

/// <summary>
/// Service half of Rebound.Forge.Hooks.Menus.dll: accepts one pipe connection
/// per menu session and shows each as a WinUI menu.
///
/// Usage (in the service host, on the UI thread):
///     var menus = new MenusModule(DispatcherQueue.GetForCurrentThread());
///     menus.Start();
///
/// The injector must NOT inject the DLL into this process (the DLL also
/// refuses to load here).
/// </summary>
internal sealed class MenusModule : IDisposable
{
    public const string PipeName = "REBOUND_MENUS";
    private const int MaxSessions = 8;

    private readonly DispatcherQueue ui;
    private readonly CancellationTokenSource cts = new();
    private readonly ConcurrentDictionary<MenuSession, byte> sessions = new();
    private Task? acceptLoop;

    public MenusModule(DispatcherQueue uiQueue) => ui = uiQueue;

    public void Start() => acceptLoop ??= Task.Run(AcceptLoopAsync);

    private static PipeSecurity CreatePipeSecurity()
    {
        // Same user only: the DLL runs in the user's own processes. (Elevated
        // processes of the same user are covered by the user SID too.)
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private async Task AcceptLoopAsync()
    {
        PipeSecurity security = CreatePipeSecurity();
        bool first = true;

        while (!cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;

            try
            {
                // FirstPipeInstance: fail instead of joining a pipe somebody else created.
                pipe = NamedPipeServerStreamAcl.Create(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
                    64 * 1024,
                    64 * 1024,
                    security);

                first = false;

                await pipe.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);

                var session = new MenuSession(pipe, ui, s => sessions.TryRemove(s, out _), sessions.Count >= MaxSessions);
                sessions.TryAdd(session, 0);
                _ = session.RunAsync();
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex) when (first)
            {
                // The name is taken (or the ACL was refused): never serve menus on it.
                Debug.WriteLine($"[Menus] cannot own pipe {PipeName}: {ex.Message}");
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Menus] accept failed: {ex.Message}");
                pipe?.Dispose();
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        cts.Cancel();

        foreach (MenuSession session in sessions.Keys.ToArray())
            session.Dispose();

        cts.Dispose();
    }
}

/// <summary>One pipe connection == one Win32 menu session == one popup window.</summary>
internal sealed class MenuSession : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly DispatcherQueue ui;
    private readonly Action<MenuSession> onEnded;
    private readonly bool reject;
    private readonly CancellationTokenSource cts = new();
    private readonly Channel<string> outbox = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true });

    private SessionInfo? info;
    private MenuPopupWindow? window;
    private MenuAnchor? pendingReset;
    private bool started;
    private volatile bool ended;
    private bool picked;
    private bool shownSent;
    private int disposed;

    public MenuSession(NamedPipeServerStream pipe, DispatcherQueue ui, Action<MenuSession> onEnded, bool reject)
    {
        this.pipe = pipe;
        this.ui = ui;
        this.onEnded = onEnded;
        this.reject = reject;
    }

    public async Task RunAsync()
    {
        _ = Task.Run(WriteLoopAsync);

        try
        {
            // Never trust the claimed pid: the OS knows who connected.
            int clientPid = GetClientPid();

            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 16 * 1024, leaveOpen: true);
            var builder = new MenuProtocol.SnapshotBuilder();
            string? line;

            while ((line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false)) is not null)
            {
                if (line.Length > MenuProtocol.MaxLineLength)
                    break;

                string[] f = MenuProtocol.Split(line);

                switch (f[0])
                {
                    case "BEGIN":
                        if (info is not null ||
                            !MenuProtocol.TryParseBegin(f, out info) ||
                            info!.ProcessId != clientPid ||
                            reject)
                        {
                            Send("REJECT");
                            return;
                        }
                        break;

                    case "RESET":
                        if (info is not null && MenuProtocol.TryParseAnchor(f, out MenuAnchor? anchor))
                            pendingReset = anchor;
                        break;

                    case "MENU": builder.BeginMenu(f); break;
                    case "ITEM": builder.AddItem(f); break;

                    case "COMMIT":
                        if (info is not null)
                            Deliver(builder.Take());
                        break;

                    case "END":
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Peer gone or module disposed.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Menus] session failed: {ex}");
        }
        finally
        {
            Dispose();
        }
    }

    private int GetClientPid()
    {
        try
        {
            return PInvoke.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid)
                ? (int)pid
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------
    // DLL -> UI
    // ------------------------------------------------------------------

    private void Deliver(IReadOnlyList<MenuModel> models)
    {
        if (models.Count == 0 || info is null)
            return;

        SessionInfo sessionInfo = info;
        MenuAnchor? reset = pendingReset;
        pendingReset = null;

        if (!started)
        {
            started = true;

            // The root is the one without a parent.
            MenuModel? root = models.FirstOrDefault(m => m.ParentId == 0);

            if (root is null)
            {
                Send("REJECT");
                return;
            }

            ui.TryEnqueue(() => StartWindow(sessionInfo, root));
            return;
        }

        ui.TryEnqueue(() =>
        {
            if (ended || window is null)
                return;

            if (reset is not null && models.FirstOrDefault(m => m.ParentId == 0) is { } newRoot)
            {
                window.Reset(reset, newRoot);
                return;
            }

            foreach (MenuModel model in models)
                window.Apply(model);
        });
    }

    private void StartWindow(SessionInfo sessionInfo, MenuModel root)
    {
        // END may have arrived while this was queued (the DLL gave up waiting).
        if (ended)
            return;

        try
        {
            var popup = new MenuPopupWindow(sessionInfo, root);

            popup.Shown += () =>
            {
                if (!shownSent)
                {
                    shownSent = true;
                    Send("SHOWN");
                }
            };

            popup.ItemInvoked += (menu, index, command, keyboard) =>
            {
                picked = true;
                Send($"PICK\t{menu}\t{index}\t{command}\t{(keyboard ? 1 : 0)}");
            };

            popup.ItemHovered += (menu, index) => Send($"HOVER\t{menu}\t{index}");
            popup.SubMenuRequested += (menu, index) => Send($"OPEN\t{menu}\t{index}");
            popup.BarNavigation += direction => Send($"NAV\t{direction}");

            popup.Dismissed += () =>
            {
                if (!picked)
                    Send("CANCEL");
            };

            window = popup;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Menus] cannot show popup: {ex}");
            Send("REJECT");
        }
    }

    // ------------------------------------------------------------------
    // UI -> DLL (single writer keeps messages in order)
    // ------------------------------------------------------------------

    private void Send(string line) => outbox.Writer.TryWrite(line);

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (string line in outbox.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Pipe closed: the read loop ends the session.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        ended = true;
        outbox.Writer.TryComplete();
        cts.Cancel();

        MenuPopupWindow? popup = window;

        if (popup is not null)
            ui.TryEnqueue(popup.CloseWindow);

        try { pipe.Dispose(); } catch { /* already closed */ }

        cts.Dispose();
        onEnded(this);
    }
}

/// <summary>
/// One WinUI menu for one Win32 menu session.
///
/// The window itself is a 1x1 px, invisible anchor placed at the pointer / menu
/// bar item; the MenuFlyout does not constrain itself to that window, so it
/// opens as its own popup anywhere on screen. The menu is mutable: Apply()
/// reconciles incoming snapshots into the live controls (so a change in the
/// Win32 menu is a property change or an item swap here, not a re-open).
/// All members must be called on the UI thread.
/// </summary>
internal sealed partial class MenuPopupWindow : WindowEx
{
    private const uint TpmRightAlign = 0x0008;
    private const uint TpmBottomAlign = 0x0020;

    private sealed class Level
    {
        public Level(IList<MenuFlyoutItemBase> items) => Items = items;
        public IList<MenuFlyoutItemBase> Items { get; }
    }

    private sealed class ItemTag
    {
        public int MenuId;
        public int Index;
        public uint Command;
        public Level? Sub;
        public DateTime LastOpenRequest;
    }

    private readonly Grid root = new();
    private readonly Border anchor = new() { Width = 1, Height = 1, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Dictionary<int, Level> levels = new();
    private readonly SessionInfo info;

    private MenuFlyout? current;
    private FlyoutPlacementMode placement = FlyoutPlacementMode.Bottom;
    private MenuModel? pendingRoot;
    private bool invoked;
    private bool closing;

    /// <summary>The flyout is on screen (the DLL waits for this).</summary>
    public event Action? Shown;

    /// <summary>(menuId, index, command, viaKeyboard)</summary>
    public event Action<int, int, uint, bool>? ItemInvoked;

    /// <summary>(menuId, index)</summary>
    public event Action<int, int>? ItemHovered;

    /// <summary>(parentMenuId, index): a sub-menu is about to be shown.</summary>
    public event Action<int, int>? SubMenuRequested;

    /// <summary>The user left without choosing anything.</summary>
    public event Action? Dismissed;

    /// <summary>Menu bar only: -1 / +1 for the previous / next drop-down.</summary>
    public event Action<int>? BarNavigation;

    public MenuPopupWindow(SessionInfo info, MenuModel rootModel)
    {
        this.info = info;
        pendingRoot = rootModel;

        root.FlowDirection = info.Rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        root.Children.Add(anchor);
        Content = root;

        // Borderless, not in the taskbar / Alt+Tab.
        this.ToggleWindowStyle(false, WindowStyle.OverlappedWindow);
        this.ToggleWindowStyle(false, WindowStyle.Border);
        this.ToggleWindowStyle(false, WindowStyle.SysMenu);
        this.ToggleExtendedWindowStyle(true, ExtendedWindowStyle.Layered);
        this.ToggleExtendedWindowStyle(true, ExtendedWindowStyle.Transparent);
        this.ToggleExtendedWindowStyle(true, ExtendedWindowStyle.NoActivate);
        SystemBackdrop = new TransparentTintBackdrop();
        AppWindow.IsShownInSwitchers = false;

        root.Loaded += OnRootLoaded;

        this.Show();

        PositionHost(info.Anchor);

        // The DLL called AllowSetForegroundWindow for this process, which lets
        // the flyout take keyboard focus away from the app that owns the menu.
        PInvoke.SetForegroundWindow(new(WindowNative.GetWindowHandle(this)));
    }

    // ------------------------------------------------------------------
    // Public surface
    // ------------------------------------------------------------------

    /// <summary>Applies a (possibly changed) snapshot of one menu level.</summary>
    public void Apply(MenuModel model)
    {
        if (closing)
            return;

        if (pendingRoot is not null && pendingRoot.Id == model.Id)
        {
            pendingRoot = model; // Not on screen yet: show the newest state.
            return;
        }

        if (levels.TryGetValue(model.Id, out Level? level))
            Reconcile(level, model);
    }

    /// <summary>Menu bar: show another drop-down, anchored at another bar item.</summary>
    public void Reset(MenuAnchor newAnchor, MenuModel rootModel)
    {
        if (closing)
            return;

        MenuFlyout? old = current;
        current = null; // Its Closed event is ignored from now on.
        invoked = false;

        try { old?.Hide(); } catch { /* already closed */ }

        PositionHost(newAnchor);
        ShowFlyout(rootModel);
    }

    public void CloseWindow()
    {
        if (closing)
            return;

        closing = true;

        try { current?.Hide(); } catch { /* already closed */ }

        try { Close(); } catch { /* already closed */ }
    }

    // ------------------------------------------------------------------
    // Placement
    // ------------------------------------------------------------------

    private Point screenPosition;

    private void PositionHost(MenuAnchor a)
    {
        bool bottom = (info.TpmFlags & TpmBottomAlign) != 0;
        bool right = (info.TpmFlags & TpmRightAlign) != 0;

        int x, y;

        if (info.Kind == MenuSessionKind.Bar)
        {
            x = a.Left;
            y = a.Bottom;
            bottom = false;
            right = info.Rtl;
        }
        else if (a.HasRect)
        {
            x = right ? a.Right : a.Left;
            y = bottom ? a.Top : a.Bottom;
        }
        else
        {
            x = a.X;
            y = a.Y;
        }

        screenPosition = new Point(x, y);

        placement = (bottom, right) switch
        {
            (false, false) => FlyoutPlacementMode.BottomEdgeAlignedLeft,
            (false, true) => FlyoutPlacementMode.BottomEdgeAlignedRight,
            (true, false) => FlyoutPlacementMode.TopEdgeAlignedLeft,
            _ => FlyoutPlacementMode.TopEdgeAlignedRight
        };

        // Position the host on the target monitor.
        AppWindow.MoveAndResize(new RectInt32(x, y, 1, 1));
    }

    // ------------------------------------------------------------------
    // Flyout
    // ------------------------------------------------------------------

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        root.Loaded -= OnRootLoaded;

        if (pendingRoot is { } model)
        {
            pendingRoot = null;
            ShowFlyout(model);
        }
    }

    private void ShowFlyout(MenuModel model)
    {
        levels.Clear();

        var flyout = new MenuFlyout
        {
            Placement = placement,
            ShouldConstrainToRootBounds = false
        };

        var level = new Level(flyout.Items);
        levels[model.Id] = level;
        Reconcile(level, model);

        flyout.Opened += (_, _) =>
        {
            if (flyout != current)
                return;

            HookRootPresenter();
            Shown?.Invoke();
        };

        flyout.Closed += (_, _) =>
        {
            // A replaced (Reset) or programmatically hidden flyout is not a dismissal.
            if (flyout != current || closing || invoked)
                return;

            Dismissed?.Invoke();
        };

        current = flyout;
        Content.Focus(FocusState.Pointer);
        flyout.ShowAt(anchor, new FlyoutShowOptions
        {
            Placement = placement,
            ShowMode = FlyoutShowMode.Standard
        });
    }

    private void HookRootPresenter()
    {
        if (info.Kind != MenuSessionKind.Bar || anchor.XamlRoot is null)
            return;

        // Only the root drop-down is open at this point, so the first
        // presenter is the root one (sub-menus are separate popups and keep
        // their own Left/Right handling).
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(anchor.XamlRoot))
        {
            if (popup.Child is MenuFlyoutPresenter presenter)
            {
                presenter.PreviewKeyDown += OnPresenterKeyDown;
                break;
            }
        }
    }

    private void OnPresenterKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Left)
        {
            e.Handled = true;
            BarNavigation?.Invoke(-1);
        }
        else if (e.Key == VirtualKey.Right &&
            FocusManager.GetFocusedElement(anchor.XamlRoot) is not MenuFlyoutSubItem)
        {
            e.Handled = true;
            BarNavigation?.Invoke(1);
        }
    }

    // ------------------------------------------------------------------
    // Reconciliation: Win32 menu changes become property changes here
    // ------------------------------------------------------------------

    private void Reconcile(Level level, MenuModel model)
    {
        IList<MenuFlyoutItemBase> target = level.Items;
        int i = 0;

        foreach (MenuItemModel item in model.Items)
        {
            if (i < target.Count && Matches(target[i], item))
            {
                Update(target[i], model.Id, item);
            }
            else
            {
                MenuFlyoutItemBase control = Create(model.Id, item);

                if (i < target.Count)
                    target[i] = control;
                else
                    target.Add(control);
            }

            i++;
        }

        while (target.Count > model.Items.Count)
            target.RemoveAt(target.Count - 1);
    }

    private static bool Matches(MenuFlyoutItemBase control, MenuItemModel item) => item.Kind switch
    {
        MenuItemKind.Separator => control is MenuFlyoutSeparator,
        MenuItemKind.Popup => control is MenuFlyoutSubItem,
        _ when (item.Flags & MenuItemFlags.Radio) != 0 => control is RadioMenuFlyoutItem,
        _ when (item.Flags & MenuItemFlags.Checked) != 0 => control is ToggleMenuFlyoutItem,
        _ => control.GetType() == typeof(MenuFlyoutItem)
    };

    private MenuFlyoutItemBase Create(int menuId, MenuItemModel item)
    {
        MenuFlyoutItemBase control;

        switch (item.Kind)
        {
            case MenuItemKind.Separator:
                control = new MenuFlyoutSeparator();
                break;

            case MenuItemKind.Popup:
                var sub = new MenuFlyoutSubItem();
                // Filled when the service answers the OPEN request.
                sub.Items.Add(new MenuFlyoutItem { Text = "\u2026", IsEnabled = false });
                sub.PointerEntered += (s, _) => RequestSubMenu((MenuFlyoutSubItem)s);
                sub.GotFocus += (s, _) => RequestSubMenu((MenuFlyoutSubItem)s);
                control = sub;
                break;

            default:
                MenuFlyoutItem leaf =
                    (item.Flags & MenuItemFlags.Radio) != 0 ? new RadioMenuFlyoutItem() :
                    (item.Flags & MenuItemFlags.Checked) != 0 ? new ToggleMenuFlyoutItem() :
                    new MenuFlyoutItem();

                leaf.Click += OnLeafClick;
                leaf.PointerEntered += (s, _) => RaiseHover((MenuFlyoutItemBase)s);
                leaf.GotFocus += (s, _) => RaiseHover((MenuFlyoutItemBase)s);
                control = leaf;
                break;
        }

        Update(control, menuId, item);
        return control;
    }

    private void Update(MenuFlyoutItemBase control, int menuId, MenuItemModel item)
    {
        ItemTag tag = control.Tag as ItemTag ?? new ItemTag();
        tag.MenuId = menuId;
        tag.Index = item.Index;
        tag.Command = item.CommandId;
        control.Tag = tag;

        switch (control)
        {
            case MenuFlyoutSubItem sub:
                sub.Text = item.Label;
                sub.IsEnabled = item.IsEnabled;
                SetIcon(sub, item);

                tag.Sub ??= new Level(sub.Items);
                levels[item.SubMenuId] = tag.Sub;
                break;

            case MenuFlyoutItem leaf:
                leaf.Text = item.Label;
                leaf.IsEnabled = item.IsEnabled;
                leaf.KeyboardAcceleratorTextOverride = item.Accelerator;
                leaf.FontWeight = (item.Flags & MenuItemFlags.Default) != 0 ? FontWeights.Bold : FontWeights.Normal;
                leaf.AccessKey = item.Mnemonic;
                SetIcon(leaf, item);

                if (leaf is RadioMenuFlyoutItem radio)
                {
                    radio.GroupName = "g" + menuId;
                    radio.IsChecked = (item.Flags & MenuItemFlags.Checked) != 0;
                }
                else if (leaf is ToggleMenuFlyoutItem toggle)
                {
                    toggle.IsChecked = (item.Flags & MenuItemFlags.Checked) != 0;
                }
                break;
        }
    }

    private void SetIcon(MenuFlyoutItem item, MenuItemModel model)
    {
        //string? glyph = MenuGlyphs.Resolve(info.Kind, model);

        //if (glyph is null)
        //    item.Icon = null;
        //else if (item.Icon is not FontIcon existing || existing.Glyph != glyph)
            item.Icon = MenuGlyphs.CreateIcon(info.Kind, model);
    }

    private void SetIcon(MenuFlyoutSubItem item, MenuItemModel model)
    {
        string? glyph = MenuGlyphs.Resolve(info.Kind, model);

        if (glyph is null)
            item.Icon = null;
        else if (item.Icon is not FontIcon existing || existing.Glyph != glyph)
            item.Icon = MenuGlyphs.CreateIcon(info.Kind, model);
    }

    // ------------------------------------------------------------------
    // Input -> events
    // ------------------------------------------------------------------

    private void OnLeafClick(object sender, RoutedEventArgs e)
    {
        var item = (MenuFlyoutItem)sender;

        if (item.Tag is not ItemTag tag)
            return;

        invoked = true;
        ItemInvoked?.Invoke(tag.MenuId, tag.Index, tag.Command, item.FocusState == FocusState.Keyboard);
    }

    private void RaiseHover(MenuFlyoutItemBase control)
    {
        if (control.Tag is ItemTag tag)
            ItemHovered?.Invoke(tag.MenuId, tag.Index);
    }

    private void RequestSubMenu(MenuFlyoutSubItem sub)
    {
        if (sub.Tag is not ItemTag tag)
            return;

        ItemHovered?.Invoke(tag.MenuId, tag.Index);

        // Pointer-enter and focus usually fire together; ask once per burst.
        DateTime now = DateTime.UtcNow;

        if (now - tag.LastOpenRequest < TimeSpan.FromMilliseconds(250))
            return;

        tag.LastOpenRequest = now;
        SubMenuRequested?.Invoke(tag.MenuId, tag.Index);
    }
}


// Wire format of \\.\pipe\REBOUND_MENUS: UTF-8 lines, TAB separated fields,
// fields escaped with \\ \t \r \n.
//
//   DLL -> service
//     BEGIN  ver pid hwnd kind x y l t r b tpmFlags rtl     (kind: popup|system|bar)
//     RESET  x y l t r b                                     (bar: switch drop-down)
//     MENU   nodeId parentId parentIndex count
//     ITEM   index kind(T|S|P) command flags subNodeId label accelerator mnemonic
//     COMMIT                                                 (ends a batch of MENU blocks)
//     END                                                    (session over; close the popup)
//
//   service -> DLL
//     SHOWN | REJECT | CANCEL
//     OPEN  nodeId index          (sub-menu about to be shown: lazy WM_INITMENUPOPUP)
//     HOVER nodeId index          (WM_MENUSELECT)
//     PICK  nodeId index command keyboard
//     NAV   -1|1                  (menu bar: previous / next drop-down)

internal enum MenuItemKind { Text, Separator, Popup }

[Flags]
internal enum MenuItemFlags
{
    None = 0,
    Enabled = 1,
    Checked = 2,
    Radio = 4,
    Default = 8,
    OwnerDraw = 32
}

internal enum MenuSessionKind { Popup, System, Bar }

internal sealed record MenuItemModel(
    int Index,
    MenuItemKind Kind,
    uint CommandId,
    MenuItemFlags Flags,
    int SubMenuId,
    string Label,
    string Accelerator,
    string Mnemonic)
{
    public bool IsEnabled => (Flags & MenuItemFlags.Enabled) != 0;
}

internal sealed record MenuModel(
    int Id,
    int ParentId,
    int ParentIndex,
    IReadOnlyList<MenuItemModel> Items);

/// <summary>Physical screen pixels.</summary>
internal sealed record MenuAnchor(int X, int Y, int Left, int Top, int Right, int Bottom)
{
    public bool HasRect => Right > Left || Bottom > Top;
}

internal sealed record SessionInfo(
    int ProcessId,
    long Hwnd,
    MenuSessionKind Kind,
    MenuAnchor Anchor,
    uint TpmFlags,
    bool Rtl);

internal static class MenuProtocol
{
    public const int MaxItemsPerMenu = 1024;
    public const int MaxMenusPerSession = 256;
    public const int MaxLineLength = 1 << 20;

    public static string[] Split(string line)
    {
        string[] parts = line.Split('\t');

        for (int i = 1; i < parts.Length; i++)
            parts[i] = Unescape(parts[i]);

        return parts;
    }

    private static string Unescape(string value)
    {
        if (value.IndexOf('\\') < 0)
            return value;

        var builder = new StringBuilder(value.Length);

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];

            if (c != '\\' || i + 1 >= value.Length)
            {
                builder.Append(c);
                continue;
            }

            char next = value[++i];
            builder.Append(next switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => next });
        }

        return builder.ToString();
    }

    private static bool Int(string[] f, int i, out int value)
    {
        value = 0;
        return i < f.Length && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseBegin(string[] f, out SessionInfo? info)
    {
        info = null;

        if (f.Length < 13 || f[1] != "1")
            return false;

        if (!Int(f, 2, out int pid) ||
            !long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwnd) ||
            !Int(f, 5, out int x) || !Int(f, 6, out int y) ||
            !Int(f, 7, out int l) || !Int(f, 8, out int t) ||
            !Int(f, 9, out int r) || !Int(f, 10, out int b) ||
            !uint.TryParse(f[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint flags))
        {
            return false;
        }

        MenuSessionKind kind = f[4] switch
        {
            "system" => MenuSessionKind.System,
            "bar" => MenuSessionKind.Bar,
            "popup" => MenuSessionKind.Popup,
            _ => (MenuSessionKind)(-1)
        };

        if (!Enum.IsDefined(kind))
            return false;

        info = new SessionInfo(pid, hwnd, kind, new MenuAnchor(x, y, l, t, r, b), flags, f[12] == "1");
        return true;
    }

    public static bool TryParseAnchor(string[] f, out MenuAnchor? anchor)
    {
        anchor = null;

        if (f.Length < 7 ||
            !Int(f, 1, out int x) || !Int(f, 2, out int y) ||
            !Int(f, 3, out int l) || !Int(f, 4, out int t) ||
            !Int(f, 5, out int r) || !Int(f, 6, out int b))
        {
            return false;
        }

        anchor = new MenuAnchor(x, y, l, t, r, b);
        return true;
    }

    /// <summary>Accumulates MENU/ITEM lines until COMMIT. Bounds everything the peer can make us allocate.</summary>
    public sealed class SnapshotBuilder
    {
        private readonly List<MenuModel> done = new();
        private List<MenuItemModel>? items;
        private int id, parent, parentIndex;

        public void BeginMenu(string[] f)
        {
            Flush();

            if (done.Count >= MaxMenusPerSession ||
                !Int(f, 1, out id) || !Int(f, 2, out parent) || !Int(f, 3, out parentIndex))
            {
                items = null;
                return;
            }

            items = new List<MenuItemModel>();
        }

        public void AddItem(string[] f)
        {
            // ITEM index kind command flags subNodeId label accelerator mnemonic
            if (items is null || items.Count >= MaxItemsPerMenu || f.Length < 9 ||
                !Int(f, 1, out int index) ||
                !uint.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint command) ||
                !Int(f, 4, out int flags) || !Int(f, 5, out int sub))
            {
                return;
            }

            MenuItemKind kind = f[2] switch
            {
                "S" => MenuItemKind.Separator,
                "P" => MenuItemKind.Popup,
                _ => MenuItemKind.Text
            };

            items.Add(new MenuItemModel(
                index, kind, command, (MenuItemFlags)flags, sub, f[6], f[7], f[8]));
        }

        public IReadOnlyList<MenuModel> Take()
        {
            Flush();
            var result = done.ToArray();
            done.Clear();
            return result;
        }

        private void Flush()
        {
            if (items is not null)
                done.Add(new MenuModel(id, parent, parentIndex, items));

            items = null;
        }
    }
}

/// <summary>
/// Segoe Fluent Icons glyphs for well-known commands.
///
/// System-menu commands are matched by their SC_* id (language independent).
/// Other menus only expose a localized label, so the label table is an
/// English-only heuristic; flip <see cref="UseLabelHeuristics"/> off to
/// restrict icons to the system menu.
///
/// Restore/Minimize/Maximize/Close are the caption-button glyphs. Move and
/// Size have no dedicated caption glyph: check E7C2 / E9A6 against the
/// Segoe Fluent Icons gallery and adjust the two constants if you prefer others.
/// </summary>
internal static class MenuGlyphs
{
    public static bool UseLabelHeuristics { get; set; } = true;

    // "Segoe Fluent Icons" on Windows 11, with the MDL2 face as a fallback on Windows 10.
    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private const string Restore = "\uE923";
    private const string Minimize = "\uE921";
    private const string Maximize = "\uE922";
    private const string Close = "\uE8BB";
    private const string Move = "\uE7C2";
    private const string Size = "\uEA60";

    private static readonly Dictionary<uint, string> SystemCommands = new()
    {
        [0xF120] = Restore,  // SC_RESTORE
        [0xF020] = Minimize, // SC_MINIMIZE
        [0xF030] = Maximize, // SC_MAXIMIZE
        [0xF060] = Close,    // SC_CLOSE
        [0xF010] = Move,     // SC_MOVE
        [0xF000] = Size,     // SC_SIZE
    };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Cut"] = "\uE8C6",
        ["Copy"] = "\uE8C8",
        ["Copy To..."] = "\uF413",
        ["Move To..."] = "\uE8DE",
        ["Paste"] = "\uE77F",
        ["Select all"] = "\uE8B3",
        ["Deselect all"] = "\uE8E6",
        ["Undo"] = "\uE7A7",
        ["Redo"] = "\uE7A6",
        ["Delete"] = "\uE74D",
        ["Save"] = "\uE74E",
        ["Print"] = "\uE749",
        ["Refresh"] = "\uE72C",
        ["Rename"] = "\uE8AC",
        ["Share"] = "\uE72D",
        ["Search"] = "\uE721",
        ["Open"] = "\uE8E5",
        ["Open with"] = "\uE7AC",
        ["View"] = "\uF0E2",
        ["Edit"] = "\uE70F",
        ["Properties"] = "\uE90F",
        ["Settings"] = "\uE713",
        ["Options"] = "\uE713",
        ["Options..."] = "\uE713",
        ["Large Icons"] = "\uE91B",
        ["Small Icons"] = "\uE8BA",
        ["List"] = "\uE762",
        ["Details"] = "\uE8BC",
        ["Name"] = "\uE8AC",
        ["Type"] = "\uF000",
        ["Date"] = "\uE787",
        ["Add"] = "\uE710",
        ["Create"] = "\uE710",
        ["New tab"] = "\uE710",
        ["Exit"] = Close,
        ["Restore"] = Restore,
        ["Minimize"] = Minimize,
        ["Maximize"] = Maximize,
        ["Close"] = Close,
        ["Quit"] = Close,
        ["Move"] = Move,
        ["Size"] = Size,
    };

    public static string? Resolve(MenuSessionKind kind, MenuItemModel item)
    {
        if (item.Kind != MenuItemKind.Text)
            return null;

        if (kind == MenuSessionKind.System &&
            SystemCommands.TryGetValue(item.CommandId & 0xFFF0, out string? glyph))
        {
            return glyph;
        }

        if (!UseLabelHeuristics)
            return null;

        string label = item.Label.TrimEnd('.', '\u2026', ' ');
        return Labels.TryGetValue(label, out glyph) ? glyph : null;
    }

    public static FontIcon? CreateIcon(MenuSessionKind kind, MenuItemModel item)
    {
        string? glyph = Resolve(kind, item);
        Thickness margin = glyph switch
        {
            Restore => new(2),
            Minimize => new(2),
            Maximize => new(2),
            Close => new(2),
            _ => new(0)
        };
        return glyph is null ? null : new FontIcon { Glyph = glyph, Margin = margin, FontFamily = IconFont };
    }
}
