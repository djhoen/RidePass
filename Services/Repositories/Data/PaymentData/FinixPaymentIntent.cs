namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// A row of finix_payment_intent (Script0320): the local stand-in for a Stripe PaymentIntent on a
    /// Finix tenant. Status uses the Stripe words: requires_payment_method, processing,
    /// requires_capture, succeeded, canceled. Amounts are integer cents.
    /// </summary>
    public class FinixPaymentIntent
    {
        public const string ModeSale = "sale";
        public const string ModeHold = "hold";

        public string Id { get; set; } = null!;
        public Guid TenantId { get; set; }
        public string Mode { get; set; } = ModeSale;
        public long AmountCents { get; set; }
        public string Currency { get; set; } = "USD";
        public long SupplementalFeeCents { get; set; }
        public string MerchantId { get; set; } = null!;
        public string Environment { get; set; } = null!;
        public string Status { get; set; } = "requires_payment_method";
        public string ClientSecret { get; set; } = null!;
        public string? ReceiptEmail { get; set; }
        public string MetadataJson { get; set; } = "{}";
        public string? BuyerIdentityId { get; set; }
        public string? PaymentInstrumentId { get; set; }
        public string? FinixTransferId { get; set; }
        public string? FinixAuthorizationId { get; set; }
        public int AttemptCount { get; set; }
        public long CapturedCents { get; set; }
        public long RefundedCents { get; set; }
        public string? CardBrand { get; set; }
        public string? CardLast4 { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureMessage { get; set; }
        public string? DeviceId { get; set; }
        public DateTime? ProcessingStartedAt { get; set; }
        public DateTime? AuthorizationExpiresAt { get; set; }
        public DateTime? ConfirmedAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        /// <summary>What the card was actually charged: the captured amount for a hold, else the sale amount.</summary>
        public long ChargedCents => Mode == ModeHold ? CapturedCents : AmountCents;
    }
}
