using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.Payments.Finix;
using Services.Repositories.Interfaces;
using webapi.Payments.Finix;

namespace webapi.Controllers
{
    /// <summary>
    /// Finix webhook receiver. Finix calls the API host, not a tenant subdomain, so no tenant is
    /// required here: the processor finds the tenant from the Finix ids in the event (see
    /// FinixWebhookProcessor). finix_webhook_event is a platform-level delivery log used only for
    /// dedupe and holds no tenant data.
    /// </summary>
    [ApiController]
    [Route("api/Payment/Finix")]
    public class FinixWebhookController : ControllerBase
    {
        private const string SignatureHeader = "Finix-Signature";

        private readonly FinixOptions _options;
        private readonly IFinixWebhookEventRepository _events;
        private readonly FinixWebhookProcessor _processor;
        private readonly ILogger<FinixWebhookController> _log;

        public FinixWebhookController(FinixOptions options, IFinixWebhookEventRepository events,
            FinixWebhookProcessor processor, ILogger<FinixWebhookController> log)
        {
            _options = options;
            _events = events;
            _processor = processor;
            _log = log;
        }

        [AllowAnonymous]
        [HttpPost("Webhook")]
        public async Task<IActionResult> Webhook()
        {
            // 1. Raw body, exactly as signed.
            Request.EnableBuffering();
            string rawBody;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
            {
                rawBody = await reader.ReadToEndAsync();
            }
            Request.Body.Position = 0;

            // 2. Optional Basic authentication Finix sends with each delivery.
            if (!string.IsNullOrEmpty(_options.WebhookBasicUsername) && !BasicAuthMatches(Request.Headers.Authorization.ToString()))
            {
                _log.LogWarning("Finix webhook rejected: Basic authentication did not match.");
                return Unauthorized();
            }

            // 3. The test event Finix sends while a webhook is being created must get a 2xx, and the
            //    signing secret does not exist yet at that moment. Anything that is not an event is
            //    answered 200 and not processed.
            FinixWebhookEnvelope? envelope = null;
            if (!string.IsNullOrWhiteSpace(rawBody))
            {
                try
                {
                    envelope = JsonSerializer.Deserialize<FinixWebhookEnvelope>(rawBody, FinixClient.ReadJsonOptions);
                }
                catch (JsonException)
                {
                    envelope = null;
                }
            }
            if (envelope == null || (string.IsNullOrWhiteSpace(envelope.Entity) && string.IsNullOrWhiteSpace(envelope.Type)))
            {
                _log.LogInformation("Finix webhook delivery with no event (test or empty body); acknowledged without processing.");
                return Ok();
            }

            // 4. No secret configured: refuse so Finix retries once it is set.
            if (string.IsNullOrEmpty(_options.WebhookSigningSecret))
            {
                _log.LogError("Finix webhook received but Finix:WebhookSigningSecret is not configured; answered 503 so Finix retries.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            // 5. Signature.
            if (!FinixWebhookSignature.Verify(Request.Headers[SignatureHeader].ToString(), rawBody, _options.WebhookSigningSecret, DateTimeOffset.UtcNow))
            {
                _log.LogWarning("Finix webhook rejected: signature did not verify.");
                return BadRequest();
            }

            // 6. Dedupe. A delivery recorded but never processed is processed again.
            var eventId = !string.IsNullOrWhiteSpace(envelope.Id)
                ? envelope.Id!
                : "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
            if (!await _events.TryBegin(eventId, envelope.Entity, envelope.Type))
            {
                return Ok();
            }

            // 7. Process. Finish the work even if Finix hangs up: every step is idempotent and a failure
            //    is answered 500 so Finix retries.
            try
            {
                await _processor.ProcessAsync(envelope, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Finix webhook {EventId} ({Entity} {Type}) failed; answered 500 so Finix retries.",
                    eventId, envelope.Entity, envelope.Type);
                try
                {
                    await _events.MarkFailed(eventId, ex.Message);
                }
                catch (Exception markEx)
                {
                    _log.LogError(markEx, "Could not record the failure of Finix webhook {EventId}.", eventId);
                }
                return StatusCode(StatusCodes.Status500InternalServerError);
            }

            await _events.MarkProcessed(eventId);
            return Ok();
        }

        private bool BasicAuthMatches(string? header)
        {
            if (string.IsNullOrEmpty(header) || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
            byte[] supplied;
            try
            {
                supplied = Convert.FromBase64String(header.Substring("Basic ".Length).Trim());
            }
            catch (FormatException)
            {
                return false;
            }
            var expected = Encoding.UTF8.GetBytes($"{_options.WebhookBasicUsername}:{_options.WebhookBasicPassword ?? ""}");
            return CryptographicOperations.FixedTimeEquals(supplied, expected);
        }
    }
}
