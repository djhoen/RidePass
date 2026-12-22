using System.Text.Json;
using System.Text.Json.Serialization;

namespace Services.Payments.Finix
{
    /// <summary>The outer body of a Finix webhook delivery. Embedded carries the entity ids.</summary>
    public sealed class FinixWebhookEnvelope
    {
        public string? Id { get; set; }
        public string? Type { get; set; }
        public string? Entity { get; set; }
        public DateTimeOffset? OccurredAt { get; set; }

        [JsonPropertyName("_embedded")]
        public JsonElement Embedded { get; set; }
    }
}
