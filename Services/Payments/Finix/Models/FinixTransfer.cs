using System.Text.Json.Serialization;

namespace Services.Payments.Finix
{
    /// <summary>
    /// A Finix Transfer: a sale (DEBIT), a reversal (REVERSAL, a refund), and other money movements.
    /// Amounts are integer cents.
    /// </summary>
    public sealed class FinixTransfer
    {
        public string Id { get; set; } = null!;
        public string? Type { get; set; }
        public string? State { get; set; }
        public long Amount { get; set; }
        public string? Currency { get; set; }
        public string? Merchant { get; set; }
        public string? Source { get; set; }
        public string? Device { get; set; }
        public string? IdempotencyId { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureMessage { get; set; }
        public long? SupplementalFee { get; set; }
        public long? Fee { get; set; }
        public Dictionary<string, string>? Tags { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public FinixCardPresentDetails? CardPresentDetails { get; set; }

        /// <summary>
        /// Id of the original transfer on a reversal. Filled from _links.parent.href by the client when
        /// Finix does not send the field.
        /// </summary>
        public string? ParentTransfer { get; set; }

        [JsonPropertyName("_links")]
        public Dictionary<string, FinixLink>? Links { get; set; }
    }
}
