using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Services.Payments.Finix
{
    /// <summary>
    /// Finix configuration (section "Finix", env form Finix__Username). Credentials come from user
    /// secrets or the environment, never appsettings. ToString never includes Username or Password.
    /// </summary>
    public sealed class FinixOptions
    {
        public const string SectionName = "Finix";
        public const string SandboxHost = "finix.sandbox-payments-api.com";
        public const string LiveHost = "finix.live-payments-api.com";
        public const string SandboxEnvironment = "sandbox";
        public const string LiveEnvironment = "live";

        public string Environment { get; init; } = SandboxEnvironment;
        public bool AllowLive { get; init; }
        public string BaseUrl { get; init; } = "https://" + SandboxHost;
        public string? Username { get; init; }
        public string? Password { get; init; }
        public string? ApplicationId { get; init; }
        public string Processor { get; init; } = "DUMMY_V1";
        public string ApiVersion { get; init; } = "2022-02-01";
        public int TimeoutSeconds { get; init; } = 30;
        public int TerminalTimeoutSeconds { get; init; } = 120;
        public int MaxConfirmAttempts { get; init; } = 5;
        public bool TerminalEnabled { get; init; }
        public string? WebhookSigningSecret { get; init; }
        public string? WebhookBasicUsername { get; init; }
        public string? WebhookBasicPassword { get; init; }
        public string? OnboardingTermsUrl { get; init; }
        public string? OnboardingFeeDetailsUrl { get; init; }
        public long OnboardingMaxTransactionAmountCents { get; init; } = 1_000_000;

        /// <summary>
        /// Sandbox requires the host to be exactly the sandbox host. Live requires AllowLive and the host
        /// to be exactly the live host. Anything else (other hosts, http, unknown environments) is false.
        /// </summary>
        public bool HostAllowed
        {
            get
            {
                if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)) return false;
                if (uri.Scheme != Uri.UriSchemeHttps) return false;
                if (!uri.IsDefaultPort) return false;
                var host = uri.Host;
                if (Environment == SandboxEnvironment)
                {
                    return string.Equals(host, SandboxHost, StringComparison.OrdinalIgnoreCase);
                }
                if (Environment == LiveEnvironment)
                {
                    return AllowLive && string.Equals(host, LiveHost, StringComparison.OrdinalIgnoreCase);
                }
                return false;
            }
        }

        public bool IsApiConfigured => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password) && HostAllowed;

        public bool IsConfigured => IsApiConfigured && !string.IsNullOrEmpty(ApplicationId);

        /// <summary>
        /// While a refund's outcome is unknown, nothing new is sent to Finix for it until this long after
        /// the last send. Derived, not a config key.
        /// </summary>
        public int RefundQuietSeconds => 2 * TimeoutSeconds + 30;

        public static FinixOptions FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            var section = configuration.GetSection(SectionName);

            var environment = Trimmed(section["Environment"])?.ToLowerInvariant() ?? SandboxEnvironment;
            var baseUrl = Trimmed(section["BaseUrl"]);
            if (baseUrl == null)
            {
                baseUrl = environment == LiveEnvironment ? "https://" + LiveHost : "https://" + SandboxHost;
            }

            return new FinixOptions
            {
                Environment = environment,
                AllowLive = ParseBool(section["AllowLive"], false),
                BaseUrl = baseUrl.TrimEnd('/'),
                Username = Trimmed(section["Username"]),
                Password = section["Password"] is { Length: > 0 } pw ? pw : null,
                ApplicationId = Trimmed(section["ApplicationId"]),
                Processor = Trimmed(section["Processor"]) ?? "DUMMY_V1",
                ApiVersion = Trimmed(section["ApiVersion"]) ?? "2022-02-01",
                TimeoutSeconds = ParsePositiveInt(section["TimeoutSeconds"], 30),
                TerminalTimeoutSeconds = ParsePositiveInt(section["TerminalTimeoutSeconds"], 120),
                MaxConfirmAttempts = ParsePositiveInt(section["MaxConfirmAttempts"], 5),
                TerminalEnabled = ParseBool(section["TerminalEnabled"], false),
                WebhookSigningSecret = Trimmed(section["WebhookSigningSecret"]),
                WebhookBasicUsername = Trimmed(section["WebhookBasicUsername"]),
                WebhookBasicPassword = section["WebhookBasicPassword"] is { Length: > 0 } wpw ? wpw : null,
                OnboardingTermsUrl = Trimmed(section["OnboardingTermsUrl"]),
                OnboardingFeeDetailsUrl = Trimmed(section["OnboardingFeeDetailsUrl"]),
                OnboardingMaxTransactionAmountCents = ParsePositiveLong(section["OnboardingMaxTransactionAmountCents"], 1_000_000),
            };
        }

        public override string ToString() =>
            $"FinixOptions(Environment={Environment}, BaseUrl={BaseUrl}, HostAllowed={HostAllowed}, " +
            $"CredentialsSet={!string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password)}, " +
            $"ApplicationIdSet={!string.IsNullOrEmpty(ApplicationId)}, Processor={Processor}, ApiVersion={ApiVersion}, " +
            $"TimeoutSeconds={TimeoutSeconds}, TerminalTimeoutSeconds={TerminalTimeoutSeconds}, TerminalEnabled={TerminalEnabled})";

        private static string? Trimmed(string? value)
        {
            if (value == null) return null;
            var t = value.Trim();
            return t.Length == 0 ? null : t;
        }

        private static bool ParseBool(string? value, bool fallback) =>
            bool.TryParse(value?.Trim(), out var b) ? b : fallback;

        private static int ParsePositiveInt(string? value, int fallback) =>
            int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;

        private static long ParsePositiveLong(string? value, long fallback) =>
            long.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;
    }
}
