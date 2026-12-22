using SIPSorcery.Net;
using System.Text.RegularExpressions;

namespace FriendLan;

public sealed class PeerLink : IDisposable
{
    public const string DefaultStun = StunServers.Default;
    private readonly RTCPeerConnection _pc;
    private RTCDataChannel? _channel;
    private RTCDataChannel? _control;
    private readonly object _sendLock = new();
    private bool _disposed;
    private string _localSdp = "", _remoteSdp = "";
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _history = new();
    private readonly System.Threading.Timer _diagnosticTimer;
    private string _lastDetail = "";
    private long _sentPackets, _receivedPackets, _sendFailures, _controlSent, _controlReceived;
    public Guid DiagnosticId { get; } = Guid.NewGuid();
    public event Action<string>? Trace;
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RemoteDescriptionAt { get; private set; }
    public bool HasRemoteDescription => RemoteDescriptionAt != null;
    public bool WasOpen { get; private set; }
    public bool HasFailed => _pc.connectionState is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed;
    public int? SecondsRemaining => RemoteDescriptionAt is { } started && !IsOpen && !HasFailed
        ? Math.Max(0, 180 - (int)(DateTimeOffset.UtcNow - started).TotalSeconds) : null;
    public string Diagnostics => $"Состояние: {State}; ICE: {_pc.iceConnectionState}; сбор адресов: {_pc.iceGatheringState}; " +
        $"локальное описание: {(_localSdp.Length > 0 ? "готово" : "нет")}; удалённое описание: {(HasRemoteDescription ? "принято" : "нет")}; " +
        $"локальные кандидаты: {CandidateSummary(_localSdp)}; удалённые: {CandidateSummary(_remoteSdp)}; " +
        $"канал IP: {_channel?.readyState.ToString() ?? "нет"}; служебный канал: {_control?.readyState.ToString() ?? "нет"}";
    public string State { get; private set; } = "ожидание кодов";
    public event Action<string>? Status;
    public event Action<byte[]>? Packet;
    public event Action? ControlOpened;
    public event Action<byte[]>? ControlReceived;
    public bool IsControlOpen => !_disposed && _pc.connectionState == RTCPeerConnectionState.connected && _control?.readyState == RTCDataChannelState.open;
    public bool IsOpen => !_disposed && _pc.connectionState == RTCPeerConnectionState.connected && _channel?.readyState == RTCDataChannelState.open;

