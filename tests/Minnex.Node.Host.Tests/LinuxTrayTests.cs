using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Minnex.Node.Host.Tray.DBus;
using Microsoft.Extensions.DependencyInjection;

namespace Minnex.Node.Host.Tests;

public class LinuxTrayWireTests
{
    static byte[] Write(string sig, object value)
    {
        var w = new DBusWriter();
        w.WriteValue(sig, value);
        return w.ToArray();
    }

    [Fact]
    public void Basic_types_have_the_exact_wire_bytes()
    {
        Assert.Equal([0x2A], Write("y", (byte)42));
        Assert.Equal([1, 0, 0, 0], Write("b", true));
        Assert.Equal([0xFF, 0xFF, 0xFF, 0xFF], Write("i", -1));
        Assert.Equal([0x78, 0x56, 0x34, 0x12], Write("u", 0x12345678u));
        Assert.Equal([2, 0, 0, 0, 0x68, 0x69, 0], Write("s", "hi"));
        Assert.Equal([2, 0, 0, 0, 0x2F, 0x61, 0], Write("o", "/a").Select((b, i) => i == 4 ? (byte)0x2F : b).ToArray());
        Assert.Equal([1, 0x73, 0], Write("g", "s"));
        Assert.Equal([8, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0], Write("ai", new List<object> { 1, 2 }));
        Assert.Equal([3, 0, 0, 0, 9, 8, 7], Write("ay", new byte[] { 9, 8, 7 }));
        Assert.Equal([0, 0, 0, 0], Write("as", new List<object>()));
    }

    [Fact]
    public void Values_are_aligned_to_their_type()
    {
        var w = new DBusWriter();
        w.WriteByte(7);
        w.WriteUInt32(5);
        Assert.Equal([7, 0, 0, 0, 5, 0, 0, 0], w.ToArray());

        var s = new DBusWriter();
        s.WriteByte(1);
        s.WriteValue("(iy)", new object[] { 2, (byte)3 });
        Assert.Equal([1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 3], s.ToArray());

        // A variant holding a string: signature "s", then padding to 4, then the string.
        var v = new DBusWriter();
        v.WriteVariant(DBusVariant.String("hi"));
        Assert.Equal([1, 0x73, 0, 0, 2, 0, 0, 0, 0x68, 0x69, 0], v.ToArray());
    }

    [Fact]
    public void Dictionary_entries_are_aligned_to_eight()
    {
        var dict = new DBusDict { { "a", DBusVariant.Bool(true) } };
        Assert.Equal(
            [0x10, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0x61, 0, 1, 0x62, 0, 0, 0, 0, 1, 0, 0, 0],
            Write("a{sv}", dict));
    }

