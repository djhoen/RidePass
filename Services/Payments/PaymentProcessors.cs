namespace Services.Payments
{
    /// <summary>
    /// The card processors a tenant can be on (tenant.payment_processor, Script0320).
    /// </summary>
    public static class PaymentProcessors
    {
        public const string Stripe = "stripe";
        public const string Finix = "finix";

        public const string FinixSetupIncompleteMessage =
            "Card payments are not available yet because this track has not finished payment setup. An admin can finish it under Settings, Payments.";

        public static bool IsValid(string? value) => value == Stripe || value == Finix;

        // Anything unreadable resolves to stripe: every tenant in that state predates Finix.
        public static string Normalize(string? value) => value == Finix ? Finix : Stripe;
    }
}
