namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// Optional field changes applied with a finix_payment_intent status transition. Only non-null
    /// members are written. ClearFailure sets failure_code and failure_message to NULL (ignored for a
    /// field that is also set here).
    /// </summary>
    public class FinixIntentUpdate
    {
        public string? FinixTransferId { get; set; }
        public string? FinixAuthorizationId { get; set; }
        public string? CardBrand { get; set; }
        public string? CardLast4 { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureMessage { get; set; }
        public string? DeviceId { get; set; }
        public long? CapturedCents { get; set; }
        public DateTime? AuthorizationExpiresAt { get; set; }
        public DateTime? ConfirmedAt { get; set; }
        public bool ClearFailure { get; set; }
    }
}
