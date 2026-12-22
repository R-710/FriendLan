using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using FriendLan;

internal static class LiveTunnelTest
{
    // Explicit opt-in: unlike the normal suite, this creates a real temporary adapter and rules.
    public static async Task RunAsync()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("The live adapter test requires administrator privileges.");
        await using var session = await NetworkSession.HostAsync("", amneziaCompatibility: true);
        Console.WriteLine("Real adapter IP: " + session.LocalIp);
        Console.WriteLine("Amnezia compatibility active: " + session.CompatibilityActive);
        using var guest = new PeerLink("");
        var offer = InviteCode.Decode(await session.InviteAsync());
        var peerPacket = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        guest.Packet += packet =>
        {
            if (!Ipv4Packet.TryRead(packet, out uint src, out uint dst) || packet[0] != 0x45 || packet[9] != 17 ||
                src != Ipv4Packet.Address(session.LocalIp) || dst != Ipv4Packet.Address(offer.GuestIp) || packet.Length < 28 ||
                BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(22)) != 32000) return;
            try
            {
                var response = (byte[])packet.Clone();
                packet.AsSpan(12, 4).CopyTo(response.AsSpan(16));
                packet.AsSpan(16, 4).CopyTo(response.AsSpan(12));
                packet.AsSpan(20, 2).CopyTo(response.AsSpan(22));
                packet.AsSpan(22, 2).CopyTo(response.AsSpan(20));
                // An IPv4 UDP checksum of zero is allowed. Recalculate the IPv4 header checksum.
                response[26] = response[27] = response[10] = response[11] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(10), HeaderChecksum(response.AsSpan(0, 20)));
                peerPacket.TrySetResult(guest.Send(response));
            }
            catch (Exception ex) { peerPacket.TrySetException(ex); }
        };
        var answerSdp = await guest.MakeAnswerAsync(offer.Sdp);
        session.Accept((offer with { Kind = "answer", Sdp = answerSdp }).Encode());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!guest.IsOpen || !session.Peers.Any(p => p.Contains("подключён — можно играть"))) await Task.Delay(25, deadline.Token);
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Parse(session.LocalIp), 0));
        var destination = new IPEndPoint(IPAddress.Parse(offer.GuestIp), 32000);
        foreach (int payloadSize in new[] { 48, 1252 })
        {
            var payload = new byte[payloadSize];
            Random.Shared.NextBytes(payload);
            Encoding.ASCII.GetBytes("FriendLan live tunnel").CopyTo(payload, 0);
            await socket.SendAsync(payload.AsMemory(), destination, deadline.Token);
            var reply = await socket.ReceiveAsync(deadline.Token);
            if (!reply.Buffer.SequenceEqual(payload) || !reply.RemoteEndPoint.Address.Equals(destination.Address) || reply.RemoteEndPoint.Port != destination.Port)
                throw new IOException("The UDP response did not match the virtual peer.");
            Console.WriteLine($"PASS: real Windows UDP -> Wintun -> WebRTC -> virtual peer -> WebRTC -> Wintun -> Windows UDP ({payloadSize} payload bytes).");
        }
        if (!await peerPacket.Task || session.Router.Counters.Sent == 0 || session.Router.Counters.Received == 0)
            throw new IOException("Tunnel counters did not advance.");
        Console.WriteLine("PASS: live Wintun integration with AmneziaVPN still active.");
    }

    private static ushort HeaderChecksum(ReadOnlySpan<byte> header)
    {
        uint sum = 0;
        for (int i = 0; i < header.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(header[i..]);
        while (sum > 65535) sum = (sum & 65535) + (sum >> 16);
        return (ushort)~sum;
    }
}
