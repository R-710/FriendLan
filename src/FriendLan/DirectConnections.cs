using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace FriendLan;

// Signaling is relayed by the authenticated lobby links. IP packets use independent peer links.
public sealed class DirectConnections : IAsyncDisposable
{
    public const int MaxGuests = 16;
    private sealed record Signal(int Version, Guid Network, string Kind, string? From = null, string? To = null,
        Guid Attempt = default, string? Sdp = null, bool Offerer = false, bool Force = false);
    private sealed record Input(string Ip, PeerLink? Link, byte[]? Data, string? Command = null);
    private sealed record Pair(string A, string B, Guid Attempt);
    private sealed class Pending(PeerLink link, Guid attempt, bool offerer)
    {
        public PeerLink Link { get; } = link;
        public Guid Attempt { get; } = attempt;
        public bool Offerer { get; } = offerer;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
    private readonly bool _host;
    private readonly Guid _networkId;
    private readonly string _localIp, _hostIp, _stun;
    private readonly Action<string>? _diagnostic;
    private readonly uint _network;
    private readonly PacketRouter _router;
    private readonly ConcurrentDictionary<string, PeerLink> _hubs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    // These two collections are used only by the serial signaling pump.
    private readonly HashSet<string> _capable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Pair> _pairs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Task> _operations = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Input> _inbox = Channel.CreateBounded<Input>(new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _pump;
    private volatile bool _enabled;
    public bool Enabled => _enabled;
    public Guid? AttemptFor(string ip) => _pending.TryGetValue(ip, out var peer) ? peer.Attempt : null;
    public event Action<string>? Log;
    public string[] Diagnostics => _pending.OrderBy(p => Ipv4Packet.Address(p.Key))
        .Select(p => $"Прямой канал {p.Key}, попытка {p.Value.Attempt}: {p.Value.Link.Diagnostics}").ToArray();

    public DirectConnections(bool host, Guid networkId, string localIp, PacketRouter router, string stun, bool enabled = true, Action<string>? diagnostic = null)
    {
        _diagnostic = diagnostic;
        _host = host; _networkId = networkId; _localIp = localIp; _router = router; _stun = stun; _enabled = enabled;
        _network = Ipv4Packet.Address(localIp) & 0xFFFFFF00;
        _hostIp = localIp[..(localIp.LastIndexOf('.') + 1)] + "1";
        _pump = Task.Run(PumpAsync);
    }

    public string DetailedDiagnostics() => string.Join("\n\n", _pending.OrderBy(p => Ipv4Packet.Address(p.Key))
        .Select(p => $"Direct remote={p.Key}; attempt={p.Value.Attempt}; offerer={p.Value.Offerer}\n" + p.Value.Link.DetailedDiagnostics()));
    public string[] DiagnosticAddresses => _pending.Values.SelectMany(p => p.Link.DiagnosticAddresses).Distinct().ToArray();

    public void AddHub(string ip, PeerLink link)
    {
        if (!ValidAddress(ip) || ip == _localIp || (!_host && ip != _hostIp)) throw new ArgumentException("Некорректный адрес координации.");
        if (!_hubs.TryAdd(ip, link)) throw new InvalidOperationException("Канал координации уже зарегистрирован.");
        link.ControlReceived += data => Queue(new Input(ip, link, data));
        link.ControlOpened += () => Queue(new Input(ip, link, null, "open"));
        link.Status += _ =>
        {
            if (link.HasFailed) Queue(new Input(ip, link, null, "offline"));
            else if (link.IsOpen && link.IsControlOpen) Queue(new Input(ip, link, null, "ready"));
        };
        if (link.IsControlOpen) Queue(new Input(ip, link, null, "open"));
    }

    public void RemoveHub(string ip, PeerLink expected)
    {
        if (_hubs.TryGetValue(ip, out var active) && ReferenceEquals(active, expected))
        { _hubs.TryRemove(ip, out _); Queue(new Input(ip, null, null, "remove")); }
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        Queue(new Input(_localIp, null, null, "toggle"));
    }
    public void Retry()
    {
        if (!_host && (!_hubs.TryGetValue(_hostIp, out var hub) || !hub.IsControlOpen))
        { Log?.Invoke("Для нового обмена параметрами нужен подключённый ведущий. Уже установленные прямые каналы продолжают работать."); return; }
        Queue(new Input(_localIp, null, null, "retry"));
    }

    public string DetailFor(string ip)
    {
        if (!_enabled) return "прямые соединения выключены";
        if (_pending.TryGetValue(ip, out var peer)) return peer.Link.IsOpen ? "прямой канал установлен" :
            peer.Link.HasFailed ? "прямой UDP-канал недоступен" : "поиск прямого пути";
        return "";
    }

    private void Queue(Input input)
    {
        if (!_stop.IsCancellationRequested && !_inbox.Writer.TryWrite(input))
            Log?.Invoke("Очередь прямых соединений заполнена; нажмите «Повторить прямые» после завершения текущих попыток.");
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var input in _inbox.Reader.ReadAllAsync(_stop.Token))
            {
                try { Process(input); }
                catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or IOException)
                { Log?.Invoke("Служебное сообщение прямых соединений отклонено: " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void Process(Input input)
    {
        if (input.Command is "toggle" or "retry")
        {
            if (_host)
            {
                foreach (var key in _pairs.Keys.ToArray()) RemovePair(key);
                if (_enabled) MakePairs();
            }
            else
            {
                if (!_enabled) foreach (var key in _pending.Keys) RemovePending(key);
                SendHub(new Signal(1, _networkId, _enabled ? "mesh-hello" : "mesh-disabled", To: _hostIp, Force: true));
            }
            return;
        }
        if (input.Command == "remove") { if (_host) DropMember(input.Ip); return; }
        if (!_hubs.TryGetValue(input.Ip, out var registered) || !ReferenceEquals(registered, input.Link)) return;
        if (input.Command == "offline")
        {
            if (_host) Log?.Invoke("Канал координации с " + input.Ip + " недоступен; уже установленные прямые пары не отзываются.");
            return;
        }
        if (input.Command is "open" or "ready")
        {
            if (!_host) SendHub(new Signal(1, _networkId, _enabled ? "mesh-hello" : "mesh-disabled", To: _hostIp));
            else if (_enabled) MakePairs();
            return;
        }
        if (input.Data == null || input.Data.Length > ParticipantNames.MaxControlBytes) return;
        var signal = JsonSerializer.Deserialize<Signal>(input.Data);
        if (signal?.Kind?.StartsWith("mesh-", StringComparison.Ordinal) != true) return;
        if (signal.Version != 1 || signal.Network != _networkId) throw new FormatException("Чужая сеть или версия сообщения.");
        _diagnostic?.Invoke($"MESH network={_networkId}; receivedFrom={input.Ip}; kind={signal.Kind}; from={signal.From}; to={signal.To}; attempt={signal.Attempt}");
        if (_host) ProcessAtHost(input.Ip, signal);
        else ProcessAtGuest(signal);
    }

    private void ProcessAtHost(string source, Signal signal)
    {
        if (signal.Kind == "mesh-disabled") { DropMember(source); return; }
        if (signal.Kind == "mesh-hello")
        {
            if (signal.To != _hostIp) throw new FormatException("Неверный адрес координатора.");
            if (!_capable.Contains(source) && _capable.Count >= MaxGuests)
            { Log?.Invoke($"Для {source} оставлена передача через ведущего: лимит {MaxGuests} участников прямой сети."); return; }
            _capable.Add(source);
            if (signal.Force) foreach (var key in _pairs.Where(p => p.Value.A == source || p.Value.B == source).Select(p => p.Key).ToArray()) RemovePair(key);
            if (_enabled) MakePairs();
            return;
        }
        if (signal.Kind is not ("mesh-offer" or "mesh-answer")) throw new FormatException("Недопустимая команда участника.");
        if (!ValidAddress(signal.To) || source == signal.To || !_capable.Contains(source) || !_capable.Contains(signal.To!))
            throw new FormatException("Участник прямой пары не зарегистрирован.");
        if (!_pairs.TryGetValue(Key(source, signal.To!), out var pair) || pair.Attempt != signal.Attempt) return;
        if ((signal.Kind == "mesh-offer" && source != pair.A) || (signal.Kind == "mesh-answer" && source != pair.B))
            throw new FormatException("Неверная роль отправителя SDP.");
        ValidateSdp(signal.Sdp);
        // Never trust a sender address supplied in client JSON.
        SendTo(signal.To!, signal with { From = source });
    }

    private void MakePairs()
    {
        var active = _capable.Where(ip => _hubs.TryGetValue(ip, out var link) && link.IsControlOpen && link.IsOpen)
            .OrderBy(Ipv4Packet.Address).ToArray();
        for (int i = 0; i < active.Length; i++)
            for (int j = i + 1; j < active.Length; j++)
            {
                string key = Key(active[i], active[j]);
                if (_pairs.ContainsKey(key)) continue;
                var pair = new Pair(active[i], active[j], Guid.NewGuid());
                _pairs.Add(key, pair);
                // Answerer is notified first; its subsequent offer arrives on the same ordered hub channel.
                SendTo(pair.B, new Signal(1, _networkId, "mesh-pair", pair.A, pair.B, pair.Attempt));
                SendTo(pair.A, new Signal(1, _networkId, "mesh-pair", pair.B, pair.A, pair.Attempt, Offerer: true));
            }
    }

    private void DropMember(string ip)
    {
        _capable.Remove(ip);
        foreach (var key in _pairs.Where(p => p.Value.A == ip || p.Value.B == ip).Select(p => p.Key).ToArray()) RemovePair(key);
    }
    private void RemovePair(string key)
    {
        if (!_pairs.Remove(key, out var pair)) return;
        SendTo(pair.A, new Signal(1, _networkId, "mesh-remove", pair.B, pair.A, pair.Attempt));
        SendTo(pair.B, new Signal(1, _networkId, "mesh-remove", pair.A, pair.B, pair.Attempt));
    }

    private void ProcessAtGuest(Signal signal)
    {
        if (signal.To != _localIp || !ValidAddress(signal.From) || signal.From == _localIp || signal.From == _hostIp || signal.Attempt == Guid.Empty)
            throw new FormatException("Недопустимый адрес прямой пары.");
        string remote = signal.From!;
        if (signal.Kind == "mesh-remove")
        { if (_pending.TryGetValue(remote, out var removed) && removed.Attempt == signal.Attempt) RemovePending(remote); return; }
        if (!_enabled) return;
        if (signal.Kind == "mesh-pair")
        {
            if (signal.Offerer != (Ipv4Packet.Address(_localIp) < Ipv4Packet.Address(remote))) throw new FormatException("Неверный инициатор пары.");
            if (_pending.TryGetValue(remote, out var existing) && existing.Attempt == signal.Attempt) return;
            if (_pending.Count >= MaxGuests && !_pending.ContainsKey(remote)) throw new FormatException("Лимит прямых соединений.");
            RemovePending(remote);
            var pending = new Pending(new PeerLink(_stun), signal.Attempt, signal.Offerer);
            pending.Link.Trace += text => _diagnostic?.Invoke($"MESH network={_networkId}; remote={remote}; attempt={signal.Attempt}; {text}");
            _diagnostic?.Invoke($"MESH peer created network={_networkId}; remote={remote}; attempt={signal.Attempt}; peer={pending.Link.DiagnosticId}; offerer={signal.Offerer}");
            if (!_pending.TryAdd(remote, pending)) { pending.Link.Dispose(); return; }
            try { _router.AddDirect(remote, pending.Link); }
            catch { _pending.TryRemove(remote, out _); pending.Link.Dispose(); throw; }
            pending.Link.Status += _ =>
            {
                if (pending.Link.IsOpen) Log?.Invoke("Прямой канал с " + remote + " установлен; игровой трафик идёт без ведущего.");
                else if (pending.Link.HasFailed) Log?.Invoke("Прямой канал с " + remote + " недоступен; используется ведущий, если он подключён.");
            };
            if (pending.Offerer) StartOperation(remote, pending, async () =>
            {
                string sdp = await pending.Link.MakeOfferAsync();
                if (Current(remote, pending)) SendHub(new Signal(1, _networkId, "mesh-offer", To: remote, Attempt: pending.Attempt, Sdp: sdp));
            });
            return;
        }
        if (!_pending.TryGetValue(remote, out var peer) || peer.Attempt != signal.Attempt) return;
        ValidateSdp(signal.Sdp);
        if (signal.Kind == "mesh-offer" && !peer.Offerer)
            StartOperation(remote, peer, async () =>
            {
                if (peer.Link.HasRemoteDescription) return;
                string answer = await peer.Link.MakeAnswerAsync(signal.Sdp!);
                if (Current(remote, peer)) SendHub(new Signal(1, _networkId, "mesh-answer", To: remote, Attempt: peer.Attempt, Sdp: answer));
            });
        else if (signal.Kind == "mesh-answer" && peer.Offerer)
            StartOperation(remote, peer, () =>
            {
                if (!peer.Link.HasRemoteDescription) peer.Link.AcceptAnswer(signal.Sdp!);
                return Task.CompletedTask;
            });
        else throw new FormatException("Неожиданный этап прямого соединения.");
    }

    private bool Current(string ip, Pending peer) => !_stop.IsCancellationRequested && _enabled && _pending.TryGetValue(ip, out var current) && ReferenceEquals(peer, current);
    private void StartOperation(string ip, Pending peer, Func<Task> operation)
    {
        var id = Guid.NewGuid();
        var task = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await peer.Gate.WaitAsync(_stop.Token); acquired = true;
                if (Current(ip, peer)) await operation();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (Current(ip, peer)) Log?.Invoke("Прямой канал " + ip + ": " + ex.Message + "; доступен резерв через ведущего."); }
            finally { if (acquired) peer.Gate.Release(); }
        });
        _operations[id] = task;
        _ = task.ContinueWith(completed => { _operations.TryRemove(id, out var removed); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private void RemovePending(string ip)
    {
        if (!_pending.TryRemove(ip, out var peer)) return;
        _router.RemoveDirect(ip, peer.Link); peer.Link.Dispose();
    }
    private void SendHub(Signal signal) => SendTo(_hostIp, signal);
    private void SendTo(string ip, Signal signal)
    {
        if (_hubs.TryGetValue(ip, out var link) && link.IsControlOpen)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(signal);
            if (!link.SendControl(bytes)) Log?.Invoke("Не удалось передать параметры прямого канала для " + ip + "; можно повторить попытку.");
        }
    }
    private bool ValidAddress(string? ip) => System.Net.IPAddress.TryParse(ip, out var parsed) &&
        parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && parsed.ToString() == ip &&
        Ipv4Packet.IsMember(Ipv4Packet.Address(ip!), _network);
    private static string Key(string a, string b) => Ipv4Packet.Address(a) < Ipv4Packet.Address(b) ? a + "|" + b : b + "|" + a;
    private void ValidateSdp(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp) || sdp.Length > 20_000 || !sdp.StartsWith("v=0", StringComparison.Ordinal) ||
            !sdp.Contains("m=application ") || !sdp.Contains("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase) ||
            sdp.Contains("m=audio ") || sdp.Contains("m=video ")) throw new FormatException("Некорректное SDP прямого канала.");
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(sdp,
            @"(?m)^a=candidate:\S+\s+\d+\s+\S+\s+\d+\s+(\S+)"))
        {
            if (System.Net.IPAddress.TryParse(match.Groups[1].Value, out var address) &&
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                Ipv4Packet.IsMember(Ipv4Packet.Address(address.ToString()), _network))
                throw new FormatException("Адрес самого туннеля не используется для прямого канала; остаётся резерв через ведущего.");
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _inbox.Writer.TryComplete();
        await _pump;
        foreach (var ip in _pending.Keys) RemovePending(ip);
        await Task.WhenAll(_operations.Values.ToArray());
    }
}
