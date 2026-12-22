using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.Helpers;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;
using webapi.AuthPolicies;
using webapi.Controllers.API.Data.Tenant;
using webapi.Multitenancy;
using webapi.Payments.Finix;

namespace webapi.Controllers
{
    /// <summary>
    /// Tenant admin endpoints for Finix payment setup (hosted onboarding) and PAX terminals. The tenant id
    /// comes only from ITenantContext, and every device lookup is GetForTenant(tenantId, id), so a terminal
    /// of another tenant reads as not found. Onboarding never changes payment_processor: a Stripe tenant
    /// can finish Finix setup first and be switched by a super admin afterwards.
    /// </summary>
    [ApiController]
    [Route("api/Tenant/Finix")]
    [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
    public class FinixTenantController : ControllerBase
    {
        public const string TerminalsDisabledMessage = "Finix terminals are not enabled on this server yet.";
        public const string TerminalNotFoundMessage = "Terminal not found.";
        public const string TerminalsNeedSetupMessage = "Finish Finix payment setup before registering a terminal.";
        public const string TerminalOtherEnvironmentMessage = "This terminal belongs to another Finix environment. Register it again on this server.";
        private const int MaxDeviceFieldLength = 100;

        private readonly ITenantContext _tenantContext;
        private readonly IFinixTenantStore _finixTenants;
        private readonly IFinixDeviceRepository _devices;
        private readonly IFinixClient _client;
        private readonly FinixOnboardingService _onboarding;
        private readonly FinixOptions _options;
        private readonly ILogger<FinixTenantController> _log;

        public FinixTenantController(
            ITenantContext tenantContext,
            IFinixTenantStore finixTenants,
            IFinixDeviceRepository devices,
            IFinixClient client,
            FinixOnboardingService onboarding,
            FinixOptions options,
            ILogger<FinixTenantController> log)
        {
            _tenantContext = tenantContext;
            _finixTenants = finixTenants;
            _devices = devices;
            _client = client;
            _onboarding = onboarding;
            _options = options;
            _log = log;
        }

        [HttpGet("Status")]
        public async Task<IActionResult> Status()
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var account = await _finixTenants.Get(_tenantContext.TenantId);
            if (account == null) return new ApiResponses().NotFoundResult(FinixOnboardingService.TrackNotFoundMessage);
            return new ApiResponses().OkResult(BuildStatus(account));
        }

        [HttpPost("Onboard")]
        public async Task<IActionResult> Onboard(CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            return await Run(async () =>
            {
                var link = await _onboarding.StartOrContinueAsync(tenantId, ct);
                return new ApiResponses().OkResult(ToLinkResponse(link));
            });
        }

        [HttpPost("Refresh")]
        public async Task<IActionResult> Refresh(CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            return await Run(async () =>
            {
                var account = await _onboarding.RefreshAsync(tenantId, ct);
                return new ApiResponses().OkResult(BuildStatus(account));
            });
        }

        [HttpGet("Devices")]
        public async Task<IActionResult> ListDevices()
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            var (_, refusal) = await RequireTerminals(tenantId);
            if (refusal != null) return refusal;

            var devices = await _devices.ListForTenant(tenantId);
            return new ApiResponses().OkResult(devices.Select(d => ToDeviceResponse(d, null)).ToList());
        }

        [HttpPost("Devices")]
        public async Task<IActionResult> RegisterDevice([FromBody] FinixRegisterDeviceRequest request, CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            var (account, refusal) = await RequireTerminals(tenantId);
            if (refusal != null) return refusal;

            var name = request?.Name?.Trim();
            var model = request?.Model?.Trim();
            var serial = request?.SerialNumber?.Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(model) || string.IsNullOrEmpty(serial))
                return new ApiResponses().BadRequestResult("Enter the terminal's name, model and serial number.");
            if (name.Length > MaxDeviceFieldLength || model.Length > MaxDeviceFieldLength || serial.Length > MaxDeviceFieldLength)
                return new ApiResponses().BadRequestResult($"Terminal name, model and serial number must each be {MaxDeviceFieldLength} characters or fewer.");

