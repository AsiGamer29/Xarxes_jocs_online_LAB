using System.IO;

// A run of packet numbers received in a row, the way acks travel (Lab 8): start and how many.
// Received 0, 1, 2, 5, 6 becomes two ranges, [0, 3] and [5, 2].
public class AckRange
{
    public int start;
    public byte count = 1;

    public AckRange(int sequence) { start = sequence; }

    // The next number in a row joins this range, up to 255.
    public bool ExtendIfShould(int sequence)
    {
        if (sequence != start + count || count == 255) return false;
        count++;
        return true;
    }

    public void Write(BinaryWriter writer)
    {
        writer.Write(start);
        writer.Write(count);
    }
}
