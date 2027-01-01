namespace SignalDx.Ft8;

/// <summary>
/// Auto-seq holds TX until the current slot's RX decode is applied.
/// Contest background hits from a previous period must not release that wait,
/// and Auto-seq must not key while the wait is still held.
/// A decode skip or failure still releases TX so the period is not missed.
/// </summary>
public static class DeferredTxAfterDecode
{
    public enum Source
    {
        /// <summary>Hits from the RX pass that just decoded the previous period.</summary>
        CurrentRxPass,
        /// <summary>Contest background leftovers, which can arrive at the next slot start.</summary>
        BackgroundPass,
        /// <summary>Decode did not run: skip, abort, busy timeout, or decoder error.</summary>
        DecodeSkipOrFail
    }

    /// <summary>True when this event may release Auto-seq's decode-before-TX wait.</summary>
    public static bool MayRelease(bool deferTxUntilDecode, Source source)
    {
        if (!deferTxUntilDecode)
            return false;
        return source is Source.CurrentRxPass or Source.DecodeSkipOrFail;
    }

    /// <summary>True when Auto-seq may key the radio now.</summary>
    public static bool MayKeyNow(bool deferTxUntilDecode) => !deferTxUntilDecode;

    /// <summary>
    /// Background may auto-reply only when TX has not started and the current slot
    /// is not still waiting for its RX decode.
    /// </summary>
    public static bool MayBackgroundAutoReply(bool transmitting, bool deferTxUntilDecode) =>
        !transmitting && !deferTxUntilDecode;
}
