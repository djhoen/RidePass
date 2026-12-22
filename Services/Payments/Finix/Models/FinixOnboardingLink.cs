namespace Services.Payments.Finix
{
    /// <summary>A link to the Finix hosted onboarding form.</summary>
    public sealed class FinixOnboardingLink
    {
        public string? LinkUrl { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
    }
}
