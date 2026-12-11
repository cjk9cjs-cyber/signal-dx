using SignalDx.Ft8;
using SignalDx.Geo;
using Xunit;

namespace SignalDx.Tests;

public class BundledDataTests
{
    [Fact]
    public void CallGridDatabase_LooksUpBundledGrid()
    {
        Assert.Equal("EN52", CallGridDatabase.Lookup("AB9AI"));
    }

    [Fact]
    public void CallGridDatabase_PrefersSixCharacterGrid()
    {
        Assert.Equal("EN54TG", CallGridDatabase.PreferredGrid("AB9AH", "EN54"));
    }

    [Fact]
    public void CallGridDatabase_Zs6mgm_IsSouthAfricaKg43()
    {
        // Stale EU grid (e.g. prior CT7BRV IM58) must not win over CALL3 for ZA.
        Assert.Equal("KG43CV", CallGridDatabase.Lookup("ZS6MGM"));
        Assert.Equal("KG43CV", CallGridDatabase.PreferredGrid("ZS6MGM", "IM58"));
    }

    [Fact]
    public void Maidenhead_En52xwToKg43cv_IsAbout8719Miles()
    {
        double? mi = Maidenhead.DistanceMiles("EN52XW", "KG43CV");
        Assert.NotNull(mi);
        Assert.InRange(mi!.Value, 8600, 8850);

        double? wrongEu = Maidenhead.DistanceMiles("EN52XW", "IM58");
        Assert.NotNull(wrongEu);
        Assert.InRange(wrongEu!.Value, 3900, 4100);
    }

    [Fact]
    public void KnownCallsigns_ContainsListedCall()
    {
        Assert.True(KnownCallsigns.Contains("1A0C"));
    }

    [Fact]
    public void KnownCallsigns_FlagsUnlistedCall()
    {
        Assert.False(KnownCallsigns.Contains("ZZ9ZZZ"));
    }
}
