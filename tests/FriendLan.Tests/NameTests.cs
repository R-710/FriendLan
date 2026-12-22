using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FriendLan;
using SIPSorcery.Net;

internal static class NameTests
{
    private static int _checks;
    private static void Check(bool value, string name)
    { if (!value) throw new Exception("FAIL: " + name); _checks++; Console.WriteLine("PASS: " + name); }
    private static void Reject(Action action, string name)
    {
        try { action(); }
        catch (FormatException) { Check(true, name); return; }
        throw new Exception("FAIL: expected rejection: " + name);
    }
    private static async Task WaitUntil(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(25, timeout.Token);
    }
    private static bool Has(ParticipantNames names, string ip, string name) => names.Views.Any(p => p.Ip == ip && p.Name == name);
    private static byte[] Message(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    public static async Task<int> RunAsync(string sdp)
    {
        _checks = 0;
        Check(ClientName.Normalize("  Стрелок  ") == "Стрелок", "Cyrillic names normalized");
        Check(ClientName.Normalize("e\u0301") == "é", "names normalized to Unicode NFC");
        Reject(() => ClientName.Normalize("   "), "empty name rejected");
        Reject(() => ClientName.Normalize(new string('a', 33)), "long name rejected");
        Reject(() => ClientName.Normalize("а\nб"), "multiline name rejected");
        Reject(() => ClientName.Normalize("а\u202Eб"), "hidden direction control rejected");
        Check(ClientName.FromOptional(null) == ClientName.Unknown, "old clients get a readable fallback");
        Check(ClientName.Normalize(new string('Я', 32)).Length == 32, "32 character name allowed");
        TestPreferences();

        var oldCode = new InviteCode(1, "offer", Guid.NewGuid(), Guid.NewGuid(), "10.203.21", 2, DateTimeOffset.UtcNow.AddMinutes(10), sdp);
        Check(InviteCode.Decode(oldCode.Encode()).Name == null, "version 0.2 invitation remains readable");
        var namedCode = oldCode with { Name = "Сидорович" };
        Check(InviteCode.Decode(namedCode.Encode()).Name == "Сидорович", "display name survives invitation encoding");
        Reject(() => (namedCode with { Name = "Bad\nName" }).Encode(), "invalid name in invitation rejected");
        using (var compressed = new MemoryStream(Convert.FromBase64String(namedCode.Encode()[InviteCode.Marker.Length..])))
        using (var zip = new BrotliStream(compressed, CompressionMode.Decompress))
        {
            var legacy = JsonSerializer.Deserialize<LegacyInvite>(zip);
            Check(legacy?.Sdp == sdp && legacy.Guest == 2, "old invitation schema ignores the new name field");
        }

        using var hostA = new PeerLink(""); using var a = new PeerLink("");
        using var hostB = new PeerLink(""); using var b = new PeerLink("");
        var hostNames = new ParticipantNames(true, "10.203.21.1", "Сидорович");
        var aNames = new ParticipantNames(false, "10.203.21.2", "Стрелок");
        var bNames = new ParticipantNames(false, "10.203.21.3", "Проводник");
        hostNames.Add("10.203.21.2", hostA, null); aNames.Add("10.203.21.1", a, "Сидорович");
        hostNames.Add("10.203.21.3", hostB, null); bNames.Add("10.203.21.1", b, "Сидорович");
        await Connect(hostA, a); await Connect(hostB, b);
        await WaitUntil(() => Has(hostNames, "10.203.21.2", "Стрелок") && Has(hostNames, "10.203.21.3", "Проводник"));
        Check(true, "host receives names over reliable WebRTC control channels");
        await WaitUntil(() => Has(aNames, "10.203.21.3", "Проводник") && Has(bNames, "10.203.21.2", "Стрелок"));
        Check(true, "both guests receive each other's names via the host");
        hostNames.Rename("Бармен");
        await WaitUntil(() => Has(aNames, "10.203.21.1", "Бармен") && Has(bNames, "10.203.21.1", "Бармен"));
        Check(true, "host rename propagates without reconnecting");
        aNames.Rename("Шрам");
        await WaitUntil(() => Has(hostNames, "10.203.21.2", "Шрам") && Has(bNames, "10.203.21.2", "Шрам"));
        Check(aNames.LocalName == "Шрам", "guest rename reaches the host and the other guest");

        var packet = new byte[20]; packet[0] = 0x45; packet[3] = 20;
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hostA.Packet += data => received.TrySetResult(data);
        Check(a.Send(packet) && (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(packet), "packet channel still works after renaming");

        int warnings = 0;
        hostNames.Warning += _ => Interlocked.Increment(ref warnings);
        a.SendControl(Message(new { Version = 1, Kind = "identity", Name = "bad\nname" }));
        await WaitUntil(() => Volatile.Read(ref warnings) > 0);
        Check(Has(hostNames, "10.203.21.2", "Шрам"), "invalid remote name cannot overwrite a valid name");
        int before = warnings;
        a.SendControl(Message(new { Version = 1, Kind = "roster", Members = new[] { new { Ip = "10.203.21.1", Name = "Подмена" } } }));
        await WaitUntil(() => Volatile.Read(ref warnings) > before);
        Check(hostNames.LocalName == "Бармен", "guest cannot publish an authoritative roster");
        int guestWarnings = 0;
        aNames.Warning += _ => Interlocked.Increment(ref guestWarnings);
        hostA.SendControl(Message(new { Version = 1, Kind = "roster", Members = new[] { new { Ip = "10.203.21.1", Name = "Бармен" }, new { Ip = "192.168.1.1", Name = "Чужая сеть" } } }));
        await WaitUntil(() => Volatile.Read(ref guestWarnings) > 0);
        Check(aNames.Views.All(p => p.Ip != "192.168.1.1") && Has(aNames, "10.203.21.3", "Проводник"), "invalid roster rejected atomically");
        hostNames.Remove("10.203.21.3");
        await WaitUntil(() => aNames.Views.All(p => p.Ip != "10.203.21.3"));
        Check(true, "removed participant disappears from the guest roster");
        bNames.Rename("Уже вышел");
        await Task.Delay(100);
        Check(hostNames.Views.All(p => p.Ip != "10.203.21.3"), "removed peer cannot register itself by renaming");
        await TestLegacyDataChannel();
        return _checks;
    }

    private static void TestPreferences()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "work", "profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "settings.json");
        try
        {
            Check(ClientPreferences.LoadName(file) == ClientName.Default, "fresh install has a neutral default name");
            ClientPreferences.SaveName(file, "Стрелок");
            Check(ClientPreferences.LoadName(file) == "Стрелок", "name saved and loaded from disk");
            ClientPreferences.SaveName(file, "Бармен");
            Reject(() => ClientPreferences.SaveName(file, ""), "invalid preference not saved");
            Check(ClientPreferences.LoadName(file) == "Бармен", "failed rename keeps the last saved name");
            File.WriteAllText(file, "not-json");
            Check(ClientPreferences.LoadName(file) == ClientName.Default, "corrupt preference file recovers safely");
        }
        finally { if (File.Exists(file)) File.Delete(file); Directory.Delete(directory); }
    }

    private static async Task Connect(PeerLink host, PeerLink guest)
    {
        var offer = await Task.Run(host.MakeOfferAsync);
        var answer = await Task.Run(() => guest.MakeAnswerAsync(offer));
        host.AcceptAnswer(answer);
        await WaitUntil(() => host.IsOpen && guest.IsOpen && host.IsControlOpen && guest.IsControlOpen);
    }

    private static async Task TestLegacyDataChannel()
    {
        using var modern = new PeerLink("");
        using var legacy = new RTCPeerConnection(new RTCConfiguration { iceServers = [], X_GatherTimeoutMs = 2000 });
        RTCDataChannel? legacyIp = null;
        legacy.ondatachannel += channel =>
        {
            if (channel.label != "friendlan-ipv4-v1") { channel.close(); return; }
            legacyIp = channel;
            channel.onmessage += (_, type, data) => { if (type == DataChannelPayloadProtocols.WebRTC_Binary) channel.send(data); };
        };
        var offer = await Task.Run(modern.MakeOfferAsync);
        if (legacy.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offer }) != SetDescriptionResultEnum.OK)
            throw new IOException("Legacy peer rejected the offer.");
        var answer = legacy.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = true });
        await legacy.setLocalDescription(answer); modern.AcceptAnswer(answer.sdp);
        await WaitUntil(() => modern.IsOpen && legacyIp?.readyState == RTCDataChannelState.open);
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        modern.Packet += data => reply.TrySetResult(data);
        var packet = new byte[20]; packet[0] = 0x45; packet[3] = 20;
        Check(modern.Send(packet) && (await reply.Task.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(packet), "IP packets interoperate with a version 0.2 style peer that rejects name channels");
        legacy.Close("legacy test complete");
    }

    private sealed record LegacyInvite(int Version, string Kind, Guid Network, Guid Connection, string Prefix, byte Guest, DateTimeOffset Expires, string Sdp);
}