    public PeerLink(string stun = DefaultStun)
    {
        // The library's default 16 seconds is too short for manual signaling.
        // This is a documented public ICE timeout, not a change to cryptography.
        RtpIceChannel.FAILED_TIMEOUT_PERIOD = 180;
        _pc = new RTCPeerConnection(new RTCConfiguration
        {
            iceServers = StunServers.Parse(stun).Select(url => new RTCIceServer { urls = url }).ToList(),
            X_GatherTimeoutMs = 12_000
        });
        _pc.ondatachannel += Attach;
        _pc.oniceconnectionstatechange += state => { Record("ICE state=" + state); SampleDiagnostics(); };
        _pc.onicegatheringstatechange += state => Record("Gathering state=" + state);
        _pc.onicecandidate += candidate => Record("Local candidate: " + CandidateInfo(candidate));
        _pc.onicecandidateerror += (candidate, error) => Record("ICE candidate error: " + CandidateInfo(candidate) + "; " + error);
        _pc.ondtlsstatechange += info => Record($"DTLS state={info.State}; client={info.IsClient}; reason={info.Reason}; alert={info.LastAlert}");
        _pc.onconnectionstatechange += state => SetState(state switch
        {
            RTCPeerConnectionState.connected => "защищённый канал установлен",
            RTCPeerConnectionState.failed => _pc.iceConnectionState == RTCIceConnectionState.failed
                ? "ICE/UDP: доступный путь не найден — проверьте принятие ответа, NAT и брандмауэр; скопируйте диагностику"
                : "защищённое соединение не установилось после проверки адресов; скопируйте диагностику",
            RTCPeerConnectionState.disconnected => "связь прервана",
            RTCPeerConnectionState.closed => "отключён",
            _ => "соединение: " + state
        });
        _diagnosticTimer = new System.Threading.Timer(_ => SampleDiagnostics(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        Record("Peer created; STUN=" + stun + "; ICE timeout=180s; gather timeout=12000ms");
    }

    private void SetState(string text)
    {
        State = text;
        Record("Connection: " + text);
        SampleDiagnostics();
        if (!_disposed) Status?.Invoke(text);
    }

    private void Attach(RTCDataChannel channel)
    {
        if (channel.label == "friendlan-control-v1") { AttachControl(channel); return; }
        if (_disposed || channel.label != "friendlan-ipv4-v1" || _channel != null)
        { channel.close(); return; }
        _channel = channel;
        Record("IP data channel attached");
        channel.onopen += () => { WasOpen = true; SetState("подключён — можно играть"); };
        channel.onclose += () => SetState("канал закрыт");
        channel.onerror += error => SetState("ошибка канала: " + error);
        channel.onmessage += (_, type, data) =>
        {
            if (!_disposed && type == DataChannelPayloadProtocols.WebRTC_Binary && data.Length <= Ipv4Packet.Mtu)
            { Interlocked.Increment(ref _receivedPackets); Packet?.Invoke(data); }
        };
        if (channel.readyState == RTCDataChannelState.open) { WasOpen = true; SetState("подключён — можно играть"); }
    }

    private void AttachControl(RTCDataChannel channel)
    {
        if (_disposed || _control != null) { channel.close(); return; }
        _control = channel;
        Record("Control data channel attached");
        channel.onopen += () => { Record("Control data channel open"); if (!_disposed) ControlOpened?.Invoke(); };
        channel.onclose += () => Record("Control data channel closed");
        channel.onerror += error => Record("Control data channel error: " + error);
        channel.onmessage += (_, type, data) =>
        {
            if (!_disposed && type == DataChannelPayloadProtocols.WebRTC_Binary && data.Length <= ParticipantNames.MaxControlBytes)
            { Interlocked.Increment(ref _controlReceived); ControlReceived?.Invoke(data); }
        };
        if (channel.readyState == RTCDataChannelState.open) ControlOpened?.Invoke();
    }

    public async Task<string> MakeOfferAsync()
    {
        Record("Creating local offer");
        Attach(await _pc.createDataChannel("friendlan-ipv4-v1", new RTCDataChannelInit { ordered = false, maxRetransmits = 0 }));
        Attach(await _pc.createDataChannel("friendlan-control-v1", new RTCDataChannelInit { ordered = true }));
        var offer = _pc.createOffer(new RTCOfferOptions { X_WaitForIceGatheringToComplete = true });
        await _pc.setLocalDescription(offer);
        _localSdp = offer.sdp;
        Record("Local offer ready: " + CandidateSummary(_localSdp));
        return offer.sdp;
    }

    public async Task<string> MakeAnswerAsync(string remoteSdp)
    {
        Record("Applying remote offer and creating answer");
        SetRemote(RTCSdpType.offer, remoteSdp);
        var answer = _pc.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = true });
        await _pc.setLocalDescription(answer);
        _localSdp = answer.sdp;
        Record("Local answer ready: " + CandidateSummary(_localSdp));
        return answer.sdp;
    }

    public void AcceptAnswer(string remoteSdp) => SetRemote(RTCSdpType.answer, remoteSdp);
    private void SetRemote(RTCSdpType type, string sdp)
    {
        var result = _pc.setRemoteDescription(new RTCSessionDescriptionInit { type = type, sdp = sdp });
        if (result != SetDescriptionResultEnum.OK) throw new IOException("WebRTC отклонил код: " + result);
        _remoteSdp = sdp;
        RemoteDescriptionAt = DateTimeOffset.UtcNow;
        Record("Remote " + type + " applied: " + CandidateSummary(sdp));
    }

    private static string CandidateSummary(string sdp)
    {
        var types = Regex.Matches(sdp, @"(?m)^a=candidate:[^\r\n]*\btyp (host|srflx|relay)\b").Select(m => m.Groups[1].Value).ToArray();
        return $"host={types.Count(t => t == "host")}, STUN={types.Count(t => t == "srflx")}, relay={types.Count(t => t == "relay")}";
    }

    private static string CandidateInfo(RTCIceCandidate? candidate) => candidate == null ? "none" :
        $"type={candidate.type}; protocol={candidate.protocol}; address={candidate.address}; port={candidate.port}";

    private void Record(string text)
    {
        string entry = $"[{DateTimeOffset.UtcNow:O}] peer={DiagnosticId} {DiagnosticJournal.Sanitize(text)}";
        _history.Enqueue(entry);
        while (_history.Count > 512) _history.TryDequeue(out _);
        Trace?.Invoke(entry);
    }