    [Fact]
    public void Empty_array_still_pads_to_the_element_alignment()
    {
        var w = new DBusWriter();
        w.WriteValue("a(ii)", new List<object>());
        w.WriteByte(1);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0, 1], w.ToArray());
    }

    [Fact]
    public void Values_round_trip_through_the_reader()
    {
        var dict = DBusDict.OfVariants(new Dictionary<string, DBusVariant>
        {
            ["a"] = DBusVariant.Int32(-5),
            ["b"] = new("as", new List<object> { "x", "yz" }),
            ["c"] = new("(sa(iiay))", new object[] { "t", new List<object> { new object[] { 1, 2, new byte[] { 1, 2, 3 } } } }),
        });
        var w = new DBusWriter();
        w.WriteValue("a{sv}", dict);
        w.WriteValue("(ia{sv}av)", new object[] { 9, new DBusDict(), new List<object> { DBusVariant.UInt32(77) } });
        w.WriteValue("t", ulong.MaxValue);
        w.WriteValue("d", 1.5);
        var r = new DBusReader(w.ToArray());

        var back = (DBusDict)r.ReadValue("a{sv}");
        Assert.Equal(-5, back.GetVariant("a")!.Value);
        Assert.Equal(["x", "yz"], ((List<object>)back.GetVariant("b")!.Value).Cast<string>());
        var pix = (object[])back.GetVariant("c")!.Value;
        Assert.Equal("t", pix[0]);
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])((object[])((List<object>)pix[1])[0])[2]);

        var layout = (object[])r.ReadValue("(ia{sv}av)");
        Assert.Equal(9, layout[0]);
        Assert.Equal(77u, ((DBusVariant)((List<object>)layout[2])[0]).Value);
        Assert.Equal(ulong.MaxValue, r.ReadValue("t"));
        Assert.Equal(1.5, r.ReadValue("d"));
        Assert.True(r.AtEnd);
    }

    [Fact]
    public void Message_serializes_with_a_valid_header_and_parses_back()
    {
        var call = DBusMessage.Call("org.example.Dest", "/Obj", "org.example.Iface", "Do", "su", w => { w.WriteString("x"); w.WriteUInt32(3); });
        call.Serial = 7;
        var bytes = call.Serialize();
        Assert.Equal((byte)'l', bytes[0]);
        Assert.Equal(1, bytes[1]);
        Assert.Equal(1, bytes[3]);
        Assert.Equal(0, (bytes.Length - call.Body.Length) % 8);

        var back = DBusMessage.Parse(bytes);
        Assert.Equal(DBusMessageType.MethodCall, back.Type);
        Assert.Equal(7u, back.Serial);
        Assert.Equal("/Obj", back.Path);
        Assert.Equal("org.example.Iface", back.Interface);
        Assert.Equal("Do", back.Member);
        Assert.Equal("org.example.Dest", back.Destination);
        Assert.Equal("su", back.Signature);
        Assert.Equal(call.Body, back.Body);
    }

    [Fact]
    public void Truncated_and_malformed_data_throws_a_D_Bus_error_not_a_crash()
    {
        Assert.Throws<DBusException>(() => new DBusReader([5, 0, 0, 0, 1]).ReadString());
        Assert.Throws<DBusException>(() => new DBusReader([255, 255, 255, 127]).ReadValue("ai"));
        Assert.Throws<DBusException>(() => DBusMessage.Parse(new byte[8]));
        Assert.Throws<DBusException>(() => DBusSignature.EndOfType("(i", 0));
        var deep = new string('a', 100) + "i";
        Assert.Throws<DBusException>(() => DBusSignature.EndOfType(deep, 0));
    }

    [Fact]
    public void Bus_addresses_are_parsed()
    {
        Assert.Equal("/run/user/1000/bus", DBusAddress.TryParse("unix:path=/run/user/1000/bus")!.Path);
        Assert.Equal("minnex", DBusAddress.TryParse("unix:abstract=minnex,guid=ab12")!.AbstractName);
        Assert.Equal("/a b", DBusAddress.TryParse("unix:path=/a%20b")!.Path);
        Assert.Equal("/ok", DBusAddress.TryParse("tcp:host=x,port=1;unix:path=/ok")!.Path);
        Assert.Null(DBusAddress.TryParse(null));
        Assert.Null(DBusAddress.TryParse(""));
        Assert.Null(DBusAddress.TryParse("tcp:host=example.org,port=1"));
        Assert.Null(DBusAddress.TryParse("unix:guid=ab"));
        Assert.Null(DBusAddress.TryParse("unix:path=%zz"));
    }
}

/// <summary>A small bus server on a loopback socket. It performs authentication, Hello, RequestName and RegisterStatusNotifierItem.</summary>
sealed class FakeBus : IDisposable
{
    public sealed class Conn
    {
        readonly Stream _stream;
        readonly object _lock = new();
        readonly ConcurrentDictionary<uint, TaskCompletionSource<DBusMessage>> _replies = new();
        uint _serial;
        public readonly ManualResetEventSlim Ended = new();

        public Conn(Stream stream) => _stream = stream;
        public Stream Stream => _stream;

        public void Send(DBusMessage m)
        {
            lock (_lock)
            {
                m.Serial = ++_serial;
                _stream.Write(m.Serialize());
            }
        }

        public void SendRaw(byte[] bytes)
        {
            lock (_lock) _stream.Write(bytes);
        }

        public void Complete(DBusMessage m)
        {
            if (m.ReplySerial is { } rs && _replies.TryRemove(rs, out var tcs)) tcs.TrySetResult(m);
        }

        public DBusMessage Call(string path, string iface, string member, string sig = "", Action<DBusWriter>? body = null)
        {
            var m = DBusMessage.Call("org.test.Client", path, iface, member, sig, body);
            m.Sender = ":1.99";
            var tcs = new TaskCompletionSource<DBusMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                m.Serial = ++_serial;
                _replies[m.Serial] = tcs;
                _stream.Write(m.Serialize());
            }

