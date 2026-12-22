namespace webapi.Payments.Finix
{
    /// <summary>
    /// Outcome of one confirm call on a Finix intent. Status is succeeded, requires_capture,
    /// processing, failed or not_found. A decline is a normal outcome (failed), not an error.
    /// </summary>
    public sealed class FinixConfirmResult
    {
        public const string StatusSucceeded = "succeeded";
        public const string StatusRequiresCapture = "requires_capture";
        public const string StatusProcessing = "processing";
        public const string StatusFailed = "failed";
        public const string StatusNotFound = "not_found";

        public string PaymentIntentId { get; init; } = "";
        public string Mode { get; init; } = "sale";
        public string Status { get; init; } = StatusFailed;
        public string? Error { get; init; }
        public string? FailureCode { get; init; }
        public bool CanRetry { get; init; }
        public bool AttemptsExhausted { get; init; }
    }
}
