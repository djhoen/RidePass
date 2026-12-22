namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// One tenant's Finix totals over a window, from succeeded intents confirmed in it. All amounts are
    /// integer cents. OutstandingFeeCreditCents is the all-time unsettled total, not windowed.
    /// </summary>
    public class FinixTenantSummary
    {
        public int SaleCount { get; set; }
        public long GrossCents { get; set; }
        public long SupplementalFeeCents { get; set; }
        public long RefundedCents { get; set; }
        public long FeeCreditCents { get; set; }
        public long OutstandingFeeCreditCents { get; set; }
    }
}
