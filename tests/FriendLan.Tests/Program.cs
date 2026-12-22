using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FriendLan;

internal static class Tests
{
    private static int _checks;
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Contains("--updates-only")) { Console.WriteLine("PASS: " + UpdateTests.RunAsync().GetAwaiter().GetResult() + " update checks."); return 0; }
            if (args.Contains("--live-tunnel"))
            {
                LiveTunnelTest.RunAsync().GetAwaiter().GetResult();
                return 0;
            }
            RunUiAndNativeChecks();
            SynchronizationContext.SetSynchronizationContext(null);
            RunPacketChecks();
            RunIntegrationAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} checks. No adapters, routes or firewall rules were changed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception("FAIL: " + name);
        _checks++; Console.WriteLine("PASS: " + name);
    }
    private static void Throws(Action action, string name)
    {
        try { action(); } catch (FormatException) { Check(true, name); return; }
        throw new Exception("FAIL: expected rejection: " + name);
    }
    private static byte[] Packet(string source, string target, int payloadSize = 40)
    {
        var bytes = new byte[20 + payloadSize]; bytes[0] = 0x45; bytes[8] = 64; bytes[9] = 17;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)bytes.Length);
        IPAddress.Parse(source).GetAddressBytes().CopyTo(bytes, 12);
        IPAddress.Parse(target).GetAddressBytes().CopyTo(bytes, 16);
        Random.Shared.NextBytes(bytes.AsSpan(20));
        return bytes;
    }

    private static void RunUiAndNativeChecks()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        ApplicationConfiguration.Initialize();
        ScopedLanPermit.ValidateInterop();
        Check(true, "Windows x64 WFP interop layout");
        using var form = new MainForm();
        form.CreateControl(); form.PerformLayout();
        Check(form.Controls.Count > 0 && form.Text.Contains("FriendLan"), "Windows Forms layout constructs");
        var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "wintun.dll"));
        try
        {
            foreach (var name in new[] { "WintunCreateAdapter", "WintunStartSession", "WintunReceivePacket", "WintunAllocateSendPacket", "WintunSendPacket", "WintunEndSession", "WintunCloseAdapter", "WintunGetReadWaitEvent", "WintunReleaseReceivePacket" })
                Check(NativeLibrary.TryGetExport(library, name, out _), "Wintun export " + name);
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void RunPacketChecks()
    {
        var packet = Packet("10.203.21.2", "10.203.21.1");
        Check(Ipv4Packet.TryRead(packet, out uint src, out uint dst) && src == Ipv4Packet.Address("10.203.21.2") && dst == Ipv4Packet.Address("10.203.21.1"), "IPv4 addresses round trip");
        Check(!Ipv4Packet.TryRead(packet[..^1], out _, out _), "truncated IPv4 rejected");
        var invalid = Packet("10.203.21.2", "10.203.21.1", 20); invalid[0] = 0x4F;
        Check(!Ipv4Packet.TryRead(invalid, out _, out _), "oversized IPv4 header rejected");
        Check(!Ipv4Packet.TryRead(Packet("10.203.21.2", "10.203.21.1", 1280), out _, out _), "MTU enforced");
        uint network = Ipv4Packet.Address("10.203.21.0");
        Check(!Ipv4Packet.IsMember(Ipv4Packet.Address("10.203.21.255"), network), "broadcast excluded");
        Check(!Ipv4Packet.IsMember(Ipv4Packet.Address("8.8.8.8"), network), "Internet addresses excluded");
        Throws(() => InviteCode.Decode("wrong"), "invalid invite prefix");
        Throws(() => InviteCode.Decode("FL1.a!!"), "invalid invite encoding");
        using var compressed = new MemoryStream();
        using (var zip = new BrotliStream(compressed, CompressionLevel.Optimal, true)) zip.Write(new byte[100_000]);
        Throws(() => InviteCode.Decode("FL1." + Convert.ToBase64String(compressed.ToArray())), "decompression size bound");
    }

    private static async Task RunIntegrationAsync()
    {
        Console.WriteLine("Opening two real local ICE/DTLS/SCTP connections (without STUN or virtual adapters)...");
        using var hostA = new PeerLink(""); using var guestA = new PeerLink("");
        using var hostB = new PeerLink(""); using var guestB = new PeerLink("");
        var host = new PacketRouter(true, "10.203.21.1");
        var a = new PacketRouter(false, "10.203.21.2");
        var b = new PacketRouter(false, "10.203.21.3");
        host.Add("10.203.21.2", hostA); host.Add("10.203.21.3", hostB);
        a.Add("10.203.21.1", guestA); b.Add("10.203.21.1", guestB);
        string offerSdp = await Connect(hostA, guestA);
        await Connect(hostB, guestB);
        Check(hostA.IsOpen && guestA.IsOpen && hostB.IsOpen && guestB.IsOpen, "two real WebRTC data channels open");

        var invite = new InviteCode(1, "offer", Guid.NewGuid(), Guid.NewGuid(), "10.203.21", 2, DateTimeOffset.UtcNow.AddMinutes(10), offerSdp);
        string encoded = invite.Encode();
        Check(InviteCode.Decode("\r\n" + encoded[..20] + "\n" + encoded[20..]) == invite, "real SDP invitation round trip with wrapped lines");
        Throws(() => (invite with { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) }).Encode(), "expired invitation rejected");
        Throws(() => (invite with { Prefix = "192.168.1" }).Encode(), "arbitrary invitation routes rejected");

        byte[] first = Packet("10.203.21.2", "10.203.21.1");
        var receivedHost = NextPacket(host);
        a.FromAdapter(first);
        Check((await receivedHost.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(first), "guest to host IPv4 delivered unchanged");

        byte[] second = Packet("10.203.21.1", "10.203.21.2", 1260);
        var receivedA = NextPacket(a); host.FromAdapter(second);
        Check((await receivedA.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(second), "host to guest full MTU packet");

        byte[] third = Packet("10.203.21.2", "10.203.21.3", 180);
        var receivedB = NextPacket(b); a.FromAdapter(third);
        Check((await receivedB.WaitAsync(TimeSpan.FromSeconds(10))).SequenceEqual(third), "guest A to guest B through host");

        long before = host.Counters.Dropped;
        guestA.Send(Packet("10.203.21.3", "10.203.21.1"));
        await WaitUntil(() => host.Counters.Dropped > before);
        Check(host.Counters.Dropped > before, "peer cannot impersonate another virtual IP");
        before = host.Counters.Dropped;
        guestA.Send(Packet("10.203.21.2", "192.168.1.1"));
        await WaitUntil(() => host.Counters.Dropped > before);
        Check(host.Counters.Dropped > before, "peer cannot route into physical LAN");
        before = a.Counters.Dropped; a.FromAdapter(Packet("10.203.21.2", "8.8.8.8"));
        Check(a.Counters.Dropped == before + 1, "local Internet traffic excluded");

        // A real UDP echo application is connected to the receiving side of the packet router.
        using var echo = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)echo.Client.LocalEndPoint!;
        var echoTask = Task.Run(async () =>
        {
            var message = await echo.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await echo.SendAsync(message.Buffer, message.RemoteEndPoint);
        });
        var roundTrip = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async void DeliverUdp(byte[] bytes)
        {
            try
            {
                await sender.SendAsync(bytes.AsMemory(20), endpoint);
                var reply = await sender.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
                roundTrip.TrySetResult(reply.Buffer.SequenceEqual(bytes[20..]));
            }
            catch (Exception ex) { roundTrip.TrySetException(ex); }
        }
        b.Deliver += DeliverUdp;
        a.FromAdapter(Packet("10.203.21.2", "10.203.21.3", 128));
        Check(await roundTrip.Task.WaitAsync(TimeSpan.FromSeconds(15)), "UDP socket echo after two tunnel hops");
        await echoTask; b.Deliver -= DeliverUdp;
        host.Remove("10.203.21.2");
        before = host.Counters.Dropped; guestA.Send(first);
        await WaitUntil(() => host.Counters.Dropped > before);
        Check(host.Counters.Dropped > before, "removed peer cannot inject packets");
        _checks += await NameTests.RunAsync(offerSdp);
        _checks += await MeshTests.RunAsync();
        _checks += await DiagnosticTests.RunAsync();
        _checks += await UpdateTests.RunAsync();
    }

    private static async Task<string> Connect(PeerLink host, PeerLink guest)
    {
        var offer = await Task.Run(host.MakeOfferAsync);
        var answer = await Task.Run(() => guest.MakeAnswerAsync(offer));
        host.AcceptAnswer(answer);
        await WaitUntil(() => host.IsOpen && guest.IsOpen);
        return offer;
    }
    private static Task<byte[]> NextPacket(PacketRouter router)
    {
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(byte[] data) { router.Deliver -= Receive; completion.TrySetResult(data); }
        router.Deliver += Receive;
        return completion.Task;
    }
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }
}
