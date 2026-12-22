namespace Services.Payments
{
    /// <summary>
    /// Everything <see cref="PaymentProcessorSwitchRules"/> needs to decide whether a tenant can move
    /// from one card processor to the other.
    /// </summary>
    public sealed class ProcessorSwitchInput
    {
        public string Current { get; init; } = "stripe";
        public string Target { get; init; } = "finix";
        public bool FinixConfigured { get; init; }
        public string FinixServerEnvironment { get; init; } = "sandbox";
        public string? FinixMerchantId { get; init; }
        public string? FinixOnboardingState { get; init; }
        public string? FinixMerchantEnvironment { get; init; }
        public bool StripeConfigured { get; init; }
        public string StripeChargeMode { get; init; } = "platform";
        public string? StripeConnectAccountId { get; init; }
        public int PendingPurchasesOnCurrent { get; init; }
        public int ProcessingFinixIntents { get; init; }
        public int OpenHoldsOnCurrent { get; init; }
        public long OutstandingFeeCreditCents { get; init; }
    }
}
