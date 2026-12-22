using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using FriendLan;

internal static class MeshTests
{
    private static int _checks;
    private static void Check(bool value, string text)
    { if (!value) throw new Exception("FAIL: " + text); _checks++; Console.WriteLine("PASS: " + text); }
    private static async Task WaitUntil(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!ready()) await Task.Delay(25, timeout.Token);
    }
    private static byte[] Packet(string source, string target, int length = 80)
    {
        var data = new byte[length]; Random.Shared.NextBytes(data);
        data[0] = 0x45; data[9] = 17; BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2), (ushort)length);
        IPAddress.Parse(source).GetAddressBytes().CopyTo(data, 12); IPAddress.Parse(target).GetAddressBytes().CopyTo(data, 16);
        return data;
    }
    private static Task<byte[]> Next(PacketRouter router)
    {
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(byte[] data) { router.Deliver -= Receive; completion.TrySetResult(data); }
        router.Deliver += Receive; return completion.Task;
    }
    private static async Task Send(PacketRouter source, PacketRouter destination, byte[] data)
    {
        var next = Next(destination); source.FromAdapter(data);
        Check((await next.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(data), "mesh packet delivered unchanged");
    }
    private static async Task Connect(PeerLink host, PeerLink guest)
    {
        var offer = await Task.Run(host.MakeOfferAsync);
        var answer = await Task.Run(() => guest.MakeAnswerAsync(offer));
        host.AcceptAnswer(answer);
        await WaitUntil(() => host.IsOpen && guest.IsOpen && host.IsControlOpen && guest.IsControlOpen);
    }
    private static void Reject(Action action, string label)
    {
        try { action(); } catch (FormatException) { Check(true, label); return; }
        throw new Exception("FAIL: " + label);
    }

    public static async Task<int> RunAsync()
    {
        _checks = 0;
        Check(StunServers.Parse(StunServers.Default).Length == 2, "two independent default STUN endpoints configured");
        Check(StunServers.Parse("stun:example.org:3478; stun:example.org:3478").Length == 1, "STUN list trims and deduplicates");
        Reject(() => StunServers.Parse("stun:example.org:99999"), "invalid STUN port rejected");
        Reject(() => StunServers.Parse("https://example.org"), "non-STUN endpoint rejected");
        using var hostA = new PeerLink(""); using var a = new PeerLink("");
        using var hostB = new PeerLink(""); using var b = new PeerLink("");
        Guid network = Guid.NewGuid();
        var host = new PacketRouter(true, "10.203.42.1"); var ar = new PacketRouter(false, "10.203.42.2"); var br = new PacketRouter(false, "10.203.42.3");
        host.Add("10.203.42.2", hostA); host.Add("10.203.42.3", hostB);
        ar.Add("10.203.42.1", a); br.Add("10.203.42.1", b);
        await using var coordinator = new DirectConnections(true, network, "10.203.42.1", host, "");
        await using var am = new DirectConnections(false, network, "10.203.42.2", ar, "");
        await using var bm = new DirectConnections(false, network, "10.203.42.3", br, "");
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        coordinator.Log += text => logs.Enqueue(text); am.Log += text => logs.Enqueue(text); bm.Log += text => logs.Enqueue(text);
        coordinator.AddHub("10.203.42.2", hostA); coordinator.AddHub("10.203.42.3", hostB);
        am.AddHub("10.203.42.1", a); bm.AddHub("10.203.42.1", b);
        try
        {
            await Connect(hostA, a); await Connect(hostB, b);
            await WaitUntil(() => ar.HasDirect("10.203.42.3") && br.HasDirect("10.203.42.2"));
            Check(true, "direct guest pair negotiated automatically through lobby signaling");
            long before = host.Counters.Received;
            await Send(ar, br, Packet("10.203.42.2", "10.203.42.3", 1280));
            await Send(br, ar, Packet("10.203.42.3", "10.203.42.2"));
            Check(host.Counters.Received == before && ar.PathCounters.Direct > 0 && br.PathCounters.Direct > 0,
                "bidirectional direct traffic never enters the coordinator router");

            am.SetEnabled(false);
            await WaitUntil(() => !ar.HasDirect("10.203.42.3") && !br.HasDirect("10.203.42.2"));
            before = host.Counters.Received;
            await Send(ar, br, Packet("10.203.42.2", "10.203.42.3"));
            Check(host.Counters.Received > before && ar.PathCounters.ViaHost > 0, "relay fallback remains usable when direct mode is disabled");
            am.SetEnabled(true);
            await WaitUntil(() => ar.HasDirect("10.203.42.3") && br.HasDirect("10.203.42.2"));
            Check(true, "direct mode can be enabled again without a new lobby code");

            a.SendControl(JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Network = network, Kind = "mesh-pair", From = "10.203.42.1", To = "10.203.42.3", Attempt = Guid.NewGuid() }));
            await WaitUntil(() => logs.Any(l => l.Contains("отклонено")));
            Check(ar.HasDirect("10.203.42.3") && br.HasDirect("10.203.42.2"), "guest cannot create an unauthorized signaling pair");
            Guid? previousAttempt = am.AttemptFor("10.203.42.3");
            am.Retry();
            await WaitUntil(() => am.AttemptFor("10.203.42.3") is { } attempt && attempt != previousAttempt && ar.HasDirect("10.203.42.3") && br.HasDirect("10.203.42.2"));
            await Send(ar, br, Packet("10.203.42.2", "10.203.42.3"));
            Check(true, "manual retry preserves lobby membership and restores direct routing");

            hostA.Dispose(); hostB.Dispose(); a.Dispose(); b.Dispose();
            before = host.Counters.Received;
            await WaitUntil(() => !a.IsOpen && !b.IsOpen);
            await Send(ar, br, Packet("10.203.42.2", "10.203.42.3"));
            await Send(br, ar, Packet("10.203.42.3", "10.203.42.2"));
            Check(host.Counters.Received == before, "established direct links survive loss of all coordinator links");
            Check(ar.PathTo("10.203.42.3") == "напрямую", "displayed path agrees with actual direct routing");
            Check(am.Diagnostics.All(line => !line.Contains("ice-pwd") && !line.Contains("a=candidate")), "diagnostics omit signaling secrets");
        }
        catch { Console.Error.WriteLine(string.Join(Environment.NewLine, logs)); throw; }
        await TestDirectSourceValidation();
        await TestConnectionDiagnostics();
        return _checks;
    }

    private static async Task TestDirectSourceValidation()
    {
        using var left = new PeerLink(""); using var right = new PeerLink("");
        var router = new PacketRouter(false, "10.203.43.2");
        router.AddDirect("10.203.43.3", left);
        await Connect(left, right);
        long before = router.Counters.Dropped;
        right.Send(Packet("10.203.43.1", "10.203.43.2"));
        await WaitUntil(() => router.Counters.Dropped > before);
        Check(true, "direct peer cannot impersonate the coordinator IP");
        before = router.Counters.Dropped;
        right.Send(Packet("10.203.43.3", "192.168.1.1"));
        await WaitUntil(() => router.Counters.Dropped > before);
        Check(true, "direct peer cannot forward into the physical LAN");
        router.RemoveDirect("10.203.43.3", left);
        Check(!router.HasDirect("10.203.43.3"), "removed direct route is no longer selected");
    }

    private static async Task TestConnectionDiagnostics()
    {
        using var host = new PeerLink(""); using var guest = new PeerLink("");
        var offer = await Task.Run(host.MakeOfferAsync);
        Check(!host.HasRemoteDescription && host.SecondsRemaining == null && host.Diagnostics.Contains("удалённое описание: нет"),
            "host diagnostics distinguish an answer that has not been accepted");
        var answer = await Task.Run(() => guest.MakeAnswerAsync(offer));
        Check(guest.HasRemoteDescription && guest.RemoteDescriptionAt != null && guest.SecondsRemaining is > 0 and <= 180,
            "guest exposes the real ICE deadline before host acceptance");
        host.AcceptAnswer(answer);
        await WaitUntil(() => host.IsOpen && guest.IsOpen);
        Check(host.HasRemoteDescription && host.WasOpen && guest.WasOpen && host.SecondsRemaining == null && host.Diagnostics.Contains("удалённое описание: принято"),
            "connected diagnostics confirm accepted SDP and stop the countdown");
        Check(!host.Diagnostics.Contains("a=ice-pwd") && !host.Diagnostics.Contains("a=fingerprint"), "connection diagnostics contain no SDP credentials");
        string detail = host.DetailedDiagnostics();
        Check(detail.Contains("selected=True") && detail.Contains("checksSent=") && detail.Contains("responsesReceived=") && detail.Contains("Remote candidate:") && detail.Contains("DTLS=connected"),
            "detailed log exposes selected ICE pair, check counters, endpoint and DTLS state");
        host.Dispose();
        Check(host.DetailedDiagnostics().Contains("selected=True") && host.DetailedDiagnostics().Contains("Remote answer applied") &&
              !detail.Contains("a=ice-pwd:") && !detail.Contains("a=ice-ufrag:") && !detail.Contains("a=fingerprint:"),
            "closed attempt retains checklist history without serializing SDP secrets");
    }
}
