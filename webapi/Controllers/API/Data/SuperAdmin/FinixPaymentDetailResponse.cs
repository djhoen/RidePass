namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>One Finix payment of a tenant: the local intent, its refunds, and Finix's own fees on it.</summary>
    public class FinixPaymentDetailResponse
    {
        public string PaymentIntentId { get; set; } = null!;
        // 'sale' | 'hold'.
        public string Mode { get; set; } = null!;
        public string Status { get; set; } = null!;
        public long AmountCents { get; set; }
        public long CapturedCents { get; set; }
        public long RefundedCents { get; set; }
        public long SupplementalFeeCents { get; set; }
        public string? TransferId { get; set; }
        public string? AuthorizationId { get; set; }
        public string? CardBrand { get; set; }
        public string? CardLast4 { get; set; }
        // ISO 8601 UTC.
        public string CreatedAt { get; set; } = null!;
        public List<FinixPaymentRefundLine> Refunds { get; set; } = new();
        public List<FinixPaymentFeeLine> Fees { get; set; } = new();
        // Set when Finix could not be asked for the fees; Fees is then empty.
        public string? FeesError { get; set; }
    }
}
