using System.IO;
using UnityEngine;

// A bullet. Position, velocity and owner travel in the replication packet.
// Its collider is a trigger and it is the hitbox: every frame the bullet moves that shape along its path,
// so it never tunnels through a wall, never gets stuck in one and nobody can stand on it.
// The host (or this PC alone, without a network) moves it and decides what it hits.
// On a client it is only a copy, drawn at the render time of the other players (Lab 9), so a bullet
// and the player it hits are seen at the same moment: it appears when its shooter is seen shooting,
// goes straight from the last state the host sent, and disappears when the host's hit is reached.
[RequireComponent(typeof(Collider2D))]
public class ReplicatedBullet : ReplicatedObject
{
    const float MaxDestroyWait = 0.5f;   // a destroy is shown at its time, but never later than this

    [SerializeField] float lifeTime = 2f;   // seconds until it disappears if it hits nothing

    public Vector2 velocity;
    public int ownerId;   // network id of the player who shot it

    static readonly RaycastHit2D[] s_hits = new RaycastHit2D[8];

    SpriteRenderer m_sprite;
    Renderer[] m_renderers;
    Collider2D m_collider;
    ContactFilter2D m_filter;
    float m_deadline;
    bool m_finished;
    bool m_shotShown;

    // a client's copy: the last state of the host and when it was, in the host's time
    Vector2 m_statePosition;
    float m_stateTime;
    float m_firstTime;
    float m_destroyTime;
    float m_destroyDeadline;
    bool m_hasState;
    bool m_destroying;

    //bounds
    Transform m_leftBound;
    Transform m_rightBound;

    void Awake()
    {
        m_sprite = GetComponentInChildren<SpriteRenderer>();
        m_renderers = GetComponentsInChildren<Renderer>();
        m_collider = GetComponent<Collider2D>();
        m_collider.isTrigger = true;    // a solid bullet could be stood on
        m_filter.useTriggers = false;   // walls and players, not the trigger zones
        m_deadline = Time.time + lifeTime;

        GameSpawner spawner = FindAnyObjectByType<GameSpawner>();
        if (spawner != null)
        {
            m_leftBound = spawner.LeftBound;
            m_rightBound = spawner.RightBound;
        }
    }

    public void SetVelocity(Vector2 value)
    {
        velocity = value;

        // the sprite looks right, so it is flipped when the bullet goes left
        if (m_sprite != null && value.x != 0f) m_sprite.flipX = value.x < 0f;
    }

    public override void Write(BinaryWriter w)
    {
        base.Write(w);
        w.Write(velocity.x);
        w.Write(velocity.y);
        w.Write(ownerId);
    }

    public override void Read(BinaryReader r)
    {
        Vector2 position = new Vector2(r.ReadSingle(), r.ReadSingle());
        float vx = r.ReadSingle();
        float vy = r.ReadSingle();
        SetVelocity(new Vector2(vx, vy));
        ownerId = r.ReadInt32();

        WorldReplicationClient replication = WorldReplicationClient.Instance;
        float time = replication != null ? replication.PacketTime : 0f;
        if (!m_hasState)
        {
            m_hasState = true;
            m_firstTime = time;
            transform.position = new Vector3(position.x, position.y, transform.position.z);
            SetVisible(false);   // until the render time reaches the shot
        }
        m_statePosition = position;
        m_stateTime = time;
    }

    // the host hit something: the copy goes on until the render time reaches that moment
    public override void OnReplicatedDestroy(float hostTime)
    {
        m_destroying = true;
        m_destroyTime = hostTime;
        m_destroyDeadline = Time.time + MaxDestroyWait;
    }

    void SetVisible(bool visible)
    {
        foreach (Renderer r in m_renderers) r.enabled = visible;
    }

    // a client learns that someone shot from the first copy of its bullet and plays the animation
    void ShowShot()
    {
        if (m_shotShown) return;

        GameObject owner = ServerSession.Linking.Find(ownerId);
        if (owner == null) return;
        m_shotShown = true;

        Vector3 position = transform.position;
        position.z = owner.transform.position.z;
        transform.position = position;

        PlayerNetSync sync = owner.GetComponent<PlayerNetSync>();
        if (sync != null && !sync.IsLocal) sync.PlayShoot();
    }

    void Update()
    {
        if (m_finished) return;

        Vector2 step = velocity * Time.deltaTime;

        if (!ServerSession.HasAuthority)
        {
            FollowHost();
            return;
        }

        if (step.sqrMagnitude > 0f)
        {
            Physics2D.SyncTransforms();   // the collider must be where the bullet is before it is moved
            Sweep(step);
        }
        if (m_finished) return;

        transform.position += (Vector3)step;
        WrapAround();
        if (Time.time >= m_deadline) Remove();
    }

    // a client's copy, drawn at the render time of the other players
    void FollowHost()
    {
        WorldReplicationClient replication = WorldReplicationClient.Instance;
        if (replication == null || !m_hasState) return;
        float renderTime = replication.RenderTime;

        if (m_destroying && (renderTime >= m_destroyTime || Time.time >= m_destroyDeadline))
        {
            m_finished = true;
            Destroy(gameObject);
            return;
        }
        if (renderTime < m_firstTime) return;   // not shot yet at the moment we draw

        if (!m_shotShown)
        {
            SetVisible(true);
            ShowShot();
        }

        // a bullet goes straight: from the host's last state to the render time
        Vector2 position = m_statePosition + velocity * (renderTime - m_stateTime);
        transform.position = new Vector3(WrapX(position.x), position.y, transform.position.z);
    }

    float WrapX(float x)
    {
        if (m_leftBound == null || m_rightBound == null) return x;
        float left = m_leftBound.position.x;
        float right = m_rightBound.position.x;
        if (x > right) return left + (x - right);
        if (x < left) return right - (left - x);
        return x;
    }

    //wrap like playercontroller
    void WrapAround()
    {
        if (m_leftBound == null || m_rightBound == null) return;

        Vector3 pos = transform.position;

        if (pos.x > m_rightBound.position.x) pos.x = m_leftBound.position.x;
        else if (pos.x < m_leftBound.position.x) pos.x = m_rightBound.position.x;
        else return;

        transform.position = pos;
    }

    // moves the collider along the path of this frame: the first wall stops the bullet, and so does the first player it can hit
    void Sweep(Vector2 step)
    {
        Vector2 direction = step.normalized;
        int count = m_collider.Cast(direction, m_filter, s_hits, step.magnitude);

        int nearest = -1;
        for (int i = 0; i < count; i++)
        {
            PlayerNetSync player = s_hits[i].collider.GetComponentInParent<PlayerNetSync>();
            if (player != null && !CanHit(player)) continue;
            if (nearest < 0 || s_hits[i].distance < s_hits[nearest].distance) nearest = i;
        }
        if (nearest < 0) return;

        transform.position += (Vector3)(direction * s_hits[nearest].distance);
        Stop(s_hits[nearest].collider.GetComponentInParent<PlayerNetSync>());
    }

    // a bullet goes through the player who shot it
    bool CanHit(PlayerNetSync player)
    {
        return player.NetworkId != ownerId || (BulletSpawner.Instance != null && BulletSpawner.Instance.HurtsShooter);
    }

    void Stop(PlayerNetSync hitPlayer)
    {
        if (hitPlayer != null && BulletSpawner.Instance != null) BulletSpawner.Instance.OnHit(hitPlayer);
        Remove();
    }

    void Remove()
    {
        m_finished = true;
        if (WorldReplicationHost.Instance != null) WorldReplicationHost.Instance.Despawn(this);
        else Destroy(gameObject);
    }
}
