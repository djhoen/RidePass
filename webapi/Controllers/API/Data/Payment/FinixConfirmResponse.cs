namespace webapi.Controllers.API.Data.Payment
{
    // Result of a Finix confirm or terminal charge. Status is succeeded, requires_capture, processing
    // or failed. A decline is a normal outcome (HTTP 200, status failed).
    public class FinixConfirmResponse
    {
        public string PaymentIntentId { get; set; } = null!;
        public string Status { get; set; } = null!;
        public string? Error { get; set; }
        public string? FailureCode { get; set; }
        public bool CanRetry { get; set; }
    }
}