    private string PairDetails()
    {
        var ice = _pc.GetRtpChannel();
        return $"UDP socket: {ice.RTPLocalEndPoint}; DTLS={_pc.dtlsState}\n" + string.Join("\n", ice.GetChecklistSnapshot().Select(pair =>
            $"Pair: local[{CandidateInfo(pair.LocalCandidate)}] remote[{CandidateInfo(pair.RemoteCandidate)}]; " +
            $"state={pair.State}; selected={pair.Selected}; nominated={pair.Nominated}; remoteNominated={pair.RemoteNominated}; " +
            $"checksSent={pair.ChecksSent}; bindingSent={pair.BindingChecksSent}; responsesReceived={pair.ResponsesReceived}; requestsReceived={pair.RequestsReceived}; " +
            $"RTT={pair.RoundTripTime}; firstCheck={pair.FirstCheckSentAt:O}; lastResponse={pair.LastResponseAt:O}; lastRequest={pair.LastRequestReceivedAt:O}"));
    }

    private void SampleDiagnostics()
    {
        if (_disposed) return;
        try
        {
            string detail = Diagnostics + "\n" + PairDetails();
            if (detail == _lastDetail) return;
            _lastDetail = detail; Record("CHECKLIST SNAPSHOT\n" + detail);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Record("Snapshot unavailable: " + ex.GetType().Name); }
    }

    public string[] DiagnosticAddresses => System.Text.RegularExpressions.Regex.Matches(_localSdp + "\n" + _remoteSdp,
        @"(?m)^a=candidate:\S+\s+\d+\s+\S+\s+\d+\s+(\S+)")
        .Select(m => m.Groups[1].Value).Where(s => System.Net.IPAddress.TryParse(s, out _)).Distinct().ToArray();

    public string DetailedDiagnostics()
    {
        SampleDiagnostics();
        // Only address, port, protocol and type; never serialize a candidate's ICE username.
        string candidates = string.Join("\n", new[] { ("Local", _localSdp), ("Remote", _remoteSdp) }.SelectMany(description =>
            Regex.Matches(description.Item2, @"(?m)^a=candidate:\S+\s+\d+\s+(\S+)\s+\d+\s+(\S+)\s+(\d+)\s+typ\s+(\S+)")
                .Select(m => $"{description.Item1} candidate: protocol={m.Groups[1].Value}; address={m.Groups[2].Value}; port={m.Groups[3].Value}; type={m.Groups[4].Value}")));
        return $"Peer ID: {DiagnosticId}\n{Diagnostics}\nCreated={CreatedAt:O}; remoteApplied={RemoteDescriptionAt:O}; wasOpen={WasOpen}; secondsRemaining={SecondsRemaining}\n" +
            $"Counters: sentPackets={Interlocked.Read(ref _sentPackets)}; receivedPackets={Interlocked.Read(ref _receivedPackets)}; sendFailures={Interlocked.Read(ref _sendFailures)}; controlSent={Interlocked.Read(ref _controlSent)}; controlReceived={Interlocked.Read(ref _controlReceived)}\n" +
            candidates + "\nLast checklist:\n" + _lastDetail + "\nPeer events:\n" + string.Join("\n", _history);
    }

    public bool Send(byte[] data)
    {
        lock (_sendLock)
        {
            if (!IsOpen || _channel!.bufferedAmount > 256 * 1024) { Interlocked.Increment(ref _sendFailures); return false; }
            try { _channel.send(data); Interlocked.Increment(ref _sentPackets); return true; }
            catch (Exception ex) { SetState("ошибка отправки: " + ex.Message); return false; }
        }
    }

    public bool SendControl(byte[] data)
    {
        if (data.Length > ParticipantNames.MaxControlBytes) return false;
        lock (_sendLock)
        {
            if (!IsControlOpen || _control!.bufferedAmount > 256 * 1024) return false;
            try { _control.send(data); Interlocked.Increment(ref _controlSent); return true; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }
    }

    public void Dispose()
    {
        SampleDiagnostics();
        lock (_sendLock) { if (_disposed) return; _disposed = true; }
        Record("Peer disposed; retaining last checklist in journal");
        _diagnosticTimer.Dispose();
        _pc.Close("FriendLan disconnect");
        _pc.Dispose();
    }
}
