using System.Runtime.Versioning;
using Minnex.Node.Host.Tray.MacOs;

namespace Minnex.Node.Host.Tray;

/// <summary>What the macOS tray needs from the Node: the menu, the actions and the change signal.</summary>
internal interface IMacOsTrayHost
{
    TrayMenuSnapshot BuildMenu();
    Task ActivateAsync(string actionId);
    event Action<TrayMenuSnapshot>? MenuChanged;
}

sealed class ControllerTrayHost(TrayController controller) : IMacOsTrayHost
{
    public TrayMenuSnapshot BuildMenu() => controller.BuildMenu();
    public Task ActivateAsync(string actionId) => controller.ActivateAsync(actionId);
    public event Action<TrayMenuSnapshot>? MenuChanged
    {
        add => controller.MenuChanged += value;
        remove => controller.MenuChanged -= value;
    }
}

/// <summary>
/// macOS native <c>NSStatusItem</c> tray adapter (Electron-free). It calls AppKit through the Objective-C runtime,
/// so no native code ships with the Node. AppKit runs on the main thread, so the host must run
/// <see cref="MacOsMainLoop.Run"/> there. Without a window session or a running main loop the adapter stays
/// inactive without a warning.
/// </summary>
public sealed class MacOsStatusItemTray : ISystemTrayAdapter
{
    public const string ActiveBackend = "macos-nsstatusitem";
    public const string InactiveBackend = "macos-headless-noop";

    /// <summary>The longest time that Start waits for the main loop.</summary>
    internal static readonly TimeSpan MainLoopTimeout = TimeSpan.FromSeconds(2);

    readonly object _gate = new();
    readonly bool _allowNativeStatusItem;
    readonly MacOsTrayEnvironment _environment;
    IMacOsBridge? _bridge;
    IMacOsTrayHost? _host;
    object? _statusItem;
    TrayMenuSnapshot? _lastMenu;
    // The click path reads this immutable snapshot without _gate. The main thread runs clicks, and a refresh or stop
    // holds _gate while it waits for the main thread, so a lock here would deadlock (AB-BA).
    ClickState? _click;
    string _backendName = InactiveBackend;
    bool _isActive;

    public MacOsStatusItemTray(bool allowNativeStatusItem = false)
        : this(allowNativeStatusItem, MacOsTrayEnvironment.FromProcess(), null)
    {
    }

    internal MacOsStatusItemTray(bool allowNativeStatusItem, MacOsTrayEnvironment environment, IMacOsBridge? bridge)
    {
        _allowNativeStatusItem = allowNativeStatusItem;
        _environment = environment;
        _bridge = bridge;
    }

    public string BackendName { get { lock (_gate) return _backendName; } }
    public bool IsActive { get { lock (_gate) return _isActive; } }
    public TrayMenuSnapshot? LastMenu { get { lock (_gate) return _lastMenu; } }

    public TrayStartResult Start(TrayController controller) => Start(new ControllerTrayHost(controller));

    internal TrayStartResult Start(IMacOsTrayHost host)
    {
        lock (_gate)
        {
            if (_isActive) return new TrayStartResult(true, _backendName, "NSStatusItem ready.", []);
            try
            {
                return StartLocked(host);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                CleanUpLocked();
                return Inactive($"The menu-bar item could not start: {e.Message}");
            }
        }
    }

    TrayStartResult StartLocked(IMacOsTrayHost host)
    {
        var availability = MacOsAvailability.Decide(_allowNativeStatusItem, _environment);
        if (!availability.CanTry) return Inactive(availability.Reason);

        var bridge = _bridge ??= CreateNativeBridge();
        if (bridge is null) return Inactive("The macOS bridge is not available.");
        if (!bridge.HasWindowServer()) return Inactive("No graphical session for a menu bar.");
        if (!bridge.EnsureMainLoopPumping(MainLoopTimeout)) return Inactive("The main run loop is not running.");

        var item = bridge.CreateStatusItem(TrayIcon.RenderPng(MacObjcNames.IconPixelSize, template: true), OnMenuClick);
        if (item is null) return Inactive("The application object could not be made.");

        _statusItem = item;
        _host = host;
        var snapshot = host.BuildMenu();
        ApplyMenuLocked(snapshot);
        host.MenuChanged += OnMenuChanged;
        _isActive = true;
        _backendName = ActiveBackend;
        return new TrayStartResult(true, ActiveBackend, "NSStatusItem ready.", []);
    }

    static IMacOsBridge? CreateNativeBridge() => OperatingSystem.IsMacOS() ? CreateMacBridge() : null;

    [SupportedOSPlatform("macos")]
    static IMacOsBridge CreateMacBridge() => new MacOsNativeBridge();

    TrayStartResult Inactive(string reason)
    {
        _isActive = false;
        _backendName = InactiveBackend;
        return new TrayStartResult(false, InactiveBackend, reason, []);
    }

    void ApplyMenuLocked(TrayMenuSnapshot snapshot)
    {
        _lastMenu = snapshot;
        var tags = new MacTagTable();
        var spec = MacMenuSpecBuilder.Build(snapshot, tags);
        _bridge!.SetMenu(_statusItem!, spec);
        Volatile.Write(ref _click, _host is null ? null : new ClickState(_host, tags));
    }

    sealed record ClickState(IMacOsTrayHost Host, MacTagTable Tags);

    void OnMenuChanged(TrayMenuSnapshot snapshot) => RefreshMenu(snapshot);

    void OnMenuClick(int tag)
    {
        // No _gate here: see _click.
        var click = Volatile.Read(ref _click);
        if (click is null || !click.Tags.TryResolve(tag, out var actionId)) return;
        _ = ActivateQuietlyAsync(click.Host, actionId);
    }

    static async Task ActivateQuietlyAsync(IMacOsTrayHost host, string actionId)
    {
        try { await host.ActivateAsync(actionId).ConfigureAwait(false); }
        catch (Exception)
        {
            // A failed action must not break the menu. The Node reports the failure through its own status.
        }
    }

    public void RefreshMenu(TrayMenuSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_isActive || _statusItem is null) return;
            try { ApplyMenuLocked(snapshot); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _lastMenu = snapshot;
                _ = e;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_host is not null) _host.MenuChanged -= OnMenuChanged;
            CleanUpLocked();
            _isActive = false;
            _backendName = InactiveBackend;
        }
    }

    void CleanUpLocked()
    {
        var item = _statusItem;
        var bridge = _bridge;
        _statusItem = null;
        _host = null;
        Volatile.Write(ref _click, null);
        if (item is null || bridge is null) return;
        try { bridge.RemoveStatusItem(item); }
        catch (Exception)
        {
            // The icon goes away with the process at the latest.
        }
    }

    public void Dispose() => Stop();
}