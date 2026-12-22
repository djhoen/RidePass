namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>The Finix side of a tenant's payment processor status.</summary>
    public class TenantPaymentProcessorFinixInfo
    {
        // Finix credentials and application id are set on this server.
        public bool Configured { get; set; }
        // 'sandbox' | 'live': the environment this server talks to.
        public string Environment { get; set; } = "sandbox";
        public string? MerchantId { get; set; }
        public string? IdentityId { get; set; }
        public string? OnboardingState { get; set; }
        // The environment the stored merchant belongs to.
        public string? MerchantEnvironment { get; set; }
        public bool CanAcceptCards { get; set; }
    }
}
