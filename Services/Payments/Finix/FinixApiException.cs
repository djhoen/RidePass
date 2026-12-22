using System.Text.Json;
using System.Text.RegularExpressions;

namespace Services.Payments.Finix
{
    /// <summary>
    /// A Finix call that did not return a usable 2xx answer. Message is Finix's own error message when it
    /// sent one, else "Finix returned HTTP {status}". It never contains the Authorization header,
    /// credentials, or the request body.
    /// </summary>
    public sealed class FinixApiException : Exception
    {
        private static readonly Regex DuplicateIdInMessage = new(@"\b(TR|AU)[A-Za-z0-9]{10,}\b", RegexOptions.Compiled);

        /// <summary>0 when no HTTP response was received.</summary>
        public int StatusCode { get; }
        /// <summary>_embedded.errors[0].code</summary>
        public string? Code { get; }
        /// <summary>_embedded.errors[0].logref</summary>
        public string? LogRef { get; }
        /// <summary>failure_code when the body carries one (a declined card on a 402, for example).</summary>
        public string? FailureCode { get; }
        /// <summary>Original resource id on an idempotency duplicate.</summary>
        public string? DuplicateOfId { get; }
        public bool IsDuplicate => DuplicateOfId != null;
        /// <summary>True when the outcome is unknown: no response, timeout, or 5xx. The call may or may not have taken effect.</summary>
        public bool IsAmbiguous { get; }

        public FinixApiException(
            string message,
            int statusCode,
            string? code = null,
            string? logRef = null,
            string? failureCode = null,
            string? duplicateOfId = null,
            bool isAmbiguous = false,
            Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            Code = code;
            LogRef = logRef;
            FailureCode = failureCode;
            DuplicateOfId = duplicateOfId;
            IsAmbiguous = isAmbiguous;
        }

        /// <summary>No HTTP response was received (network error or timeout). The outcome is unknown.</summary>
        public static FinixApiException NoResponse(string message, Exception? innerException = null) =>
            new(message, 0, isAmbiguous: true, innerException: innerException);

        /// <summary>Builds the exception for a non-2xx response from its status and body.</summary>
        public static FinixApiException FromResponse(int statusCode, string? body)
        {
            string? message = null;
            string? code = null;
            string? logRef = null;
            string? failureCode = null;
            string? duplicateOfId = null;
            var isDuplicateMessage = false;

            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        failureCode = ReadString(root, "failure_code");
                        if (root.TryGetProperty("_embedded", out var embedded) && embedded.ValueKind == JsonValueKind.Object
                            && embedded.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                        {
                            var index = 0;
                            foreach (var error in errors.EnumerateArray())
                            {
                                if (error.ValueKind != JsonValueKind.Object) continue;
                                var entryMessage = ReadString(error, "message");
                                if (index == 0)
                                {
                                    message = entryMessage;
                                    code = ReadString(error, "code");
                                    logRef = ReadString(error, "logref");
                                }
                                index++;

                                if (statusCode == 422 && entryMessage != null
                                    && entryMessage.Contains("already exists with idempotency", StringComparison.OrdinalIgnoreCase))
                                {
                                    isDuplicateMessage = true;
                                    duplicateOfId = ReadString(error, "transfer")
                                        ?? ReadString(error, "authorization")
                                        ?? LastSegmentOfLink(error, "transfer")
                                        ?? LastSegmentOfLink(error, "authorization")
                                        ?? MatchIdInMessage(entryMessage);
                                    break;
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Not JSON (a proxy error page, for example). Fall through to the generic message.
                }
            }

            if (statusCode == 402 && failureCode == null)
            {
                failureCode = code;
            }

            // A duplicate whose original id could not be found is not reported as a duplicate: the caller
            // could not fetch the original, so it must treat the call as unresolved.
            var ambiguous = statusCode >= 500 || (isDuplicateMessage && duplicateOfId == null);
            return new FinixApiException(
                message ?? $"Finix returned HTTP {statusCode}",
                statusCode,
                code,
                logRef,
                failureCode,
                duplicateOfId,
                ambiguous);
        }

        private static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? (string.IsNullOrEmpty(value.GetString()) ? null : value.GetString())
                : null;

        private static string? LastSegmentOfLink(JsonElement error, string rel)
        {
            if (!error.TryGetProperty("_links", out var links) || links.ValueKind != JsonValueKind.Object) return null;
            if (!links.TryGetProperty(rel, out var link) || link.ValueKind != JsonValueKind.Object) return null;
            var href = ReadString(link, "href");
            return FinixIds.LastPathSegment(href);
        }

        private static string? MatchIdInMessage(string message)
        {
            var match = DuplicateIdInMessage.Match(message);
            return match.Success ? match.Value : null;
        }
    }
}
