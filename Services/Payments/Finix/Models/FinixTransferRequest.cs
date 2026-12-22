namespace Services.Payments.Finix
{
    /// <summary>
    /// Body of POST /transfers. Null members are not sent. Source is set for a card sale, Device and
    /// OperationKey (CARD_PRESENT_DEBIT) for a terminal sale. SupplementalFee is sent only when greater
    /// than zero.
    /// </summary>
    public sealed class FinixTransferRequest
    {
        public long Amount { get; set; }
        public string Currency { get; set; } = "USD";
        public string Merchant { get; set; } = null!;
        public string? Source { get; set; }
        public string? Device { get; set; }
        public string? OperationKey { get; set; }
        public string? IdempotencyId { get; set; }
        public long? SupplementalFee { get; set; }
        public string? FraudSessionId { get; set; }
        public Dictionary<string, string>? Tags { get; set; }
    }
}
