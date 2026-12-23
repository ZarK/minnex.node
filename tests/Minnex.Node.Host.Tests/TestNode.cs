using System.IO.Pipes;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

/// <summary>A Node host on a test transport, with its own folders in the temp folder.</summary>
sealed class TestNode : IAsyncDisposable
{
    public string Root { get; }
    public NodePaths Paths { get; }
    public INodeTransport Transport { get; }
    public WebApplication App { get; }

    TestNode(string root, NodePaths paths, INodeTransport transport, WebApplication app)
    {
        Root = root;
        Paths = paths;
        Transport = transport;
        App = app;
    }

    public static string NewRoot() => Directory.CreateTempSubdirectory("mxn-").FullName;

    public static NodePaths PathsIn(string root) => new(
        Path.Combine(root, "data"), Path.Combine(root, "cache"), Path.Combine(root, "logs"),
        Path.Combine(root, "state"), Path.Combine(root, "apps"));

    /// <summary>The devices of a test Node: the CPU and one graphics adapter, without loading ONNX Runtime.</summary>
    public static readonly IReadOnlyList<NodeDevice> Devices =
        [NodeDevices.Cpu, new NodeDevice("gpu:0", "gpu", "Test graphics adapter", "webgpu")];

    public static async Task<TestNode> Start(Func<NodePaths, INodeTransport> transport, NodeOptions? options = null, Action<NodePaths>? before = null,
        Func<NodePaths, IdleTracker, Packs.PackStore>? packs = null, Action? releaseInstance = null,
        Broker.INativeEngine? native = null, Broker.ICredentialStore? credentials = null, Func<TimeSpan?>? inputIdle = null, Func<NodeSettings, NodeSettings>? settings = null, TimeProvider? time = null)
    {
        var root = NewRoot();
        var paths = PathsIn(root);
        paths.EnsureCreated();
        before?.Invoke(paths);
        var t = transport(paths);
        var loaded = NodeSettings.Load(paths.Data);
        loaded = settings?.Invoke(loaded) ?? loaded;
        var app = NodeHost.Build(options ?? new NodeOptions { Spike = true }, paths, t, loaded, time: time, devices: () => Devices,
            packs: idle => packs?.Invoke(paths, idle) ?? new Packs.PackStore(paths.Data, [], new HttpClient(),
                env: name => name == Runtime.PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null, idle: idle),
            releaseInstance: releaseInstance,
            // Tests never reach the credential store of the user, and never load ONNX Runtime unless they ask.
            native: native ?? new Broker.OnnxEngine(new Packs.PackStore(paths.Data, [], new HttpClient(),
                env: name => name == Runtime.PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null)),
            credentials: credentials ?? new Broker.MemoryCredentialStore(),
            inputIdle: inputIdle ?? (() => TimeSpan.Zero),
            mdnsPacketSink: _ => { });
        await app.StartAsync();
        return new TestNode(root, paths, t, app);
    }

    public static Task<TestNode> StartOnPipe(NodeOptions? options = null, Action<NodePaths>? before = null, Action? releaseInstance = null) =>
        Start(_ => OperatingSystem.IsWindows()
            ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
            : throw new PlatformNotSupportedException(), options, before, releaseInstance: releaseInstance);

    /// <summary>The addresses that Kestrel listens on.</summary>
    public ICollection<string> Addresses =>
        App.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses;

    /// <summary>An HttpClient that connects through the transport of this Node.</summary>
    public HttpClient Client() => new(Handler()) { BaseAddress = BaseAddress };

    public Uri BaseAddress => Transport is LoopbackTokenTransport
        ? new Uri(Endpoint.Url!)
        : new Uri("http://localhost");

    public NodeEndpoint Endpoint => Transport.Started(App);

    public SocketsHttpHandler Handler()
    {
        var handler = new SocketsHttpHandler();
        switch (Transport)
        {
            case NamedPipeTransport pipe when OperatingSystem.IsWindows():
                var pipeName = pipe.PipeName;
                handler.ConnectCallback = async (_, ct) =>
                {
                    var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await stream.ConnectAsync(ct);
                    return stream;
                };
                break;
            case UnixSocketTransport unix:
                handler.ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(unix.SocketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                };
                break;
        }
        return handler;
    }

    public string RecordText() => File.ReadAllText(RecordPath(Paths));

    public static string RecordPath(NodePaths paths) => Path.Combine(paths.Apps, "node.json");

    public async ValueTask DisposeAsync()
    {
        try { await App.StopAsync(); } catch (ObjectDisposedException) { }
        await App.DisposeAsync();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only.";
    }
}

public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "macOS and Linux only.";
    }
}

/// <summary>A clock that moves only when a test moves it.</summary>
sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
