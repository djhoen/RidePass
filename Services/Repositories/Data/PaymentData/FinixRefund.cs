namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// A row of finix_refund (Script0320): one refund (Finix reversal) of a Finix payment. Status is
    /// pending, succeeded or failed. SendStartedAt is the send lease: when the reversal request was last
    /// handed to Finix.
    /// </summary>
    public class FinixRefund
    {
        public const string StatusPending = "pending";
        public const string StatusSucceeded = "succeeded";
        public const string StatusFailed = "failed";

        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string IntentId { get; set; } = null!;
        public string IdempotencyKey { get; set; } = null!;
        public long AmountCents { get; set; }
        public int AttemptCount { get; set; } = 1;
        public string? FinixReversalId { get; set; }
        public string Status { get; set; } = StatusPending;
        public string? FailureMessage { get; set; }
        public long FeeCreditCents { get; set; }
        public DateTime? FeeCreditSettledAt { get; set; }
        public DateTime? SendStartedAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        /// <summary>Sent or about to be sent, outcome not known.</summary>
        public bool IsOpen => FinixReversalId == null && Status == StatusPending;
    }
}
