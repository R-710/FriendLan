using System.Collections.Concurrent;
using System.Net.NetworkInformation;

namespace FriendLan;

public sealed class NetworkSession : IAsyncDisposable
{
    public bool IsHost { get; }
    public Guid Id { get; }
    public string Prefix { get; }
    public string LocalIp { get; }
    public PacketRouter Router { get; }
    public bool CompatibilityActive => _adapter?.CompatibilityActive == true;
    public string LocalName => _participants.LocalName;
    private readonly ParticipantNames _participants;
    private readonly DirectConnections _direct;
    private readonly Action<string>? _diagnostic;
    private WintunAdapter? _adapter;
    private readonly ConcurrentDictionary<Guid, (InviteCode Code, PeerLink Link)> _links = new();
    private int _nextGuest = 2;
    private readonly string _stun;
    private readonly bool _amneziaCompatibility;
    public event Action<string>? Log;
    public string[] Peers => _participants.Views.Select(p => string.Join("  ·  ", new[]
    {
        p.Name, p.Ip, p.IsHost ? "ведущий" : "", p.IsLocal ? "вы" : Router.PathTo(p.Ip),
        p.IsLocal ? "" : IsHost || p.IsHost ? p.State : _direct.DetailFor(p.Ip)
    }.Where(part => part.Length > 0))).ToArray();
    public string ConnectionNote
    {
        get
        {
            if (IsHost)
            {
                int waiting = _links.Values.Count(p => !p.Link.HasRemoteDescription && !p.Link.HasFailed);
                return waiting > 0 ? $"Ожидаются ответы на приглашения: {waiting}. Вставьте ответ друга и нажмите «Принять ответ друга»." : "";
            }
            var hub = _links.Values.FirstOrDefault().Link;
            if (hub == null) return "";
            if (hub.HasFailed) return Router.ActiveDirectCount > 0
                ? "Связи с ведущим нет, но установленные прямые каналы работают. Для создания новых пар нужен ведущий."
                : "Соединения с ведущим нет. Скопируйте диагностику с обоих компьютеров; для новой попытки нужен новый обмен кодами.";
            if (hub.SecondsRemaining is int seconds) return $"Проверка соединения с ведущим: осталось {seconds / 60}:{seconds % 60:00}. Ведущий должен принять ваш ответ до окончания проверки.";
            return "";
        }
    }

    private NetworkSession(bool host, Guid id, string prefix, string localIp, string stun, bool amneziaCompatibility, string name, bool directConnections, Action<string>? diagnostic)
    {
        _diagnostic = diagnostic;
        IsHost = host; Id = id; Prefix = prefix; LocalIp = localIp; _stun = stun;
        _amneziaCompatibility = amneziaCompatibility;
        Router = new PacketRouter(host, localIp);
        _participants = new ParticipantNames(host, localIp, name);
        _participants.Warning += message => Log?.Invoke(message);
        _direct = new DirectConnections(host, id, localIp, Router, stun, directConnections, diagnostic);
        _direct.Log += message => Log?.Invoke(message);
        _diagnostic?.Invoke($"SESSION network={Id}; host={host}; virtualIP={localIp}; STUN={stun}; AmneziaCompatibility={amneziaCompatibility}; mesh={directConnections}");
    }

    public static async Task<NetworkSession> HostAsync(string stun, bool amneziaCompatibility = false, string? name = null, bool directConnections = true, Action<string>? diagnostic = null)
    {
        var occupied = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(x => x.Address.ToString()).ToHashSet();
        var prefixes = Enumerable.Range(0, 256).OrderBy(_ => Random.Shared.Next())
            .Select(n => "10.203." + n);
        string prefix = prefixes.First(p => !occupied.Any(ip => ip.StartsWith(p + ".", StringComparison.Ordinal)));
        var session = new NetworkSession(true, Guid.NewGuid(), prefix, prefix + ".1", stun, amneziaCompatibility, ClientName.Normalize(name ?? ClientName.Default), directConnections, diagnostic);
        try { await session.StartAdapterAsync(); return session; }
        catch { await session.DisposeAsync(); throw; }
    }

