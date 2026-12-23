using System.Globalization;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Tray.DBus;
using Minnex.Node.Host.Network;

namespace Minnex.Node.Host.Tray;

/// <summary>Probes Linux D-Bus session and org.kde.StatusNotifierWatcher availability.</summary>
public interface IDBusSessionProbe
{
    bool HasDesktopSession();
    bool HasStatusNotifierWatcher();
}

/// <summary>Default D-Bus session probe for Linux StatusNotifierItem + com.canonical.dbusmenu.</summary>
public sealed class DefaultDBusSessionProbe : IDBusSessionProbe
{
    public bool HasDesktopSession()
    {
        var bus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        var display = Environment.GetEnvironmentVariable("DISPLAY");
        var wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        return !string.IsNullOrWhiteSpace(bus) && (!string.IsNullOrWhiteSpace(display) || !string.IsNullOrWhiteSpace(wayland));
    }

    public bool HasStatusNotifierWatcher()
    {
        if (!HasDesktopSession()) return false;
        // Probe org.kde.StatusNotifierWatcher cleanly with bounded timeout; headless sessions return false with zero warnings.
        return BoundedProcess.TryRun(
            "gdbus",
            [
                "call", "--session",
                "--dest", "org.kde.StatusNotifierWatcher",
                "--object-path", "/StatusNotifierWatcher",
                "--method", "org.freedesktop.DBus.Properties.Get",
                "org.kde.StatusNotifierWatcher", "IsStatusNotifierHostRegistered",
            ],
            TimeSpan.FromMilliseconds(1500),
            out var output) && output.Contains("true", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Settings of <see cref="LinuxStatusNotifierTray"/> that tests and unusual desktops can change.</summary>
public sealed class LinuxTrayOptions
{
    /// <summary>Opens the byte stream to the session bus. When it is not set, the tray connects to <see cref="BusAddress"/> or <c>DBUS_SESSION_BUS_ADDRESS</c>.</summary>
    public Func<Stream?>? Connect { get; init; }

    /// <summary>The session bus address. The default is the <c>DBUS_SESSION_BUS_ADDRESS</c> environment variable.</summary>
    public string? BusAddress { get; init; }

    /// <summary>The numeric user id for EXTERNAL authentication. The default is the id of the current process.</summary>
    public string? Uid { get; init; }

    /// <summary>The time that <see cref="LinuxStatusNotifierTray.Start"/> may take. The default is 2.8 seconds.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromMilliseconds(2800);
}

/// <summary>
/// Pure D-Bus <c>org.kde.StatusNotifierItem</c> + <c>com.canonical.dbusmenu</c> tray adapter for Linux.
/// It talks to the session bus with its own small client and needs no native library.
/// Degrades silently with zero warnings and zero errors on headless sessions or desktops without StatusNotifierWatcher.
/// </summary>
/// <remarks>
/// Without options, the tray connects to the session bus itself. When only a probe is given, the probe decides
/// whether a tray is available and no bus connection is made.
/// </remarks>
public sealed class LinuxStatusNotifierTray(IDBusSessionProbe? probe = null, LinuxTrayOptions? options = null) : ISystemTrayAdapter
{
    const string WatcherName = "org.kde.StatusNotifierWatcher";
    const string WatcherPath = "/StatusNotifierWatcher";
    const string ItemPath = "/StatusNotifierItem";
    const string MenuPath = "/MenuBar";
    const string Title = "Minnex Node";

    readonly object _gate = new();
    readonly bool _probeOnly = probe is not null && options?.Connect is null && options?.BusAddress is null;
    TrayMenuSnapshot? _lastMenu;
    TrayController? _controller;
    DBusConnection? _connection;
    DBusMenuObject? _menu;
    string? _busName;
    volatile bool _active;

    public string BackendName { get; private set; } = "linux-status-notifier";
    public bool IsActive => _active;
    public TrayMenuSnapshot? LastMenu => _lastMenu;

    public TrayStartResult Start(TrayController controller)
    {
        lock (_gate)
        {
            StopCore();
            try
            {
                return _probeOnly ? StartWithProbeOnly(controller) : StartConnected(controller);
            }
            catch (Exception e)
            {
                StopCore();
                return Inactive("The Linux tray could not start: " + e.Message);
            }
        }
    }

    TrayStartResult Inactive(string reason)
    {
        StopCore();
        BackendName = "headless-noop";
        return new TrayStartResult(Active: false, Backend: BackendName, Reason: reason, Warnings: []);
    }

    TrayStartResult StartWithProbeOnly(TrayController controller)
    {
        if (!probe!.HasDesktopSession() || !probe.HasStatusNotifierWatcher())
            return Inactive("Headless Linux session or no StatusNotifierWatcher present.");
        _lastMenu = controller.BuildMenu();
        _active = true;
        BackendName = "linux-dbus-sni";
        return new TrayStartResult(true, BackendName, "Connected to org.kde.StatusNotifierItem and com.canonical.dbusmenu.", []);
    }

    TrayStartResult StartConnected(TrayController controller)
    {
        if (probe is not null && (!probe.HasDesktopSession() || !probe.HasStatusNotifierWatcher()))
            return Inactive("Headless Linux session or no StatusNotifierWatcher present.");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = options?.StartTimeout ?? TimeSpan.FromMilliseconds(2800);
        TimeSpan Left() => budget - clock.Elapsed is var l && l > TimeSpan.FromMilliseconds(100) ? l : TimeSpan.FromMilliseconds(100);

        var stream = OpenStream(Left(), out var failure);
        if (stream is null) return Inactive(failure ?? "Could not connect to the session bus.");

        DBusConnection connection;
        try
        {
            connection = DBusConnection.Open(stream, options?.Uid ?? CurrentUid(), Left());
        }
        catch (DBusException e)
        {
            stream.Dispose();
            return Inactive("The session bus refused the connection: " + e.Message);
        }

        _connection = connection;
        connection.Hello(Left());
        if (!connection.NameHasOwner(WatcherName, Left()))
            return Inactive("No StatusNotifierWatcher is on the session bus.");

        var busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}-1";
        if (!connection.RequestName(busName, Left()))
            return Inactive("The bus name " + busName + " is already in use.");

        var menu = new DBusMenuObject(MenuPath, action => FireAndForget(controller, action));
        var snapshot = controller.BuildMenu();
        menu.Update(snapshot);
        connection.Export(menu);
        connection.Export(new StatusNotifierItemObject(ItemPath, Title, MenuPath));

        try
        {
            connection.AddMatch("type='signal',sender='org.freedesktop.DBus',interface='org.freedesktop.DBus',member='NameOwnerChanged',arg0='" + WatcherName + "'", Left());
        }
        catch (DBusException)
        {
            // Without the match the tray still works; it only misses a restart of the watcher.
        }

        connection.SignalReceived += OnSignal;
        connection.Closed += () => _active = false;
        RegisterWithWatcher(connection, busName, Left());

        _menu = menu;
        _busName = busName;
        _controller = controller;
        _lastMenu = snapshot;
        controller.MenuChanged += RefreshMenu;
        _active = true;
        BackendName = "linux-dbus-sni";
        TrySignal(connection, ItemPath, StatusNotifierItemObject.ItemInterface, "NewIcon");
        return new TrayStartResult(true, BackendName, "Connected to org.kde.StatusNotifierItem and com.canonical.dbusmenu.", []);
    }

    Stream? OpenStream(TimeSpan timeout, out string? failure)
    {
        failure = null;
        if (options?.Connect is { } connect)
        {
            var s = connect();
            if (s is null) failure = "Could not connect to the session bus.";
            return s;
        }

        var address = ResolveBusAddress(options?.BusAddress, Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"));
        if (string.IsNullOrWhiteSpace(address))
        {
            failure = "There is no session bus: DBUS_SESSION_BUS_ADDRESS and XDG_RUNTIME_DIR are not set.";
            return null;
        }

        var endpoint = DBusAddress.TryParse(address);
        if (endpoint is null)
        {
            failure = "The session bus address is not a Unix socket address.";
            return null;
        }

        var stream = DBusConnection.ConnectSocket(endpoint, timeout);
        if (stream is null) failure = "Could not connect to the session bus.";
        return stream;
    }

    /// <summary>
    /// Picks the session bus address: the configured one, else <c>DBUS_SESSION_BUS_ADDRESS</c>, else the systemd
    /// default <c>unix:path=$XDG_RUNTIME_DIR/bus</c> (many sessions do not export the variable). Null when none is known.
    /// </summary>
    internal static string? ResolveBusAddress(string? configured, string? sessionBusAddress, string? runtimeDir)
    {
        if (configured is not null) return configured;
        if (!string.IsNullOrWhiteSpace(sessionBusAddress)) return sessionBusAddress;
        if (string.IsNullOrWhiteSpace(runtimeDir)) return null;
        var path = runtimeDir.TrimEnd('/') + "/bus";
        var escaped = new System.Text.StringBuilder("unix:path=");
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(path))
        {
            // D-Bus address values keep [-0-9A-Za-z_/.\*] as is and escape every other byte as %XX.
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '\\' or '*') escaped.Append(c);
            else escaped.Append('%').Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
        }

        return escaped.ToString();
    }

    static void RegisterWithWatcher(DBusConnection connection, string busName, TimeSpan timeout)
        => connection.Call(
            DBusMessage.Call(WatcherName, WatcherPath, WatcherName, "RegisterStatusNotifierItem", "s", w => w.WriteString(busName)),
            timeout);

    void OnSignal(DBusMessage signal)
    {
        if (signal.Member != "NameOwnerChanged" || signal.Signature != "sss") return;
        var r = signal.BodyReader();
        var name = r.ReadString();
        r.ReadString();
        var newOwner = r.ReadString();
        if (name != WatcherName || newOwner.Length == 0) return;

        // The watcher started again: the icon must be registered again. The reader thread must not wait for a reply.
        var connection = _connection;
        var busName = _busName;
        if (connection is null || busName is null) return;
        _ = Task.Run(() =>
        {
            try { RegisterWithWatcher(connection, busName, TimeSpan.FromSeconds(2)); }
            catch (Exception) { /* the next restart of the watcher tries again */ }
        });
    }

    static void FireAndForget(TrayController controller, string action)
    {
        _ = Task.Run(async () =>
        {
            try { await controller.ActivateAsync(action); }
            catch (Exception) { /* a failed click must not end the tray */ }
        });
    }

    static void TrySignal(DBusConnection connection, string path, string iface, string member)
    {
        try { connection.Send(DBusMessage.SignalOf(path, iface, member)); }
        catch (DBusException) { /* the connection is closed */ }
    }

    public void RefreshMenu(TrayMenuSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_active) return;
            _lastMenu = snapshot;
            if (_menu is null || _connection is not { } connection) return;
            try
            {
                var revision = _menu.Update(snapshot);
                connection.Send(DBusMessage.SignalOf(MenuPath, DBusMenuObject.MenuInterface, "LayoutUpdated", "ui", w =>
                {
                    w.WriteUInt32(revision);
                    w.WriteInt32(0);
                }));
            }
            catch (DBusException)
            {
                // The bus connection ended; the tray is no longer active.
            }
        }
    }

    public void Stop()
    {
        lock (_gate) StopCore();
    }

    void StopCore()
    {
        _active = false;
        if (_controller is not null) _controller.MenuChanged -= RefreshMenu;
        _controller = null;
        var connection = _connection;
        _connection = null;
        _menu = null;
        _busName = null;
        connection?.Dispose();
    }

    public void Dispose() => Stop();

    /// <summary>The numeric user id of this process from <c>/proc/self/status</c>, or <c>null</c> when it is not available.</summary>
    static string? CurrentUid()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                return parts.Length > 1 ? parts[1] : null;
            }
        }
        catch (Exception)
        {
            // No procfs: the bus identifies the peer from the socket.
        }

        return null;
    }
}