            return await Run(async () =>
            {
                var created = await _client.CreateDeviceAsync(account!.FinixMerchantId!, new FinixDeviceRequest
                {
                    Name = name,
                    Model = model,
                    SerialNumber = serial,
                }, ct);

                FinixDeviceRecord stored;
                try
                {
                    stored = await _devices.Insert(new FinixDeviceRecord
                    {
                        TenantId = tenantId,
                        FinixDeviceId = created.Id,
                        Name = name,
                        Model = model,
                        SerialNumber = serial,
                        // Usable for charges only after an explicit Activate.
                        Enabled = false,
                        Environment = _options.Environment,
                    });
                }
                catch (Exception ex)
                {
                    // Finix holds the device but RidePass could not record it. Log the id so it can be linked by hand.
                    _log.LogError(ex, "Finix device {FinixDeviceId} was created for tenant {TenantId} but could not be stored.", created.Id, tenantId);
                    throw;
                }

                _log.LogInformation("Finix device {FinixDeviceId} registered for tenant {TenantId}.", created.Id, tenantId);
                return new ApiResponses().OkResult(ToDeviceResponse(stored, null));
            });
        }

        [HttpPost("Devices/{id:guid}/Activate")]
        public Task<IActionResult> ActivateDevice(Guid id, CancellationToken ct) => SetDeviceEnabled(id, true, ct);

        [HttpPost("Devices/{id:guid}/Deactivate")]
        public Task<IActionResult> DeactivateDevice(Guid id, CancellationToken ct) => SetDeviceEnabled(id, false, ct);

        [HttpGet("Devices/{id:guid}/Connection")]
        public async Task<IActionResult> DeviceConnection(Guid id, CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            var (_, refusal) = await RequireTerminals(tenantId);
            if (refusal != null) return refusal;

            var (device, deviceRefusal) = await LoadDevice(tenantId, id);
            if (deviceRefusal != null) return deviceRefusal;

            return await Run(async () =>
            {
                var remote = await _client.GetDeviceAsync(device!.FinixDeviceId, includeConnection: true, ct);
                return new ApiResponses().OkResult(ToDeviceResponse(device, remote.Connection));
            });
        }

        private async Task<IActionResult> SetDeviceEnabled(Guid id, bool enabled, CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenantId = _tenantContext.TenantId;
            var (_, refusal) = await RequireTerminals(tenantId);
            if (refusal != null) return refusal;

            var (device, deviceRefusal) = await LoadDevice(tenantId, id);
            if (deviceRefusal != null) return deviceRefusal;

            return await Run(async () =>
            {
                await _client.SetDeviceActionAsync(device!.FinixDeviceId, enabled ? "ACTIVATE" : "DEACTIVATE", ct);
                if (!await _devices.SetEnabled(tenantId, device.Id, enabled))
                    return new ApiResponses().NotFoundResult(TerminalNotFoundMessage);

                _log.LogInformation("Finix device {FinixDeviceId} of tenant {TenantId} {Action}.",
                    device.FinixDeviceId, tenantId, enabled ? "activated" : "deactivated");
                var fresh = await _devices.GetForTenant(tenantId, device.Id);
                if (fresh == null) return new ApiResponses().NotFoundResult(TerminalNotFoundMessage);
                return new ApiResponses().OkResult(ToDeviceResponse(fresh, null));
            });
        }

        // Terminals need the server switch and a merchant approved in this server's environment.
        private async Task<(FinixTenantAccount? Account, IActionResult? Refusal)> RequireTerminals(Guid tenantId)
        {
            if (!_options.TerminalEnabled) return (null, new ApiResponses().BadRequestResult(TerminalsDisabledMessage));
            var account = await _finixTenants.Get(tenantId);
            if (account == null) return (null, new ApiResponses().NotFoundResult(FinixOnboardingService.TrackNotFoundMessage));
            if (!_options.IsApiConfigured || !account.ReadyFor(_options.Environment))
                return (null, new ApiResponses().BadRequestResult(TerminalsNeedSetupMessage));
            return (account, null);
        }

        // Device lookup is always by (tenant, id).
        private async Task<(FinixDeviceRecord? Device, IActionResult? Refusal)> LoadDevice(Guid tenantId, Guid id)
        {
            var device = await _devices.GetForTenant(tenantId, id);
            if (device == null) return (null, new ApiResponses().NotFoundResult(TerminalNotFoundMessage));
            if (!string.Equals(device.Environment, _options.Environment, StringComparison.Ordinal))
                return (null, new ApiResponses().BadRequestResult(TerminalOtherEnvironmentMessage));
            return (device, null);
        }

        private static async Task<IActionResult> Run(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (FinixApiException ex)
            {
                return new ApiResponses().BadRequestResult("Finix could not complete this request: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return new ApiResponses().BadRequestResult(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return new ApiResponses().BadRequestResult(ex.Message);
            }
        }

        private FinixTenantStatusResponse BuildStatus(FinixTenantAccount account)
        {
            var ready = _options.IsConfigured && account.ReadyFor(_options.Environment);
            return new FinixTenantStatusResponse
            {
                PaymentProcessor = PaymentProcessors.Normalize(account.PaymentProcessor),
                FinixConfigured = _options.IsConfigured,
                Environment = _options.Environment,
                MerchantId = account.FinixMerchantId,
                OnboardingState = account.FinixOnboardingState,
                HasOnboardingForm = !string.IsNullOrEmpty(account.FinixOnboardingFormId),
                CanAcceptCards = ready,
                TerminalsEnabled = _options.TerminalEnabled,
                Message = StatusMessage(account, _options),
            };
        }

        /// <summary>The ready to show sentence for a tenant's Finix setup (HTTP API contract 18.3).</summary>
        public static string StatusMessage(FinixTenantAccount account, FinixOptions options)
        {
            if (!options.IsConfigured) return "Finix is not set up on this server yet.";
            var hasStoredIds = !string.IsNullOrEmpty(account.FinixMerchantId)
                || !string.IsNullOrEmpty(account.FinixIdentityId)
                || !string.IsNullOrEmpty(account.FinixOnboardingFormId);
            if (hasStoredIds && !string.IsNullOrEmpty(account.FinixEnvironment)
                && !string.Equals(account.FinixEnvironment, options.Environment, StringComparison.Ordinal))
            {
                return "The stored Finix account belongs to another environment. Contact RidePass support.";
            }
            if (string.IsNullOrEmpty(account.FinixMerchantId)) return "Finish Finix payment setup to take card payments.";
            return account.FinixOnboardingState switch
            {
                "APPROVED" => "Finix is ready. Card payments settle to your bank account.",
                "PROVISIONING" => "Finix is reviewing your account. This usually takes a few minutes.",
                "UPDATE_REQUESTED" => "Finix needs more information. Continue onboarding to provide it.",
                "REJECTED" => "Finix did not approve this account. Contact RidePass support.",
                _ => "Finish Finix payment setup to take card payments.",
            };
        }

        internal static FinixOnboardingLinkResponse ToLinkResponse(FinixOnboardingLink link) => new()
        {
            Url = link.LinkUrl ?? throw new InvalidOperationException(FinixOnboardingService.NoLinkMessage),
            ExpiresAt = link.ExpiresAt?.UtcDateTime.ToString("o"),
        };

        private static FinixDeviceResponse ToDeviceResponse(FinixDeviceRecord d, string? connection) => new()
        {
            Id = d.Id,
            FinixDeviceId = d.FinixDeviceId,
            Name = d.Name,
            Model = d.Model,
            SerialNumber = d.SerialNumber,
            Enabled = d.Enabled,
            Connection = connection,
        };
    }
}
