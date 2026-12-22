namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>One tenant's Finix totals over a window. Amounts are integer cents.</summary>
    public class FinixTenantSummaryResponse
    {
        // ISO 8601 UTC.
        public string FromUtc { get; set; } = null!;
        public string ToUtc { get; set; } = null!;
        public int SaleCount { get; set; }
        public long GrossCents { get; set; }
        public long SupplementalFeeCents { get; set; }
        public long RefundedCents { get; set; }
        public long FeeCreditCents { get; set; }
        // All time, not windowed.
        public long OutstandingFeeCreditCents { get; set; }
    }
}
