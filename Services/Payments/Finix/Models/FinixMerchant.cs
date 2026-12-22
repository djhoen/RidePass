namespace Services.Payments.Finix
{
    /// <summary>A Finix Merchant. OnboardingState is PROVISIONING, APPROVED, REJECTED or UPDATE_REQUESTED.</summary>
    public sealed class FinixMerchant
    {
        public string Id { get; set; } = null!;
        public string? Identity { get; set; }
        public string? Application { get; set; }
        public string? Processor { get; set; }
        public string? OnboardingState { get; set; }
        public bool ProcessingEnabled { get; set; }
        public bool SettlementEnabled { get; set; }
        public string? Verification { get; set; }
    }
}
