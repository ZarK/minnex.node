using System.Collections.Concurrent;

namespace Minnex.Node.Host.Network;

/// <summary>Snapshot of a cancellation token paired with its monotonic 64-bit generation counter.</summary>
public readonly record struct ScopedSecurityToken(CancellationToken Token, long Generation);

/// <summary>
/// Thread-safe hub managing per-device, per-grant, per-share, inbound <c>AcceptCompute</c>, and per-outbound-peer
/// <see cref="CancellationTokenSource"/> instances paired with monotonic 64-bit generation counters (Spec §7.1).
/// Rotating a scope cancels all linked streams, semaphore waiters, and outbound transfers immediately and prevents
/// stale work from resurrecting after a rapid disable/re-enable cycle.
/// </summary>
public sealed class SecurityCancellationHub : IDisposable
{
    readonly Lock _gate = new();
    readonly Dictionary<string, ScopeSlot> _devices = new(StringComparer.Ordinal);
    readonly Dictionary<string, ScopeSlot> _grants = new(StringComparer.Ordinal);
    readonly Dictionary<string, ScopeSlot> _shares = new(StringComparer.Ordinal);
    readonly Dictionary<string, ScopeSlot> _outboundPeers = new(StringComparer.Ordinal);
    ScopeSlot _acceptCompute = new();
    bool _disposed;

    sealed class ScopeSlot
    {
        public long Generation { get; set; } = 1;
        public CancellationTokenSource Cts { get; set; } = new();
    }

    public ScopedSecurityToken DeviceToken(string deviceId) => GetToken(_devices, deviceId);
    public ScopedSecurityToken GrantToken(string grantId) => GetToken(_grants, grantId);
    public ScopedSecurityToken ShareToken(string shareKey) => GetToken(_shares, shareKey);
    public ScopedSecurityToken OutboundPeerToken(string peerId) => GetToken(_outboundPeers, peerId);

    public ScopedSecurityToken AcceptComputeToken()
    {
        lock (_gate)
        {
            return new ScopedSecurityToken(_acceptCompute.Cts.Token, _acceptCompute.Generation);
        }
    }

    public long GetDeviceGeneration(string deviceId) => GetGeneration(_devices, deviceId);
    public long GetGrantGeneration(string grantId) => GetGeneration(_grants, grantId);
    public long GetShareGeneration(string shareKey) => GetGeneration(_shares, shareKey);
    public long GetOutboundPeerGeneration(string peerId) => GetGeneration(_outboundPeers, peerId);

    public long AcceptComputeGeneration
    {
        get { lock (_gate) return _acceptCompute.Generation; }
    }

    public long CancelAndRotateDevice(string deviceId) => Rotate(_devices, deviceId);
    public long CancelAndRotateGrant(string grantId) => Rotate(_grants, grantId);
    public long CancelAndRotateShare(string shareKey) => Rotate(_shares, shareKey);
    public long CancelAndRotateOutboundPeer(string peerId) => Rotate(_outboundPeers, peerId);

    public long CancelAndRotateAcceptCompute()
    {
        CancellationTokenSource oldCts;
        long nextGen;
        lock (_gate)
        {
            oldCts = _acceptCompute.Cts;
            _acceptCompute.Generation++;
            nextGen = _acceptCompute.Generation;
            _acceptCompute.Cts = _disposed ? CreateCanceled() : new CancellationTokenSource();
        }
        SafeCancel(oldCts);
        return nextGen;
    }

    /// <summary>Cancels and rotates all active inbound gateway scopes (shares, devices, grants, and acceptCompute).</summary>
    public void CancelAllInboundGateway()
    {
        var toCancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            CollectAndRotateAllLocked(_devices, toCancel);
            CollectAndRotateAllLocked(_grants, toCancel);
            CollectAndRotateAllLocked(_shares, toCancel);
            toCancel.Add(_acceptCompute.Cts);
            _acceptCompute.Generation++;
            _acceptCompute.Cts = _disposed ? CreateCanceled() : new CancellationTokenSource();
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
    }

    /// <summary>Cancels and rotates all outbound peer scopes (for example when global <c>sendCompute</c> turns off).</summary>
    public void CancelAllOutboundPeers()
    {
        var toCancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            CollectAndRotateAllLocked(_outboundPeers, toCancel);
        }
        foreach (var cts in toCancel)
            SafeCancel(cts);
    }

    ScopedSecurityToken GetToken(Dictionary<string, ScopeSlot> map, string key)
    {
        lock (_gate)
        {
            if (!map.TryGetValue(key, out var slot))
            {
                slot = new ScopeSlot { Cts = _disposed ? CreateCanceled() : new CancellationTokenSource() };
                map[key] = slot;
            }
            return new ScopedSecurityToken(slot.Cts.Token, slot.Generation);
        }
    }

    long GetGeneration(Dictionary<string, ScopeSlot> map, string key)
    {
        lock (_gate)
        {
            return map.TryGetValue(key, out var slot) ? slot.Generation : 1;
        }
    }

    long Rotate(Dictionary<string, ScopeSlot> map, string key)
    {
        CancellationTokenSource? oldCts;
        long nextGen;
        lock (_gate)
        {
            if (!map.TryGetValue(key, out var slot))
            {
                slot = new ScopeSlot { Generation = 2, Cts = _disposed ? CreateCanceled() : new CancellationTokenSource() };
                map[key] = slot;
                return slot.Generation;
            }
            oldCts = slot.Cts;
            slot.Generation++;
            nextGen = slot.Generation;
            slot.Cts = _disposed ? CreateCanceled() : new CancellationTokenSource();
        }
        SafeCancel(oldCts);
        return nextGen;
    }

    void CollectAndRotateAllLocked(Dictionary<string, ScopeSlot> map, List<CancellationTokenSource> toCancel)
    {
        foreach (var slot in map.Values)
        {
            toCancel.Add(slot.Cts);
            slot.Generation++;
            slot.Cts = _disposed ? CreateCanceled() : new CancellationTokenSource();
        }
    }

    static CancellationTokenSource CreateCanceled()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();
        return cts;
    }

    static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        var toCancel = new List<CancellationTokenSource>();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var s in _devices.Values) toCancel.Add(s.Cts);
            foreach (var s in _grants.Values) toCancel.Add(s.Cts);
            foreach (var s in _shares.Values) toCancel.Add(s.Cts);
            foreach (var s in _outboundPeers.Values) toCancel.Add(s.Cts);
            toCancel.Add(_acceptCompute.Cts);
        }
        foreach (var cts in toCancel)
        {
            SafeCancel(cts);
        }
    }
}
