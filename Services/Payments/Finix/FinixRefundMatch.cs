namespace Services.Payments.Finix
{
    /// <summary>One reversal at Finix assigned to one local refund row by <see cref="FinixRefundMatcher"/>.</summary>
    public sealed class FinixRefundMatch
    {
        public Guid RefundId { get; init; }
        public FinixTransfer Reversal { get; init; } = null!;
        /// <summary>Which rule matched: idempotency_id, refund_key, or amount_and_time.</summary>
        public string Rule { get; init; } = null!;
    }
}