            Assert.True(tcs.Task.Wait(TimeSpan.FromSeconds(5)), "no reply to " + member);
            return tcs.Task.Result;
        }
    }

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly List<Conn> _all = [];
    readonly BlockingCollection<Conn> _connections = [];
    public bool WatcherPresent = true;
    public bool RejectAuth;
    public bool SilentAuth;
    public bool NameTaken;
    public readonly BlockingCollection<string> Registered = [];
    public readonly BlockingCollection<string> Names = [];
    public readonly BlockingCollection<DBusMessage> Signals = [];

    public FakeBus()
    {
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true }.Start();
    }

    public Func<Stream?> Connector => () =>
    {
        var client = new TcpClient();
        client.Connect(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
        return client.GetStream();
    };

    public LinuxTrayOptions Options(TimeSpan? timeout = null) => new() { Connect = Connector, Uid = "1000", StartTimeout = timeout ?? TimeSpan.FromSeconds(3) };

    public DBusMessage NextSignal(string member)
    {
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var s = Signals.Take(cts.Token);
            if (s.Member == member) return s;
        }
    }

    public Conn WaitForConnection() => _connections.Take(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);

    void AcceptLoop()
    {
        try
        {
            while (true)
            {
                var client = _listener.AcceptTcpClient();
                var conn = new Conn(client.GetStream());
                lock (_all) _all.Add(conn);
                new Thread(() => Serve(conn)) { IsBackground = true }.Start();
            }
        }
        catch
        {
            // The listener is closed.
        }
    }

    static string ReadLine(Stream s)
    {
        var sb = new System.Text.StringBuilder();
        var one = new byte[1];
        while (s.Read(one, 0, 1) == 1)
        {
            if (one[0] == '\n') return sb.ToString();
            sb.Append((char)one[0]);
        }

        throw new EndOfStreamException();
    }

    void Serve(Conn conn)
    {
        try
        {
            var s = conn.Stream;
            var first = ReadLine(s);
            Assert.Contains("AUTH EXTERNAL 31303030", first); // "1000" in hex
            if (SilentAuth) { Thread.Sleep(5000); return; }
            if (RejectAuth) { s.Write("REJECTED EXTERNAL\r\n"u8); return; }
            s.Write("OK 0123456789abcdef\r\n"u8);
            Assert.StartsWith("BEGIN", ReadLine(s));
            _connections.Add(conn);
            while (true)
            {
                var m = DBusMessage.ReadFrom(s);
                if (m.Type == DBusMessageType.MethodReturn || m.Type == DBusMessageType.Error) { conn.Complete(m); continue; }
                if (m.Type == DBusMessageType.Signal) { Signals.Add(m); continue; }
                Reply(conn, m);
            }
        }
        catch
        {
            // The client closed the connection, or the test closed it.
        }
        finally
        {
            conn.Ended.Set();
        }
    }

    void Reply(Conn conn, DBusMessage m)
    {
        DBusMessage Ret(string sig, Action<DBusWriter>? body)
        {
            var w = new DBusWriter();
            body?.Invoke(w);
            return new DBusMessage { Type = DBusMessageType.MethodReturn, ReplySerial = m.Serial, Signature = sig, Body = w.ToArray(), Sender = "org.freedesktop.DBus" };
        }

        var r = m.BodyReader();
        switch (m.Member)
        {
            case "Hello": conn.Send(Ret("s", w => w.WriteString(":1.42"))); break;
            case "NameHasOwner": conn.Send(Ret("b", w => w.WriteBool(WatcherPresent))); break;
            case "RequestName":
                var name = r.ReadString();
                Names.Add(name);
                conn.Send(Ret("u", w => w.WriteUInt32(NameTaken ? 3u : 1u)));
                break;
            case "AddMatch": conn.Send(Ret("", null)); break;
            case "RegisterStatusNotifierItem":
                Registered.Add(r.ReadString());
                conn.Send(Ret("", null));
                break;
            default:
                conn.Send(new DBusMessage { Type = DBusMessageType.Error, ErrorName = "org.freedesktop.DBus.Error.UnknownMethod", ReplySerial = m.Serial, Signature = "s", Body = StringBody("no") });
                break;
        }
    }

    static byte[] StringBody(string s)
    {
        var w = new DBusWriter();
        w.WriteString(s);
        return w.ToArray();
    }

    public void Dispose()
    {
        _listener.Stop();
        lock (_all)
            foreach (var c in _all)
                try { c.Stream.Dispose(); } catch { /* closed */ }
    }
}

