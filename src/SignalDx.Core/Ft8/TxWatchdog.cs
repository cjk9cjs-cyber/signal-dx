namespace SignalDx.Ft8;

/// <summary>
/// JTDX runaway Tx watchdog. Timeout is minutes: 0 = Disabled, 1-99, default 6.
/// Idle minutes count on the UTC minute while a recent transmission has occurred.
/// Operator activity, AutoSeq QSO progress, and a changed TX message reset the timer.
/// </summary>
public sealed class TxWatchdog
{
    public const int MinMinutes = 0;
    public const int MaxMinutes = 99;
    public const int DefaultMinutes = 6;
    public const string ExpiredStatus = "Tx watchdog expired";

    public int TimeoutMinutes { get; private set; } = DefaultMinutes;
    public int IdleMinutes { get; private set; }
    public bool Tripped { get; private set; }

    public static int ClampMinutes(int minutes) =>
        Math.Clamp(minutes, MinMinutes, MaxMinutes);

    public bool IsActive(bool wsprMode) => TimeoutMinutes > 0 && !wsprMode;

    public int RemainingMinutes(bool wsprMode) =>
        IsActive(wsprMode) ? Math.Max(0, TimeoutMinutes - IdleMinutes) : 0;

    public string Label(bool wsprMode) =>
        IsActive(wsprMode) ? $"WD {RemainingMinutes(wsprMode)}m" : "";

    public void SetTimeoutMinutes(int minutes)
    {
        TimeoutMinutes = ClampMinutes(minutes);
        if (TimeoutMinutes <= 0)
            Reset();
    }

    public void Reset()
    {
        IdleMinutes = 0;
        Tripped = false;
    }

    /// <summary>JTDX only advances idle minutes when TX stopped recently.</summary>
    public static int RecentTxWindowSeconds(string? mode)
    {
        string m = (mode ?? "").Trim().ToUpperInvariant();
        return m switch
        {
            "FT4" => 16,
            "FT8" or "" => 32,
            _ => 134
        };
    }

    /// <summary>
    /// JTDX <c>on_the_minute</c>: increment idle when the watchdog is on, the mode is not WSPR,
    /// and (unless already tripped) the last TX ended inside the mode window.
    /// </summary>
    public void OnUtcMinute(
        bool wsprMode,
        string? mode,
        DateTime utcNow,
        DateTime? lastTxEndUtc,
        bool transmitting)
    {
        if (!IsActive(wsprMode))
        {
            Reset();
            return;
        }

        bool update = true;
        if (!Tripped)
        {
            DateTime? txEnd = lastTxEndUtc;
            if (transmitting)
                txEnd = utcNow;
            if (txEnd is null)
                update = false;
            else if ((utcNow - txEnd.Value).TotalSeconds > RecentTxWindowSeconds(mode))
                update = false;
        }

        if (update && IdleMinutes < TimeoutMinutes)
            IdleMinutes++;
    }

    /// <summary>JTDX trips once per second after idle reaches the timeout and TX is idle.</summary>
    public bool ShouldTrip(bool wsprMode, bool transmitting)
    {
        if (Tripped) return false;
        if (!IsActive(wsprMode)) return false;
        if (transmitting) return false;
        return IdleMinutes >= TimeoutMinutes;
    }

    public void Trip() => Tripped = true;

    /// <summary>JTDX resets on AutoSeq RCALL / RREPORT while Enable TX and AutoSeq are on.</summary>
    public static bool QsoProgressResets(bool enableTx, bool autoSequence) =>
        enableTx && autoSequence;
}
