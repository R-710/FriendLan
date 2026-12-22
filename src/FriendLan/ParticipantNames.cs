using System.Text.Json;

namespace FriendLan;

public sealed record ParticipantEntry(string Ip, string Name);
public sealed record ParticipantView(string Ip, string Name, string State, bool IsLocal, bool IsHost);

// The host owns the roster; each direct peer may change only its own display name.
public sealed class ParticipantNames
{
    public const int MaxControlBytes = 65_536;
    private sealed record Message(int Version, string Kind, string? Name = null, ParticipantEntry[]? Members = null);
    private sealed class NamedPeer(PeerLink link, string name) { public PeerLink Link { get; } = link; public string Name = name; }
    private readonly object _gate = new();
    private readonly Dictionary<string, NamedPeer> _peers = new(StringComparer.Ordinal);
    private ParticipantEntry[] _roster = [];
    private readonly string _localIp, _hostIp;
    private readonly bool _host;
    private readonly uint _network;
    private string _localName;
    public string LocalName { get { lock (_gate) return _localName; } }
    public event Action<string>? Warning;

    public ParticipantNames(bool host, string localIp, string name)
    {
        _host = host; _localIp = localIp; _localName = ClientName.Normalize(name);
        _network = Ipv4Packet.Address(localIp) & 0xFFFFFF00;
        _hostIp = localIp[..(localIp.LastIndexOf('.') + 1)] + "1";
    }

    public ParticipantView[] Views
    {
        get
        {
            lock (_gate)
            {
                var result = new List<ParticipantView> { new(_localIp, _localName, "вы", true, _host) };
                result.AddRange(_peers.Select(p => new ParticipantView(p.Key, p.Value.Name, p.Value.Link.State, false, p.Key == _hostIp)));
                if (!_host)
                    result.AddRange(_roster.Where(p => p.Ip != _localIp && !_peers.ContainsKey(p.Ip))
                        .Select(p => new ParticipantView(p.Ip, p.Name, "через ведущего", false, p.Ip == _hostIp)));
                return result.OrderBy(p => Ipv4Packet.Address(p.Ip)).ToArray();
            }
        }
    }

    public void Add(string ip, PeerLink link, string? initialName)
    {
        if (!Ipv4Packet.IsMember(Ipv4Packet.Address(ip), _network) || ip == _localIp || (!_host && ip != _hostIp))
            throw new ArgumentException("Недопустимый адрес участника.");
        var named = new NamedPeer(link, ClientName.FromOptional(initialName));
        lock (_gate) _peers.Add(ip, named);
        link.ControlOpened += () =>
        {
            if (!IsCurrent(ip, named)) return;
            SendIdentity(link);
            if (_host) BroadcastRoster();
        };
        link.ControlReceived += data => Receive(ip, named, data);
        link.Status += _ => { if (_host && IsCurrent(ip, named)) BroadcastRoster(); };
        if (link.IsControlOpen) { SendIdentity(link); if (_host) BroadcastRoster(); }
    }

    public void SetPeerName(string ip, string? name)
    {
        string validated = ClientName.FromOptional(name);
        lock (_gate) { if (_peers.TryGetValue(ip, out var peer)) peer.Name = validated; }
        if (_host) BroadcastRoster();
    }

    public void Remove(string ip, bool broadcast = true)
    {
        lock (_gate) _peers.Remove(ip);
        if (_host && broadcast) BroadcastRoster();
    }

    public void Rename(string name)
    {
        string validated = ClientName.Normalize(name);
        PeerLink[] links;
        lock (_gate) { _localName = validated; links = _peers.Values.Select(p => p.Link).ToArray(); }
        foreach (var link in links) SendIdentity(link);
        if (_host) BroadcastRoster();
    }

    private bool IsCurrent(string ip, NamedPeer peer)
    { lock (_gate) return _peers.TryGetValue(ip, out var current) && ReferenceEquals(current, peer); }

    private void SendIdentity(PeerLink link) => link.SendControl(JsonSerializer.SerializeToUtf8Bytes(new Message(1, "identity", LocalName)));

    private void Receive(string ip, NamedPeer peer, byte[] data)
    {
        if (!IsCurrent(ip, peer) || data.Length > MaxControlBytes) return;
        try
        {
            var message = JsonSerializer.Deserialize<Message>(data) ?? throw new FormatException("Пустое сообщение имён.");
            if (message.Kind?.StartsWith("mesh-", StringComparison.Ordinal) == true) return;
            if (message.Version != 1) throw new FormatException("Неизвестная версия списка участников.");
            switch (message.Kind)
            {
                case "identity":
                    if (message.Name == null || message.Members != null) throw new FormatException("Некорректное имя участника.");
                    string name = ClientName.Normalize(message.Name);
                    lock (_gate) { if (IsCurrent(ip, peer)) peer.Name = name; }
                    if (_host) BroadcastRoster();
                    break;
                case "roster":
                    if (_host || ip != _hostIp) throw new FormatException("Список участников может отправлять только ведущий.");
                    var members = ValidateRoster(message.Members, _network, _hostIp);
                    lock (_gate) { if (IsCurrent(ip, peer)) _roster = members; }
                    break;
                default: throw new FormatException("Неизвестное сообщение имён.");
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        { Warning?.Invoke("Пропущено некорректное сообщение имён от " + ip + ": " + ex.Message); }
    }

    private static ParticipantEntry[] ValidateRoster(ParticipantEntry[]? members, uint network, string hostIp)
    {
        if (members == null || members.Length is < 1 or > 254) throw new FormatException("Некорректный размер списка участников.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var validated = new List<ParticipantEntry>();
        foreach (var member in members)
        {
            if (member == null || !System.Net.IPAddress.TryParse(member.Ip, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != member.Ip ||
                !Ipv4Packet.IsMember(Ipv4Packet.Address(member.Ip), network) || !seen.Add(member.Ip))
                throw new FormatException("Некорректный адрес в списке участников.");
            validated.Add(new(member.Ip, ClientName.Normalize(member.Name)));
        }
        if (!seen.Contains(hostIp)) throw new FormatException("В списке отсутствует ведущий.");
        return validated.ToArray();
    }

    private void BroadcastRoster()
    {
        ParticipantEntry[] members; PeerLink[] links;
        lock (_gate)
        {
            members = new[] { new ParticipantEntry(_localIp, _localName) }.Concat(_peers.Where(p => p.Value.Link.IsOpen)
                .Select(p => new ParticipantEntry(p.Key, p.Value.Name))).ToArray();
            links = _peers.Values.Select(p => p.Link).ToArray();
        }
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new Message(1, "roster", Members: members));
        foreach (var link in links) link.SendControl(data);
    }
}
