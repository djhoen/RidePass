namespace Services.Payments.Finix
{
    /// <summary>
    /// What RidePass needs to create a Finix hosted onboarding form or a fresh link to one. The client
    /// builds the nested wire body from these fields.
    /// </summary>
    public sealed class FinixOnboardingFormRequest
    {
        public string Processor { get; set; } = "DUMMY_V1";
        public string BusinessName { get; set; } = null!;
        public long MaxTransactionAmountCents { get; set; }
        public string ReturnUrl { get; set; } = null!;
        public string ExpiredSessionUrl { get; set; } = null!;
        public string? FeeDetailsUrl { get; set; }
        public string? TermsOfServiceUrl { get; set; }
        public int ExpirationInMinutes { get; set; } = 60;
    }
}
