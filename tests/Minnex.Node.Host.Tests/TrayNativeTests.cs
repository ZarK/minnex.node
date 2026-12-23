using System.Text;
using Minnex.Node.Host.Tray;
using Minnex.Node.Host.Tray.DBus;
using Minnex.Node.Host.Tray.MacOs;
using Xunit;

namespace Minnex.Node.Host.Tests;

/// <summary>Regression tests for the native tray adapters: icon pixels, Windows click dispatch, D-Bus auth and properties, bus address fallback, and macOS menu clicks during a refresh.</summary>
public sealed class TrayNativeTests
{
    // A message-only window (HWND_MESSAGE) never gets the TaskbarCreated broadcast, so the icon stayed gone after Explorer restarted.
    [WindowsFact]
    public void Windows_tray_window_is_a_hidden_top_level_window()
    {
        if (!OperatingSystem.IsWindows()) return;
        var instance = WindowsTrayWindow.ModuleInstance;
        Assert.True(WindowsTrayWindow.EnsureWindowClass(instance));
        Assert.True(WindowsTrayWindow.EnsureWindowClass(instance)); // a second registration is not an error
        var hwnd = WindowsTrayWindow.CreateHiddenWindow(instance, WindowsNotifyIconTray.WindowClassName);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        try
        {
            var (topLevel, visible) = WindowsTrayWindow.DescribeWindow(hwnd);
            Assert.True(topLevel);
            Assert.False(visible);
        }
        finally
        {
            Assert.True(WindowsTrayWindow.DestroyHiddenWindow(hwnd));
        }
    }

    // Dispose after a Start timeout disposed the ready event while the tray thread could still set it.
    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Windows_tray_thread_that_finishes_after_a_start_timeout_and_dispose_does_not_crash()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var release = new ManualResetEventSlim(false);
        Exception? threadFault = null;
        var window = new WindowsTrayWindow(null!, () => new TrayMenuSnapshot("Minnex Node", "idle", []))
        {
            CreateWindowOverride = self =>
            {
                try
                {
                    release.Wait(TimeSpan.FromSeconds(10));
                    self.SignalReady();
                }
                catch (Exception e)
                {
                    threadFault = e;
                }
                return false;
            },
        };

        Assert.False(window.Start(null, TimeSpan.FromMilliseconds(50), out var reason));
        Assert.Contains("did not answer in time", reason, StringComparison.Ordinal);
        var disposer = Task.Run(window.Dispose);
        release.Set();
        Assert.True(disposer.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(window.TrayThread!.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(threadFault);

        // A second Dispose and a late signal on a disposed event are both harmless.
        window.Dispose();
        window.SignalReady();
    }
    // The icon channels were 0..1 values cast to bytes, so every pixel came out black.
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(48)]
    public void Tray_icon_pixels_are_not_black(int size)
    {
        var pixels = TrayIcon.RenderArgb(size);
        var opaque = pixels.Where(p => p >> 24 == 0xFF).ToArray();
        Assert.NotEmpty(opaque);
        // The cream background of the mark (#F7F2E4) is the most common opaque colour.
        Assert.Contains(0xFFF7F2E4u, opaque);
        Assert.Contains(opaque, p => (p & 0xFFFFFF) == 0x2A2118); // the dark "M" stroke
        Assert.True(opaque.Count(p => (p & 0xFFFFFF) == 0) < opaque.Length / 10);

        var bytes = TrayIcon.RenderArgbBytes(size);
        Assert.Contains(bytes.Chunk(4), argb => argb[0] == 0xFF && argb[1] == 0xF7 && argb[2] == 0xF2 && argb[3] == 0xE4);
    }

    [Fact]
    public void Template_icon_stays_black_on_clear()
    {
        var pixels = TrayIcon.RenderArgb(32, template: true);
        Assert.All(pixels, p => Assert.Equal(0u, p & 0xFFFFFF));
        Assert.Contains(pixels, p => p >> 24 == 0xFF);
    }

