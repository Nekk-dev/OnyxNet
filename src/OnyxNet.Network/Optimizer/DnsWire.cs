using System.Buffers.Binary;
using System.Text;

namespace OnyxNet.Network.Optimizer;

/// <summary>Minimal DNS wire format: one A question out, and a check that a reply belongs to it.</summary>
public static class DnsWire
{
    public static byte[] BuildQuery(ushort id, string name)
    {
        var ms = new List<byte>(32 + name.Length);
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 0x0100); // recursion desired
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], 1);      // one question
        ms.AddRange(header.ToArray());
        foreach (var label in name.Trim('.').Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63) throw new ArgumentException("Invalid DNS name.", nameof(name));
            ms.Add((byte)bytes.Length);
            ms.AddRange(bytes);
        }
        ms.Add(0);
        ms.AddRange(new byte[] { 0, 1, 0, 1 }); // type A, class IN
        return ms.ToArray();
    }

    /// <summary>True when the packet is a response with the given id. <paramref name="rcode"/> is the DNS result code (0 = no error, 3 = name does not exist).</summary>
    public static bool IsResponseTo(ReadOnlySpan<byte> packet, ushort id, out int rcode)
    {
        rcode = -1;
        if (packet.Length < 12) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(packet) != id) return false;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if ((flags & 0x8000) == 0) return false; // not a response
        rcode = flags & 0x000F;
        return true;
    }
}
