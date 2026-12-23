using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Minnex.Node.Host.Tray;

/// <summary>
/// Windows notification area icon, made with <c>Shell_NotifyIconW</c> and a hidden top-level window.
/// The icon opens the dashboard on a click. A right click opens the menu from the latest <see cref="TrayMenuSnapshot"/>.
/// The adapter shows nothing in a service, SSH, or CI session. It needs no library beyond Windows itself.
/// </summary>
public sealed class WindowsNotifyIconTray(bool allowNativeShellIcon = false) : ISystemTrayAdapter
{
    readonly object _gate = new();
    TrayMenuSnapshot? _lastMenu;
    TrayController? _controller;
    Action<TrayMenuSnapshot>? _menuChanged;
    object? _window;

    public string BackendName { get; private set; } = "windows-notify-icon";
    public bool IsActive { get; private set; }
    public TrayMenuSnapshot? LastMenu => _lastMenu;
    internal IntPtr WindowHandle => OperatingSystem.IsWindows() && _window is WindowsTrayWindow w ? w.Handle : IntPtr.Zero;

    public TrayStartResult Start(TrayController controller)
    {
        lock (_gate)
        {
            if (IsActive)
                return new TrayStartResult(true, BackendName, "The tray icon is already shown.", []);

            if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || !allowNativeShellIcon)
            {
                BackendName = "windows-headless-noop";
                return new TrayStartResult(false, BackendName, "Non-interactive or headless session.", []);
            }

            _controller = controller;
            _lastMenu = controller.BuildMenu();
            var window = new WindowsTrayWindow(controller, () => _lastMenu ?? controller.BuildMenu());
            var started = window.Start(_lastMenu, TimeSpan.FromSeconds(3), out var reason);
            if (!started)
            {
                window.Dispose();
                BackendName = "windows-headless-noop";
                return new TrayStartResult(false, BackendName, reason, []);
            }

            _window = window;
            _menuChanged = RefreshMenu;
            controller.MenuChanged += _menuChanged;
            IsActive = true;
            BackendName = "windows-shell-notifyicon";
            return new TrayStartResult(true, BackendName, "Shell_NotifyIcon ready.", []);
        }
    }

    public void RefreshMenu(TrayMenuSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!IsActive) return;
            _lastMenu = snapshot;
            if (OperatingSystem.IsWindows() && _window is WindowsTrayWindow window)
                window.SetTooltip(snapshot.StatusLine);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_controller is not null && _menuChanged is not null)
                _controller.MenuChanged -= _menuChanged;
            _menuChanged = null;
            _controller = null;
            if (OperatingSystem.IsWindows() && _window is WindowsTrayWindow window)
                window.Dispose();
            _window = null;
            IsActive = false;
        }
    }

    public void Dispose() => Stop();

    /// <summary>What a tray icon callback event asks for.</summary>
    internal enum ClickAction { None, OpenStatus, ShowMenu }

    internal const uint WmContextMenu = 0x007B, WmLButtonUp = 0x0202, WmRButtonUp = 0x0205, NinSelect = 0x0400, NinKeySelect = 0x0401;

    /// <summary>
    /// Maps the event of a tray icon callback to an action. Under <c>NOTIFYICON_VERSION_4</c> the shell sends both the
    /// raw mouse message and the semantic one (<c>WM_RBUTTONUP</c> then <c>WM_CONTEXTMENU</c>, <c>WM_LBUTTONUP</c> then
    /// <c>NIN_SELECT</c>), so only the semantic ones count there. Without version 4 only the mouse messages come.
    /// </summary>
    internal static ClickAction DecideClick(uint callbackEvent, bool version4) => version4
        ? callbackEvent switch
        {
            WmContextMenu => ClickAction.ShowMenu,
            NinSelect or NinKeySelect => ClickAction.OpenStatus,
            _ => ClickAction.None,
        }
        : callbackEvent switch
        {
            WmRButtonUp => ClickAction.ShowMenu,
            WmLButtonUp => ClickAction.OpenStatus,
            _ => ClickAction.None,
        };
    /// <summary>Gives the menu command id of an action in a snapshot, as the popup menu uses it. It returns 0 when the action is not in the menu.</summary>
    public static int CommandIdFor(TrayMenuSnapshot snapshot, string actionId)
    {
        var id = 0;
        return Find(snapshot.Items, actionId, ref id) ? id : 0;

        static bool Find(IReadOnlyList<TrayMenuItem> items, string actionId, ref int next)
        {
            foreach (var item in items)
            {
                var own = ++next;
                if (item.Id == actionId && item.Children is null) { next = own; return true; }
                if (item.Children is { } children && Find(children, actionId, ref next)) return true;
            }

            return false;
        }
    }

    /// <summary>The window class name of the hidden window, so that a test can find the window.</summary>
    public const string WindowClassName = "MinnexNodeTrayWindow";
}

