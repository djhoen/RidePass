namespace Services.Payments.Finix
{
    /// <summary>A Finix Authorization (a card hold). Transfer is null until it is captured.</summary>
    public sealed class FinixAuthorization
    {
        public string Id { get; set; } = null!;
        public string? State { get; set; }
        public long Amount { get; set; }
        public string? Currency { get; set; }
        public string? Merchant { get; set; }
        public string? Source { get; set; }
        public string? Transfer { get; set; }
        public bool IsVoid { get; set; }
        public string? VoidState { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureMessage { get; set; }
        public Dictionary<string, string>? Tags { get; set; }
        public string? IdempotencyId { get; set; }
    }
}
