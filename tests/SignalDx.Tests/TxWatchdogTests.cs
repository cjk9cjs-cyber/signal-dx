using SignalDx.Ft8;
using Xunit;

namespace SignalDx.Tests;

public class TxWatchdogTests
{
    static readonly DateTime T0 = new(2026, 12, 28, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void DefaultTimeoutIsSixMinutesAndClampsToJtdxRange()
    {
        var wd = new TxWatchdog();
        Assert.Equal(6, TxWatchdog.DefaultMinutes);
        Assert.Equal(6, wd.TimeoutMinutes);
        Assert.Equal(0, TxWatchdog.ClampMinutes(-3));
        Assert.Equal(99, TxWatchdog.ClampMinutes(150));
        wd.SetTimeoutMinutes(10);
        Assert.Equal(10, wd.TimeoutMinutes);
        wd.SetTimeoutMinutes(0);
        Assert.Equal(0, wd.TimeoutMinutes);
        Assert.False(wd.IsActive(wsprMode: false));
        Assert.Equal("", wd.Label(wsprMode: false));
    }

    [Fact]
    public void DisabledOrWsprNeverTrips()
    {
        var wd = new TxWatchdog();
        wd.SetTimeoutMinutes(0);
        AdvanceMinutes(wd, 12, "FT8", recentTx: true);
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: false));
        Assert.Equal(0, wd.IdleMinutes);

        wd.SetTimeoutMinutes(2);
        AdvanceMinutes(wd, 4, "WSPR2", recentTx: true, wspr: true);
        Assert.False(wd.IsActive(wsprMode: true));
        Assert.False(wd.ShouldTrip(wsprMode: true, transmitting: false));
        Assert.Equal(0, wd.IdleMinutes);
    }

    [Fact]
    public void IdleMinutesCountOnlyAfterRecentTxThenTripWhenTxIdle()
    {
        var wd = new TxWatchdog();
        wd.SetTimeoutMinutes(3);

        AdvanceMinutes(wd, 5, "FT8", recentTx: false);
        Assert.Equal(0, wd.IdleMinutes);
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: false));

        AdvanceMinutes(wd, 2, "FT8", recentTx: true);
        Assert.Equal(2, wd.IdleMinutes);
        Assert.Equal("WD 1m", wd.Label(wsprMode: false));
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: false));

        wd.OnUtcMinute(false, "FT8", T0.AddMinutes(3), T0.AddMinutes(3).AddSeconds(-10), transmitting: true);
        Assert.Equal(3, wd.IdleMinutes);
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: true));

        Assert.True(wd.ShouldTrip(wsprMode: false, transmitting: false));
        wd.Trip();
        Assert.True(wd.Tripped);
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: false));
        Assert.Equal("WD 0m", wd.Label(wsprMode: false));
    }

    [Fact]
    public void OperatorActivityOrQsoProgressResetsIdleAndTrip()
    {
        var wd = new TxWatchdog();
        wd.SetTimeoutMinutes(2);
        AdvanceMinutes(wd, 2, "FT8", recentTx: true);
        Assert.True(wd.ShouldTrip(wsprMode: false, transmitting: false));
        wd.Trip();

        wd.Reset();
        Assert.False(wd.Tripped);
        Assert.Equal(0, wd.IdleMinutes);
        Assert.Equal("WD 2m", wd.Label(wsprMode: false));
        Assert.False(wd.ShouldTrip(wsprMode: false, transmitting: false));

        Assert.True(TxWatchdog.QsoProgressResets(enableTx: true, autoSequence: true));
        Assert.False(TxWatchdog.QsoProgressResets(enableTx: true, autoSequence: false));
        Assert.False(TxWatchdog.QsoProgressResets(enableTx: false, autoSequence: true));
    }

    [Fact]
    public void Ft4UsesShorterRecentTxWindowThanFt8()
    {
        Assert.Equal(32, TxWatchdog.RecentTxWindowSeconds("FT8"));
        Assert.Equal(16, TxWatchdog.RecentTxWindowSeconds("FT4"));
        Assert.Equal(134, TxWatchdog.RecentTxWindowSeconds("JT65"));

        var wd = new TxWatchdog();
        wd.SetTimeoutMinutes(1);
        // 20 s after TX is still recent for FT8, stale for FT4.
        wd.OnUtcMinute(false, "FT8", T0, T0.AddSeconds(-20), transmitting: false);
        Assert.Equal(1, wd.IdleMinutes);

        wd.Reset();
        wd.OnUtcMinute(false, "FT4", T0, T0.AddSeconds(-20), transmitting: false);
        Assert.Equal(0, wd.IdleMinutes);
    }

    static void AdvanceMinutes(TxWatchdog wd, int minutes, string mode, bool recentTx, bool wspr = false)
    {
        for (int i = 1; i <= minutes; i++)
        {
            DateTime now = T0.AddMinutes(i);
            DateTime? lastTx = recentTx ? now.AddSeconds(-8) : null;
            wd.OnUtcMinute(wspr, mode, now, lastTx, transmitting: false);
        }
    }
}
