namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>
    /// A tenant's card processor, both processors' readiness, the work still in flight, and what a
    /// switch to the other processor would be refused for (blockers) or warn about (warnings).
    /// </summary>
    public class TenantPaymentProcessorResponse
    {
        public Guid TenantId { get; set; }
        public string Subdomain { get; set; } = null!;
        // 'stripe' | 'finix'.
        public string PaymentProcessor { get; set; } = "stripe";
        public TenantPaymentProcessorFinixInfo Finix { get; set; } = new();
        public TenantPaymentProcessorStripeInfo Stripe { get; set; } = new();
        public TenantPaymentProcessorInFlight InFlight { get; set; } = new();
        // Platform fees RidePass owes the tenant on refunded Finix sales, integer cents.
        public long OutstandingFeeCreditCents { get; set; }
        // The other processor.
        public string SwitchTarget { get; set; } = "finix";
        public List<string> SwitchBlockers { get; set; } = new();
        public List<string> SwitchWarnings { get; set; } = new();
    }
}