    [Theory]
    [InlineData(16, 0.95)]
    [InlineData(32, 0.95)]
    [InlineData(48, 0.8)]
    [InlineData(64, 0.8)]
    [InlineData(128, 0.65)]
    [InlineData(256, 0.65)]
    public void Tray_icon_uses_optical_stroke_weights_across_size_tiers(int size, double expectedHalfWidth)
    {
        Assert.Equal(expectedHalfWidth, TrayIcon.OpticalStrokeHalfWidth(size));
    }

    // Under NOTIFYICON_VERSION_4 the shell sends the mouse message and the semantic one, which fired twice.
    [Theory]
    [InlineData(WindowsNotifyIconTray.WmContextMenu, true, 2)]
    [InlineData(WindowsNotifyIconTray.WmRButtonUp, true, 0)]
    [InlineData(WindowsNotifyIconTray.NinSelect, true, 1)]
    [InlineData(WindowsNotifyIconTray.NinKeySelect, true, 1)]
    [InlineData(WindowsNotifyIconTray.WmLButtonUp, true, 0)]
    [InlineData(WindowsNotifyIconTray.WmRButtonUp, false, 2)]
    [InlineData(WindowsNotifyIconTray.WmLButtonUp, false, 1)]
    [InlineData(WindowsNotifyIconTray.WmContextMenu, false, 0)]
    [InlineData(WindowsNotifyIconTray.NinSelect, false, 0)]
    [InlineData(0x0200u, true, 0)] // WM_MOUSEMOVE
    public void Windows_click_dispatch_fires_once_per_gesture(uint evt, bool version4, int expected) =>
        Assert.Equal((WindowsNotifyIconTray.ClickAction)expected, WindowsNotifyIconTray.DecideClick(evt, version4));

    [Fact]
    public void Windows_click_gestures_under_version_4_give_one_action_each()
    {
        // Right click: WM_RBUTTONUP then WM_CONTEXTMENU. Left click: WM_LBUTTONUP then NIN_SELECT.
        uint[] right = [WindowsNotifyIconTray.WmRButtonUp, WindowsNotifyIconTray.WmContextMenu];
        uint[] left = [WindowsNotifyIconTray.WmLButtonUp, WindowsNotifyIconTray.NinSelect];
        Assert.Single(right, e => WindowsNotifyIconTray.DecideClick(e, true) != WindowsNotifyIconTray.ClickAction.None);
        Assert.Single(left, e => WindowsNotifyIconTray.DecideClick(e, true) != WindowsNotifyIconTray.ClickAction.None);
    }

    // With no uid the first line had a trailing space, and a DATA challenge failed the handshake.
    [Fact]
    public void Sasl_external_auth_line_has_no_trailing_space_without_uid()
    {
        Assert.Equal("AUTH EXTERNAL\r\n", DBusConnection.AuthLine(null));
        Assert.Equal("AUTH EXTERNAL\r\n", DBusConnection.AuthLine(""));
        Assert.Equal("AUTH EXTERNAL 31303030\r\n", DBusConnection.AuthLine("1000"));

        Assert.Equal("DATA\r\n", DBusConnection.ReplyFor("DATA"));
        Assert.Equal("DATA\r\n", DBusConnection.ReplyFor("DATA 00"));
        Assert.Null(DBusConnection.ReplyFor("OK 0123456789abcdef"));
        Assert.Null(DBusConnection.ReplyFor("OK"));
        Assert.Throws<DBusException>(() => DBusConnection.ReplyFor("REJECTED EXTERNAL"));
        Assert.Throws<DBusException>(() => DBusConnection.ReplyFor("ERROR"));
        Assert.Throws<DBusException>(() => DBusConnection.ReplyFor("OKAY"));
    }

    [Fact]
    public void Sasl_external_without_uid_answers_the_data_challenge_then_begins()
    {
        using var stream = new ScriptedStream("DATA\r\nOK 0123456789abcdef0123456789abcdef\r\n");
        var connection = DBusConnection.Open(stream, null, TimeSpan.FromSeconds(5));
        connection.Close();
        Assert.Equal("\0AUTH EXTERNAL\r\nDATA\r\nBEGIN\r\n", stream.Written);
    }

