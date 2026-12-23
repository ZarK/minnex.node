using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace Minnex.Node.Host.Tray.DBus;

/// <summary>
/// A minimal D-Bus client over a byte stream: EXTERNAL authentication, method calls with replies, signals, and exported objects.
/// A dedicated background thread reads the stream. Every read and loop is bounded; bad input closes the connection and never throws to callers of the thread.
/// </summary>
public sealed class DBusConnection : IDisposable
{
    public const string BusName = "org.freedesktop.DBus";
    public const string BusPath = "/org/freedesktop/DBus";

    readonly Stream _stream;
    readonly object _writeLock = new();
    readonly ConcurrentDictionary<uint, TaskCompletionSource<DBusMessage>> _pending = new();
    readonly ConcurrentDictionary<string, DBusExportedObject> _objects = new();
    uint _serial;
    int _closed;
    Thread? _thread;

    DBusConnection(Stream stream) => _stream = stream;

    /// <summary>The unique name that the bus gave this connection (set by <see cref="Hello"/>).</summary>
    public string? UniqueName { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Raised once, on the reader thread or the closing thread, when the connection ends.</summary>
    public event Action? Closed;

    /// <summary>Raised on the reader thread for every signal that the bus sends to this connection.</summary>
    public event Action<DBusMessage>? SignalReceived;

    /// <summary>Opens a socket to the bus address. Returns <c>null</c> when the address is unusable or the connect fails.</summary>
    public static Stream? ConnectSocket(DBusEndpoint endpoint, TimeSpan timeout)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var cts = new CancellationTokenSource(timeout);
            socket.ConnectAsync(endpoint.ToEndPoint(), cts.Token).AsTask().Wait(timeout + TimeSpan.FromMilliseconds(200));
            if (!socket.Connected) { socket.Dispose(); return null; }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Runs the EXTERNAL authentication on the stream and starts the reader thread. The stream is closed after <paramref name="timeout"/>
    /// when the handshake has not finished. Throws <see cref="DBusException"/> when the server refuses.
    /// </summary>
    public static DBusConnection Open(Stream stream, string? uid, TimeSpan timeout)
    {
        var connection = new DBusConnection(stream);
        try
        {
            using var guard = new Timer(_ => connection.Close(), null, timeout, Timeout.InfiniteTimeSpan);
            connection.Authenticate(uid);
        }
        catch (Exception e) when (e is not DBusException)
        {
            connection.Close();
            throw new DBusException("Authentication failed: " + e.Message);
        }
        catch
        {
            connection.Close();
            throw;
        }

        connection._thread = new Thread(connection.ReadLoop) { IsBackground = true, Name = "dbus-reader" };
        connection._thread.Start();
        return connection;
    }

    void Authenticate(string? uid)
    {
        _stream.Write(Encoding.ASCII.GetBytes("\0" + AuthLine(uid)));
        _stream.Flush();
        // Without an initial response the server asks for one with DATA. An empty DATA reply means
        // "use the credentials of the socket". Allow a few rounds, then give up.
        for (var round = 0; round < 4; round++)
        {
            var line = ReadLine();
            switch (ReplyFor(line))
            {
                case null:
                    _stream.Write(Encoding.ASCII.GetBytes("BEGIN\r\n"));
                    _stream.Flush();
                    return;
                case { } reply:
                    _stream.Write(Encoding.ASCII.GetBytes(reply));
                    _stream.Flush();
                    break;
            }
        }

        throw new DBusException("The bus did not finish authentication.");
    }

    /// <summary>
    /// The first SASL line. With a uid it carries the hex uid as the initial response. Without one it ends right
    /// after the mechanism name (no trailing space), and the server then asks with DATA.
    /// </summary>
    internal static string AuthLine(string? uid) => string.IsNullOrEmpty(uid)
        ? "AUTH EXTERNAL\r\n"
        : "AUTH EXTERNAL " + Convert.ToHexStringLower(Encoding.ASCII.GetBytes(uid)) + "\r\n";

    /// <summary>
    /// The client answer to one server line during EXTERNAL authentication: null after OK (send BEGIN), an empty
    /// DATA line for a DATA challenge. Throws <see cref="DBusException"/> for REJECTED, ERROR or an unknown line.
    /// </summary>
    internal static string? ReplyFor(string serverLine)
    {
        if (serverLine == "OK" || serverLine.StartsWith("OK ", StringComparison.Ordinal)) return null;
        if (serverLine == "DATA" || serverLine.StartsWith("DATA ", StringComparison.Ordinal)) return "DATA\r\n";
        throw new DBusException("The bus refused authentication.");
    }

    string ReadLine()
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        for (var i = 0; i < 1024; i++)
        {
            if (_stream.Read(one, 0, 1) != 1) throw new DBusException("The bus closed the connection during authentication.");
            if (one[0] == (byte)'\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)one[0]);
        }

        throw new DBusException("Authentication line is too long.");
    }

    /// <summary>Exports an object. Method calls to its path are answered on the reader thread.</summary>
    public void Export(DBusExportedObject obj) => _objects[obj.Path] = obj;

    /// <summary>Sends the message with a new serial number and without waiting for a reply.</summary>
    public uint Send(DBusMessage message) => Send(message, null);

    uint Send(DBusMessage message, TaskCompletionSource<DBusMessage>? waiter)
    {
        if (IsClosed) throw new DBusException("The connection is closed.");
        try
        {
            lock (_writeLock)
            {
                message.Serial = ++_serial;
                if (waiter is not null) _pending[message.Serial] = waiter;
                var bytes = message.Serialize();
                _stream.Write(bytes);
                _stream.Flush();
                return message.Serial;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or NotSupportedException)
        {
            Close();
            throw new DBusException("Could not write to the bus: " + e.Message);
        }
    }

    /// <summary>Calls a method and waits for its reply. Throws <see cref="DBusException"/> for a D-Bus error, a timeout, or a closed connection.</summary>
    public DBusMessage Call(DBusMessage call, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<DBusMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint serial = 0;
        try
        {
            serial = Send(call, tcs);
            if (!tcs.Task.Wait(timeout)) throw new DBusException("The bus did not answer in time.");
            var reply = tcs.Task.Result;
            if (reply.Type == DBusMessageType.Error)
            {
                var text = reply.Signature.StartsWith('s') ? reply.BodyReader().ReadString() : "";
                throw new DBusException($"{reply.ErrorName}: {text}", reply.ErrorName);
            }

            return reply;
        }
        catch (AggregateException e) when (e.InnerException is DBusException inner)
        {
            throw inner;
        }
        finally
        {
            if (serial != 0) _pending.TryRemove(serial, out _);
        }
    }

    /// <summary>Calls <c>org.freedesktop.DBus.Hello</c> and stores the unique name.</summary>
    public string Hello(TimeSpan timeout)
    {
        var reply = Call(DBusMessage.Call(BusName, BusPath, BusName, "Hello"), timeout);
        UniqueName = reply.BodyReader().ReadString();
        return UniqueName;
    }

    public bool NameHasOwner(string name, TimeSpan timeout)
    {
        var reply = Call(DBusMessage.Call(BusName, BusPath, BusName, "NameHasOwner", "s", w => w.WriteString(name)), timeout);
        return reply.BodyReader().ReadBool();
    }

    /// <summary>Requests a well-known name. Returns <c>true</c> when this connection now owns it.</summary>
    public bool RequestName(string name, TimeSpan timeout)
    {
        var reply = Call(DBusMessage.Call(BusName, BusPath, BusName, "RequestName", "su", w => { w.WriteString(name); w.WriteUInt32(0); }), timeout);
        return reply.BodyReader().ReadUInt32() == 1;
    }

    public void AddMatch(string rule, TimeSpan timeout)
        => Call(DBusMessage.Call(BusName, BusPath, BusName, "AddMatch", "s", w => w.WriteString(rule)), timeout);

    /// <summary>Closes the stream and waits briefly for the reader thread. Safe to call more than once.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _stream.Dispose(); } catch { /* already closed */ }
        foreach (var pair in _pending)
            if (_pending.TryRemove(pair.Key, out var tcs))
                tcs.TrySetException(new DBusException("The connection is closed."));
        try { Closed?.Invoke(); } catch { /* a handler must not break the close */ }
    }

    public void Dispose()
    {
        Close();
        var t = _thread;
        if (t is not null && t != Thread.CurrentThread) t.Join(TimeSpan.FromSeconds(1));
    }

    void ReadLoop()
    {
        try
        {
            while (!IsClosed)
            {
                var message = DBusMessage.ReadFrom(_stream);
                Dispatch(message);
            }
        }
        catch
        {
            // End of stream, a bad message, or a closed stream: the connection ends. Nothing reaches the host.
        }
        finally
        {
            Close();
        }
    }

    void Dispatch(DBusMessage message)
    {
        switch (message.Type)
        {
            case DBusMessageType.MethodReturn or DBusMessageType.Error:
                if (message.ReplySerial is { } rs && _pending.TryRemove(rs, out var tcs)) tcs.TrySetResult(message);
                break;
            case DBusMessageType.Signal:
                try { SignalReceived?.Invoke(message); } catch { /* a handler must not break the reader */ }
                break;
            case DBusMessageType.MethodCall:
                DispatchCall(message);
                break;
        }
    }

    void DispatchCall(DBusMessage call)
    {
        DBusResult result;
        if (call.Path is not null && _objects.TryGetValue(call.Path, out var obj))
        {
            try { result = obj.Handle(call); }
            catch (Exception e) { result = DBusResult.Error("org.freedesktop.DBus.Error.Failed", e.Message); }
        }
        else
        {
            result = DBusResult.Error("org.freedesktop.DBus.Error.UnknownObject", "No object at " + call.Path);
        }

        if ((call.Flags & DBusMessage.FlagNoReplyExpected) != 0) return;
        try { Send(result.ToMessage(call)); } catch (DBusException) { /* the connection is closed */ }
    }
}