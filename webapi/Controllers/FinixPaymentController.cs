using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services.Helpers;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;
using webapi.AuthPolicies;
using webapi.Controllers.API.Data.Payment;
using webapi.Multitenancy;
using webapi.Payments;
using webapi.Payments.Finix;

namespace webapi.Controllers
{
    /// <summary>
    /// Browser and POS endpoints that charge a Finix intent. Every action reads the tenant from
    /// ITenantContext only, and every intent and device lookup is scoped to that tenant. A sale that
    /// succeeds is finalized synchronously through the shared purchase finalizer (idempotent; the
    /// reconciler and ConfirmIntent retry it when this call fails).
    /// </summary>
    [ApiController]
    [Route("api/Payment/Finix")]
    public class FinixPaymentController : ControllerBase
    {
        private const string SessionNotFoundMessage = "This payment session was not found. Start checkout again.";
        private const string TerminalsDisabledMessage = "Finix terminals are not enabled on this server yet.";

        private readonly ITenantContext _tenantContext;
        private readonly FinixConfirmService _confirm;
        private readonly IStripePurchaseFinalizer _finalizer;
        private readonly IFinixDeviceRepository _devices;
        private readonly IFinixClient _client;
        private readonly FinixOptions _options;
        private readonly ILogger<FinixPaymentController> _log;

        public FinixPaymentController(
            ITenantContext tenantContext,
            FinixConfirmService confirm,
            IStripePurchaseFinalizer finalizer,
            IFinixDeviceRepository devices,
            IFinixClient client,
            FinixOptions options,
            ILogger<FinixPaymentController> log)
        {
            _tenantContext = tenantContext;
            _confirm = confirm;
            _finalizer = finalizer;
            _devices = devices;
            _client = client;
            _options = options;
            _log = log;
        }

