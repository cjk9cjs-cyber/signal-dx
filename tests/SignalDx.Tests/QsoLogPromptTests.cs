using SignalDx.Ft8;
using SignalDx.Models;
using Xunit;

namespace SignalDx.Tests;

public class QsoLogPromptTests
{
    static StationSettings Station() => new() { MyCall = "K9CJS", MyGrid = "EN52" };

    [Fact]
    public void Their73_ThenOurRr73_OffersLog_AndDoesNotSendSecond73()
    {
        var station = Station();
        var seq = new AutoSequencer();
        seq.StartWorking("W1ABC", "FN42", "-08");
        Assert.True(seq.TryAdvanceFromDecode("K9CJS W1ABC -12", station));
        Assert.Equal(QsoPhase.SentRogerReport, seq.Phase);

        // They send 73 first → we still owe RR73, and the log must be offered.
        Assert.True(seq.TryAdvanceFromDecode("K9CJS W1ABC 73", station));
        Assert.Equal(QsoPhase.Sent73, seq.Phase);
        Assert.Equal("W1ABC K9CJS RR73", seq.NextTxMessage(station));
        Assert.True(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: false, "W1ABC", QsoPhase.SentRogerReport, signedOff: false, Ft8QsoToken.SeventyThree));

        // After we transmit RR73 the QSO is signed off. Reciprocal 73 must not queue another TX.
        seq.MarkComplete();
        Assert.True(QsoLogPrompt.TheirReplyEndsQsoWithoutAnotherFarewell(QsoPhase.Complete, signedOff: true));
        Assert.True(AutoSequencer.FarewellAlreadySent(QsoPhase.Complete, signedOff: true));
        Assert.Null(seq.NextTxMessage(station));

        // If the first offer never opened, completion still offers the log.
        Assert.True(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: false, "W1ABC", QsoPhase.Complete, signedOff: true, Ft8QsoToken.SeventyThree));
        Assert.False(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: true, "W1ABC", QsoPhase.Complete, signedOff: true, Ft8QsoToken.SeventyThree));
    }

    [Fact]
    public void TheirRr73_AfterOurReport_OffersLog()
    {
        Assert.True(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: false, "OZ1FHU", QsoPhase.SentRogerReport, signedOff: false, Ft8QsoToken.Rr73));
        Assert.True(QsoLogPrompt.ShouldOfferAfterOurFarewellTx(
            alreadyShown: false, "OZ1FHU", "OZ1FHU K9CJS RR73"));
    }

    [Fact]
    public void WeSend73First_OffersLogAfterTx_ThenTheir73DoesNotQueueAnother73()
    {
        Assert.True(QsoLogPrompt.ShouldOfferAfterOurFarewellTx(
            alreadyShown: false, "F1TXI", "F1TXI K9CJS 73"));
        Assert.True(QsoLogPrompt.ShouldOfferAfterOurFarewellTx(
            alreadyShown: false, "F1TXI", "F1TXI K9CJS RR73"));

        // We already signed off. Their 73 completes the exchange and must not start another farewell.
        Assert.True(QsoLogPrompt.TheirReplyEndsQsoWithoutAnotherFarewell(QsoPhase.Complete, signedOff: true));
        Assert.True(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: false, "F1TXI", QsoPhase.Complete, signedOff: true, Ft8QsoToken.SeventyThree));
        Assert.False(QsoLogPrompt.ShouldOfferAfterOurFarewellTx(
            alreadyShown: true, "F1TXI", "F1TXI K9CJS RR73"));
    }

    [Fact]
    public void AlreadyShownOrMissingCall_DoesNotOfferAgain()
    {
        Assert.False(QsoLogPrompt.ShouldOffer(alreadyShown: true, "W1ABC"));
        Assert.False(QsoLogPrompt.ShouldOffer(alreadyShown: false, ""));
        Assert.False(QsoLogPrompt.ShouldOfferOnTheirFarewell(
            alreadyShown: false, "W1ABC", QsoPhase.SentRogerReport, signedOff: false, Ft8QsoToken.RogerReport));
    }
}
