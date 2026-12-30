using System;
using System.IO;

// One end of our virtual UDP connection (Lab 6 + Lab 8): the delivery notification manager that
// writes and reads the header of every packet, and the reliable channel for the events.
// The host has one per client, a client has one with the host.
public class NetConnection
{
    public readonly DeliveryNotificationManager Delivery = new DeliveryNotificationManager();
    public readonly ReliableChannel Events = new ReliableChannel();

    // For whoever sent something that must be fixed if lost (the replication manager): packet, arrived.
    public Action<int, bool> onDelivery;

    public NetConnection()
    {
        Delivery.onDeliverySuccess = sequence =>
        {
            Events.HandleDeliverySuccess(sequence);
            if (onDelivery != null) onDelivery(sequence, true);
        };
        Delivery.onDeliveryFailure = sequence =>
        {
            Events.HandleDeliveryFailure(sequence);
            if (onDelivery != null) onDelivery(sequence, false);
        };
    }

    // Every frame.
    public void Update()
    {
        Delivery.ProcessTimedOutPackets();
    }

    // Header + our packet. sequence is the number to wait for its ack.
    public byte[] Wrap(byte[] packet, out int sequence)
    {
        MemoryStream stream = new MemoryStream();
        BinaryWriter writer = new BinaryWriter(stream);
        sequence = Delivery.WriteSequenceNumber(writer);
        Delivery.WritePendingAcks(writer);
        writer.Write(packet);
        return stream.ToArray();
    }

    // Reads the header (number and acks) and gives back our packet. False: broken, drop it.
    // A packet that arrives after a newer one (jitter) is acked and delivered too: every message checks
    // its own order (replication and player states have their own sequence, the events their ids), so
    // the newest replication is not lost behind a newer keep-alive.
    public bool TryUnwrap(byte[] data, out byte[] packet)
    {
        packet = null;
        try
        {
            MemoryStream stream = new MemoryStream(data);
            BinaryReader reader = new BinaryReader(stream);
            Delivery.ProcessSequenceNumber(reader);
            Delivery.ProcessAcks(reader);
            packet = Rest(data, stream);
            return packet.Length > 0;
        }
        catch (EndOfStreamException) { return false; }
    }

    // A packet from an address with no connection yet (a Hello): its header is only skipped.
    public static bool TrySkipHeader(byte[] data, out byte[] packet)
    {
        packet = null;
        try
        {
            MemoryStream stream = new MemoryStream(data);
            BinaryReader reader = new BinaryReader(stream);
            reader.ReadInt32();
            int ranges = reader.ReadByte();
            for (int i = 0; i < ranges; i++) { reader.ReadInt32(); reader.ReadByte(); }
            packet = Rest(data, stream);
            return packet.Length > 0;
        }
        catch (EndOfStreamException) { return false; }
    }

    static byte[] Rest(byte[] data, MemoryStream stream)
    {
        int offset = (int)stream.Position;
        byte[] packet = new byte[data.Length - offset];
        Buffer.BlockCopy(data, offset, packet, 0, packet.Length);
        return packet;
    }
}
