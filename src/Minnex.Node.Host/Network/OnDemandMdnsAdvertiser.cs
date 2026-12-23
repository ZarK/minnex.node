using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Minnex.Node.Host.Network;

/// <summary>Advertisement payload broadcast via mDNS strictly while a pairing window is open.</summary>
public sealed record MdnsAdvertisement(
    string ComputerName,
    string GatewayUrl,
    int Port,
    string OsSummary,
    string HardwareSummary,
    IReadOnlyList<string> Apps);

/// <summary>
/// On-demand mDNS broadcaster (RFC 6762 / DNS-SD <c>_minnex._tcp.local</c>).
/// Opens zero sockets and sends zero multicast packets when inactive; only activates during an explicit pairing window
/// and closes immediately when the window closes, expires, or locks out.
/// </summary>
public sealed class OnDemandMdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_minnex._tcp.local";
    public static readonly IPEndPoint MulticastEndPoint = new(IPAddress.Parse("224.0.0.251"), 5353);

    readonly Action<byte[]>? _packetSink;
    readonly Lock _gate = new();
    UdpClient? _udp;
    bool _active;

    public OnDemandMdnsAdvertiser(Action<byte[]>? packetSink = null)
    {
        _packetSink = packetSink;
    }

    public bool IsActive
    {
        get { lock (_gate) return _active; }
    }

    public int PacketsSent { get; private set; }

    public void Start(MdnsAdvertisement advertisement)
    {
        ArgumentNullException.ThrowIfNull(advertisement);
        var packet = BuildAnnouncementPacket(advertisement);
        lock (_gate)
        {
            _active = true;
            SendLocked(packet);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _active = false;
            _udp?.Dispose();
            _udp = null;
        }
    }

    public void Dispose() => Stop();

    void SendLocked(byte[] packet)
    {
        if (_packetSink is not null)
        {
            _packetSink(packet);
            PacketsSent++;
            return;
        }

        try
        {
            _udp ??= new UdpClient(AddressFamily.InterNetwork);
            _udp.Send(packet, packet.Length, MulticastEndPoint);
            PacketsSent++;
        }
        catch (SocketException)
        {
            // Isolated/loopback-only networks may disallow multicast; pairing still works directly via QR/URL.
        }
    }

    /// <summary>Encodes an RFC 6762 unsolicited DNS-SD response packet with PTR, SRV, and TXT records.</summary>
    public static byte[] BuildAnnouncementPacket(MdnsAdvertisement ad)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[0..2], 0);      // Transaction ID = 0 (mDNS)
        BinaryPrimitives.WriteUInt16BigEndian(header[2..4], 0x8400); // Standard response, authoritative
        BinaryPrimitives.WriteUInt16BigEndian(header[4..6], 0);      // Questions = 0
        BinaryPrimitives.WriteUInt16BigEndian(header[6..8], 3);      // Answers = 3 (PTR, SRV, TXT)
        BinaryPrimitives.WriteUInt16BigEndian(header[8..10], 0);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..12], 0);
        ms.Write(header);

        var instanceLabel = SanitizeDnsLabel(ad.ComputerName);
        var instanceName = $"{instanceLabel}.{ServiceType}";
        var hostTarget = $"{SanitizeDnsLabel(Environment.MachineName)}.local";

        // 1. PTR record: _minnex._tcp.local -> <instance>._minnex._tcp.local
        var ptrData = EncodeDnsName(instanceName);
        WriteRecord(ms, ServiceType, type: 12, ttl: 120, ptrData);

        // 2. SRV record: <instance>._minnex._tcp.local -> port + host
        using (var srv = new MemoryStream())
        {
            Span<byte> srvHead = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[0..2], 0); // priority
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[2..4], 0); // weight
            BinaryPrimitives.WriteUInt16BigEndian(srvHead[4..6], (ushort)ad.Port);
            srv.Write(srvHead);
            srv.Write(EncodeDnsName(hostTarget));
            WriteRecord(ms, instanceName, type: 33, ttl: 120, srv.ToArray());
        }

        // 3. TXT record: computer name, gateway URL, OS, hardware, available apps
        using (var txt = new MemoryStream())
        {
            WriteTxtPair(txt, "name", ad.ComputerName);
            WriteTxtPair(txt, "url", ad.GatewayUrl);
            WriteTxtPair(txt, "os", ad.OsSummary);
            WriteTxtPair(txt, "hw", ad.HardwareSummary);
            WriteTxtPair(txt, "apps", string.Join(",", ad.Apps));
            WriteRecord(ms, instanceName, type: 16, ttl: 120, txt.ToArray());
        }

        return ms.ToArray();
    }

    static void WriteRecord(Stream stream, string name, ushort type, uint ttl, byte[] rdata)
    {
        stream.Write(EncodeDnsName(name));
        Span<byte> meta = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(meta[0..2], type);
        BinaryPrimitives.WriteUInt16BigEndian(meta[2..4], 0x0001); // Class IN
        BinaryPrimitives.WriteUInt32BigEndian(meta[4..8], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(meta[8..10], (ushort)rdata.Length);
        stream.Write(meta);
        stream.Write(rdata);
    }

    static byte[] EncodeDnsName(string name)
    {
        using var ms = new MemoryStream();
        foreach (var raw in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(raw);
            var len = Math.Min(bytes.Length, 63);
            ms.WriteByte((byte)len);
            ms.Write(bytes, 0, len);
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    static void WriteTxtPair(Stream stream, string key, string value)
    {
        var bytes = Encoding.UTF8.GetBytes($"{key}={value}");
        var len = Math.Min(bytes.Length, 255);
        stream.WriteByte((byte)len);
        stream.Write(bytes, 0, len);
    }

    static string SanitizeDnsLabel(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or ' ') sb.Append(ch);
        }
        var result = sb.ToString().Trim();
        if (result.Length == 0) return "Minnex";
        return result.Length > 60 ? result[..60] : result;
    }
}
