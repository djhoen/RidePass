namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>The Stripe side of a tenant's payment processor status.</summary>
    public class TenantPaymentProcessorStripeInfo
    {
        // Stripe:SecretKey is set on this server.
        public bool Configured { get; set; }
        // 'platform' | 'direct'.
        public string ChargeMode { get; set; } = "platform";
        public string? ConnectStatus { get; set; }
        public string? ConnectAccountId { get; set; }
        // Configured, and not direct mode without a connected account.
        public bool Usable { get; set; }
    }
}
