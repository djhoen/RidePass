using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Services.Audit;
using Services.Helpers;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Interfaces;
using webapi.AuthPolicies;
using webapi.Controllers.API.Data.SuperAdmin;
using webapi.Payments.Finix;

namespace webapi.Controllers
{
    /// <summary>
    /// Super admin endpoints for a tenant's card processor: read and switch it (Stripe and Finix, both
    /// directions, no deploy), link or refresh the Finix merchant, settle platform fee credits, and read
    /// Finix totals and one payment's fees. These are platform-level actions on the tenant named in the
    /// route, the same shape as PUT api/SuperAdmin/Tenants/{tenantId}; every repository call passes that
    /// tenant id. Switching back to Stripe leaves the Finix merchant columns untouched.
    /// </summary>
    [ApiController]
    [Route("api/SuperAdmin")]
    [Authorize(Policy = SuperAdminRequirement.PolicyName)]
    public class SuperAdminFinixController : ControllerBase
    {
        private const string TenantNotFoundMessage = "Tenant not found.";

        private readonly ITenantRepository _tenants;
        private readonly IFinixIntentRepository _intents;
        private readonly IPendingPurchaseRepository _pending;
        private readonly IFinixTenantStore _finixTenants;
        private readonly IFinixClient _client;
        private readonly FinixOnboardingService _onboarding;
        private readonly FinixPaymentProvider _finixProvider;
        private readonly FinixOptions _options;
        private readonly IConfiguration _configuration;
        private readonly IAuditLogger _audit;
        private readonly IMemoryCache _cache;
        private readonly ILogger<SuperAdminFinixController> _log;

        public SuperAdminFinixController(
            ITenantRepository tenants,
            IFinixIntentRepository intents,
            IPendingPurchaseRepository pending,
            IFinixTenantStore finixTenants,
            IFinixClient client,
            FinixOnboardingService onboarding,
            FinixPaymentProvider finixProvider,
            FinixOptions options,
            IConfiguration configuration,
            IAuditLogger audit,
            IMemoryCache cache,
            ILogger<SuperAdminFinixController> log)
        {
            _tenants = tenants;
            _intents = intents;
            _pending = pending;
            _finixTenants = finixTenants;
            _client = client;
            _onboarding = onboarding;
            _finixProvider = finixProvider;
            _options = options;
            _configuration = configuration;
            _audit = audit;
            _cache = cache;
            _log = log;
        }

        [HttpGet("Tenants/{tenantId:guid}/PaymentProcessor")]
        public async Task<IActionResult> GetPaymentProcessor(Guid tenantId)
        {
            var status = await BuildStatus(tenantId, null);
            if (status == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);
            return new ApiResponses().OkResult(status.Response);
        }

        [HttpPut("Tenants/{tenantId:guid}/PaymentProcessor")]
        public async Task<IActionResult> SetPaymentProcessor(Guid tenantId, [FromBody] SetPaymentProcessorRequest request)
        {
            var target = request?.PaymentProcessor?.Trim().ToLowerInvariant() ?? string.Empty;
            var status = await BuildStatus(tenantId, target);
            if (status == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);

            var current = status.Response.PaymentProcessor;
            if (target == current)
            {
                // Same value: nothing to do. Report the status for the other direction as usual.
                var unchanged = await BuildStatus(tenantId, null);
                return new ApiResponses().OkResult((unchanged ?? status).Response);
            }

            var verdict = status.Verdict;
            if (!verdict.Allowed) return new ApiResponses().BadRequestResult(verdict.Blockers[0], status.Response);
            if (verdict.Warnings.Count > 0 && request?.AcknowledgeWarnings != true)
                return new ApiResponses().BadRequestResult("Review the warnings before switching.", status.Response);

            // The switch is one UPDATE tenant ... WHERE id = @tenantId, which must touch exactly one row.
            var rows = await _finixTenants.SetPaymentProcessor(tenantId, target);
            if (rows != 1)
            {
                _log.LogError("Payment processor switch for tenant {TenantId} ({Subdomain}) from {From} to {To} updated {Rows} rows, expected 1.",
                    tenantId, status.Response.Subdomain, current, target, rows);
                return StatusCode(500, new APIResponse
                {
                    Status = "500",
                    Message = APIResponseMessage.Fail,
                    Error = $"The processor switch updated {rows} tracks instead of 1. Check the tenant row before trying again.",
                });
            }

            await _audit.Log("tenant.payment_processor.changed",
                $"Payment processor for {status.Response.Subdomain} changed from {current} to {target}",
                targetKind: "tenant", targetId: tenantId, tenantId: tenantId,
                metadata: new { from = current, to = target, warnings = verdict.Warnings });
            EvictTenantCache(status.Response.Subdomain);
            _log.LogInformation("Payment processor for tenant {TenantId} ({Subdomain}) changed from {From} to {To}.",
                tenantId, status.Response.Subdomain, current, target);

            var fresh = await BuildStatus(tenantId, null);
            if (fresh == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);
            return new ApiResponses().OkResult(fresh.Response);
        }

