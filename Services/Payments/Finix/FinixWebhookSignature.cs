using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Services.Payments.Finix
{
    /// <summary>
    /// Verifies the Finix-Signature header: "timestamp=&lt;epoch seconds&gt;, sig=&lt;hex hmac&gt;", where the
    /// HMAC-SHA256 key is the UTF-8 signing secret and the message is "{timestamp}:{rawBody}".
    /// </summary>
    public static class FinixWebhookSignature
    {
        public static bool Verify(string? header, string rawBody, string signingSecret, DateTimeOffset now, int toleranceSeconds = 300)
        {
            if (string.IsNullOrWhiteSpace(header) || rawBody == null || string.IsNullOrEmpty(signingSecret)) return false;

            string? timestampText = null;
            string? signatureHex = null;
            foreach (var part in header.Split(','))
            {
                var trimmed = part.Trim();
                var eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;
                var name = trimmed.Substring(0, eq).Trim();
                var value = trimmed.Substring(eq + 1).Trim();
                if (name.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) timestampText = value;
                else if (name.Equals("sig", StringComparison.OrdinalIgnoreCase)) signatureHex = value;
            }
            if (string.IsNullOrEmpty(timestampText) || string.IsNullOrEmpty(signatureHex)) return false;
            if (!long.TryParse(timestampText, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)) return false;

            var age = now.ToUnixTimeSeconds() - timestamp;
            if (age > toleranceSeconds || age < -toleranceSeconds) return false;

            byte[] provided;
            try
            {
                provided = Convert.FromHexString(signatureHex);
            }
            catch (FormatException)
            {
                return false;
            }
            var expected = ComputeBytes(signingSecret, timestamp, rawBody);
            return CryptographicOperations.FixedTimeEquals(provided, expected);
        }

        /// <summary>Lowercase hex HMAC-SHA256 of "{timestamp}:{rawBody}".</summary>
        public static string Compute(string signingSecret, long timestamp, string rawBody) =>
            Convert.ToHexString(ComputeBytes(signingSecret, timestamp, rawBody)).ToLowerInvariant();

        private static byte[] ComputeBytes(string signingSecret, long timestamp, string rawBody)
        {
            var key = Encoding.UTF8.GetBytes(signingSecret);
            var message = Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + ":" + rawBody);
            return HMACSHA256.HashData(key, message);
        }
    }
}
