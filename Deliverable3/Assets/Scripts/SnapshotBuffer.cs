using System.Collections.Generic;
using UnityEngine;

// The last states received of one remote player, each with the sender's time (Lab 9). Sample(t)
// gives the state at render time t: the position between the two states around t, and what the
// player was doing in the older one. Past the newest state it holds the newest, it never guesses.
public class SnapshotBuffer
{
    const float Keep = 1f;          // seconds of history
    const float BigJump = 5f;       // the level wraps around and players respawn: never interpolate across that

    readonly List<(float time, PlayerStateDTO state)> m_snapshots = new List<(float, PlayerStateDTO)>();

    public int Count { get { return m_snapshots.Count; } }

    public void Add(float time, PlayerStateDTO state)
    {
        int last = m_snapshots.Count - 1;
        if (last >= 0 && time <= m_snapshots[last].time) return;   // late or repeated

        m_snapshots.Add((time, state));
        while (m_snapshots.Count > 2 && m_snapshots[1].time < time - Keep) m_snapshots.RemoveAt(0);
    }

    public bool TrySample(float time, out PlayerStateDTO state)
    {
        state = default(PlayerStateDTO);
        int count = m_snapshots.Count;
        if (count == 0) return false;

        if (time <= m_snapshots[0].time) { state = m_snapshots[0].state; return true; }
        if (time >= m_snapshots[count - 1].time) { state = m_snapshots[count - 1].state; return true; }

        int i = 1;
        while (m_snapshots[i].time < time) i++;
        var a = m_snapshots[i - 1];
        var b = m_snapshots[i];

        state = a.state;
        Vector2 from = new Vector2(a.state.x, a.state.y);
        Vector2 to = new Vector2(b.state.x, b.state.y);
        if (Vector2.Distance(from, to) > BigJump) return true;   // stays at a until b's time

        float t = (time - a.time) / (b.time - a.time);
        Vector2 position = Vector2.Lerp(from, to, t);
        state.x = position.x;
        state.y = position.y;
        return true;
    }
}
