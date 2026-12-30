using System.Collections.Generic;
using System.IO;
using System.Linq;

public enum ReplicationAction : byte { Create = 1, Update = 2, Destroy = 3 }

// replication manager, host side, one per client
// the game marks what happened to each object and once per tick WritePacket turns it into one packet:
// [MsgType.Replication][sequence][host time][count] and then per object [id][action][type][length][fields]
// (a destroy has no more). the length lets a client skip an object it cannot read without losing the rest.
// the host time is what the clients interpolate with (Lab 9).
// updates go again every tick anyway, but a create or a destroy must arrive: the connection tells us
// which packets were lost (Lab 8) and the creates and destroys they carried are marked again
public class WorldReplicationServer
{
    readonly LinkingContext m_linking;
    readonly Dictionary<int, ReplicationAction> m_pending = new Dictionary<int, ReplicationAction>();
    readonly Dictionary<int, List<(int id, ReplicationAction action)>> m_inFlight =
        new Dictionary<int, List<(int, ReplicationAction)>>();   // packet -> its creates and destroys
    List<(int id, ReplicationAction action)> m_lastWritten = new List<(int, ReplicationAction)>();
    int m_sequence;

    public WorldReplicationServer(LinkingContext linking)
    {
        m_linking = linking;
    }

    public void MarkCreate(int id)
    {
        m_pending[id] = ReplicationAction.Create;
    }

    public void MarkDestroy(int id)
    {
        m_pending[id] = ReplicationAction.Destroy;
    }

    public void MarkUpdate(int id)
    {
        // a create or a destroy already pending wins over an update
        if (!m_pending.ContainsKey(id)) m_pending[id] = ReplicationAction.Update;
    }

    // call it once per tick and send the bytes to this client
    public byte[] WritePacket(float hostTime)
    {
        // an object destroyed without MarkDestroy would crash the write, so we skip it
        foreach (int id in m_pending.Keys.ToList())
            if (m_pending[id] != ReplicationAction.Destroy && m_linking.Find(id) == null)
                m_pending.Remove(id);

        MemoryStream stream = new MemoryStream();
        BinaryWriter writer = new BinaryWriter(stream);

        writer.Write((byte)MsgType.Replication);   // 1. mark the packet
        writer.Write(m_sequence++);
        writer.Write(hostTime);
        writer.Write(m_pending.Count);

        m_lastWritten = new List<(int, ReplicationAction)>();
        foreach (KeyValuePair<int, ReplicationAction> entry in m_pending)
        {
            writer.Write(entry.Key);               // 2. identify the object
            writer.Write((byte)entry.Value);
            if (entry.Value != ReplicationAction.Update) m_lastWritten.Add((entry.Key, entry.Value));
            if (entry.Value == ReplicationAction.Destroy) continue;

            ReplicatedObject obj = m_linking.Find(entry.Key).GetComponent<ReplicatedObject>();
            writer.Write(obj.type);                // 3. its class, which prefab
            WriteFields(writer, obj);              // 4. its fields
        }

        m_pending.Clear();
        return stream.ToArray();
    }

    // the number the connection gave to the packet WritePacket made
    public void OnSent(int packet)
    {
        if (m_lastWritten.Count > 0) m_inFlight[packet] = m_lastWritten;
    }

    public void HandleDeliverySuccess(int packet)
    {
        m_inFlight.Remove(packet);
    }

    // a lost packet: its destroys go again, and its creates too if the object still exists
    public void HandleDeliveryFailure(int packet)
    {
        List<(int id, ReplicationAction action)> lost;
        if (!m_inFlight.TryGetValue(packet, out lost)) return;
        m_inFlight.Remove(packet);

        foreach ((int id, ReplicationAction action) in lost)
        {
            ReplicationAction pending;
            bool destroyPending = m_pending.TryGetValue(id, out pending) && pending == ReplicationAction.Destroy;
            if (action == ReplicationAction.Destroy) m_pending[id] = ReplicationAction.Destroy;
            else if (!destroyPending && m_linking.Find(id) != null) m_pending[id] = ReplicationAction.Create;
        }
    }

    // the object writes itself in a separate buffer first, so its length can go before it
    static void WriteFields(BinaryWriter writer, ReplicatedObject obj)
    {
        MemoryStream fields = new MemoryStream();
        BinaryWriter fieldWriter = new BinaryWriter(fields);
        obj.Write(fieldWriter);
        fieldWriter.Flush();

        writer.Write((ushort)fields.Length);
        writer.Write(fields.GetBuffer(), 0, (int)fields.Length);
    }
}
