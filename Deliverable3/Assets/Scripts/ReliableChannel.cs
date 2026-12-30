using System;
using System.Collections.Generic;
using System.IO;

// Messages that must arrive, every one, once, in order (Lab 8): shots, button presses,
// trampolines, a player that left. One channel per connection and direction.
// Every tick the packet carries every message not confirmed yet, oldest first, up to 32:
//   [MsgType.Events][count] then per message [id][length, ushort][bytes]
// When a packet is acked, the messages it carried leave the list; if it is lost, they simply go
// again in the next packets. The receiver skips the ids it already handled.
// Each message is a whole packet of ours ([MsgType][payload]), so the receiver handles it as usual.
public class ReliableChannel
{
    const int MaxPerPacket = 32;   // keeps the packet far under 1200 bytes

    readonly List<(int id, byte[] data)> m_unacked = new List<(int, byte[])>();   // oldest first
    readonly Dictionary<int, int> m_lastIdIn = new Dictionary<int, int>();         // packet -> newest message in it
    int m_nextId;
    int m_lastWritten;
    int m_nextExpected;

    public int Unacked { get { return m_unacked.Count; } }

    public void Send(byte[] message)
    {
        m_unacked.Add((m_nextId++, message));
    }

    // Once per tick. Null when nothing is waiting.
    public byte[] WritePacket()
    {
        if (m_unacked.Count == 0) return null;

        int count = Math.Min(m_unacked.Count, MaxPerPacket);
        MemoryStream stream = new MemoryStream();
        BinaryWriter writer = new BinaryWriter(stream);
        writer.Write((byte)MsgType.Events);
        writer.Write(count);
        for (int i = 0; i < count; i++)
        {
            writer.Write(m_unacked[i].id);
            writer.Write((ushort)m_unacked[i].data.Length);
            writer.Write(m_unacked[i].data);
        }
        m_lastWritten = m_unacked[count - 1].id;
        return stream.ToArray();
    }

    // The packet number the connection gave to the packet WritePacket made.
    public void OnSent(int packet)
    {
        m_lastIdIn[packet] = m_lastWritten;
    }

    public void HandleDeliverySuccess(int packet)
    {
        int last;
        if (m_lastIdIn.TryGetValue(packet, out last))
        {
            m_lastIdIn.Remove(packet);
            m_unacked.RemoveAll(m => m.id <= last);
        }
    }

    // Its messages are still in the list and go in the next packet.
    public void HandleDeliveryFailure(int packet)
    {
        m_lastIdIn.Remove(packet);
    }

    // The MsgType byte is already read. handle gets each new message once, in order.
    public void ReadPacket(BinaryReader reader, Action<byte[]> handle)
    {
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            byte[] data = reader.ReadBytes(reader.ReadUInt16());   // read whole, even to skip it

            if (id < m_nextExpected) continue;   // a copy, already handled
            m_nextExpected = id + 1;
            handle(data);
        }
    }
}
