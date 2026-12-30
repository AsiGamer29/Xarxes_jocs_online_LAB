using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// Delivery notification manager (Lab 8, Glazer & Madhav chapter 7). One per connection: the host has
// one per client, a client has one. Every UDP packet starts with its header:
//   [sequence, 4 bytes][ranges, 1 byte]{[start, 4][count, 1]}    5 bytes + 5 per range of acks
// The other side acks the numbers it received, so for every packet we sent we learn, sooner or
// later, whether it arrived (success) or not (failure: no ack within the timeout).
// UDP itself never says it. What to do about a lost packet is up to whoever sent it.
//
// Two changes from the Lab, for 30 ms of jitter and 10 % loss in both directions:
//  - A packet that comes after a newer one (reordered by the jitter) is acked too. In the Lab it was
//    not, so every reordered packet counted as lost and was sent again for nothing.
//  - Every packet repeats the acks of the last AckRepeatTime seconds, not only the new ones. If the
//    packet with an ack is lost, the next one carries it again; in the Lab the ack was gone and a
//    packet that did arrive counted as lost. A packet is lost only when no ack comes within the timeout.
public class DeliveryNotificationManager
{
    public float timeout = 0.5f;   // no ack after this many seconds: the packet is lost
    public float rtt;              // round trip, smoothed, in seconds
    public int dispatched, delivered, dropped;
    public Action<int> onDeliverySuccess, onDeliveryFailure;

    const float AckRepeatTime = 0.25f;   // every ack travels in all our packets for this long
    const int MaxAcked = 64;              // at most this many numbers in the acks
    const int MaxRanges = 16;             // and this many ranges per packet

    int m_nextOutgoingSequence;
    readonly List<(int sequence, float timeDispatched)> m_inFlight = new List<(int, float)>();   // oldest first
    readonly List<(int sequence, float timeReceived)> m_received = new List<(int, float)>();     // lowest number first

    public int InFlight { get { return m_inFlight.Count; } }
    public float Loss { get { return dropped + delivered == 0 ? 0f : dropped / (float)(dropped + delivered); } }

    // ------------------------------------------------------------------------------- sending ---
    public int WriteSequenceNumber(BinaryWriter writer)
    {
        int sequence = m_nextOutgoingSequence++;
        writer.Write(sequence);
        dispatched++;
        m_inFlight.Add((sequence, Time.time));
        return sequence;
    }

    // The numbers received in the last AckRepeatTime seconds, as ranges.
    public void WritePendingAcks(BinaryWriter writer)
    {
        float now = Time.time;
        m_received.RemoveAll(r => now - r.timeReceived > AckRepeatTime);

        List<AckRange> ranges = new List<AckRange>();
        foreach (var r in m_received)
            if (ranges.Count == 0 || !ranges[ranges.Count - 1].ExtendIfShould(r.sequence))
                ranges.Add(new AckRange(r.sequence));

        int first = Math.Max(0, ranges.Count - MaxRanges);   // too many: the newest ones
        writer.Write((byte)(ranges.Count - first));
        for (int i = first; i < ranges.Count; i++) ranges[i].Write(writer);
    }

    // ----------------------------------------------------------------------------- receiving ---
    // False for a number we already got (nothing new to ack).
    public bool ProcessSequenceNumber(BinaryReader reader)
    {
        int sequence = reader.ReadInt32();
        int i = m_received.Count;
        while (i > 0 && m_received[i - 1].sequence > sequence) i--;   // usually at the end
        if (i > 0 && m_received[i - 1].sequence == sequence) return false;
        m_received.Insert(i, (sequence, Time.time));
        if (m_received.Count > MaxAcked) m_received.RemoveAt(0);
        return true;
    }

    // Every acked number that is still in flight arrived. One acked again, or after its timeout, is ignored.
    public void ProcessAcks(BinaryReader reader)
    {
        int ranges = reader.ReadByte();
        for (int r = 0; r < ranges; r++)
        {
            int start = reader.ReadInt32();
            int count = reader.ReadByte();
            for (int i = m_inFlight.Count - 1; i >= 0; i--)
            {
                var packet = m_inFlight[i];
                if (packet.sequence < start || packet.sequence >= start + count) continue;
                m_inFlight.RemoveAt(i);
                Success(packet.sequence, packet.timeDispatched);
            }
        }
    }

    // Every frame: a packet with no ack after the timeout is lost.
    public void ProcessTimedOutPackets()
    {
        while (m_inFlight.Count > 0 && Time.time - m_inFlight[0].timeDispatched > timeout)
        {
            int sequence = m_inFlight[0].sequence;
            m_inFlight.RemoveAt(0);
            Failure(sequence);
        }
    }

    void Success(int sequence, float timeDispatched)
    {
        delivered++;
        rtt += (Time.time - timeDispatched - rtt) * 0.1f;
        if (onDeliverySuccess != null) onDeliverySuccess(sequence);
    }

    void Failure(int sequence)
    {
        dropped++;
        if (onDeliveryFailure != null) onDeliveryFailure(sequence);
    }
}
