namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>Card work of one tenant that has not settled yet, per processor.</summary>
    public class TenantPaymentProcessorInFlight
    {
        public int PendingStripePurchases { get; set; }
        public int PendingFinixPurchases { get; set; }
        public int ProcessingFinixIntents { get; set; }
        // Best effort: rental deposits and open concession tabs held on Stripe.
        public int OpenStripeHolds { get; set; }
        public int OpenFinixHolds { get; set; }
    }
}