[SupportedOSPlatform("windows")]
sealed class WindowsTrayWindow : IDisposable
{
    const uint WM_NULL = 0x0000;
    const uint WM_DESTROY = 0x0002;
    const uint WM_CLOSE = 0x0010;
    const uint WM_COMMAND = 0x0111;
    const uint WM_APP = 0x8000;
    const uint TrayCallback = WM_APP + 1;
    const uint SetTooltipMessage = WM_APP + 2;

    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_SHOWTIP = 0x80;
    const uint NOTIFYICON_VERSION_4 = 4;
    const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 2, TPM_BOTTOMALIGN = 0x20, TPM_RETURNCMD = 0x100;
    const int SM_CXSMICON = 49;

    readonly ManualResetEventSlim _ready = new(false);
    // One window class serves every window of the process, so the procedure is static and finds the window object by handle.
    static readonly NativeMethods.WndProc s_wndProc = Dispatch;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, WindowsTrayWindow> s_windows = new();
    readonly TrayController _controller;
    readonly Func<TrayMenuSnapshot> _currentMenu;
    Thread? _thread;
    IntPtr _hwnd;
    IntPtr _icon;
    public IntPtr Handle => _hwnd;
    uint _taskbarCreated;
    string _tooltip = "Minnex Node";
    string? _failure;
    bool _added;
    bool _version4;
    int _disposed;
    Dictionary<int, string> _commands = [];

