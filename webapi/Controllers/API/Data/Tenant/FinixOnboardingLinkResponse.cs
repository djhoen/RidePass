namespace webapi.Controllers.API.Data.Tenant
{
    /// <summary>A link to the Finix hosted onboarding form.</summary>
    public class FinixOnboardingLinkResponse
    {
        public string Url { get; set; } = null!;
        // ISO 8601 UTC, or null when Finix gave no expiry.
        public string? ExpiresAt { get; set; }
    }
}
