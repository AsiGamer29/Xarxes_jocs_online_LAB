using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

// UDP game channel, host side. Lobby, chat and START go through TCP (LobbyServer).
// On top of UDP we keep a virtual connection with every client (Lab 6): Hello / Welcome to join,
// Ping / Pong every second, and 5 s of silence means that client is gone.
// Every packet carries the delivery header of that client's NetConnection (Lab 8), and the events
// (buttons, trampolines, a player that left) go through its reliable channel.
// Everything we send goes through NetSim, so latency and loss can be added on purpose.
public class UdpGameServer : MonoBehaviour
{
    public enum State { Idle, Starting, Running, Failed, Stopped }

    public int port = 9050;

    public readonly Dictionary<int, PlayerStateDTO> RemoteStates = new Dictionary<int, PlayerStateDTO>();
    public string LastError = "";
    public State Status { get { return m_state; } }
    public NetSim Sim { get { return m_sim; } }

    // Whether a packet sent with SendReplication arrived: client's player id, packet number, arrived.
    public event Action<int, int, bool> ReplicationDelivery;

    const int MaxPacketSize = 4 * 1024;
    const float CheckInterval = 0.5f;
    const float TickInterval = 0.05f;   // events and keep-alives, 20 times per second
    const float Timeout = 5f;
    const int SioUdpConnReset = -1744830452;

    uint m_buttonSeq;

    struct Packet { public byte[] data; public IPEndPoint from; }

    // One per client (Lab 6 slide 9). The address comes from ReceiveFrom, never from inside a message.
    class ClientProxy
    {
        public IPEndPoint endpoint;
        public string name;
        public int playerId;
        public int objectId;
        public float lastSeen;
        public int pingMs;
        public uint lastPress;
        public uint lastShot;
        public NetConnection connection;
        public bool sentThisTick;
    }

    Socket m_socket;
    NetSim m_sim;
    readonly List<Thread> m_threads = new List<Thread>();
    readonly ConcurrentQueue<Packet> m_inbox = new ConcurrentQueue<Packet>();
    readonly List<ClientProxy> m_clients = new List<ClientProxy>();
    volatile bool m_running;
    volatile State m_state = State.Idle;
    float m_nextCheck;
    float m_nextTick;

    public void StartNetwork()
    {
        if (m_running) return;
        m_running = true;
        m_state = State.Starting;
        StartThread(ServerThread);
    }

    public void Disconnect()
    {
        if (!m_running) return;
        m_running = false;

        CloseSocket(m_socket); m_socket = null;

        Thread[] threads;
        lock (m_threads) { threads = m_threads.ToArray(); m_threads.Clear(); }
        foreach (Thread t in threads) if (t != Thread.CurrentThread) t.Join(500);

        m_state = State.Stopped;
        Debug.Log("[UDP SERVER] Stopped");
    }

    void OnDestroy() { Disconnect(); }

    void Update()
    {
        Packet p;
        while (m_inbox.TryDequeue(out p)) HandleMessage(p.data, p.from);

        if (m_state != State.Running) return;
        foreach (ClientProxy c in m_clients) c.connection.Update();
        if (Time.time >= m_nextTick)
        {
            m_nextTick = Time.time + TickInterval;
            Tick();
        }
        m_sim.Update();
        ShowClients();

        if (Time.realtimeSinceStartup < m_nextCheck) return;
        m_nextCheck = Time.realtimeSinceStartup + CheckInterval;
        CheckClients();
    }

    // Every tick each client gets its events not acked yet, and at least one packet, so our acks travel.
    void Tick()
    {
        foreach (ClientProxy c in m_clients)
        {
            byte[] events = c.connection.Events.WritePacket();
            if (events != null) c.connection.Events.OnSent(SendPacket(events, c));
            if (!c.sentThisTick) SendPacket(Serializer.WriteKeepAlive(), c);
            c.sentThisTick = false;
        }
    }

