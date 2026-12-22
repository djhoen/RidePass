using System.Security.Cryptography;

namespace Services.Payments.Finix
{
    /// <summary>
    /// Id shapes for Finix-backed payments. A local Finix intent id is "fpi_" + 32 hex and is stored in
    /// the same columns that hold Stripe "pi_" ids, so the prefix routes every id-keyed call. Stripe
    /// connected accounts always start with "acct_" and Stripe intents with "pi_", so neither test here
    /// can match a Stripe id.
    /// </summary>
    public static class FinixIds
    {
        public const string IntentPrefix = "fpi_";
        public const string SecretSeparator = "_secret_";

        public static bool IsFinixIntent(string? id) => id != null && id.StartsWith(IntentPrefix, StringComparison.Ordinal);

        public static bool IsFinixMerchant(string? id) => id != null && id.StartsWith("MU", StringComparison.Ordinal);

        public static string NewIntentId() => IntentPrefix + Guid.NewGuid().ToString("N");

        /// <summary>intentId + "_secret_" + 48 lowercase hex characters from a cryptographic RNG.</summary>
        public static string NewClientSecret(string intentId)
        {
            if (!IsFinixIntent(intentId)) throw new ArgumentException("Not a Finix intent id.", nameof(intentId));
            return intentId + SecretSeparator + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        }

        /// <summary>The intent id before "_secret_", or null when the value is not a Finix client secret.</summary>
        public static string? IntentIdFromClientSecret(string? clientSecret)
        {
            if (string.IsNullOrEmpty(clientSecret) || !IsFinixIntent(clientSecret)) return null;
            var at = clientSecret.IndexOf(SecretSeparator, StringComparison.Ordinal);
            if (at <= IntentPrefix.Length) return null;
            if (at + SecretSeparator.Length >= clientSecret.Length) return null;
            return clientSecret.Substring(0, at);
        }

        public static bool IsFinixClientSecret(string? clientSecret) => IntentIdFromClientSecret(clientSecret) != null;

        /// <summary>Last non-empty path segment of a URL (a HAL href), query string ignored. Null when absent.</summary>
        public static string? LastPathSegment(string? href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            var path = href;
            var q = path.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) path = path.Substring(0, q);
            path = path.TrimEnd('/');
            var slash = path.LastIndexOf('/');
            var segment = slash >= 0 ? path.Substring(slash + 1) : path;
            return segment.Length == 0 ? null : segment;
        }
    }
}
