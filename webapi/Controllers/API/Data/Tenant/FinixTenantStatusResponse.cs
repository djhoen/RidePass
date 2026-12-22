namespace webapi.Controllers.API.Data.Tenant
{
    /// <summary>GET api/Tenant/Finix/Status: the tenant's Finix payment setup, for Settings, Payments.</summary>
    public class FinixTenantStatusResponse
    {
        // 'stripe' | 'finix': the processor this tenant takes cards through today.
        public string PaymentProcessor { get; set; } = "stripe";
        // Finix credentials and application id are set on this server.
        public bool FinixConfigured { get; set; }
        // 'sandbox' | 'live': the Finix environment this server talks to.
        public string Environment { get; set; } = "sandbox";
        public string? MerchantId { get; set; }
        // PROVISIONING | APPROVED | REJECTED | UPDATE_REQUESTED, or null before onboarding.
        public string? OnboardingState { get; set; }
        public bool HasOnboardingForm { get; set; }
        // Finix is configured and the merchant is APPROVED in this server's environment.
        public bool CanAcceptCards { get; set; }
        public bool TerminalsEnabled { get; set; }
        // A ready to show sentence describing the state.
        public string Message { get; set; } = string.Empty;
    }
}
