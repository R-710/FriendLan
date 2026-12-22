using System.Collections.Concurrent;

namespace FriendLan;

// All routes are contained in a single /24. Nothing is forwarded into the user's physical LAN or Internet.
public sealed class PacketRouter(bool host, string localIp)
{
    private readonly uint _local = Ipv4Packet.Address(localIp);
    private readonly uint _network = Ipv4Packet.Address(localIp) & 0xFFFFFF00;
    private readonly ConcurrentDictionary<uint, PeerLink> _peers = new();
    private readonly ConcurrentDictionary<uint, PeerLink> _direct = new();
    private long _directSent, _relayedSent;
    public (long Direct, long ViaHost) PathCounters => (Interlocked.Read(ref _directSent), Interlocked.Read(ref _relayedSent));
    private long _sent, _received, _dropped;
    public (long Sent, long Received, long Dropped) Counters => (Interlocked.Read(ref _sent), Interlocked.Read(ref _received), Interlocked.Read(ref _dropped));
    public event Action<byte[]>? Deliver;

    public void Add(string ip, PeerLink peer)
    {
        uint address = Ipv4Packet.Address(ip);
        if (!Ipv4Packet.IsMember(address, _network) || address == _local || (!host && (address & 255) != 1))
            throw new ArgumentException("Недопустимый маршрут участника.");
        if (!_peers.TryAdd(address, peer)) throw new InvalidOperationException("Этот IP уже занят.");
        peer.Packet += data => FromPeer(address, peer, data);
    }

    public void Remove(string ip) => _peers.TryRemove(Ipv4Packet.Address(ip), out _);
    public void AddDirect(string ip, PeerLink link)
    {
        uint address = Ipv4Packet.Address(ip);
        if (host || !Ipv4Packet.IsMember(address, _network) || address == _local || (address & 255) == 1)
            throw new ArgumentException("Недопустимый прямой маршрут.");
        if (!_direct.TryAdd(address, link)) throw new InvalidOperationException("Прямой маршрут уже существует.");
        link.Packet += data =>
        {
            if (!_direct.TryGetValue(address, out var active) || !ReferenceEquals(active, link) || !link.IsOpen ||
                !Ipv4Packet.TryRead(data, out uint src, out uint dst) || src != address || dst != _local)
            { Interlocked.Increment(ref _dropped); return; }
            Interlocked.Add(ref _received, data.Length); Deliver?.Invoke(data);
        };
    }
    public void RemoveDirect(string ip, PeerLink expected)
    {
        uint address = Ipv4Packet.Address(ip);
        if (_direct.TryGetValue(address, out var active) && ReferenceEquals(active, expected)) _direct.TryRemove(address, out _);
    }
    public bool HasDirect(string ip) => _direct.TryGetValue(Ipv4Packet.Address(ip), out var link) && link.IsOpen;
    public int ActiveDirectCount => _direct.Count(p => p.Value.IsOpen);
    public string PathTo(string ip)
    {
        uint address = Ipv4Packet.Address(ip);
        if (address == _local) return "этот компьютер";
        if (host) return _peers.TryGetValue(address, out var hosted) && hosted.IsOpen ? "напрямую" : "нет соединения";
        if (_direct.TryGetValue(address, out var direct) && direct.IsOpen) return "напрямую";
        bool hubOpen = _peers.TryGetValue(_network + 1, out var hub) && hub.IsOpen;
        return (address & 255) == 1 ? (hubOpen ? "напрямую к ведущему" : "нет соединения с ведущим") :
            hubOpen ? "через ведущего" : "нет доступного маршрута";
    }
    public void FromAdapter(byte[] data)
    {
        if (!Ipv4Packet.TryRead(data, out uint src, out uint dst) || src != _local || !Ipv4Packet.IsMember(dst, _network) || dst == _local)
        { Interlocked.Increment(ref _dropped); return; }
        if (!host && _direct.TryGetValue(dst, out var direct) && direct.Send(data))
        { Interlocked.Add(ref _sent, data.Length); Interlocked.Add(ref _directSent, data.Length); return; }
        if (Forward(host ? dst : _network + 1, data))
        {
            if (host || (dst & 255) == 1) Interlocked.Add(ref _directSent, data.Length);
            else Interlocked.Add(ref _relayedSent, data.Length);
        }
    }

    private void FromPeer(uint peer, PeerLink link, byte[] data)
    {
        // Removed/disconnected invitations cannot continue injecting packets into the network.
        if (!_peers.TryGetValue(peer, out var active) || !ReferenceEquals(active, link) || !Ipv4Packet.TryRead(data, out uint src, out uint dst) ||
            !Ipv4Packet.IsMember(src, _network) || !Ipv4Packet.IsMember(dst, _network) ||
            src == _local || (host && src != peer) || (!host && dst != _local))
        { Interlocked.Increment(ref _dropped); return; }
        Interlocked.Add(ref _received, data.Length);
        if (dst == _local) Deliver?.Invoke(data);
        else if (dst != src) { if (Forward(dst, data)) Interlocked.Add(ref _relayedSent, data.Length); }
        else Interlocked.Increment(ref _dropped);
    }

    private bool Forward(uint nextHop, byte[] data)
    {
        if (_peers.TryGetValue(nextHop, out var peer) && peer.Send(data)) { Interlocked.Add(ref _sent, data.Length); return true; }
        Interlocked.Increment(ref _dropped); return false;
    }
}