        [HttpPost("Tenants/{tenantId:guid}/Finix/LinkMerchant")]
        public async Task<IActionResult> LinkMerchant(Guid tenantId, [FromBody] FinixLinkMerchantRequest request, CancellationToken ct)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);
            var merchantId = request?.MerchantId?.Trim();
            if (string.IsNullOrEmpty(merchantId)) return new ApiResponses().BadRequestResult("Enter the Finix merchant id (it starts with MU).");
            if (!_options.IsApiConfigured) return new ApiResponses().BadRequestResult("Finix is not configured on this server.");

            return await Run(async () =>
            {
                var account = await _onboarding.LinkMerchantAsync(tenantId, merchantId, ct);
                await _audit.Log("tenant.finix.merchant_linked",
                    $"Finix merchant {account.FinixMerchantId} linked to {tenant.Subdomain}",
                    targetKind: "tenant", targetId: tenantId, tenantId: tenantId,
                    metadata: new { merchantId = account.FinixMerchantId, state = account.FinixOnboardingState, environment = _options.Environment });
                return await StatusResult(tenantId);
            });
        }

        [HttpPost("Tenants/{tenantId:guid}/Finix/Refresh")]
        public async Task<IActionResult> Refresh(Guid tenantId, CancellationToken ct)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);
            if (!_options.IsApiConfigured) return new ApiResponses().BadRequestResult("Finix is not configured on this server.");

            return await Run(async () =>
            {
                await _onboarding.RefreshAsync(tenantId, ct);
                return await StatusResult(tenantId);
            });
        }

        [HttpPost("Tenants/{tenantId:guid}/Finix/OnboardingLink")]
        public async Task<IActionResult> OnboardingLink(Guid tenantId, CancellationToken ct)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);

            return await Run(async () =>
            {
                var link = await _onboarding.StartOrContinueAsync(tenantId, ct);
                return new ApiResponses().OkResult(FinixTenantController.ToLinkResponse(link));
            });
        }

        [HttpPost("Tenants/{tenantId:guid}/Finix/FeeCredits/Settle")]
        public async Task<IActionResult> SettleFeeCredits(Guid tenantId)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);

            var outstanding = await _intents.OutstandingFeeCreditCents(tenantId);
            var settled = await _intents.SettleFeeCredits(tenantId);
            await _audit.Log("tenant.finix.fee_credits_settled",
                $"Settled {settled} Finix fee credit(s) for {tenant.Subdomain} ({FormatDollars(outstanding)} outstanding before)",
                targetKind: "tenant", targetId: tenantId, tenantId: tenantId,
                metadata: new { refunds = settled, outstandingCentsBefore = outstanding });
            return await StatusResult(tenantId);
        }

        [HttpGet("Tenants/{tenantId:guid}/Finix/Summary")]
        public async Task<IActionResult> Summary(Guid tenantId, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);

            var to = toUtc.HasValue ? AsUtc(toUtc.Value) : DateTime.UtcNow;
            var from = fromUtc.HasValue ? AsUtc(fromUtc.Value) : to.AddDays(-30);
            if (from >= to) return new ApiResponses().BadRequestResult("The start of the range must be before its end.");

            var summary = await _intents.Summarize(tenantId, from, to);
            return new ApiResponses().OkResult(new FinixTenantSummaryResponse
            {
                FromUtc = from.ToString("o"),
                ToUtc = to.ToString("o"),
                SaleCount = summary.SaleCount,
                GrossCents = summary.GrossCents,
                SupplementalFeeCents = summary.SupplementalFeeCents,
                RefundedCents = summary.RefundedCents,
                FeeCreditCents = summary.FeeCreditCents,
                OutstandingFeeCreditCents = summary.OutstandingFeeCreditCents,
            });
        }

        [HttpGet("Tenants/{tenantId:guid}/Finix/Payments/{intentId}")]
        public async Task<IActionResult> PaymentDetail(Guid tenantId, string intentId, CancellationToken ct)
        {
            if (!FinixIds.IsFinixIntent(intentId)) return new ApiResponses().NotFoundResult("Payment not found.");
            // Tenant scoped: an intent of another tenant reads as not found.
            var intent = await _intents.GetForTenant(tenantId, intentId);
            if (intent == null) return new ApiResponses().NotFoundResult("Payment not found.");
            var refunds = await _intents.ListRefunds(tenantId, intentId);

            var response = new FinixPaymentDetailResponse
            {
                PaymentIntentId = intent.Id,
                Mode = intent.Mode,
                Status = intent.Status,
                AmountCents = intent.AmountCents,
                CapturedCents = intent.CapturedCents,
                RefundedCents = intent.RefundedCents,
                SupplementalFeeCents = intent.SupplementalFeeCents,
                TransferId = intent.FinixTransferId,
                AuthorizationId = intent.FinixAuthorizationId,
                CardBrand = intent.CardBrand,
                CardLast4 = intent.CardLast4,
                CreatedAt = AsUtc(intent.CreatedAt).ToString("o"),
                Refunds = refunds.Select(r => new FinixPaymentRefundLine
                {
                    Id = r.Id,
                    AmountCents = r.AmountCents,
                    Status = r.Status,
                    ReversalId = r.FinixReversalId,
                    FeeCreditCents = r.FeeCreditCents,
                    FeeCreditSettled = r.FeeCreditSettledAt.HasValue,
                    CreatedAt = AsUtc(r.CreatedAt).ToString("o"),
                }).ToList(),
            };

            if (!_options.IsApiConfigured)
            {
                response.FeesError = "Finix is not configured on this server, so its fees cannot be read.";
            }
            else if (!string.Equals(intent.Environment, _options.Environment, StringComparison.Ordinal))
            {
                response.FeesError = $"This payment belongs to the {intent.Environment} Finix environment, but this server uses {_options.Environment}.";
            }
            else if (string.IsNullOrEmpty(intent.FinixTransferId))
            {
                response.FeesError = "This payment has no Finix transfer yet, so there are no fees to show.";
            }
            else
            {
                try
                {
                    var fees = await _finixProvider.GetFeesAsync(tenantId, intentId, ct);
                    response.Fees = fees.Select(f => new FinixPaymentFeeLine
                    {
                        FeeType = f.FeeType,
                        FeeSubtype = f.FeeSubtype,
                        // Finix reports fractional cents on basis-point fees; round once here for display.
                        AmountCents = FinixFee.RoundedCents(f.Amount),
                    }).ToList();
                }
                catch (FinixApiException ex)
                {
                    _log.LogWarning("Finix fees for intent {IntentId} of tenant {TenantId} could not be read: HTTP {Status}, logref {LogRef}.",
                        intentId, tenantId, ex.StatusCode, ex.LogRef);
                    response.FeesError = "Finix could not return the fees for this payment: " + ex.Message;
                }
                catch (InvalidOperationException ex)
                {
                    response.FeesError = ex.Message;
                }
            }

            return new ApiResponses().OkResult(response);
        }

        [HttpPost("Finix/Test")]
        public async Task<IActionResult> TestPlatform(CancellationToken ct)
        {
            var response = new FinixPlatformTestResponse
            {
                Environment = _options.Environment,
                Host = HostOf(_options.BaseUrl),
            };

            if (!_options.HostAllowed)
            {
                response.Message = $"The Finix host {response.Host} is not allowed for the {_options.Environment} environment. Check Finix:BaseUrl, Finix:Environment and Finix:AllowLive.";
                return new ApiResponses().OkResult(response);
            }
            if (!_options.IsApiConfigured)
            {
                response.Message = "Finix is not configured on this server. Set Finix:Username and Finix:Password.";
                return new ApiResponses().OkResult(response);
            }

            try
            {
                var ok = await _client.PingAsync(ct);
                response.Ok = ok;
                if (!ok)
                {
                    response.Message = "Finix refused the credentials. Check Finix:Username and Finix:Password for this environment.";
                }
                else if (string.IsNullOrEmpty(_options.ApplicationId))
                {
                    response.Message = $"Connected to Finix {_options.Environment}, but Finix:ApplicationId is not set, so browser card entry will not work yet.";
                }
                else
                {
                    response.Message = $"Connected to Finix {_options.Environment}.";
                }
            }
            catch (FinixApiException ex)
            {
                response.Ok = false;
                response.Message = "Finix did not answer: " + ex.Message;
            }

            return new ApiResponses().OkResult(response);
        }

        // ---- Helpers ------------------------------------------------------------------------------

        private sealed class ProcessorStatus
        {
            public TenantPaymentProcessorResponse Response { get; init; } = null!;
            public ProcessorSwitchVerdict Verdict { get; init; } = null!;
        }

        private async Task<IActionResult> StatusResult(Guid tenantId)
        {
            var status = await BuildStatus(tenantId, null);
            if (status == null) return new ApiResponses().NotFoundResult(TenantNotFoundMessage);
            return new ApiResponses().OkResult(status.Response);
        }

        /// <summary>
        /// Reads the tenant fresh from the database (not the 5 minute cache), counts the work in flight,
        /// and evaluates a switch to <paramref name="target"/> (null means the other processor). Null when
        /// the tenant does not exist.
        /// </summary>
        private async Task<ProcessorStatus?> BuildStatus(Guid tenantId, string? target)
        {
            var tenant = await _tenants.GetById(tenantId);
            if (tenant == null) return null;

            var current = PaymentProcessors.Normalize(tenant.PaymentProcessor);
            var other = current == PaymentProcessors.Finix ? PaymentProcessors.Stripe : PaymentProcessors.Finix;

            var pending = await _pending.CountPendingCardPurchases(tenantId);
            var openStripeHolds = await _pending.CountOpenStripeHolds(tenantId);
            var finixInFlight = await _intents.CountInFlight(tenantId);
            var outstandingFeeCredit = await _intents.OutstandingFeeCreditCents(tenantId);

            var stripeConfigured = !string.IsNullOrEmpty(_configuration["Stripe:SecretKey"]);
            var stripeDirectWithoutAccount = tenant.StripeChargeMode == "direct" && string.IsNullOrEmpty(tenant.StripeConnectAccountId);
            var finixReady = _options.IsConfigured
                && !string.IsNullOrEmpty(tenant.FinixMerchantId)
                && tenant.FinixOnboardingState == "APPROVED"
                && string.Equals(tenant.FinixEnvironment, _options.Environment, StringComparison.Ordinal);

            var onCurrentIsFinix = current == PaymentProcessors.Finix;
            var verdict = PaymentProcessorSwitchRules.Evaluate(new ProcessorSwitchInput
            {
                Current = current,
                Target = target ?? other,
                FinixConfigured = _options.IsConfigured,
                FinixServerEnvironment = _options.Environment,
                FinixMerchantId = tenant.FinixMerchantId,
                FinixOnboardingState = tenant.FinixOnboardingState,
                FinixMerchantEnvironment = tenant.FinixEnvironment,
                StripeConfigured = stripeConfigured,
                StripeChargeMode = tenant.StripeChargeMode,
                StripeConnectAccountId = tenant.StripeConnectAccountId,
                PendingPurchasesOnCurrent = onCurrentIsFinix ? pending.Finix : pending.Stripe,
                ProcessingFinixIntents = finixInFlight.ProcessingIntents,
                OpenHoldsOnCurrent = onCurrentIsFinix ? finixInFlight.OpenHolds : openStripeHolds,
                OutstandingFeeCreditCents = outstandingFeeCredit,
            });

            var response = new TenantPaymentProcessorResponse
            {
                TenantId = tenant.Id,
                Subdomain = tenant.Subdomain,
                PaymentProcessor = current,
                Finix = new TenantPaymentProcessorFinixInfo
                {
                    Configured = _options.IsConfigured,
                    Environment = _options.Environment,
                    MerchantId = tenant.FinixMerchantId,
                    IdentityId = tenant.FinixIdentityId,
                    OnboardingState = tenant.FinixOnboardingState,
                    MerchantEnvironment = tenant.FinixEnvironment,
                    CanAcceptCards = finixReady,
                },
                Stripe = new TenantPaymentProcessorStripeInfo
                {
                    Configured = stripeConfigured,
                    ChargeMode = tenant.StripeChargeMode,
                    ConnectStatus = tenant.StripeConnectStatus,
                    ConnectAccountId = tenant.StripeConnectAccountId,
                    Usable = stripeConfigured && !stripeDirectWithoutAccount,
                },
                InFlight = new TenantPaymentProcessorInFlight
                {
                    PendingStripePurchases = pending.Stripe,
                    PendingFinixPurchases = pending.Finix,
                    ProcessingFinixIntents = finixInFlight.ProcessingIntents,
                    OpenStripeHolds = openStripeHolds,
                    OpenFinixHolds = finixInFlight.OpenHolds,
                },
                OutstandingFeeCreditCents = outstandingFeeCredit,
                SwitchTarget = other,
                SwitchBlockers = verdict.Blockers.ToList(),
                SwitchWarnings = verdict.Warnings.ToList(),
            };
            return new ProcessorStatus { Response = response, Verdict = verdict };
        }

        private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (FinixApiException ex)
            {
                _log.LogWarning("Finix request from a super admin action failed: HTTP {Status}, logref {LogRef}.", ex.StatusCode, ex.LogRef);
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

        private void EvictTenantCache(string subdomain) => _cache.Remove($"tenant:{subdomain.ToLowerInvariant()}");

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        private static string HostOf(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : (url ?? string.Empty);

        // Integer math only: cents to "$1,234.56".
        private static string FormatDollars(long cents)
        {
            var sign = cents < 0 ? "-" : string.Empty;
            var abs = cents < 0 ? -cents : cents;
            return $"{sign}${abs / 100:N0}.{abs % 100:D2}";
        }
    }
}