        // Guests check out too, the same as POST api/Payment/ConfirmIntent.
        [AllowAnonymous]
        [EnableRateLimiting("finix-confirm")]
        [HttpPost("Confirm")]
        public async Task<IActionResult> Confirm([FromBody] FinixConfirmRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (request == null || string.IsNullOrWhiteSpace(request.ClientSecret))
                return new ApiResponses().BadRequestResult("The payment session is missing. Start checkout again.");

            var hasToken = !string.IsNullOrWhiteSpace(request.Token);
            var hasReuse = !string.IsNullOrWhiteSpace(request.ReuseFromClientSecret);
            if (hasToken == hasReuse)
                return new ApiResponses().BadRequestResult("Card details are missing. Enter the card and try again.");
            if (!FinixIds.IsFinixClientSecret(request.ClientSecret))
                return new ApiResponses().NotFoundResult(SessionNotFoundMessage);

            var tenantId = _tenantContext.TenantId;
            FinixConfirmResult result;
            try
            {
                result = hasToken
                    ? await _confirm.ConfirmWithTokenAsync(tenantId, request.ClientSecret, request.Token!.Trim(),
                        string.IsNullOrWhiteSpace(request.FraudSessionId) ? null : request.FraudSessionId, HttpContext.RequestAborted)
                    : await _confirm.ConfirmReusingAsync(tenantId, request.ClientSecret, request.ReuseFromClientSecret!, HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Finix confirm failed unexpectedly for tenant {TenantId}.", tenantId);
                return StatusCode(500, new APIResponse
                {
                    Status = "500",
                    Message = APIResponseMessage.Fail,
                    Error = FinixConfirmService.OutcomeUnknownMessage,
                });
            }

            if (result.Status == FinixConfirmResult.StatusNotFound) return new ApiResponses().NotFoundResult(SessionNotFoundMessage);
            await FinalizeAsync(result, tenantId);
            return new ApiResponses().OkResult(ToResponse(result));
        }

        [Authorize(Policy = TenantPermissions.Policy.AnyCounter)]
        [HttpPost("TerminalCharge")]
        public async Task<IActionResult> TerminalCharge([FromBody] FinixTerminalChargeRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (!_options.TerminalEnabled) return new ApiResponses().BadRequestResult(TerminalsDisabledMessage);
            if (request == null || string.IsNullOrWhiteSpace(request.PaymentIntentId) || request.DeviceId == Guid.Empty)
                return new ApiResponses().BadRequestResult("Choose a payment and a terminal, then try again.");
            if (!FinixIds.IsFinixIntent(request.PaymentIntentId))
                return new ApiResponses().BadRequestResult("This payment is not a Finix payment, so it cannot be charged on a Finix terminal.");

            var tenantId = _tenantContext.TenantId;
            var (device, refusal) = await LoadDeviceAsync(tenantId, request.DeviceId);
            if (refusal != null) return refusal;

            FinixConfirmResult result;
            try
            {
                result = await _confirm.ConfirmOnDeviceAsync(tenantId, request.PaymentIntentId, device!.FinixDeviceId, HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Finix terminal charge failed unexpectedly for intent {IntentId} tenant {TenantId}.", request.PaymentIntentId, tenantId);
                return StatusCode(500, new APIResponse
                {
                    Status = "500",
                    Message = APIResponseMessage.Fail,
                    Error = FinixConfirmService.OutcomeUnknownMessage,
                });
            }

            if (result.Status == FinixConfirmResult.StatusNotFound) return new ApiResponses().NotFoundResult(SessionNotFoundMessage);
            await FinalizeAsync(result, tenantId);
            return new ApiResponses().OkResult(ToResponse(result));
        }

        [Authorize(Policy = TenantPermissions.Policy.AnyCounter)]
        [HttpPost("TerminalCancel")]
        public async Task<IActionResult> TerminalCancel([FromBody] FinixTerminalCancelRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (!_options.TerminalEnabled) return new ApiResponses().BadRequestResult(TerminalsDisabledMessage);
            if (request == null || request.DeviceId == Guid.Empty)
                return new ApiResponses().BadRequestResult("Choose a terminal, then try again.");

            var tenantId = _tenantContext.TenantId;
            var (device, refusal) = await LoadDeviceAsync(tenantId, request.DeviceId);
            if (refusal != null) return refusal;

            try
            {
                await _client.SetDeviceActionAsync(device!.FinixDeviceId, "CANCEL", HttpContext.RequestAborted);
            }
            catch (FinixApiException ex)
            {
                _log.LogWarning("Finix terminal cancel failed for device {DeviceId} tenant {TenantId}: HTTP {Status}, logref {LogRef}.",
                    device!.Id, tenantId, ex.StatusCode, ex.LogRef);
                return new ApiResponses().BadRequestResult("Finix could not cancel the terminal request: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                _log.LogError(ex, "Finix terminal cancel was not sent for device {DeviceId} tenant {TenantId}.", device!.Id, tenantId);
                return new ApiResponses().BadRequestResult(ex.Message);
            }
            return new ApiResponses().OkResult(new { canceled = true });
        }

        // Device lookup is always by (tenant, id): a terminal of another tenant reads as not found.
        private async Task<(FinixDeviceRecord? Device, IActionResult? Refusal)> LoadDeviceAsync(Guid tenantId, Guid deviceId)
        {
            var device = await _devices.GetForTenant(tenantId, deviceId);
            if (device == null) return (null, new ApiResponses().NotFoundResult("Terminal not found."));
            if (!device.Enabled) return (null, new ApiResponses().BadRequestResult("This terminal is not activated."));
            if (!string.Equals(device.Environment, _options.Environment, StringComparison.Ordinal))
                return (null, new ApiResponses().BadRequestResult("This terminal belongs to another Finix environment. Register it again on this server."));
            return (device, null);
        }

        /// <summary>
        /// A succeeded sale is finalized now; an intent canceled after too many attempts is failed so its
        /// held inventory is released. A failure here is logged and the payment result is still returned:
        /// the money moved, and the reconciler and ConfirmIntent retry finalization.
        /// </summary>
        private async Task FinalizeAsync(FinixConfirmResult result, Guid tenantId)
        {
            string? eventType = null;
            if (result.Status == FinixConfirmResult.StatusSucceeded && result.Mode == "sale") eventType = "payment_intent.succeeded";
            else if (result.AttemptsExhausted) eventType = "payment_intent.payment_failed";
            if (eventType == null) return;

            try
            {
                await _finalizer.ProcessPaymentIntentAsync(result.PaymentIntentId, eventType);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Finalizing Finix intent {IntentId} tenant {TenantId} ({EventType}) failed. The reconciler will retry it.",
                    result.PaymentIntentId, tenantId, eventType);
            }
        }

        private static FinixConfirmResponse ToResponse(FinixConfirmResult result) => new()
        {
            PaymentIntentId = result.PaymentIntentId,
            Status = result.Status,
            Error = result.Error,
            FailureCode = result.FailureCode,
            CanRetry = result.CanRetry,
        };
    }
}
