using UnityEngine;

// The time at which we draw what others sent (Lab 9, entity interpolation). We never draw the
// newest state: we draw a moment Delay seconds older, so there is almost always a state before and
// one after it to interpolate between, even with jitter and a lost packet.
// The clock follows the sender's own time (the time written in each packet): it runs with our
// frames and is nudged toward "newest received - Delay", and jumps if it is far off.
public class RenderClock
{
    public static float Delay = 0.1f;   // seconds behind the newest state, two ticks at 20 per second

    const float CatchUp = 2f;      // how fast an error is corrected, per second
    const float SnapError = 0.25f; // a bigger error is not corrected little by little, the clock jumps

    float m_newest;
    float m_time;
    bool m_started;

    public bool Started { get { return m_started; } }
    public float Now { get { return m_time; } }

    // A packet arrived with the sender's time on it.
    public void Observe(float senderTime)
    {
        if (!m_started)
        {
            m_started = true;
            m_newest = senderTime;
            m_time = senderTime - Delay;
            return;
        }
        if (senderTime > m_newest) m_newest = senderTime;
    }

    // Every frame.
    public void Advance(float deltaTime)
    {
        if (!m_started) return;

        m_time += deltaTime;
        float error = m_newest - Delay - m_time;
        if (Mathf.Abs(error) > SnapError) m_time = m_newest - Delay;
        else m_time += error * Mathf.Min(1f, deltaTime * CatchUp);
    }
}
