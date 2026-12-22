namespace Services.Payments.Finix
{
    /// <summary>A Finix hosted onboarding form. IdentityId is set once the merchant has submitted it.</summary>
    public sealed class FinixOnboardingForm
    {
        public string Id { get; set; } = null!;
        public string? Status { get; set; }
        public string? IdentityId { get; set; }
        public FinixOnboardingLink? OnboardingLink { get; set; }
    }
}
