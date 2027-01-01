using SignalDx.Ft8;
using SignalDx.Models;
using Xunit;

namespace SignalDx.Tests;

public class HeardCallTableTests
{
    [Fact]
    public void CqThenSameHzHash_RestoresFullCall()
    {
        var table = new HeardCallTable();
        var t0 = new DateTime(2027, 1, 1, 17, 19, 0, DateTimeKind.Utc);
        table.RememberMessage("CQ VP2MAA FK86", 2409, t0);

        string resolved = table.ResolveMessage("KA1MXL <...> R-12", 2409, t0.AddSeconds(15), "K9CJS");
        Assert.Equal("KA1MXL VP2MAA R-12", resolved);

        string hashedTx = table.ResolveMessage("KA1MXL <...> R+02", 2410, t0.AddSeconds(30), "K9CJS");
        Assert.Equal("KA1MXL VP2MAA R+02", hashedTx);
    }

    [Fact]
    public void Type4PartnerHash_RestoresCallHeardOnCq()
    {
        var table = new HeardCallTable();
        var t0 = new DateTime(2027, 1, 1, 17, 20, 0, DateTimeKind.Utc);
        table.RememberMessage("CQ VP2MAA FK86", 1500, t0);

        Assert.Equal(
            "PJ4/W1ABC VP2MAA RR73",
            table.ResolveMessage("PJ4/W1ABC <...> RR73", 1500, t0.AddSeconds(15), "K9CJS"));
    }

    [Fact]
    public void AddresseeHash_UsesUniqueQsoPartner()
    {
        var table = new HeardCallTable();
        var t0 = new DateTime(2027, 1, 1, 17, 21, 0, DateTimeKind.Utc);
        table.RememberMessage("CQ VP2MAA FK86", 1500, t0);
        table.RememberMessage("KA1MXL VP2MAA R-12", 1500, t0.AddSeconds(15));

        Assert.Equal(
            "VP2MAA KA1MXL RR73",
            table.ResolveMessage("<...> KA1MXL RR73", 1810, t0.AddSeconds(30), "K9CJS"));
    }

    [Fact]
    public void AmbiguousSameHz_LeavesHashUnresolved()
    {
        var table = new HeardCallTable();
        var t0 = new DateTime(2027, 1, 1, 17, 22, 0, DateTimeKind.Utc);
        table.RememberMessage("CQ VP2MAA FK86", 1500, t0);
        table.RememberMessage("CQ K1ABC FN42", 1502, t0);

        Assert.Equal(
            "<...> W1XYZ -10",
            table.ResolveMessage("<...> W1XYZ -10", 1501, t0.AddSeconds(15), "K9CJS"));
    }

    [Fact]
    public void DoesNotResolveUnknownHashToMyCall()
    {
        var table = new HeardCallTable();
        var t0 = DateTime.UtcNow;
        table.RememberMessage("CQ K9CJS EN52", 1500, t0);

        Assert.Equal(
            "<...> VP2MAA -10",
            table.ResolveMessage("<...> VP2MAA -10", 1500, t0.AddSeconds(15), "K9CJS"));
    }

    [Fact]
    public void UnknownHash_StaysUnresolved()
    {
        var table = new HeardCallTable();
        Assert.Equal("<...> EA5IXU -24", table.ResolveMessage("<...> EA5IXU -24", 1393, DateTime.UtcNow, "K9CJS"));
        Assert.True(HeardCallTable.HasUnresolvedHash("<...> EA5IXU -24"));
    }
}
