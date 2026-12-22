using System.Buffers.Binary;
using System.Net;

namespace FriendLan;

public static class Ipv4Packet
{
    public const int Mtu = 1280;
    public static bool TryRead(ReadOnlySpan<byte> data, out uint source, out uint destination)
    {
        source = destination = 0;
        if (data.Length < 20 || data.Length > Mtu || data[0] >> 4 != 4) return false;
        int header = (data[0] & 15) * 4;
        if (header < 20 || header > data.Length || BinaryPrimitives.ReadUInt16BigEndian(data[2..]) != data.Length) return false;
        source = BinaryPrimitives.ReadUInt32BigEndian(data[12..]);
        destination = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        return true;
    }

    public static uint Address(string address) => BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(address).GetAddressBytes());
    public static bool IsMember(uint address, uint network) =>
        (address & 0xFFFFFF00) == network && (address & 255) is >= 1 and <= 254;
}