    // TCP decides who is in the room, and UDP silence decides who is still there.
    void CheckClients()
    {
        LobbyServer lobby = ServerSession.Server;
        float now = Time.realtimeSinceStartup;

        for (int i = m_clients.Count - 1; i >= 0; i--)
        {
            ClientProxy c = m_clients[i];
            if (lobby != null && !lobby.Players.Contains(c.name)) Forget(c);
            else if (now - c.lastSeen > Timeout) TimeOut(c);
        }
    }

    // 5 s without a single packet: take its player off every screen and out of the lobby.
    void TimeOut(ClientProxy c)
    {
        Debug.Log("[UDP SERVER] " + c.name + " timed out");
        Forget(c);
        SendEvent(Serializer.WritePlayerLeft(c.objectId), null);

        GameSpawner spawner = FindAnyObjectByType<GameSpawner>();
        if (spawner != null) spawner.RemovePlayer(c.objectId);
        if (ServerSession.Server != null) ServerSession.Server.Kick(c.name, "timed out");
    }

    void Forget(ClientProxy c)
    {
        m_clients.Remove(c);
        RemoteStates.Remove(c.objectId);
        NetDebugOverlay.SetLine(c.name, null);
    }

    void ShowClients()
    {
        float now = Time.realtimeSinceStartup;
        foreach (ClientProxy c in m_clients)
        {
            DeliveryNotificationManager d = c.connection.Delivery;
            NetDebugOverlay.SetLine(c.name, "player " + c.playerId + ", id " + c.objectId + ", ping " + c.pingMs +
                                    " ms, silent " + (now - c.lastSeen).ToString("0.0") + " s, lost " +
                                    Mathf.RoundToInt(d.Loss * 100f) + " %, events waiting " + c.connection.Events.Unacked);
        }
    }

    void ServerThread()
    {
        Socket socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            socket.ReceiveTimeout = 200;
            try { socket.IOControl(SioUdpConnReset, new byte[] { 0 }, null); } catch { }
        }
        catch (SocketException e)
        {
            if (socket != null) { try { socket.Close(); } catch { } }
            LastError = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? "UDP port " + port + " is already being used."
                : "Unable to create UDP server: " + e.SocketErrorCode;
            m_running = false;
            m_state = State.Failed;
            return;
        }

        m_socket = socket;
        m_sim = new NetSim(socket);
        m_state = State.Running;
        Debug.Log("[UDP SERVER] Listening on " + port);

