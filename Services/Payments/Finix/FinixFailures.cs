namespace Services.Payments.Finix
{
    /// <summary>Buyer-facing wording for a declined Finix payment, keyed on Finix's failure_code.</summary>
    public static class FinixFailures
    {
        public const string GenericDecline = "The card was declined. Try a different card or contact your bank.";

        public static string FriendlyMessage(string? failureCode, string? failureMessage)
        {
            // failureMessage is Finix's own text. It is not shown to the buyer (it can be processor
            // jargon); callers store it on the intent for staff.
            _ = failureMessage;
            if (string.IsNullOrWhiteSpace(failureCode)) return GenericDecline;
            var code = failureCode.ToUpperInvariant();

            if (code.Contains("INSUFFICIENT_FUNDS")) return "The card has insufficient funds. Try a different card.";
            if (code.Contains("EXPIRED_CARD")) return "The card has expired. Try a different card.";
            if (code.Contains("CVV") || code.Contains("CVC") || code.Contains("SECURITY_CODE"))
                return "The card security code did not match. Check it and try again.";
            if (code.Contains("AVS")) return "The billing postal code did not match the card. Check it and try again.";
            if (code.Contains("INVALID_CARD_NUMBER") || code.Contains("INVALID_ACCOUNT_NUMBER"))
                return "The card number is not valid. Check it and try again.";
            if (code.Contains("FRAUD")) return "This payment could not be approved. Please use a different payment method.";
            if (code.Contains("CANCELLATION_VIA_API") || code.Contains("CANCELLATION_VIA_DEVICE"))
                return "The payment was canceled on the terminal.";
            if (code.Contains("DEVICE_UNREACHABLE")) return "The card terminal is not reachable. Check that it is powered on and online.";
            return GenericDecline;
        }
    }
}
