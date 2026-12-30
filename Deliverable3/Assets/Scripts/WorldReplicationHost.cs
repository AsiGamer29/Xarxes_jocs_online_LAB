using System.Collections.Generic;
using UnityEngine;

// The replication of the host: the players, the coins and the bullets all go through it, one packet
// per tick with the whole world. It keeps one WorldReplicationServer per client, because each client
// loses different packets and only gets again what it lost.
// A client that joins late creates what it does not have from the updates, which go every tick.
// In the game scene opened without a network it only gives out the network ids.
public class WorldReplicationHost : MonoBehaviour
{
    const float TickInterval = 0.05f;   // 20 replication packets per second

    public static WorldReplicationHost Instance;

    readonly List<ReplicatedObject> m_objects = new List<ReplicatedObject>();
    readonly Dictionary<int, WorldReplicationServer> m_clients = new Dictionary<int, WorldReplicationServer>();
    float m_nextTick;

    void Awake()
    {
        Instance = this;
        if (ServerSession.UdpServer != null) ServerSession.UdpServer.ReplicationDelivery += OnDelivery;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (ServerSession.UdpServer != null) ServerSession.UdpServer.ReplicationDelivery -= OnDelivery;
    }

    // gives the object its network id and tells the clients to create it
    public void Spawn(ReplicatedObject obj)
    {
        obj.id = ServerSession.Linking.Register(obj.gameObject);
        m_objects.Add(obj);
        foreach (WorldReplicationServer client in m_clients.Values) client.MarkCreate(obj.id);
    }

    // an object every PC already has with this id (the players: GameSpawner creates them on every PC
    // and the Welcome gives the ids), so only its updates travel
    public void Track(ReplicatedObject obj)
    {
        if (!m_objects.Contains(obj)) m_objects.Add(obj);
    }

    public void Untrack(ReplicatedObject obj)
    {
        m_objects.Remove(obj);
    }

    // tells the clients to destroy it, then destroys it here
    public void Despawn(ReplicatedObject obj)
    {
        foreach (WorldReplicationServer client in m_clients.Values) client.MarkDestroy(obj.id);
        ServerSession.Linking.Unregister(obj.id);
        m_objects.Remove(obj);
        Destroy(obj.gameObject);
    }

    void Update()
    {
        UdpGameServer server = ServerSession.UdpServer;
        if (server == null || Time.time < m_nextTick) return;
        m_nextTick = Time.time + TickInterval;

        SyncClients(server.ClientIds());
        m_objects.RemoveAll(obj => obj == null);

        foreach (KeyValuePair<int, WorldReplicationServer> client in m_clients)
        {
            foreach (ReplicatedObject obj in m_objects) client.Value.MarkUpdate(obj.id);
            int packet = server.SendReplication(client.Key, client.Value.WritePacket(Time.time));
            if (packet >= 0) client.Value.OnSent(packet);
        }
    }

    // a manager for each client that joined, none for the ones that left
    void SyncClients(List<int> ids)
    {
        foreach (int id in ids)
            if (!m_clients.ContainsKey(id)) m_clients[id] = new WorldReplicationServer(ServerSession.Linking);

        List<int> gone = new List<int>();
        foreach (int id in m_clients.Keys)
            if (!ids.Contains(id)) gone.Add(id);
        foreach (int id in gone) m_clients.Remove(id);
    }

    void OnDelivery(int clientId, int packet, bool arrived)
    {
        WorldReplicationServer client;
        if (!m_clients.TryGetValue(clientId, out client)) return;
        if (arrived) client.HandleDeliverySuccess(packet);
        else client.HandleDeliveryFailure(packet);
    }
}
