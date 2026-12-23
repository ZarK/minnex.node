using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Dashboard;

/// <summary>
/// Implements <c>minnex-node open</c>: connects to the running local Minnex Node (starting it detached
/// if stopped), requests a single-use 60-second loopback dashboard URL, prints the address or JSON,
/// and opens the user's default browser unless <c>--no-browser</c> is passed.
/// </summary>
public static class OpenCommand
{
    public const string Usage = """
        Usage: minnex-node open [options]

        Opens the local Minnex Node browser dashboard on 127.0.0.1 with a single-use
        authentication handoff, starting Minnex Node in the background if needed.

        Options:
          --no-browser         Print the one-time launch URL without opening a browser.
          --json               Print the launch response as JSON.
          --section <name>     Focus a dashboard section (compute, pair, engines, packs).
          --data <dir>         The data folder of Minnex Node.
          --help               Show this help.
        """;

    public static async Task<int> Run(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<string, string?>? env = null,
        Func<NodePaths, string?, CancellationToken, Task<bool>>? startDetachedNode = null,
        Action<string>? launchBrowser = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        var noBrowser = false;
        var jsonOutput = false;
        string? data = null;
        string? section = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    stdout.WriteLine(Usage);
                    return 0;
                case "--no-browser":
                    noBrowser = true;
                    break;
                case "--json":
                    jsonOutput = true;
                    break;
                case "--data":
                    if (i + 1 >= args.Length) { stderr.WriteLine("--data needs a value."); return 2; }
                    data = args[++i];
                    break;
                case "--section":
                    if (i + 1 >= args.Length) { stderr.WriteLine("--section needs a value."); return 2; }
                    section = args[++i].Trim();
                    if (section is not ("compute" or "pair" or "engines" or "packs"))
                    {
                        stderr.WriteLine("--section must be compute, pair, engines, or packs.");
                        return 2;
                    }
                    break;
                default:
                    stderr.WriteLine($"Unknown argument: {args[i]}");
                    stderr.WriteLine(Usage);
                    return 2;
            }
        }

        NodePaths paths;
        try
        {
            paths = env is null
                ? NodePaths.Resolve(data)
                : NodePaths.Resolve(NodePaths.CurrentPlatform, env, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), data);
        }
        catch (NodePathException e)
        {
            stderr.WriteLine(e.Message);
            return 1;
        }

        using var startupCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = startupCts.Token;

        var running = await TryFindHealthyRunningNodeAsync(paths, ct);
        var startedNode = false;
        if (running is null)
        {
            var starter = startDetachedNode ?? ((p, d, token) => StartDetachedHostAsync(p, d, env, token));
            bool launched;
            try
            {
                launched = await starter(paths, data, ct);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                stderr.WriteLine($"Could not start Minnex Node: {e.Message}");
                return 1;
            }

            if (!launched)
            {
                stderr.WriteLine("Minnex Node did not start in time.");
                return 1;
            }

            startedNode = true;
            running = await WaitForHealthyRunningNodeAsync(paths, ct);
            if (running is null)
            {
                stderr.WriteLine("Minnex Node started, but its app record did not become ready in time.");
                return 1;
            }
        }

        DashboardOpenResponse? opened;
        try
        {
            using var client = CreateLocalClient(running, out var baseUri, out var bearerToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/v1/ui/open"))
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            if (bearerToken is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            var body = section is null ? "{}" : JsonSerializer.Serialize(new { section }, NodeJson.Options);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                stderr.WriteLine($"Failed to open dashboard ({(int)response.StatusCode}): {text}");
                return 1;
            }

            opened = JsonSerializer.Deserialize<DashboardOpenResponse>(text, NodeJson.Options);
            if (opened is null || string.IsNullOrWhiteSpace(opened.Url))
            {
                stderr.WriteLine("Minnex Node returned an empty dashboard URL.");
                return 1;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or JsonException or OperationCanceledException)
        {
            stderr.WriteLine($"Could not reach Minnex Node: {e.Message}");
            return 1;
        }

        var finalResponse = opened with { StartedNode = startedNode };
        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(finalResponse, NodeJson.Indented));
        }
        else
        {
            stdout.WriteLine($"Minnex Node dashboard: {finalResponse.Url}");
        }

        if (!noBrowser)
        {
            var opener = launchBrowser ?? (url => BrowserLauncher.TryOpen(url));
            opener(finalResponse.Url);
        }

        return 0;
    }

    static async Task<RunningInfo?> TryFindHealthyRunningNodeAsync(NodePaths paths, CancellationToken ct)
    {
        Tjalve.Minnex.Storage.Surfaces.AppRecord? record;
        try { record = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(NodePaths.AppId, paths.Apps); }
        catch (SurfaceException) { return null; }
        if (record?.Running is null) return null;

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var client = CreateLocalClient(record.Running, out var baseUri, out _);
            using var resp = await client.GetAsync(new Uri(baseUri, "/health"), probeCts.Token);
            return resp.IsSuccessStatusCode ? record.Running : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            return null;
        }
    }

    static async Task<RunningInfo?> WaitForHealthyRunningNodeAsync(NodePaths paths, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var found = await TryFindHealthyRunningNodeAsync(paths, ct);
            if (found is not null) return found;
            try { await Task.Delay(120, ct); }
            catch (OperationCanceledException) { break; }
        }
        return null;
    }

    static Task<bool> StartDetachedHostAsync(
        NodePaths paths,
        string? dataFlag,
        Func<string, string?>? envOverride,
        CancellationToken ct)
    {
        paths.EnsureCreated();
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            throw new IOException("Cannot determine the current minnex-node executable path.");

        var stem = Path.GetFileNameWithoutExtension(processPath);
        var siblingAppHost = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "minnex-node.exe" : "minnex-node");
        var launchFile = processPath;
        string? managedDll = null;

        if (!string.Equals(stem, "minnex-node", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(siblingAppHost))
            {
                launchFile = siblingAppHost;
            }
            else if (string.Equals(stem, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var candidateDll = Path.Combine(AppContext.BaseDirectory, "minnex-node.dll");
                if (!File.Exists(candidateDll))
                    throw new IOException($"Cannot find minnex-node.dll in {AppContext.BaseDirectory}.");
                managedDll = candidateDll;
            }
            else
            {
                throw new IOException($"Cannot locate minnex-node executable beside {AppContext.BaseDirectory}.");
            }
        }

        var hostArgs = new List<string>();
        if (managedDll is not null)
            hostArgs.Add(managedDll);

        if (!string.IsNullOrWhiteSpace(dataFlag))
        {
            hostArgs.Add("--data");
            hostArgs.Add(dataFlag);
        }

        var psi = BuildDetachedStartInfo(launchFile, hostArgs, OperatingSystem.IsWindows());

        if (envOverride is not null)
        {
            foreach (var key in new[] { "MINNEX_HOME", "MINNEX_NODE_HOME", "MINNEX_ARCHIVE_HOME", "MINNEX_APPS_DIR", "MINNEX_PACKS_DIR", "MINNEX_LOCAL_ROOT", "MINNEX_SERVICES_DIR", "MINNEX_AUTOSTART_DIR", "MINNEX_DISABLE_TRAY", "MINNEX_MODEL_DEVICE" })
            {
                if (envOverride(key) is { } val)
                    psi.Environment[key] = val;
            }
        }

        if (OperatingSystem.IsWindows())
            StopStdHandleInheritance();
        using var proc = Process.Start(psi);
        if (proc is not null && OperatingSystem.IsWindows())
            DetachRedirectedStdio(proc);
        return Task.FromResult(proc is not null && !ct.IsCancellationRequested);
    }

    /// <summary>The POSIX shell wrapper that reopens fds 0/1/2 on /dev/null before it execs the detached host.</summary>
    internal const string PosixDetachScript = "exec \"$0\" \"$@\" </dev/null >/dev/null 2>&1";

    /// <summary>
    /// Builds the start info of the detached background host so that it never shares the caller's stdio: a caller that
    /// pipes <c>minnex-node open --json</c> must see only our JSON and reach EOF when we exit, not when the daemon exits.
    /// On POSIX, <c>/bin/sh</c> reopens fds 0/1/2 on <c>/dev/null</c> and execs the host. On Windows, all three streams are
    /// redirected to private pipes that <see cref="DetachRedirectedStdio"/> closes at once (stdin reads EOF, output is
    /// discarded), and <see cref="StopStdHandleInheritance"/> keeps the caller's handles out of the child.
    /// </summary>
    internal static ProcessStartInfo BuildDetachedStartInfo(string launchFile, IReadOnlyList<string> hostArgs, bool windows)
    {
        ProcessStartInfo psi;
        if (windows)
        {
            psi = new ProcessStartInfo(launchFile)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in hostArgs) psi.ArgumentList.Add(arg);
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PosixDetachScript);
            psi.ArgumentList.Add(launchFile);
            foreach (var arg in hostArgs) psi.ArgumentList.Add(arg);
        }
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.WorkingDirectory = AppContext.BaseDirectory;
        return psi;
    }

    internal static void DetachRedirectedStdio(Process proc)
    {
        try { proc.StandardInput.Close(); } catch (IOException) { }
        try { proc.StandardOutput.Close(); } catch (IOException) { }
        try { proc.StandardError.Close(); } catch (IOException) { }
    }

    const int StdInputHandle = -10;
    const int StdOutputHandle = -11;
    const int StdErrorHandle = -12;
    const uint HandleFlagInherit = 0x1;

    /// <summary>Clears the inherit flag of this process's std handles so CreateProcess cannot hand the caller's pipes to the daemon.</summary>
    internal static void StopStdHandleInheritance()
    {
        foreach (var id in new[] { StdInputHandle, StdOutputHandle, StdErrorHandle })
        {
            var handle = GetStdHandle(id);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                _ = SetHandleInformation(handle, HandleFlagInherit, 0);
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    internal static HttpClient CreateLocalClient(RunningInfo running, out Uri baseUri, out string? bearerToken)
    {
        bearerToken = null;
        if (!string.IsNullOrEmpty(running.Url))
        {
            baseUri = new Uri(running.Url);
            if (!string.IsNullOrEmpty(running.TokenFile) && File.Exists(running.TokenFile))
                bearerToken = File.ReadAllText(running.TokenFile).Trim();
            return new HttpClient(new SocketsHttpHandler { EnableMultipleHttp2Connections = true })
            {
                Timeout = TimeSpan.FromSeconds(15),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
        }

        if (string.IsNullOrEmpty(running.Socket))
            throw new IOException("Minnex Node app record has neither socket nor url.");

        var socket = running.Socket;
        baseUri = new Uri("http://localhost");
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                if (socket.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
                {
                    var pipeName = socket[@"\\.\pipe\".Length..];
                    var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.ConnectAsync(ct);
                    return pipe;
                }
                var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
                    return new NetworkStream(unix, ownsSocket: true);
                }
                catch
                {
                    unix.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }
}

/// <summary>Opens validated loopback <c>http://127.0.0.1:&lt;port&gt;/...</c> dashboard URLs in the user's default browser.</summary>
public static class BrowserLauncher
{
    public static bool TryOpen(string url)
    {
        if (!IsSafeLoopbackHttpUrl(url))
            return false;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return p is not null;
            }
            if (OperatingSystem.IsMacOS())
            {
                using var p = Process.Start(new ProcessStartInfo("open")
                {
                    ArgumentList = { url },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                return p is not null;
            }
            using var linux = Process.Start(new ProcessStartInfo("xdg-open")
            {
                ArgumentList = { url },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return linux is not null;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static bool IsSafeLoopbackHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.Ordinal)) return false;
        if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)
            && !string.Equals(uri.Host, "localhost", StringComparison.Ordinal))
            return false;
        return uri.Port > 0 && string.IsNullOrEmpty(uri.UserInfo);
    }
}