    private async Task StartAdapterAsync()
    {
        _diagnostic?.Invoke("ADAPTER creation started for " + LocalIp);
        try { _adapter = await WintunAdapter.CreateAsync(LocalIp, Prefix, _amneziaCompatibility); }
        catch (Exception ex) { _diagnostic?.Invoke("ADAPTER creation failed: " + ex); throw; }
        _diagnostic?.Invoke("ADAPTER ready; compatibilityActive=" + CompatibilityActive);
        _adapter.Packet += Router.FromAdapter;
        _adapter.Error += text => { _diagnostic?.Invoke("ADAPTER " + text); Log?.Invoke(text); };
        Router.Deliver += data => _adapter.Write(data);
    }

    private PeerLink AddLink(InviteCode code)
    {
        var peer = new PeerLink(_stun);
        peer.Trace += text => _diagnostic?.Invoke($"network={Id}; connection={code.Connection}; {text}");
        _diagnostic?.Invoke($"LINK registered network={Id}; connection={code.Connection}; peer={peer.DiagnosticId}; hostIP={code.HostIp}; guestIP={code.GuestIp}; expires={code.Expires:O}");
        try
        {
            _links[code.Connection] = (code, peer);
            Router.Add(IsHost ? code.GuestIp : code.HostIp, peer);
            _participants.Add(IsHost ? code.GuestIp : code.HostIp, peer, IsHost ? null : code.Name);
            _direct.AddHub(IsHost ? code.GuestIp : code.HostIp, peer);
            peer.Status += text => Log?.Invoke((IsHost ? code.GuestIp : code.HostIp) + ": " + text);
            return peer;
        }
        catch { _links.TryRemove(code.Connection, out _); peer.Dispose(); throw; }
    }

    public async Task<string> InviteAsync()
    {
        if (!IsHost) throw new InvalidOperationException("Приглашать может только ведущий.");
        // Only abandoned, expired handshakes are pruned. Established connections remain intact.
        foreach (var item in _links.ToArray())
            if (!item.Value.Link.WasOpen && (item.Value.Code.Expires < DateTimeOffset.UtcNow || item.Value.Link.HasFailed)) RemoveLink(item.Key);
        var used = _links.Values.Select(x => (int)x.Code.Guest).ToHashSet();
        _nextGuest = Enumerable.Range(2, 253).FirstOrDefault(n => !used.Contains(n));
        if (_nextGuest == 0) throw new InvalidOperationException("Нет свободных адресов.");
        var code = new InviteCode(1, "offer", Id, Guid.NewGuid(), Prefix, (byte)_nextGuest, DateTimeOffset.UtcNow.AddMinutes(15), "");
        var peer = AddLink(code);
        try
        {
            var sdp = await Task.Run(peer.MakeOfferAsync);
            code = code with { Sdp = sdp, Name = LocalName };
            _links[code.Connection] = (code, peer);
            if (!sdp.Contains("typ srflx")) Log?.Invoke("STUN не вернул внешний адрес. Соединение через интернет может не установиться.");
            return code.Encode();
        }
        catch { RemoveLink(code.Connection); throw; }
    }

    public static async Task<(NetworkSession Session, string Answer)> JoinAsync(InviteCode offer, string stun, bool amneziaCompatibility = false, string? name = null, bool directConnections = true, Action<string>? diagnostic = null)
    {
        offer.Validate();
        if (offer.Kind != "offer") throw new FormatException("Нужен код приглашения ведущего.");
        var session = new NetworkSession(false, offer.Network, offer.Prefix, offer.GuestIp, stun, amneziaCompatibility, ClientName.Normalize(name ?? ClientName.Default), directConnections, diagnostic);
        try
        {
            await session.StartAdapterAsync();
            var peer = session.AddLink(offer);
            var answerSdp = await Task.Run(() => peer.MakeAnswerAsync(offer.Sdp));
            var answer = offer with { Kind = "answer", Sdp = answerSdp, Expires = (peer.RemoteDescriptionAt ?? DateTimeOffset.UtcNow).AddMinutes(3), Name = session.LocalName };
            return (session, answer.Encode());
        }
        catch { await session.DisposeAsync(); throw; }
    }