    [Fact]
    public void Sasl_external_rejection_throws()
    {
        using var stream = new ScriptedStream("REJECTED EXTERNAL\r\n");
        Assert.Throws<DBusException>(() => DBusConnection.Open(stream, "1000", TimeSpan.FromSeconds(5)));
    }

    // An empty interface name in Properties.Get/GetAll means "any interface".
    [Fact]
    public void Properties_get_and_get_all_accept_an_empty_interface()
    {
        var item = new StatusNotifierItemObject("/StatusNotifierItem", "Minnex Node", "/MenuBar");

        var get = Call(item, "Get", "ss", w => { w.WriteString(""); w.WriteString("Id"); });
        Assert.Null(get.ErrorName);
        Assert.Equal("minnex-node", new DBusReader(get.Body).ReadVariant().Value);

        var all = Call(item, "GetAll", "s", w => w.WriteString(""));
        Assert.Null(all.ErrorName);
        var props = (DBusDict)new DBusReader(all.Body).ReadValue("a{sv}");
        Assert.Equal("minnex-node", props.GetVariant("Id")!.Value);

        var other = Call(item, "Get", "ss", w => { w.WriteString("org.example.Other"); w.WriteString("Id"); });
        Assert.Equal("org.freedesktop.DBus.Error.UnknownProperty", other.ErrorName);
        var otherAll = Call(item, "GetAll", "s", w => w.WriteString("org.example.Other"));
        Assert.Empty((DBusDict)new DBusReader(otherAll.Body).ReadValue("a{sv}"));
    }

    // WindowId is INT32 in the StatusNotifierItem specification, and IconThemePath was not introspected.
    [Fact]
    public void Status_notifier_window_id_is_int32_and_icon_theme_path_is_introspected()
    {
        var item = new StatusNotifierItemObject("/StatusNotifierItem", "Minnex Node", "/MenuBar");

        var windowId = new DBusReader(Call(item, "Get", "ss", w => { w.WriteString(StatusNotifierItemObject.ItemInterface); w.WriteString("WindowId"); }).Body).ReadVariant();
        Assert.Equal("i", windowId.Signature);
        Assert.Equal(0, windowId.Value);

        var introspect = item.Handle(DBusMessage.Call("org.test", "/StatusNotifierItem", DBusExportedObject.IntrospectableInterface, "Introspect"));
        var xml = new DBusReader(introspect.Body).ReadString();
        Assert.Contains("<property name=\"WindowId\" type=\"i\" access=\"read\"/>", xml);
        Assert.Contains("<property name=\"IconThemePath\" type=\"s\" access=\"read\"/>", xml);

        // Every property that GetAll returns is in the introspection data, with the same type.
        var props = (DBusDict)new DBusReader(Call(item, "GetAll", "s", w => w.WriteString(StatusNotifierItemObject.ItemInterface)).Body).ReadValue("a{sv}");
        foreach (var (key, _) in props)
        {
            var variant = props.GetVariant((string)key)!;
            Assert.Contains($"<property name=\"{key}\" type=\"{variant.Signature}\" access=\"read\"/>", xml);
        }
    }

    // Many sessions do not export DBUS_SESSION_BUS_ADDRESS; the systemd user bus is at $XDG_RUNTIME_DIR/bus.
    [Fact]
    public void Session_bus_address_falls_back_to_the_runtime_dir()
    {
        Assert.Equal("unix:path=/run/user/1000/bus", LinuxStatusNotifierTray.ResolveBusAddress(null, null, "/run/user/1000"));
        Assert.Equal("unix:path=/run/user/1000/bus", LinuxStatusNotifierTray.ResolveBusAddress(null, "", "/run/user/1000/"));
        Assert.Equal("unix:path=/run/user/1000/bus", LinuxStatusNotifierTray.ResolveBusAddress(null, "  ", "/run/user/1000"));
        Assert.Equal("unix:abstract=x", LinuxStatusNotifierTray.ResolveBusAddress(null, "unix:abstract=x", "/run/user/1000"));
        Assert.Equal("unix:path=/c", LinuxStatusNotifierTray.ResolveBusAddress("unix:path=/c", "unix:abstract=x", "/run/user/1000"));
        Assert.Null(LinuxStatusNotifierTray.ResolveBusAddress(null, null, null));
        Assert.Null(LinuxStatusNotifierTray.ResolveBusAddress(null, "", ""));

        var odd = LinuxStatusNotifierTray.ResolveBusAddress(null, null, "/tmp/a b%c")!;
        Assert.Equal("/tmp/a b%c/bus", DBusAddress.TryParse(odd)!.Path);
    }

