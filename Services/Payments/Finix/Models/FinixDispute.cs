namespace Services.Payments.Finix
{
    /// <summary>A Finix Dispute (chargeback) against a transfer. Amount is integer cents.</summary>
    public sealed class FinixDispute
    {
        public string Id { get; set; } = null!;
        public long Amount { get; set; }
        public string? State { get; set; }
        public string? Reason { get; set; }
        public string? Transfer { get; set; }
        public string? Merchant { get; set; }
        public DateTimeOffset? RespondBy { get; set; }
        public DateTimeOffset? OccurredAt { get; set; }
    }
}