    public void Accept(string text)
    {
        var answer = InviteCode.Decode(text);
        if (!IsHost || answer.Kind != "answer" || answer.Network != Id || answer.Prefix != Prefix ||
            !_links.TryGetValue(answer.Connection, out var value) || value.Code.Guest != answer.Guest)
            throw new FormatException("Этот ответ не соответствует приглашению в вашу сеть.");
        if (value.Link.IsOpen) throw new InvalidOperationException("Участник уже подключён.");
        if (value.Link.HasFailed) throw new InvalidOperationException("Попытка уже завершилась ошибкой. Создайте новое приглашение и повторите обмен.");
        if (value.Link.HasRemoteDescription) throw new InvalidOperationException("Этот ответ уже принят; проверка соединения продолжается. При ошибке создайте новое приглашение.");
        if (value.Code.Expires < DateTimeOffset.UtcNow) throw new FormatException("Приглашение истекло. Создайте новое.");
        _participants.SetPeerName(answer.GuestIp, answer.Name);
        value.Link.AcceptAnswer(answer.Sdp);
        Log?.Invoke($"Ответ для {ClientName.FromOptional(answer.Name)} ({answer.GuestIp}) принят в {DateTime.Now:HH:mm:ss}. Удалённое описание применено, начата проверка ICE/UDP.");
    }

    public void Rename(string name) => _participants.Rename(name);
    public void SetDirectConnections(bool enabled) => _direct.SetEnabled(enabled);
    public void RetryDirectConnections() => _direct.Retry();
    public string GetDiagnostics()
    {
        var lines = new List<string>
        {
            "FriendLan " + typeof(NetworkSession).Assembly.GetName().Version!.ToString(3) + " · " + DateTimeOffset.UtcNow.ToString("u"),
            $"Участник: {LocalName}; IP: {LocalIp}; роль: {(IsHost ? "ведущий" : "гость")}",
            $"Совместимость с Amnezia: {CompatibilityActive}; прямые соединения: {_direct.Enabled}",
            "Активные адаптеры: " + string.Join(", ", NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).Select(n => n.Name)),
            $"Трафик: напрямую {Router.PathCounters.Direct} Б; через ведущего {Router.PathCounters.ViaHost} Б",
        };
        foreach (var item in _links.Values.OrderBy(v => v.Code.Guest))
            lines.Add($"Канал {(IsHost ? item.Code.GuestIp : item.Code.HostIp)}: создан {item.Link.CreatedAt:u}; ранее работал: {item.Link.WasOpen}; ответ применён {item.Link.RemoteDescriptionAt?.ToString("u") ?? "не применён"}; {item.Link.Diagnostics}");
        lines.AddRange(_direct.Diagnostics);
        var programs = new List<string>();
        foreach (string processName in new[] { "AmneziaVPN", "RvControlSvc", "RadminVPN", "winws", "winws2" })
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(processName);
            if (processes.Length > 0) programs.Add(processName);
            foreach (var process in processes) process.Dispose();
        }
        lines.Add("Сетевые программы, найденные по именам процессов: " + (programs.Count > 0 ? string.Join(", ", programs) : "известные процессы не найдены"));
        lines.Add("Краткая диагностика не включает полные SDP, ICE-пароли и публичные IP-адреса. Подробный лог сохраняется отдельно.");
        return string.Join(Environment.NewLine, lines);
    }

    public string GetDetailedDiagnostics() => GetDiagnostics() + $"\nNetwork ID: {Id}; subnet={Prefix}.0/24\n" +
        "Participants:\n" + string.Join("\n", Peers) + "\n" +
        string.Join("\n\n", _links.Values.OrderBy(v => v.Code.Guest).Select(item =>
            $"Connection ID: {item.Code.Connection}; host={item.Code.HostIp}; guest={item.Code.GuestIp}; inviteExpires={item.Code.Expires:O}\n" + item.Link.DetailedDiagnostics())) +
        "\nDirect pairs:\n" + _direct.DetailedDiagnostics();

    public string[] DiagnosticAddresses => _links.Values.SelectMany(item => item.Link.DiagnosticAddresses)
        .Concat(_links.Values.Select(item => IsHost ? item.Code.GuestIp : item.Code.HostIp)).Concat(_direct.DiagnosticAddresses).Distinct().ToArray();

    private void RemoveLink(Guid id, bool silent = false)
    {
        if (!_links.TryRemove(id, out var item)) return;
        _direct.RemoveHub(IsHost ? item.Code.GuestIp : item.Code.HostIp, item.Link);
        _participants.Remove(IsHost ? item.Code.GuestIp : item.Code.HostIp, broadcast: !silent);
        Router.Remove(IsHost ? item.Code.GuestIp : item.Code.HostIp);
        item.Link.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _diagnostic?.Invoke("SESSION stopping network=" + Id);
        await _direct.DisposeAsync();
        foreach (var id in _links.Keys) RemoveLink(id, silent: true);
        if (_adapter != null) { await _adapter.DisposeAsync(); _adapter = null; }
    }
}
