using SignalDx.Ft8;
using Xunit;

namespace SignalDx.Tests;

public class HeardCallTableTests
{
    [Fact]
    public void UnresolvedHashToken_IsRecognized()
    {
        Assert.True(Ft8MessageBuilder.IsUnresolvedHashToken("<...>"));
        Assert.True(Ft8MessageBuilder.IsUnresolvedHashToken("..."));
        Assert.False(Ft8MessageBuilder.IsUnresolvedHashToken("<VP2MAA>"));
        Assert.False(Ft8MessageBuilder.IsUnresolvedHashToken("VP2MAA"));
    }
}