    public bool Start(TrayMenuSnapshot? snapshot, TimeSpan timeout, out string reason)
    {
        if (snapshot is not null) _tooltip = snapshot.StatusLine;
        _thread = new Thread(Run) { IsBackground = true, Name = "minnex-node-tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_ready.Wait(timeout))
        {
            reason = "The notification area did not answer in time.";
            return false;
        }

        reason = _failure ?? "Shell_NotifyIcon ready.";
        return _failure is null;
    }

    public void SetTooltip(string text)
    {
        _tooltip = text;
        if (_hwnd != IntPtr.Zero)
            NativeMethods.PostMessageW(_hwnd, SetTooltipMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        var hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
            NativeMethods.PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        // After a Start timeout the thread can still be starting. It then sees _disposed and closes its own window.
        var thread = _thread;
        if (thread is null || thread.Join(TimeSpan.FromSeconds(3)))
            _ready.Dispose();
    }

    // The thread can outlive a timed-out Start and its Dispose, so a disposed event must not crash it.
    internal void SignalReady()
    {
        try { _ready.Set(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Test seam: replaces window and icon creation on the tray thread. It must call <see cref="SignalReady"/>.</summary>
    internal Func<WindowsTrayWindow, bool>? CreateWindowOverride { get; init; }

    /// <summary>The tray thread, so that a test can wait for it after Dispose.</summary>
    internal Thread? TrayThread => _thread;

    /// <summary>Registers the one window class of the process. A second registration finds the class and is not an error.</summary>
    internal static bool EnsureWindowClass(IntPtr instance)
    {
        var wc = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = s_wndProc,
            hInstance = instance,
            lpszClassName = WindowsNotifyIconTray.WindowClassName,
        };
        return NativeMethods.RegisterClassExW(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410;
    }

    /// <summary>
    /// Creates the hidden top-level window (parent <see cref="IntPtr.Zero"/>, no WS_VISIBLE), not a message-only window
    /// (HWND_MESSAGE): only top-level windows get the TaskbarCreated broadcast when Explorer starts again.
    /// </summary>
    internal static IntPtr CreateHiddenWindow(IntPtr instance, string className) =>
        NativeMethods.CreateWindowExW(0, className, "Minnex Node", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

    /// <summary>Whether a window is top-level (its parent is the desktop, so it is not message-only) and whether it is visible.</summary>
    internal static (bool TopLevel, bool Visible) DescribeWindow(IntPtr hwnd)
    {
        const uint GA_PARENT = 1;
        return (NativeMethods.GetAncestor(hwnd, GA_PARENT) == NativeMethods.GetDesktopWindow(), NativeMethods.IsWindowVisible(hwnd));
    }

    internal static IntPtr ModuleInstance => NativeMethods.GetModuleHandleW(null);

    internal static bool DestroyHiddenWindow(IntPtr hwnd) => NativeMethods.DestroyWindow(hwnd);

    public WindowsTrayWindow(TrayController controller, Func<TrayMenuSnapshot> currentMenu)
    {
        _controller = controller;
        _currentMenu = currentMenu;
    }

    void Run()
    {
        try
        {
            if (!CreateWindowAndIcon())
                return;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or ExternalException)
        {
            _failure = $"The tray window could not start: {e.Message}";
            SignalReady();
            return;
        }

        SignalReady();
        // Dispose ran while the window was still being made: close it, so the icon does not stay behind.
        if (Volatile.Read(ref _disposed) == 1)
            NativeMethods.PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        while (NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessageW(ref msg);
        }
    }

    bool CreateWindowAndIcon()
    {
        var override_ = CreateWindowOverride;
        if (override_ is not null)
            return override_(this);

        var instance = NativeMethods.GetModuleHandleW(null);
        var className = WindowsNotifyIconTray.WindowClassName;
        if (!EnsureWindowClass(instance))
        {
            _failure = "The tray window class could not be registered.";
            SignalReady();
            return false;
        }

        _hwnd = CreateHiddenWindow(instance, className);
        if (_hwnd == IntPtr.Zero)
        {
            _failure = "The tray window could not be created.";
            SignalReady();
            return false;
        }

        s_windows[_hwnd] = this;
        _taskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        _icon = CreateIcon(Math.Max(16, NativeMethods.GetSystemMetrics(SM_CXSMICON)));
        if (!AddIcon())
        {
            _failure = "The notification area is not available.";
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
            SignalReady();
            return false;
        }

        return true;
    }

    bool AddIcon()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = TrayCallback;
        data.hIcon = _icon;
        data.szTip = Trim(_tooltip);
        if (!NativeMethods.Shell_NotifyIconW(NIM_ADD, ref data)) return false;
        data.uVersion = NOTIFYICON_VERSION_4;
        // Click handling depends on the version that the shell really took.
        _version4 = NativeMethods.Shell_NotifyIconW(NIM_SETVERSION, ref data);
        _added = true;
        return true;
    }

    void UpdateTooltip()
    {
        if (!_added) return;
        var data = NewData();
        data.uFlags = NIF_TIP | NIF_SHOWTIP;
        data.szTip = Trim(_tooltip);
        NativeMethods.Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    void RemoveIcon()
    {
        if (!_added) return;
        var data = NewData();
        NativeMethods.Shell_NotifyIconW(NIM_DELETE, ref data);
        _added = false;
    }

    NativeMethods.NOTIFYICONDATA NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    static string Trim(string text) => text.Length <= 120 ? text : text[..120];

    static IntPtr Dispatch(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam) =>
        s_windows.TryGetValue(hwnd, out var window)
            ? window.OnMessage(hwnd, message, wParam, lParam)
            : NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);

    IntPtr OnMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case TrayCallback:
            {
                var evt = (uint)((long)lParam & 0xFFFF);
                switch (WindowsNotifyIconTray.DecideClick(evt, _version4))
                {
                    case WindowsNotifyIconTray.ClickAction.ShowMenu: ShowMenu(hwnd); break;
                    case WindowsNotifyIconTray.ClickAction.OpenStatus: Activate(TrayController.ActionOpenStatus); break;
                }
                return IntPtr.Zero;
            }
            case SetTooltipMessage:
                UpdateTooltip();
                return IntPtr.Zero;
            case WM_COMMAND:
            {
                var command = (int)((long)wParam & 0xFFFF);
                if (_commands.TryGetValue(command, out var action) || Flatten(_currentMenu()).TryGetValue(command, out action)) Activate(action);
                return IntPtr.Zero;
            }
            case WM_CLOSE:
                RemoveIcon();
                NativeMethods.DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                s_windows.TryRemove(hwnd, out _);
                RemoveIcon();
                if (_icon != IntPtr.Zero) { NativeMethods.DestroyIcon(_icon); _icon = IntPtr.Zero; }
                _hwnd = IntPtr.Zero;
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        // Windows sends this when Explorer starts again. The icon must be added again.
        if (_taskbarCreated != 0 && message == _taskbarCreated)
        {
            _added = false;
            AddIcon();
            return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProcW(hwnd, message, wParam, lParam);
    }

    void Activate(string action)
    {
        // The click must never block the message loop, and a failed action must never stop it.
        _ = Task.Run(async () =>
        {
            try { await _controller.ActivateAsync(action); }
            catch (Exception e) when (e is not OutOfMemoryException) { _ = e; }
        });
    }

    void ShowMenu(IntPtr hwnd)
    {
        var snapshot = _currentMenu();
        var popup = NativeMethods.CreatePopupMenu();
        if (popup == IntPtr.Zero) return;
        try
        {
            var commands = new Dictionary<int, string>();
            var next = 0;
            NativeMethods.AppendMenuW(popup, MF_STRING | MF_GRAYED, UIntPtr.Zero, snapshot.StatusLine);
            NativeMethods.AppendMenuW(popup, MF_SEPARATOR, UIntPtr.Zero, null);
            Fill(popup, snapshot.Items, commands, ref next);
            _commands = commands;

            NativeMethods.GetCursorPos(out var point);
            NativeMethods.SetForegroundWindow(hwnd);
            var chosen = NativeMethods.TrackPopupMenuEx(popup, TPM_RIGHTBUTTON | TPM_BOTTOMALIGN | TPM_RETURNCMD, point.X, point.Y, hwnd, IntPtr.Zero);
            NativeMethods.PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (chosen != 0 && commands.TryGetValue(chosen, out var action))
                Activate(action);
        }
        finally
        {
            NativeMethods.DestroyMenu(popup);
        }
    }

    static Dictionary<int, string> Flatten(TrayMenuSnapshot snapshot)
    {
        var commands = new Dictionary<int, string>();
        var next = 0;
        Walk(snapshot.Items, commands, ref next);
        return commands;

        static void Walk(IReadOnlyList<TrayMenuItem> items, Dictionary<int, string> commands, ref int next)
        {
            foreach (var item in items)
            {
                var id = ++next;
                if (item.Children is { Count: > 0 } children) Walk(children, commands, ref next);
                else commands[id] = item.Id;
            }
        }
    }

    static void Fill(IntPtr menu, IReadOnlyList<TrayMenuItem> items, Dictionary<int, string> commands, ref int next)
    {
        foreach (var item in items)
        {
            if (item.Id == TrayController.ActionQuit && next > 0)
                NativeMethods.AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            var id = ++next;
            var flags = MF_STRING | (item.Enabled ? 0u : MF_GRAYED) | (item.Checked == true ? MF_CHECKED : 0u);
            if (item.Children is { Count: > 0 } children)
            {
                var sub = NativeMethods.CreatePopupMenu();
                Fill(sub, children, commands, ref next);
                NativeMethods.AppendMenuW(menu, flags | MF_POPUP, (UIntPtr)(nuint)(nint)sub, item.Label);
            }
            else
            {
                commands[id] = item.Id;
                NativeMethods.AppendMenuW(menu, flags, (UIntPtr)(uint)id, item.Label);
            }
        }
    }

    static IntPtr CreateIcon(int size)
    {
        var pixels = TrayIcon.RenderArgb(size);
        var bgra = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            bgra[i * 4] = (byte)p;
            bgra[i * 4 + 1] = (byte)(p >> 8);
            bgra[i * 4 + 2] = (byte)(p >> 16);
            bgra[i * 4 + 3] = (byte)(p >> 24);
        }

        var color = NativeMethods.CreateBitmap(size, size, 1, 32, bgra);
        var mask = NativeMethods.CreateBitmap(size, size, 1, 1, new byte[((size + 15) / 16) * 2 * size]);
        var info = new NativeMethods.ICONINFO { fIcon = true, hbmColor = color, hbmMask = mask };
        var icon = NativeMethods.CreateIconIndirect(ref info);
        NativeMethods.DeleteObject(color);
        NativeMethods.DeleteObject(mask);
        return icon;
    }

    static class NativeMethods
    {
        public delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProc lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO
        {
            [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
            public uint xHotspot;
            public uint yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct NOTIFYICONDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATA data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DispatchMessageW(ref MSG msg);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int exitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessageW(string name);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        public static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);

        [DllImport("user32.dll")]
        public static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern IntPtr CreateIconIndirect(ref ICONINFO info);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr icon);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, byte[] bits);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandleW(string? name);
    }
}
