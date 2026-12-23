using System.Diagnostics;
using Minnex.Node.Host.Dashboard;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Launches installed Minnex apps on demand when an authenticated gateway request targets a stopped or crashed app.
/// Uses per-app single-flight coalescing so concurrent requests never spawn duplicate processes, refuses missing
/// binaries or live PIDs, and enforces a bounded wait for <c>running.url</c> to appear in <c>Apps/&lt;app&gt;.json</c>.
/// </summary>
public sealed class AppOnDemandStarter : IDisposable
{
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(100);

    static readonly HashSet<string> BareRuntimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "dotnet", "python", "python3", "pwsh", "powershell", "cmd", "sh", "bash",
    };

    readonly string _appsDir;
    readonly TimeSpan _startTimeout;
    readonly TimeSpan _pollInterval;
    readonly Func<int, string, bool> _isProcessAlive;
    readonly Func<string, IReadOnlyList<string>, ILaunchedApp?> _launchProcess;
    readonly Action<string> _log;
    readonly Lock _gate = new();
    readonly Dictionary<string, Task<bool>> _inFlight = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _shutdownCts = new();
    bool _disposed;
    bool _shutdownCtsDisposed;

    public interface ILaunchedApp
    {
        bool HasExited { get; }
        int? ExitCode { get; }
        void Release();
    }

    public AppOnDemandStarter(
        string appsDir,
        TimeSpan? startTimeout = null,
        TimeSpan? pollInterval = null,
        Func<int, string, bool>? isProcessAlive = null,
        Func<string, IReadOnlyList<string>, ILaunchedApp?>? launchProcess = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(appsDir))
            throw new ArgumentException("Apps directory is required.", nameof(appsDir));
        _appsDir = appsDir;
        _startTimeout = startTimeout ?? DefaultStartTimeout;
        if (_startTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(startTimeout), "Start timeout must be positive.");
        _pollInterval = pollInterval ?? DefaultPollInterval;
        if (_pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), "Poll interval must be positive.");
        _isProcessAlive = isProcessAlive ?? MinnexStorage.ProcessCanHaveWritten;
        _launchProcess = launchProcess ?? LaunchDetachedProcess;
        _log = log ?? Console.Error.WriteLine;
    }

    public async Task<bool> StartAsync(string appId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(appId)
            || !MinnexApps.IsAppId(appId)
            || string.Equals(appId, NodePaths.AppId, StringComparison.Ordinal))
        {
            return false;
        }

        Task<bool> waitTask;
        TaskCompletionSource<bool>? owner = null;
        CancellationTokenSource? linkedCts = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (!_inFlight.TryGetValue(appId, out var existing))
            {
                owner = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                linkedCts.CancelAfter(_startTimeout);
                _inFlight[appId] = owner.Task;
                waitTask = owner.Task;
            }
            else
            {
                waitTask = existing;
            }
        }

        if (owner is not null)
        {
            _ = CompleteStartAsync(appId, owner, linkedCts!);
        }

        return await waitTask.WaitAsync(ct);
    }

    public void Dispose()
    {
        bool shouldDisposeCts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            shouldDisposeCts = _inFlight.Count == 0 && !_shutdownCtsDisposed;
            if (shouldDisposeCts) _shutdownCtsDisposed = true;
        }
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        if (shouldDisposeCts)
            _shutdownCts.Dispose();
    }

    async Task CompleteStartAsync(string appId, TaskCompletionSource<bool> tcs, CancellationTokenSource cts)
    {
        var started = false;
        try
        {
            started = await StartCoreAsync(appId, cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException or SurfaceException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log($"[gateway] on-demand start for '{appId}' failed ({ex.GetType().Name}): {ex.Message}");
            started = false;
        }
        finally
        {
            cts.Dispose();
            bool shouldDisposeShutdown;
            lock (_gate)
            {
                if (_inFlight.TryGetValue(appId, out var current) && ReferenceEquals(current, tcs.Task))
                    _inFlight.Remove(appId);
                shouldDisposeShutdown = _disposed && _inFlight.Count == 0 && !_shutdownCtsDisposed;
                if (shouldDisposeShutdown) _shutdownCtsDisposed = true;
            }
            if (shouldDisposeShutdown)
                _shutdownCts.Dispose();
            tcs.TrySetResult(started);
        }
    }

    async Task<bool> StartCoreAsync(string appId, CancellationToken ct)
    {
        var record = GatewayProxy.TryReadRecord(_appsDir, appId);
        if (record is null)
        {
            _log($"[gateway] on-demand start for '{appId}' skipped: app record is missing or unreadable.");
            return false;
        }

        // If a live process already owns record.Running.Pid, never spawn a duplicate copy.
        if (record.Running is { } existing && _isProcessAlive(existing.Pid, existing.StartedAt))
            return IsReadyRunning(existing);

        if (!IsLaunchable(record, out var launchArgs))
        {
            _log($"[gateway] on-demand start for '{appId}' refused: executable is missing, linked, or not launchable.");
            return false;
        }

        var previousDeadRunning = record.Running;
        var launched = _launchProcess(record.Executable, launchArgs);
        if (launched is null)
        {
            _log($"[gateway] on-demand start for '{appId}' failed: OS did not start process.");
            return false;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (IsFreshRunningReady(appId, previousDeadRunning))
                    return true;

                if (launched.HasExited && launched.ExitCode is { } code && code != 0)
                {
                    if (IsFreshRunningReady(appId, previousDeadRunning))
                        return true;
                    _log($"[gateway] on-demand start for '{appId}' exited early with code {code}.");
                    return false;
                }

                try
                {
                    await Task.Delay(_pollInterval, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            if (IsFreshRunningReady(appId, previousDeadRunning))
                return true;
            _log($"[gateway] on-demand start for '{appId}' timed out after {_startTimeout.TotalSeconds:0.##}s waiting for running.url.");
            return false;
        }
        finally
        {
            launched.Release();
        }
    }

    bool IsFreshRunningReady(string appId, RunningInfo? previousDeadRunning)
    {
        var updated = GatewayProxy.TryReadRecord(_appsDir, appId);
        if (updated?.Running is not { } running) return false;
        if (previousDeadRunning is not null
            && running.Pid == previousDeadRunning.Pid
            && string.Equals(running.StartedAt, previousDeadRunning.StartedAt, StringComparison.Ordinal))
        {
            return false;
        }
        return IsReadyRunning(running) && _isProcessAlive(running.Pid, running.StartedAt);
    }

    static bool IsReadyRunning(RunningInfo running)
    {
        if (string.IsNullOrWhiteSpace(running.Url)) return false;
        if (!Uri.TryCreate(running.Url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            || !GatewayProxy.IsLoopbackHost(uri.Host))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(running.TokenFile) && !File.Exists(running.TokenFile))
            return false;
        return true;
    }

    internal static bool IsLaunchable(Tjalve.Minnex.Storage.Surfaces.AppRecord record, out IReadOnlyList<string> args)
    {
        args = [];
        if (string.Equals(record.Kind, "tool", StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(record.Executable) || !Path.IsPathFullyQualified(record.Executable))
            return false;

        FileInfo file;
        try
        {
            file = new FileInfo(record.Executable);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!file.Exists || file.LinkTarget is not null)
            return false;

        if (record.Args is { Count: > 0 })
        {
            if (record.Args.Any(a => a is null)) return false;
            args = record.Args;
            return true;
        }

        return !IsBareRuntimeExecutable(record.Executable);
    }

    static bool IsBareRuntimeExecutable(string executable)
    {
        var slash = executable.LastIndexOfAny(['/', '\\']);
        var baseName = slash >= 0 ? executable[(slash + 1)..] : executable;
        if (string.IsNullOrEmpty(baseName)) return false;
        var stem = baseName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? baseName[..^4] : baseName;
        return BareRuntimes.Contains(stem);
    }

    static ILaunchedApp? LaunchDetachedProcess(string executable, IReadOnlyList<string> args)
    {
        var psi = OpenCommand.BuildDetachedStartInfo(executable, args, OperatingSystem.IsWindows());
        psi.WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory;
        if (OperatingSystem.IsWindows())
            OpenCommand.StopStdHandleInheritance();

        var proc = Process.Start(psi);
        if (proc is null) return null;
        if (OperatingSystem.IsWindows())
            OpenCommand.DetachRedirectedStdio(proc);
        return new ProcessLaunchedApp(proc);
    }

    sealed class ProcessLaunchedApp(Process process) : ILaunchedApp
    {
        int _released;

        public bool HasExited
        {
            get
            {
                try { return process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public int? ExitCode
        {
            get
            {
                try { return process.HasExited ? process.ExitCode : null; }
                catch (InvalidOperationException) { return null; }
            }
        }

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            if (HasExited)
            {
                process.Dispose();
                return;
            }
            _ = ReapWhenExitedAsync(process);
        }

        static async Task ReapWhenExitedAsync(Process proc)
        {
            try { await proc.WaitForExitAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { }
            finally { proc.Dispose(); }
        }
    }
}
