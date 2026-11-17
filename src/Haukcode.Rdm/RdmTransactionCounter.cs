namespace Haukcode.Rdm;

/// <summary>
/// Hands out RDM transaction numbers: 0, 1, ... 255, 0, ... (E1.20 6.2.6: "increment this field
/// every time an RDM packet is transmitted"). Thread-safe; controllers that share a line or a
/// gateway can share one so their numbers don't overlap.
/// </summary>
public sealed class RdmTransactionCounter
{
    private int next;

    /// <summary>The next transaction number.</summary>
    public byte Next() => (byte)(Interlocked.Increment(ref this.next) - 1);
}
