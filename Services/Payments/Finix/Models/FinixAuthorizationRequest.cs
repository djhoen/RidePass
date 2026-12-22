namespace Services.Payments.Finix
{
    /// <summary>Body of POST /authorizations (a card hold). Null members are not sent.</summary>
    public sealed class FinixAuthorizationRequest
    {
        public long Amount { get; set; }
        public string Currency { get; set; } = "USD";
        public string Merchant { get; set; } = null!;
        public string Source { get; set; } = null!;
        public string? IdempotencyId { get; set; }
        public string? FraudSessionId { get; set; }
        public Dictionary<string, string>? Tags { get; set; }
    }
}