    // A refresh holds the tray lock while the main thread builds the menu. A click on the main thread must not
    // need that lock, or the two wait for each other.
    [Fact]
    public async Task Mac_menu_click_during_a_refresh_does_not_wait_for_the_tray_lock()
    {
        var bridge = new MainThreadBridge();
        var host = new RecordingHost();
        using var tray = new MacOsStatusItemTray(true, new MacOsTrayEnvironment(true, null, null), bridge);
        Assert.True(tray.Start(host).Active);
        var pairTag = bridge.LastSpec!.First(s => s.Title == "Pair").Tag;

        // While SetMenu runs inside RefreshMenu (tray lock held), the "main thread" delivers a click and waits for it.
        bridge.ClickDuringSetMenu = pairTag;
        var refresh = Task.Run(() => tray.RefreshMenu(Menu("Running")));
        await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(bridge.ClickReturnedInTime, "The click waited for the tray lock (AB-BA deadlock).");
        await host.Seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["pair"], host.Activated);

        // After Stop, a late click does nothing.
        tray.Stop();
        bridge.Click(pairTag);
        Assert.Single(host.Activated);
    }

    static DBusResult Call(DBusExportedObject obj, string member, string signature, Action<DBusWriter> body) =>
        obj.Handle(DBusMessage.Call("org.test", obj.Path, DBusExportedObject.PropertiesInterface, member, signature, body));

    static TrayMenuSnapshot Menu(string status) => new(status, "idle", [new TrayMenuItem("pair", "Pair", "action")]);

    sealed class RecordingHost : IMacOsTrayHost
    {
        public readonly List<string> Activated = [];
        public readonly TaskCompletionSource<bool> Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TrayMenuSnapshot BuildMenu() => Menu("Idle");
        public Task ActivateAsync(string actionId)
        {
            lock (Activated) Activated.Add(actionId);
            Seen.TrySetResult(true);
            return Task.CompletedTask;
        }
        public event Action<TrayMenuSnapshot>? MenuChanged { add { } remove { } }
    }

    /// <summary>Acts like the real bridge: SetMenu waits for a "main thread" that may be busy with a click.</summary>
    sealed class MainThreadBridge : IMacOsBridge
    {
        Action<int>? _click;
        public IReadOnlyList<MacMenuSpec>? LastSpec;
        public int? ClickDuringSetMenu;
        public bool ClickReturnedInTime;

        public bool HasWindowServer() => true;
        public bool EnsureMainLoopPumping(TimeSpan timeout) => true;
        public object? CreateStatusItem(byte[] iconPng, Action<int> onMenuClick) { _click = onMenuClick; return new object(); }
        public void SetMenu(object statusItem, IReadOnlyList<MacMenuSpec> menu)
        {
            if (ClickDuringSetMenu is { } tag)
            {
                ClickDuringSetMenu = null;
                var main = Task.Run(() => _click!(tag));
                ClickReturnedInTime = main.Wait(TimeSpan.FromSeconds(3));
            }

            LastSpec = menu;
        }
        public void RemoveStatusItem(object statusItem) { }
        public void Click(int tag) => _click!(tag);
    }

    /// <summary>A stream that returns fixed server bytes, then end of stream, and records what the client writes.</summary>
    sealed class ScriptedStream(string server) : Stream
    {
        readonly byte[] _server = Encoding.ASCII.GetBytes(server);
        readonly MemoryStream _written = new();
        int _position;

        public string Written { get { lock (_written) return Encoding.ASCII.GetString(_written.ToArray()); } }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_server)
            {
                var n = Math.Min(count, _server.Length - _position);
                Array.Copy(_server, _position, buffer, offset, n);
                _position += n;
                return n;
            }
        }
        public override void Write(byte[] buffer, int offset, int count) { lock (_written) _written.Write(buffer, offset, count); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
