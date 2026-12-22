namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>One refund (reversal) of a Finix payment.</summary>
    public class FinixPaymentRefundLine
    {
        public Guid Id { get; set; }
        public long AmountCents { get; set; }
        // pending | succeeded | failed.
        public string Status { get; set; } = null!;
        public string? ReversalId { get; set; }
        public long FeeCreditCents { get; set; }
        public bool FeeCreditSettled { get; set; }
        // ISO 8601 UTC.
        public string CreatedAt { get; set; } = null!;
    }
}
