namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// The narrow slice of a tenant row the Finix code needs (IFinixTenantStore). Safe to load from
    /// singletons, unlike the scoped tenant context.
    /// </summary>
    public class FinixTenantAccount
    {
        public Guid TenantId { get; set; }
        public string Subdomain { get; set; } = null!;
        public string DisplayName { get; set; } = null!;
        public string PaymentProcessor { get; set; } = "stripe";
        public string StripeChargeMode { get; set; } = "platform";
        public string? StripeConnectAccountId { get; set; }
        public string? FinixIdentityId { get; set; }
        public string? FinixMerchantId { get; set; }
        public string? FinixOnboardingState { get; set; }
        public string? FinixOnboardingFormId { get; set; }
        public string? FinixEnvironment { get; set; }

        public bool IsFinix => PaymentProcessor == "finix";

        public bool ReadyFor(string environment) =>
            !string.IsNullOrEmpty(FinixMerchantId) && FinixOnboardingState == "APPROVED" && FinixEnvironment == environment;
    }
}
