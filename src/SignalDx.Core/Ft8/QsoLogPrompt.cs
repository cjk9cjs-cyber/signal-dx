namespace SignalDx.Ft8;

/// <summary>
/// Auto-seq Log QSO offer rules for a 73 / RR73 exchange.
/// The dialog is offered on the first farewell and again when the QSO completes
/// if it never actually opened. A second 73 must not be transmitted after sign-off.
/// </summary>
public static class QsoLogPrompt
{
    /// <summary>True when the review dialog should be offered for this DX call.</summary>
    public static bool ShouldOffer(bool alreadyShown, string? dxCall) =>
        !alreadyShown && !string.IsNullOrWhiteSpace(dxCall);

    /// <summary>
    /// Their 73 or RR73 after we already sent ours ends the QSO.
    /// Auto-seq must not queue another farewell.
    /// </summary>
    public static bool TheirReplyEndsQsoWithoutAnotherFarewell(QsoPhase phase, bool signedOff) =>
        AutoSequencer.FarewellAlreadySent(phase, signedOff) &&
        phase is not (QsoPhase.Sent73 or QsoPhase.SendingSeventyThree);

    /// <summary>
    /// Offer the log when their farewell is the first one, when it completes a
    /// queued RR73/73, or when it arrives after we already signed off.
    /// </summary>
    public static bool ShouldOfferOnTheirFarewell(
        bool alreadyShown,
        string? dxCall,
        QsoPhase phase,
        bool signedOff,
        Ft8QsoToken token)
    {
        _ = phase;
        _ = signedOff;
        if (token is not (Ft8QsoToken.SeventyThree or Ft8QsoToken.Rr73))
            return false;
        return ShouldOffer(alreadyShown, dxCall);
    }

    /// <summary>After our 73 or RR73 is transmitted, offer the log if it has not opened.</summary>
    public static bool ShouldOfferAfterOurFarewellTx(
        bool alreadyShown,
        string? dxCall,
        string? transmittedMessage)
    {
        if (!ShouldOffer(alreadyShown, dxCall))
            return false;
        return IsFarewellMessage(transmittedMessage);
    }

    public static bool IsFarewellMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;
        string last = parts[^1];
        return last.Equals("73", StringComparison.OrdinalIgnoreCase) ||
               last.Equals("RR73", StringComparison.OrdinalIgnoreCase);
    }
}
