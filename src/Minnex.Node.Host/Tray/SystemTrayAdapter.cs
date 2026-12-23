using System.Runtime.InteropServices;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;

namespace Minnex.Node.Host.Tray;

/// <summary>One item in the Minnex Node system tray menu.</summary>
public sealed record TrayMenuItem(
    string Id,
    string Label,
    string Kind,
    bool Enabled = true,
    bool? Checked = null,
    IReadOnlyList<TrayMenuItem>? Children = null);

/// <summary>Live snapshot of the tray menu synchronized with the HTTP API state.</summary>
public sealed record TrayMenuSnapshot(
    string StatusLine,
    string State,
    IReadOnlyList<TrayMenuItem> Items);

/// <summary>Result of invoking a tray menu item.</summary>
public sealed record TrayActionResult(
    string Action,
    bool Applied,
    string Message,
    object? Payload = null);

/// <summary>Startup outcome of a platform system tray adapter.</summary>
public sealed record TrayStartResult(
    bool Active,
    string Backend,
    string? Reason,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Shared controller for the 6 system tray menu items, wired directly to the same services as the HTTP API:
/// Pair with another computer, Open Node status, Pause AI jobs (1 hour / Until resumed / Resume),
/// Allow paired computers to run AI jobs on this computer, Start Minnex Node automatically when I sign in,
/// and Quit Minnex Node.
/// </summary>
public sealed class TrayController(
    ComputePoolManager pool,
    NetworkGatewayService gateway,
    AutostartManager autostart,
    Func<CancellationToken, Task<string?>>? dashboardUrl = null,
    Func<string, bool>? launchBrowser = null,
    Action? requestQuit = null)
{
    /// <summary>Raised after a menu action ran, with the new menu, so that the adapter can redraw it.</summary>
    public event Action<TrayMenuSnapshot>? MenuChanged;

    public const string ActionPair = "pair";
    public const string ActionOpenStatus = "open-status";
    public const string ActionPauseOneHour = "pause-1h";
    public const string ActionPauseIndefinite = "pause-indefinite";
    public const string ActionResume = "resume";
    public const string ActionToggleRemoteCompute = "toggle-remote-compute";
    public const string ActionToggleAutostart = "toggle-autostart";
    public const string ActionQuit = "quit";

    public TrayMenuSnapshot BuildMenu()
    {
        var poolStatus = pool.GetPoolStatus();
        var pause = poolStatus.Pause;
        var autostartStatus = autostart.GetStatus();
        var state = pause.Paused ? "paused"
            : poolStatus.RemainingQueueItems > 0 ? "running"
            : "idle";
        var statusLine = pause.Paused
            ? (pause.Mode == "timed" && pause.RemainingSeconds is { } rem
                ? $"Minnex Node: Paused ({Math.Ceiling(rem / 60.0)} min left)"
                : "Minnex Node: Paused until resumed")
            : poolStatus.RemainingQueueItems > 0
                ? $"Minnex Node: Running ({poolStatus.CombinedItemsPerSecond:F1} items/s, {poolStatus.RemainingQueueItems} queued)"
                : "Minnex Node: Ready";

        var items = new TrayMenuItem[]
        {
            new(ActionPair, "Pair with another computer\u2026", "action"),
            new(ActionOpenStatus, "Open Node status\u2026", "action"),
            new("pause", "Pause AI jobs", "submenu", Enabled: true, Checked: pause.Paused, Children:
            [
                new(ActionPauseOneHour, "1 hour", "radio", Enabled: true, Checked: pause.Paused && pause.Mode == "timed"),
                new(ActionPauseIndefinite, "Until resumed", "radio", Enabled: true, Checked: pause.Paused && pause.Mode == "indefinite"),
                new(ActionResume, "Resume", "action", Enabled: pause.Paused),
            ]),
            new(ActionToggleRemoteCompute, "Allow paired computers to run AI jobs here", "toggle",
                Enabled: true, Checked: pool.AllowRemoteCompute),
            new(ActionToggleAutostart, "Start Minnex Node automatically when you sign in", "toggle",
                Enabled: autostartStatus.Supported, Checked: autostartStatus.Enabled),
            new(ActionQuit, "Quit Minnex Node", "action", Enabled: requestQuit is not null),
        };

        return new TrayMenuSnapshot(statusLine, state, items);
    }

    /// <summary>
    /// Runs the action of a click on a menu item. "Open Node status" opens the browser dashboard.
    /// Then it raises <see cref="MenuChanged"/>. A failed action returns a result with <c>Applied</c> false and never throws.
    /// </summary>
    public async Task<TrayActionResult> ActivateAsync(string action, CancellationToken ct = default)
    {
        TrayActionResult result;
        try
        {
            result = action == ActionOpenStatus ? await OpenDashboardAsync(ct) : await InvokeAsync(action, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            result = new TrayActionResult(action, false, e.Message);
        }

        MenuChanged?.Invoke(BuildMenu());
        return result;
    }

    async Task<TrayActionResult> OpenDashboardAsync(CancellationToken ct)
    {
        if (dashboardUrl is null)
            return await InvokeAsync(ActionOpenStatus, ct);

        var url = await dashboardUrl(ct);
        if (string.IsNullOrEmpty(url))
            return new TrayActionResult(ActionOpenStatus, false, "The dashboard is not available.");
        var opened = (launchBrowser ?? Dashboard.BrowserLauncher.TryOpen)(url);
        return new TrayActionResult(ActionOpenStatus, opened, opened ? "Dashboard opened." : "Could not open the browser.");
    }

    public async Task<TrayActionResult> InvokeAsync(string action, CancellationToken ct = default)
    {
        switch (action)
        {
            case ActionPair:
            {
                var session = await gateway.OpenPairingWindowAsync(ct: ct);
                return new TrayActionResult(action, true, "Pairing window opened.", session);
            }
            case ActionOpenStatus:
            {
                var status = pool.GetPoolStatus();
                var url = gateway.GatewayUrl is not null ? $"{gateway.GatewayUrl}/" : "/v1/status";
                return new TrayActionResult(action, true, "Node status ready.", new { url, status });
            }
            case ActionPauseOneHour:
            {
                var paused = pool.Pause.PauseFor(TimeSpan.FromHours(1));
                return new TrayActionResult(action, true, "Paused AI jobs for 1 hour.", paused);
            }
            case ActionPauseIndefinite:
            {
                var paused = pool.Pause.PauseIndefinitely();
                return new TrayActionResult(action, true, "Paused AI jobs until resumed.", paused);
            }
            case ActionResume:
            {
                var resumed = pool.Pause.Resume();
                return new TrayActionResult(action, true, "Resumed AI jobs.", resumed);
            }
            case ActionToggleRemoteCompute:
            {
                var next = await pool.SetRemoteComputeAsync(!pool.AllowRemoteCompute, ct);
                return new TrayActionResult(action, true,
                    next ? "Paired computers can now run AI jobs here." : "Remote AI jobs disabled.",
                    new { remoteCompute = next });
            }
            case ActionToggleAutostart:
            {
                var current = autostart.GetStatus();
                var next = autostart.SetEnabled(!current.Enabled);
                return new TrayActionResult(action, true,
                    next.Enabled ? "Minnex Node will start automatically when you sign in." : "Autostart disabled.",
                    next);
            }
            case ActionQuit:
            {
                if (requestQuit is null)
                    return new TrayActionResult(action, false, "Quit is not available.");
                requestQuit();
                return new TrayActionResult(action, true, "Stopping Minnex Node.");
            }
            default:
                throw NodeFailure.Invalid($"Unknown tray action '{action}'.", "action");
        }
    }
}

/// <summary>Electron-free platform system tray adapter contract.</summary>
public interface ISystemTrayAdapter : IDisposable
{
    string BackendName { get; }
    bool IsActive { get; }
    /// <summary>Shows the icon. Menu clicks go to <see cref="TrayController.ActivateAsync"/>. After <see cref="Stop"/>, Start can run again.</summary>
    TrayStartResult Start(TrayController controller);
    void RefreshMenu(TrayMenuSnapshot snapshot);
    /// <summary>Removes the icon and ends the tray threads. It is safe to call more than once.</summary>
    void Stop();
}


/// <summary>Selects the native Electron-free tray adapter for the current operating system.</summary>
public static class SystemTrayFactory
{
    public static ISystemTrayAdapter CreateDefault(bool enableDesktopTray = false)
    {
        if (Environment.GetEnvironmentVariable("MINNEX_DISABLE_TRAY") == "1") return new DisabledTray();
        if (OperatingSystem.IsWindows()) return new WindowsNotifyIconTray(true);
        if (OperatingSystem.IsMacOS()) return new MacOsStatusItemTray(true);
        return new LinuxStatusNotifierTray();
    }
}

/// <summary>The adapter for MINNEX_DISABLE_TRAY=1. It never shows an icon.</summary>
public sealed class DisabledTray : ISystemTrayAdapter
{
    public string BackendName => "disabled";
    public bool IsActive => false;
    public TrayStartResult Start(TrayController controller) => new(false, BackendName, "Turned off by MINNEX_DISABLE_TRAY.", []);
    public void RefreshMenu(TrayMenuSnapshot snapshot) { }
    public void Stop() { }
    public void Dispose() { }
}

/// <summary>
/// Starts the tray with the Node and applies the saved <c>tray.enabled</c> setting. <see cref="Apply"/> shows or removes
/// the icon while the Node keeps serving requests.
/// </summary>
public sealed class SystemTrayHostedService(
    ISystemTrayAdapter adapter,
    TrayController controller,
    NodeSettings settings,
    ILogger<SystemTrayHostedService> logger) : IHostedService
{
    readonly object _gate = new();
    Timer? _refresh;
    bool _stopped;

    public TrayStartResult? StartResult { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Apply(settings.TrayEnabled);
        return Task.CompletedTask;
    }

    /// <summary>Shows the icon when <paramref name="enabled"/> is true, and removes it when false.</summary>
    public TrayStartResult Apply(bool enabled)
    {
        lock (_gate)
        {
            if (_stopped)
                return new TrayStartResult(false, adapter.BackendName, "Minnex Node is stopping.", []);

            if (!enabled)
            {
                _refresh?.Dispose();
                _refresh = null;
                adapter.Stop();
                StartResult = new TrayStartResult(false, "settings", "Turned off in settings.", []);
                logger.LogDebug("Minnex Node system tray is turned off in settings.");
                return StartResult;
            }

            if (adapter.IsActive && StartResult is { Active: true })
                return StartResult;

            try
            {
                StartResult = adapter.Start(controller);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                StartResult = new TrayStartResult(false, adapter.BackendName, $"The tray could not start: {e.Message}", []);
                logger.LogDebug(e, "Minnex Node system tray failed to start.");
                return StartResult;
            }

            if (StartResult.Active)
            {
                logger.LogInformation("Minnex Node system tray active ({Backend}).", StartResult.Backend);
                // The pause time left and the queue size change without a click, so the menu is read again every 15 seconds.
                _refresh ??= new Timer(_ => RefreshMenu(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
            }
            else
                logger.LogDebug("Minnex Node system tray inactive ({Backend}): {Reason}", StartResult.Backend, StartResult.Reason);
            return StartResult;
        }
    }

    void RefreshMenu()
    {
        lock (_gate)
        {
            if (_stopped || !adapter.IsActive) return;
            try { adapter.RefreshMenu(controller.BuildMenu()); }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogDebug(e, "Minnex Node system tray menu refresh failed."); }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _stopped = true;
            _refresh?.Dispose();
            _refresh = null;
            adapter.Dispose();
        }

        return Task.CompletedTask;
    }
}