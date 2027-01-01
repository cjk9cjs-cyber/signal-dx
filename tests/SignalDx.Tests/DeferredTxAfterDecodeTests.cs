using SignalDx.Ft8;
using Xunit;

namespace SignalDx.Tests;

public class DeferredTxAfterDecodeTests
{
    [Fact]
    public void BackgroundHitWhileDecodePending_DoesNotReleaseTx()
    {
        Assert.False(DeferredTxAfterDecode.MayRelease(
            deferTxUntilDecode: true,
            DeferredTxAfterDecode.Source.BackgroundPass));
        Assert.False(DeferredTxAfterDecode.MayBackgroundAutoReply(
            transmitting: false,
            deferTxUntilDecode: true));
        Assert.False(DeferredTxAfterDecode.MayKeyNow(deferTxUntilDecode: true));
    }

    [Fact]
    public void CurrentDecodeCompletion_MayReleaseTx()
    {
        Assert.True(DeferredTxAfterDecode.MayRelease(
            deferTxUntilDecode: true,
            DeferredTxAfterDecode.Source.CurrentRxPass));
        Assert.True(DeferredTxAfterDecode.MayKeyNow(deferTxUntilDecode: false));
    }

    [Fact]
    public void DecodeSkipOrFail_StillReleasesTx()
    {
        Assert.True(DeferredTxAfterDecode.MayRelease(
            deferTxUntilDecode: true,
            DeferredTxAfterDecode.Source.DecodeSkipOrFail));
    }

    [Fact]
    public void NothingReleasesWhenTxWasNotDeferred()
    {
        Assert.False(DeferredTxAfterDecode.MayRelease(
            deferTxUntilDecode: false,
            DeferredTxAfterDecode.Source.CurrentRxPass));
        Assert.False(DeferredTxAfterDecode.MayRelease(
            deferTxUntilDecode: false,
            DeferredTxAfterDecode.Source.BackgroundPass));
        Assert.True(DeferredTxAfterDecode.MayBackgroundAutoReply(
            transmitting: false,
            deferTxUntilDecode: false));
        Assert.False(DeferredTxAfterDecode.MayBackgroundAutoReply(
            transmitting: true,
            deferTxUntilDecode: false));
    }
}