public class LinuxTrayBusTests
{
    static async Task<(TestNode Host, TrayController Controller)> StartHostAsync()
    {
        var host = await TestNode.Start(paths => new LoopbackTokenTransport(paths.State));
        return (host, host.App.Services.GetRequiredService<TrayController>());
    }

    static void WaitFor(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "timeout: " + what);
            Thread.Sleep(20);
        }
    }

    [Fact]
    public async Task Tray_registers_on_the_bus_and_serves_the_menu_the_icon_and_clicks()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus();
        using var tray = new LinuxStatusNotifierTray(options: bus.Options());

        var result = tray.Start(controller);
        Assert.True(result.Active, result.Reason);
        Assert.Equal("linux-dbus-sni", result.Backend);
        Assert.Empty(result.Warnings);
        Assert.True(tray.IsActive);
        Assert.NotNull(tray.LastMenu);

        var name = bus.Names.Take();
        Assert.Equal($"org.kde.StatusNotifierItem-{Environment.ProcessId}-1", name);
        Assert.Equal(name, bus.Registered.Take());
        var conn = bus.WaitForConnection();

        // GetLayout of the whole menu: status line, separator, then the 5 items of the controller.
        var layoutReply = conn.Call("/MenuBar", "com.canonical.dbusmenu", "GetLayout", "iias", w => { w.WriteInt32(0); w.WriteInt32(-1); w.WriteValue("as", new List<object>()); });
        Assert.Equal("u(ia{sv}av)", layoutReply.Signature);
        var r = layoutReply.BodyReader();
        Assert.Equal(1u, r.ReadUInt32());
        var root = (object[])r.ReadValue("(ia{sv}av)");
        Assert.Equal(0, root[0]);
        var children = ((List<object>)root[2]).Select(c => (object[])((DBusVariant)c).Value).ToList();
        Assert.Equal(9, children.Count);
        Assert.Equal("separator", ((DBusDict)children[^2][1]).GetVariant("type")!.Value);
        Assert.Equal("Quit Minnex Node", ((DBusDict)children[^1][1]).GetVariant("label")!.Value);
        var snapshot = controller.BuildMenu();
        var status = (DBusDict)children[0][1];
        Assert.Equal(snapshot.StatusLine, status.GetVariant("label")!.Value);
        Assert.Equal(false, status.GetVariant("enabled")!.Value);
        Assert.Equal("separator", ((DBusDict)children[1][1]).GetVariant("type")!.Value);

        var toggle = children.Single(c => ((DBusDict)c[1]).GetVariant("label")?.Value as string == "Allow paired computers to run AI jobs here");
        var toggleProps = (DBusDict)toggle[1];
        Assert.Equal("checkmark", toggleProps.GetVariant("toggle-type")!.Value);
        Assert.Equal(0, toggleProps.GetVariant("toggle-state")!.Value);

        var pause = children.Single(c => ((DBusDict)c[1]).GetVariant("label")?.Value as string == "Pause AI jobs");
        Assert.Equal("submenu", ((DBusDict)pause[1]).GetVariant("children-display")!.Value);
        var pauseKids = ((List<object>)pause[2]).Select(c => (object[])((DBusVariant)c).Value).ToList();
        Assert.Equal(3, pauseKids.Count);
        Assert.Equal("radio", ((DBusDict)pauseKids[0][1]).GetVariant("toggle-type")!.Value);
        var oneHour = (int)pauseKids[0][0];

        // GetGroupProperties and GetProperty on the same ids.
        var group = conn.Call("/MenuBar", "com.canonical.dbusmenu", "GetGroupProperties", "aias", w =>
        {
            w.WriteValue("ai", new List<object> { oneHour });
            w.WriteValue("as", new List<object> { "label" });
        });
        var groupList = (List<object>)group.BodyReader().ReadValue("a(ia{sv})");
        Assert.Single(groupList);
        Assert.Equal("1 hour", ((DBusDict)((object[])groupList[0])[1]).GetVariant("label")!.Value);
        var prop = conn.Call("/MenuBar", "com.canonical.dbusmenu", "GetProperty", "is", w => { w.WriteInt32(oneHour); w.WriteString("toggle-type"); });
        Assert.Equal("radio", prop.BodyReader().ReadVariant().Value);

        // Menu properties and AboutToShow.
        var version = conn.Call("/MenuBar", "org.freedesktop.DBus.Properties", "Get", "ss", w => { w.WriteString("com.canonical.dbusmenu"); w.WriteString("Version"); });
        Assert.Equal(3u, version.BodyReader().ReadVariant().Value);
        var about = conn.Call("/MenuBar", "com.canonical.dbusmenu", "AboutToShow", "i", w => w.WriteInt32(0));
        Assert.False(about.BodyReader().ReadBool());

        // Item properties: ARGB pixmaps of 22, 32 and 48 pixels, the menu path and ItemIsMenu.
        var pix = conn.Call("/StatusNotifierItem", "org.freedesktop.DBus.Properties", "Get", "ss", w => { w.WriteString("org.kde.StatusNotifierItem"); w.WriteString("IconPixmap"); });
        var pixVariant = pix.BodyReader().ReadVariant();
        Assert.Equal("a(iiay)", pixVariant.Signature);
        var pixmaps = ((List<object>)pixVariant.Value).Select(p => (object[])p).ToList();
        Assert.Equal([22, 32, 48], pixmaps.Select(p => (int)p[0]));
        foreach (var p in pixmaps)
        {
            Assert.Equal(p[0], p[1]);
            Assert.Equal(TrayIcon.RenderArgbBytes((int)p[0]), (byte[])p[2]);
        }

        var all = conn.Call("/StatusNotifierItem", "org.freedesktop.DBus.Properties", "GetAll", "s", w => w.WriteString("org.kde.StatusNotifierItem"));
        var props = (DBusDict)all.BodyReader().ReadValue("a{sv}");
        Assert.Equal("ApplicationStatus", props.GetVariant("Category")!.Value);
        Assert.Equal("minnex-node", props.GetVariant("Id")!.Value);
        Assert.Equal("Active", props.GetVariant("Status")!.Value);
        Assert.Equal(true, props.GetVariant("ItemIsMenu")!.Value);
        Assert.Equal("/MenuBar", props.GetVariant("Menu")!.Value);
        var noop = conn.Call("/StatusNotifierItem", "org.kde.StatusNotifierItem", "Activate", "ii", w => { w.WriteInt32(1); w.WriteInt32(2); });
        Assert.Equal(DBusMessageType.MethodReturn, noop.Type);

        var xml = conn.Call("/MenuBar", "org.freedesktop.DBus.Introspectable", "Introspect");
        Assert.Contains("com.canonical.dbusmenu", xml.BodyReader().ReadString());
        var unknown = conn.Call("/MenuBar", "com.canonical.dbusmenu", "Nope");
        Assert.Equal(DBusMessageType.Error, unknown.Type);
        var missing = conn.Call("/Other", "org.freedesktop.DBus.Introspectable", "Introspect");
        Assert.Equal("org.freedesktop.DBus.Error.UnknownObject", missing.ErrorName);
        var badId = conn.Call("/MenuBar", "com.canonical.dbusmenu", "Event", "isvu", w => { w.WriteInt32(9999); w.WriteString("clicked"); w.WriteVariant(DBusVariant.Int32(0)); w.WriteUInt32(0); });
        Assert.Equal(DBusMessageType.Error, badId.Type);

        // A click on "1 hour" runs the controller action, and the menu change is announced.
        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        Assert.False(pool.GetPoolStatus().Pause.Paused);
        var click = conn.Call("/MenuBar", "com.canonical.dbusmenu", "Event", "isvu", w => { w.WriteInt32(oneHour); w.WriteString("clicked"); w.WriteVariant(DBusVariant.Int32(0)); w.WriteUInt32(0); });
        Assert.Equal(DBusMessageType.MethodReturn, click.Type);
        WaitFor(() => pool.GetPoolStatus().Pause.Paused, "pause after click");
        var layoutSignal = bus.NextSignal("LayoutUpdated");
        Assert.Equal("LayoutUpdated", layoutSignal.Member);
        Assert.Equal("/MenuBar", layoutSignal.Path);
        Assert.Equal("ui", layoutSignal.Signature);
        Assert.NotNull(tray.LastMenu);
    }

    [Fact]
    public async Task EventGroup_and_non_click_events()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus();
        using var tray = new LinuxStatusNotifierTray(options: bus.Options());
        Assert.True(tray.Start(controller).Active);
        var conn = bus.WaitForConnection();
        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();

        // "hovered" does nothing; an unknown id is reported in the error list.
        var reply = conn.Call("/MenuBar", "com.canonical.dbusmenu", "EventGroup", "a(isvu)", w => w.WriteValue("a(isvu)", new List<object>
        {
            new object[] { 3, "hovered", DBusVariant.Int32(0), 0u },
            new object[] { 4242, "clicked", DBusVariant.Int32(0), 0u },
        }));
        Assert.Equal([4242], ((List<object>)reply.BodyReader().ReadValue("ai")).Cast<int>());
        Assert.False(pool.GetPoolStatus().Pause.Paused);
    }

    [Fact]
    public async Task Refresh_emits_LayoutUpdated_and_stop_releases_the_bus_so_that_start_works_again()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus();
        using var tray = new LinuxStatusNotifierTray(options: bus.Options());
        Assert.True(tray.Start(controller).Active);
        var first = bus.WaitForConnection();

        tray.RefreshMenu(new TrayMenuSnapshot("Minnex Node: Ready", "idle", [new TrayMenuItem("only", "Only_one", "action")]));
        var sig = bus.NextSignal("LayoutUpdated");
        var r = sig.BodyReader();
        Assert.Equal(2u, r.ReadUInt32());
        Assert.Equal(0, r.ReadInt32());
        Assert.Equal("only", tray.LastMenu!.Items[0].Id);
        var layout = first.Call("/MenuBar", "com.canonical.dbusmenu", "GetLayout", "iias", w => { w.WriteInt32(0); w.WriteInt32(1); w.WriteValue("as", new List<object>()); });
        var lr = layout.BodyReader();
        Assert.Equal(2u, lr.ReadUInt32());
        var kids = ((List<object>)((object[])lr.ReadValue("(ia{sv}av)"))[2]).Select(c => (object[])((DBusVariant)c).Value).ToList();
        Assert.Equal(3, kids.Count);
        Assert.Equal("Only__one", ((DBusDict)kids[2][1]).GetVariant("label")!.Value); // a literal underscore is doubled

        tray.Stop();
        Assert.False(tray.IsActive);
        Assert.True(first.Ended.Wait(TimeSpan.FromSeconds(5)), "the connection must close on Stop");
        tray.Stop(); // twice is safe
        tray.RefreshMenu(controller.BuildMenu()); // inactive: no effect

        var again = tray.Start(controller);
        Assert.True(again.Active, again.Reason);
        Assert.NotSame(first, bus.WaitForConnection());
        Assert.NotEmpty(bus.Registered);
    }

    [Fact]
    public async Task A_restarted_watcher_gets_the_icon_registered_again()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus();
        using var tray = new LinuxStatusNotifierTray(options: bus.Options());
        Assert.True(tray.Start(controller).Active);
        var conn = bus.WaitForConnection();
        var name = bus.Registered.Take();

        var changed = DBusMessage.SignalOf("/org/freedesktop/DBus", "org.freedesktop.DBus", "NameOwnerChanged", "sss", w =>
        {
            w.WriteString("org.kde.StatusNotifierWatcher");
            w.WriteString("");
            w.WriteString(":1.77");
        });
        changed.Sender = "org.freedesktop.DBus";
        conn.Send(changed);
        Assert.True(bus.Registered.TryTake(out var again, TimeSpan.FromSeconds(5)), "no second registration");
        Assert.Equal(name, again);
    }

    [Fact]
    public async Task Missing_watcher_refused_auth_taken_name_and_bad_address_leave_the_tray_inactive_without_throwing()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;

        using (var noWatcher = new FakeBus { WatcherPresent = false })
        {
            using var tray = new LinuxStatusNotifierTray(options: noWatcher.Options());
            var result = tray.Start(controller);
            Assert.False(result.Active);
            Assert.Equal("headless-noop", result.Backend);
            Assert.Empty(result.Warnings);
            Assert.Contains("StatusNotifierWatcher", result.Reason);
            Assert.False(tray.IsActive);
            Assert.True(noWatcher.WaitForConnection().Ended.Wait(TimeSpan.FromSeconds(5)), "the connection must be closed");
        }

        using (var rejecting = new FakeBus { RejectAuth = true })
        {
            using var tray = new LinuxStatusNotifierTray(options: rejecting.Options());
            var result = tray.Start(controller);
            Assert.False(result.Active);
            Assert.Empty(result.Warnings);
            Assert.NotNull(result.Reason);
        }

        using (var taken = new FakeBus { NameTaken = true })
        {
            using var tray = new LinuxStatusNotifierTray(options: taken.Options());
            Assert.False(tray.Start(controller).Active);
            Assert.Empty(taken.Registered);
        }

        foreach (var address in new[] { "tcp:host=example.org,port=1", "garbage", "unix:path=" + Path.Combine(Path.GetTempPath(), "no-such-bus-socket") })
        {
            using var tray = new LinuxStatusNotifierTray(options: new LinuxTrayOptions { BusAddress = address });
            var result = tray.Start(controller);
            Assert.False(result.Active);
            Assert.Empty(result.Warnings);
            Assert.False(string.IsNullOrEmpty(result.Reason));
        }

        using (var noConnect = new LinuxStatusNotifierTray(options: new LinuxTrayOptions { Connect = () => null }))
            Assert.False(noConnect.Start(controller).Active);
        using (var throwing = new LinuxStatusNotifierTray(options: new LinuxTrayOptions { Connect = () => throw new IOException("boom") }))
            Assert.False(throwing.Start(controller).Active);
    }

    [Fact]
    public async Task A_bus_that_never_answers_does_not_block_start()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus { SilentAuth = true };
        using var tray = new LinuxStatusNotifierTray(options: bus.Options(TimeSpan.FromMilliseconds(600)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = tray.Start(controller);
        Assert.False(result.Active);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), "Start took " + clock.Elapsed);
    }

    [Fact]
    public async Task An_oversized_message_closes_the_connection()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var bus = new FakeBus();
        using var tray = new LinuxStatusNotifierTray(options: bus.Options());
        Assert.True(tray.Start(controller).Active);
        var conn = bus.WaitForConnection();

        var head = new byte[16];
        head[0] = (byte)'l';
        head[1] = 4;
        head[3] = 1;
        BitConverter.TryWriteBytes(head.AsSpan(4), 20u * 1024 * 1024); // body: 20 MiB, over the limit of 16 MiB
        BitConverter.TryWriteBytes(head.AsSpan(8), 1u);
        conn.SendRaw(head);

        WaitFor(() => !tray.IsActive, "tray inactive after an oversized message");
        Assert.True(conn.Ended.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(16 * 1024 * 1024, DBusMessage.MaxMessageSize);
    }

    [Fact]
    public async Task A_truncated_message_or_garbage_closes_the_connection()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        foreach (var garbage in new[] { new byte[] { (byte)'l', 4, 0, 1, 0, 0 }, "this is not a D-Bus message at all"u8.ToArray() })
        {
            using var bus = new FakeBus();
            using var tray = new LinuxStatusNotifierTray(options: bus.Options());
            Assert.True(tray.Start(controller).Active);
            var conn = bus.WaitForConnection();
            conn.SendRaw(garbage);
            if (garbage.Length < 16) conn.Stream.Dispose();
            WaitFor(() => !tray.IsActive, "tray inactive after bad data");
            tray.Stop();
        }
    }

    [Fact]
    public async Task A_probe_alone_still_decides_when_no_bus_options_are_given()
    {
        var (host, controller) = await StartHostAsync();
        await using var _ = host;
        using var tray = new LinuxStatusNotifierTray(new Probe(true, true));
        var result = tray.Start(controller);
        Assert.True(result.Active);
        Assert.Equal("linux-dbus-sni", result.Backend);
        Assert.Equal(6, tray.LastMenu!.Items.Count);
        tray.Stop();
        Assert.False(tray.IsActive);
        using var none = new LinuxStatusNotifierTray(new Probe(true, false));
        Assert.Equal("headless-noop", none.Start(controller).Backend);
    }

    sealed class Probe(bool session, bool watcher) : IDBusSessionProbe
    {
        public bool HasDesktopSession() => session;
        public bool HasStatusNotifierWatcher() => watcher;
    }
}