        byte[] buffer = new byte[MaxPacketSize];
        while (m_running)
        {
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int read;
            try { read = socket.ReceiveFrom(buffer, ref remote); }
            catch (SocketException e)
            {
                if (IsTransient(e.SocketErrorCode)) continue;
                return;
            }
            catch (ObjectDisposedException) { return; }

            if (read <= 0) continue;

            byte[] data = new byte[read];
            Buffer.BlockCopy(buffer, 0, data, 0, read);
            m_inbox.Enqueue(new Packet { data = data, from = (IPEndPoint)remote });
        }
    }

    static bool IsTransient(SocketError error)
    {
        return error == SocketError.TimedOut
            || error == SocketError.WouldBlock
            || error == SocketError.ConnectionReset
            || error == SocketError.MessageSize;
    }

    void HandleMessage(byte[] received, IPEndPoint from)
    {
        if (received.Length == 0) return;
        NetDebugOverlay.CountReceived(received.Length);

        // A known client: its connection reads the header (and drops old packets). Anyone else can
        // only be saying Hello, so the header is skipped.
        byte[] data;
        ClientProxy client = FindClient(from);
        if (client != null)
        {
            if (!client.connection.TryUnwrap(received, out data)) return;
            client.lastSeen = Time.realtimeSinceStartup;
        }
        else if (!NetConnection.TrySkipHeader(received, out data)) return;

        switch ((MsgType)data[0])
        {
            case MsgType.Hello:
                HandleHello(data, from);
                break;

            case MsgType.PlayerState:
                {
                    PlayerStateDTO state;
                    if (client == null || !Serializer.TryRead(data, out state)) return;
                    state.objectId = client.objectId;   // trust the address, not what the packet says
                    if (!ServerSession.StoreIfNewer(RemoteStates, state)) return;   // the replication packet takes it to the others

                    GameObject player = ServerSession.Linking.Find(client.objectId);
                    if (player != null) player.GetComponent<PlayerNetSync>().OnStateReceived(state);
                    break;
                }

            case MsgType.Ping:
                {
                    float time;
                    int pingMs;
                    if (client == null || !Serializer.TryReadPing(data, out time, out pingMs)) return;
                    client.pingMs = pingMs;
                    SendPacket(Serializer.WritePong(time), client);
                    break;
                }

            case MsgType.Events:
                if (client == null) return;
                try
                {
                    BinaryReader reader = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
                    client.connection.Events.ReadPacket(reader, message => HandleEvent(message, client));
                }
                catch (EndOfStreamException) { }   // broken packet
                break;
        }
    }

    // What a client's reliable channel brings: each event once, in order.
    void HandleEvent(byte[] data, ClientProxy client)
    {
        if (data.Length == 0) return;

        switch ((MsgType)data[0])
        {
            case MsgType.ButtonPress:
                {
                    uint pressSeq;
                    int key;
                    if (!Serializer.TryReadButtonPress(data, out pressSeq, out key)) return;
                    // a repeat of a press we already did
                    if ((int)(pressSeq - client.lastPress) <= 0) return;
                    client.lastPress = pressSeq;
                    PButton.PressFromNetwork(key);
                    SendButtonState(PButton.Mask);
                    break;
                }

            case MsgType.Shoot:
                {
                    uint shotSeq;
                    bool facingRight;
                    if (!Serializer.TryReadShoot(data, out shotSeq, out facingRight)) return;
                    // a repeat of a shot we already did
                    if ((int)(shotSeq - client.lastShot) <= 0) return;
                    client.lastShot = shotSeq;
                    if (BulletSpawner.Instance != null) BulletSpawner.Instance.TryShoot(client.objectId, facingRight);
                    break;
                }

            case MsgType.Trampoline:
                {
                    int index;
                    if (!Serializer.TryReadTrampoline(data, out index)) return;
                    Trampoline.PlayFromNetwork(index);
                    SendEvent(data, client);
                    break;
                }
        }
    }

    // Hello: <name, version>. The name must be one the TCP lobby gave out. The answer is Welcome,
    // with the network ID of every player, so the client knows which ID is which player.
    void HandleHello(byte[] data, IPEndPoint from)
    {
        string name;
        int version;
        if (!Serializer.TryReadHello(data, out name, out version)) return;

        if (version != ServerSession.GameVersion)
        {
            SendConnectionless(Serializer.WriteRefuse("Different game version (host " + ServerSession.GameVersion +
                                                      ", you " + version + ")"), from);
            return;
        }

        LobbyServer lobby = ServerSession.Server;
        if (lobby == null) return;

        int playerId = lobby.Players.IndexOf(name);
        if (playerId <= 0)   // -1: not in the room. 0: that is the host.
        {
            SendConnectionless(Serializer.WriteRefuse("You are not in this game"), from);
            return;
        }

        // The game scene is still loading here: no IDs yet. The client repeats Hello, so wait.
        GameSpawner spawner = FindAnyObjectByType<GameSpawner>();
        int objectId = spawner != null ? spawner.NetworkIdOf(name) : 0;
        if (objectId == 0) return;

        ClientProxy client = FindClientByName(name);
        if (client == null)
        {
            client = new ClientProxy { name = name };
            m_clients.Add(client);
            Debug.Log("[UDP SERVER] " + name + " joined as player " + playerId + ", network ID " + objectId);
        }
        // A new address (or the same name joining again) starts a new connection: its numbers start at 0.
        if (client.connection == null || !from.Equals(client.endpoint)) client.connection = NewConnection(objectId);
        client.endpoint = from;
        client.playerId = playerId;
        client.objectId = objectId;
        client.lastSeen = Time.realtimeSinceStartup;

        SendPacket(Serializer.Write(BuildWelcome(spawner, client)), client);
    }

    static WelcomeDTO BuildWelcome(GameSpawner spawner, ClientProxy client)
    {
        List<int> ids = new List<int>();
        List<string> names = new List<string>();
        foreach (string playerName in spawner.Players.Keys)
        {
            ids.Add(spawner.NetworkIdOf(playerName));
            names.Add(playerName);
        }

        return new WelcomeDTO
        {
            playerId = client.playerId,
            objectId = client.objectId,
            objectIds = ids.ToArray(),
            names = names.ToArray(),
        };
    }

    NetConnection NewConnection(int objectId)
    {
        NetConnection connection = new NetConnection();
        connection.onDelivery = (sequence, arrived) =>
        {
            if (ReplicationDelivery != null) ReplicationDelivery(objectId, sequence, arrived);
        };
        return connection;
    }

    public void SendButtonState(int mask)
    {
        if (m_state != State.Running) return;
        SendEvent(Serializer.WriteButtonState(++m_buttonSeq, mask), null);
    }

    // the host bounced on a trampoline, the clients that did it send theirs to HandleEvent
    public void SendTrampoline(int index)
    {
        if (m_state != State.Running) return;
        SendEvent(Serializer.WriteTrampoline(index), null);
    }

    public void SendGameState(GameStateDTO game)
    {
        if (m_state != State.Running) return;
        SendToOthers(Serializer.Write(game), null);
    }

    // The players' network ids of the clients connected now, one replication manager each.
    public List<int> ClientIds()
    {
        List<int> ids = new List<int>();
        foreach (ClientProxy c in m_clients) ids.Add(c.objectId);
        return ids;
    }

    // One client's replication packet. Returns its number, to learn later if it arrived, or -1.
    public int SendReplication(int clientId, byte[] packet)
    {
        if (m_state != State.Running) return -1;
        foreach (ClientProxy c in m_clients)
            if (c.objectId == clientId) return SendPacket(packet, c);
        return -1;
    }

    // Every client except 'skip' (the one who sent it). null = all of them.
    void SendToOthers(byte[] packet, ClientProxy skip)
    {
        foreach (ClientProxy c in m_clients)
            if (c != skip) SendPacket(packet, c);
    }

    // An event: it goes in the reliable channel of every client except 'skip'.
    void SendEvent(byte[] message, ClientProxy skip)
    {
        foreach (ClientProxy c in m_clients)
            if (c != skip) c.connection.Events.Send(message);
    }

    // Header of this client's connection + our packet. Returns the packet number.
    int SendPacket(byte[] packet, ClientProxy to)
    {
        if (m_sim == null || m_socket == null || to.endpoint == null) return -1;
        int sequence;
        byte[] data = to.connection.Wrap(packet, out sequence);
        to.sentThisTick = true;
        NetDebugOverlay.CountSent(data.Length);
        m_sim.Send(data, to.endpoint);
        return sequence;
    }

    // To an address with no connection (a refused Hello): a connection of its own, used once.
    void SendConnectionless(byte[] packet, IPEndPoint to)
    {
        if (m_sim == null || m_socket == null) return;
        int sequence;
        byte[] data = new NetConnection().Wrap(packet, out sequence);
        NetDebugOverlay.CountSent(data.Length);
        m_sim.Send(data, to);
    }

    ClientProxy FindClient(IPEndPoint ep)
    {
        foreach (ClientProxy c in m_clients) if (c.endpoint != null && c.endpoint.Equals(ep)) return c;
        return null;
    }

    ClientProxy FindClientByName(string name)
    {
        foreach (ClientProxy c in m_clients) if (c.name == name) return c;
        return null;
    }

    void StartThread(ThreadStart work)
    {
        Thread t = new Thread(work);
        t.IsBackground = true;
        lock (m_threads) m_threads.Add(t);
        t.Start();
    }

    void CloseSocket(Socket socket)
    {
        if (socket == null) return;
        try { socket.Close(); } catch { }
    }
}
