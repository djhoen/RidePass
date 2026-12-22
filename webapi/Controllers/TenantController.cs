using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Services.Helpers;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PlatformData;
using Services.Repositories.Interfaces;
using Services.Storage;
using webapi.AuthPolicies;
using webapi.Controllers.API.Data.Tenant;
using webapi.Multitenancy;

namespace webapi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class TenantController : ControllerBase
    {
        private static readonly HashSet<string> AllowedImageKinds = new(StringComparer.Ordinal)
        {
            "logo", "logoWhite", "favicon", "hero", "secondaryHero", "benefits"
        };

        // SVG is intentionally excluded: uploads are served same-origin from /uploads in local-disk
        // mode, and an SVG can carry inline <script>, giving a malicious tenant admin a stored-XSS
        // vector that runs on any tenant's origin (JWT lives in localStorage). Raster + icon only.
        private static readonly Dictionary<string, string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["image/png"]     = ".png",
            ["image/jpeg"]    = ".jpg",
            ["image/webp"]    = ".webp",
            ["image/x-icon"]  = ".ico",
            ["image/vnd.microsoft.icon"] = ".ico",
        };

        private const long MaxUploadBytes = 5 * 1024 * 1024; // 5 MB

        private readonly ITenantBrandingRepository _branding;
        private readonly ITenantRepository _tenants;
        private readonly ITenantContext _tenantContext;
        private readonly IImageStorage _imageStorage;
        private readonly IPaymentProvider _payments;
        private readonly IHomePageRepository _homePage;
        private readonly IConfiguration _configuration;
        private readonly IPlatformSettingRepository _platformSettings;
        private readonly IMemoryCache _cache;
        private readonly IPageRepository _pages;
        private readonly FinixOptions _finixOptions;

        public TenantController(
            ITenantBrandingRepository branding,
            ITenantRepository tenants,
            ITenantContext tenantContext,
            IImageStorage imageStorage,
            IPaymentProvider payments,
            IHomePageRepository homePage,
            IConfiguration configuration,
            IPlatformSettingRepository platformSettings,
            IMemoryCache cache,
            IPageRepository pages,
            FinixOptions finixOptions)
        {
            _finixOptions = finixOptions;
            _branding = branding;
            _tenants = tenants;
            _tenantContext = tenantContext;
            _imageStorage = imageStorage;
            _payments = payments;
            _homePage = homePage;
            _configuration = configuration;
            _platformSettings = platformSettings;
            _cache = cache;
            _pages = pages;
        }

        // Evict the middleware's cached tenant (tenant:{subdomain}) so a just-saved
        // setting/feature change takes effect on the very next request instead of
        // lagging up to 5 minutes behind the resolution cache.
        private void InvalidateTenantCache()
        {
            if (_tenantContext.IsResolved)
            {
                _cache.Remove($"tenant:{_tenantContext.Tenant.Subdomain.ToLowerInvariant()}");
            }
        }

        // ── Stripe Connect onboarding ───────────────────────────────────────────
        /// <summary>
        /// Tenant admin clicks "Connect Stripe" → we either create a new Standard account
        /// (first time) or reuse the existing one, then return a Stripe-hosted onboarding
        /// URL for them to complete KYC. Stripe redirects them back to the settings page.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("StripeConnect/Onboard")]
        public async Task<IActionResult> StartStripeConnectOnboarding(CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var tenant = _tenantContext.Tenant;

            string accountId;
            if (string.IsNullOrEmpty(tenant.StripeConnectAccountId))
            {
                // Direct-mode tenants charge on their OWN account, so onboard a Standard account
                // (they own the Stripe dashboard + are merchant of record). Platform-mode tenants
                // get an Express account used only as the payout rail.
                var accountType = tenant.StripeChargeMode == "direct" ? "standard" : "express";
                accountId = await _payments.CreateConnectAccountAsync(
                    tenantEmail: $"connect+{tenant.Subdomain}@ridepass.io",   // Stripe needs an email; we use a tenant-scoped one
                    tenantDisplayName: tenant.DisplayName,
                    accountType: accountType,
                    ct: ct);
                await _tenants.SetStripeConnectAccount(tenant.Id, accountId, "pending");
                InvalidateTenantCache();
            }
            else
            {
                accountId = tenant.StripeConnectAccountId;
            }

            var apex = _configuration["App:RootDomain"] ?? "ridepass.io";
            var baseUrl = $"https://{tenant.Subdomain}.{apex}/Admin/Settings/Payments";
            var url = await _payments.CreateAccountLinkAsync(
                accountId,
                returnUrl: $"{baseUrl}?stripe=connect_complete",
                refreshUrl: $"{baseUrl}?stripe=connect_refresh",
                ct: ct);

            return new ApiResponses().OkResult(new { onboardingUrl = url, accountId });
        }

        /// <summary>
        /// Re-poll Stripe for the connected account's status. The webhook also keeps this
        /// in sync, but on first onboarding-complete redirect the webhook may lag, so the
        /// frontend hits this to refresh.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("StripeConnect/Refresh")]
        public async Task<IActionResult> RefreshStripeConnectStatus(CancellationToken ct)
        {
            var tenant = _tenantContext.Tenant;
            if (string.IsNullOrEmpty(tenant.StripeConnectAccountId))
            {
                return new ApiResponses().BadRequestResult("No connected account on file.");
            }
            var status = await _payments.GetConnectAccountStatusAsync(tenant.StripeConnectAccountId, ct);
            await _tenants.UpdateStripeConnectStatus(tenant.StripeConnectAccountId, status);
            InvalidateTenantCache();
            return new ApiResponses().OkResult(new { status });
        }

        /// <summary>
        /// Disconnect: clears the Stripe Connect link on our side. Note: this does NOT
        /// delete the tenant's Stripe account — they keep it and can disconnect from the
        /// platform via their Stripe Dashboard if they want a clean break.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpDelete("StripeConnect")]
        public async Task<IActionResult> DisconnectStripe()
        {
            await _tenants.ClearStripeConnect(_tenantContext.TenantId);
            InvalidateTenantCache();
            return new ApiResponses().OkResult();
        }

        /// <summary>
        /// Round-trips a no-op call to Stripe acting on the connected account, to confirm
        /// the integration is wired up correctly. Catches and surfaces Stripe errors so the
        /// admin gets a useful "what's wrong" message instead of a 500.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("StripeConnect/Test")]
        public async Task<IActionResult> TestStripeConnect(CancellationToken ct)
        {
            var tenant = _tenantContext.Tenant;
            if (string.IsNullOrEmpty(tenant.StripeConnectAccountId))
            {
                return new ApiResponses().BadRequestResult("No connected account on file.");
            }
            try
            {
                var result = await _payments.TestConnectAccountAsync(tenant.StripeConnectAccountId, ct);
                return new ApiResponses().OkResult(result);
            }
            catch (Stripe.StripeException ex)
            {
                return new ApiResponses().BadRequestResult($"Stripe rejected the call: {ex.StripeError?.Message ?? ex.Message}");
            }
            catch (Exception ex)
            {
                return new ApiResponses().BadRequestResult($"Test failed: {ex.Message}");
            }
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut]
        public async Task<IActionResult> UpdateTenantSettings([FromBody] UpdateTenantRequest request)
        {
            // Validate IANA timezone against the runtime's time-zone database.
            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(request.Timezone);
            }
            catch (TimeZoneNotFoundException)
            {
                return new ApiResponses().BadRequestResult($"Unknown IANA timezone: {request.Timezone}.");
            }
            if (request.BirthdateVerifyMode is not null
                && !Services.Riders.IdVerificationWindow.IsValidMode(request.BirthdateVerifyMode))
                return new ApiResponses().BadRequestResult("Birthdate check must be off, prompt or required.");
            if (request.BirthdateVerifyValidDays is < 1 or > 3650)
                return new ApiResponses().BadRequestResult("A birthdate check can count for 1 to 3650 days.");
            if (request.RiderPhotoMode is not null
                && !Services.Riders.IdVerificationWindow.IsValidMode(request.RiderPhotoMode))
                return new ApiResponses().BadRequestResult("Rider photo must be off, prompt or required.");
            if (request.KioskHeightWeightMode is not null
                && !Services.Riders.RiderMeasurementRules.IsValidMode(request.KioskHeightWeightMode))
                return new ApiResponses().BadRequestResult("Kiosk height and weight must be off, optional or required.");

            await _tenants.UpdateTimezone(_tenantContext.TenantId, request.Timezone);
            await _tenants.UpdateRequireReservation(_tenantContext.TenantId, request.RequireReservationForPasses);
            await _tenants.UpdateRequireEmergencyContact(_tenantContext.TenantId, request.RequireEmergencyContact);
            await _tenants.UpdateAllowEventSubscriptions(_tenantContext.TenantId, request.AllowEventSubscriptions);
            await _tenants.UpdateRequireIdAtCheckin(_tenantContext.TenantId, request.RequireIdAtCheckin);
            await _tenants.UpdateRequireIdForWristband(_tenantContext.TenantId, request.RequireIdForWristband);
            await _tenants.UpdateSeasonPassAdmissionType(_tenantContext.TenantId, request.SeasonPassAdmissionTypeId);
            // Yearly birthdate check: only the half the caller sent (older settings screens send
            // neither); the other half is kept in SQL, never re-written from the cached tenant.
            if (request.BirthdateVerifyMode is not null || request.BirthdateVerifyValidDays is not null)
            {
                await _tenants.UpdateBirthdateVerification(_tenantContext.TenantId,
                    request.BirthdateVerifyMode, request.BirthdateVerifyValidDays);
            }
            // Rider photo: only when sent (older settings screens don't), written as-is in SQL.
            if (request.RiderPhotoMode is not null)
                await _tenants.UpdateRiderPhotoMode(_tenantContext.TenantId, request.RiderPhotoMode);
            if (request.RefundsAdminOnly is { } refundsAdminOnly)
                await _tenants.UpdateRefundsAdminOnly(_tenantContext.TenantId, refundsAdminOnly);
            if (request.LessonRebookOnly is not null || request.LessonChangeCutoffHours is not null)
                await _tenants.UpdateLessonChangePolicy(_tenantContext.TenantId, request.LessonRebookOnly,
                    request.LessonChangeCutoffHours);
            if (request.KioskHeightWeightMode is not null)
                await _tenants.UpdateKioskHeightWeightMode(_tenantContext.TenantId, request.KioskHeightWeightMode);
            // The resolution cache would otherwise serve the old settings for up to 5 minutes.
            InvalidateTenantCache();
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("GiftCardSettings")]
        public async Task<IActionResult> UpdateGiftCardSettings([FromBody] UpdateGiftCardSettingsRequest request)
        {
            if (request.MinCents < 100) return new ApiResponses().BadRequestResult("Minimum must be at least $1.");
            if (request.MaxCents < request.MinCents) return new ApiResponses().BadRequestResult("Maximum must be ≥ minimum.");
            if (request.MaxCents > 1_000_000) return new ApiResponses().BadRequestResult("Maximum can't exceed $10,000.");
            await _tenants.UpdateGiftCardSettings(_tenantContext.TenantId, request.Enabled, request.MinCents, request.MaxCents);
            return await GetBranding();
        }

        /// <summary>
        /// Where and when staff may run money-moving operations (Script0239). Validated hard on
        /// the way in: a typo in a CIDR is exactly what would lock a track out of its own register
        /// mid-event, so a bad entry is rejected here rather than quietly ignored at check time.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("StaffAccessPolicy")]
        public async Task<IActionResult> UpdateStaffAccessPolicy([FromBody] UpdateStaffAccessPolicyRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");

            var cidrs = (request.AllowedCidrs ?? new List<string>())
                .Select(c => (c ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var c in cidrs)
            {
                var ok = c.Contains('/')
                    ? System.Net.IPNetwork.TryParse(c, out _)
                    : System.Net.IPAddress.TryParse(c, out _);
                if (!ok)
                    return new ApiResponses().BadRequestResult(
                        $"\"{c}\" isn't a valid address or network. Use a single address like "
                        + "203.0.113.45, or a range like 203.0.113.0/24.");
            }

            TimeSpan? start = null, end = null;
            var hasStart = !string.IsNullOrWhiteSpace(request.HoursStart);
            var hasEnd = !string.IsNullOrWhiteSpace(request.HoursEnd);
            if (hasStart != hasEnd)
                return new ApiResponses().BadRequestResult(
                    "Set both an opening and a closing time, or leave both blank for no time limit.");
            if (hasStart)
            {
                if (!TimeSpan.TryParse(request.HoursStart, out var s) || !TimeSpan.TryParse(request.HoursEnd, out var e))
                    return new ApiResponses().BadRequestResult("Times must look like 06:00 and 22:00.");
                start = s;
                end = e;
            }

            // Refuse to switch enforcement on with nothing to enforce: it would read as protection
            // while changing nothing at all.
            if (request.Mode == 1 && cidrs.Length == 0 && start is null)
                return new ApiResponses().BadRequestResult(
                    "Add at least one allowed network or an hours window before turning enforcement on.");

            await _tenants.UpdateStaffAccessPolicy(_tenantContext.TenantId, request.Mode, cidrs, start, end);
            await _tenants.UpdateStaffAlertSettings(_tenantContext.TenantId, request.AlertsEnabled, request.AlertRefundCents);
            InvalidateTenantCache();
            return await GetBranding();
        }

        /// <summary>The address this request came from, so an admin can allowlist the track
        /// without having to look it up elsewhere and without guessing wrong.</summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpGet("MyIpAddress")]
        public IActionResult GetMyIpAddress()
        {
            var ip = HttpContext.Connection.RemoteIpAddress;
            if (ip is not null && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return new ApiResponses().OkResult(new { ipAddress = ip?.ToString() });
        }

        /// <summary>The bike shop's customer-notification policy: whether a repair marked ready
        /// emails and/or texts the customer, and how many days after pickup to send a service
        /// reminder (0 = off). Saved together because they're edited on one screen.</summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ShopNotifications")]
        public async Task<IActionResult> UpdateShopNotifications([FromBody] UpdateShopNotificationsRequest request)
        {
            if (request.ServiceReminderDays < 0 || request.ServiceReminderDays > 730)
                return new ApiResponses().BadRequestResult("Pick between 0 and 730 days (0 turns reminders off).");
            await _tenants.UpdateShopNotificationSettings(
                _tenantContext.TenantId, request.ReadyNotifyEmail, request.ReadyNotifySms,
                request.ServiceReminderDays);
            return await GetBranding();
        }

        /// <summary>Shop supply fee on repair bills: basis points of LABOR, an optional cap, and
        /// the label the customer reads. 0 bps turns it off.</summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ShopSupplyFee")]
        public async Task<IActionResult> UpdateShopSupplyFee([FromBody] UpdateShopSupplyFeeRequest request)
        {
            if (request.Bps < 0 || request.Bps > 5000)
                return new ApiResponses().BadRequestResult("The fee must be between 0% and 50%.");
            if (request.CapCents is < 0)
                return new ApiResponses().BadRequestResult("The cap can't be negative.");
            await _tenants.UpdateShopSupplyFee(
                _tenantContext.TenantId, request.Bps, request.CapCents, request.Label);
            return await GetBranding();
        }

        /// <summary>Default shop labor rate in cents per hour. Null clears it (labor lines then take
        /// a typed price). When set, a labor line entered by hours bills hours * this rate.</summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ShopLaborRate")]
        public async Task<IActionResult> UpdateShopLaborRate([FromBody] UpdateShopLaborRateRequest request)
        {
            if (request.RateCents is < 0)
                return new ApiResponses().BadRequestResult("The labor rate can't be negative.");
            if (request.RateCents is > 100_000)
                return new ApiResponses().BadRequestResult("That labor rate looks too high — enter dollars per hour.");
            await _tenants.UpdateShopLaborRate(_tenantContext.TenantId, request.RateCents);
            return await GetBranding();
        }

        /// <summary>
        /// How much of the tenant service charge the RENTER pays on a rental, in basis points.
        /// 10000 = the renter pays all of it, 0 = the track absorbs it. The RATE is not settable
        /// here: it is tenant.service_charge_bps, the same percentage events use.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("RentalSettings")]
        public async Task<IActionResult> UpdateRentalSettings([FromBody] UpdateRentalSettingsRequest request)
        {
            if (request.RiderPaidBps < 0 || request.RiderPaidBps > 10000)
                return new ApiResponses().BadRequestResult("The renter's share must be between 0% and 100%.");
            if (request.TaxBps is < 0 or > 10000)
                return new ApiResponses().BadRequestResult("The rental tax rate must be between 0% and 100%.");
            if (request.RentalInsuranceBps is < 0 or > 10000)
                return new ApiResponses().BadRequestResult("The damage-protection rate must be between 0% and 100%.");
            await _tenants.UpdateRentalSettings(
                _tenantContext.TenantId, request.RiderPaidBps, request.TaxBps, request.ServiceChargeTaxable,
                request.RentalInsuranceEnabled, request.RentalInsuranceLabel, request.RentalInsuranceBps);
            InvalidateTenantCache();
            return await GetBranding();
        }

        /// <summary>
        /// Who funds the platform service charge on a bike shop sale. This never changes WHETHER
        /// the charge is owed, only whether it is added to the customer's total or absorbed out of
        /// the shop's margin. Default 0 (absorbed), so turning the charge on never silently put a
        /// fee line in front of a walk-in customer.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ShopServiceCharge")]
        public async Task<IActionResult> UpdateShopServiceCharge(
            [FromBody] webapi.Controllers.API.Data.BikeShop.UpdateShopServiceChargeRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (request.BuyerPaidBps is < 0 or > 10000)
                return new ApiResponses().BadRequestResult("The customer's share must be between 0% and 100%.");
            await _tenants.UpdateShopServiceChargeSettings(
                _tenantContext.TenantId, request.BuyerPaidBps, request.TaxServiceCharge);
            InvalidateTenantCache();
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ExtrasEnabled")]
        public async Task<IActionResult> UpdateExtrasEnabled([FromBody] webapi.Controllers.API.Data.Extras.UpdateExtrasEnabledRequest request)
        {
            await _tenants.UpdateExtrasEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("SeasonPassesEnabled")]
        public async Task<IActionResult> UpdateSeasonPassesEnabled([FromBody] UpdateSeasonPassesEnabledRequest request)
        {
            await _tenants.UpdateSeasonPassesEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("BikeShopEnabled")]
        public async Task<IActionResult> UpdateBikeShopEnabled([FromBody] UpdateBikeShopEnabledRequest request)
        {
            await _tenants.UpdateBikeShopEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("WristbandsEnabled")]
        public async Task<IActionResult> UpdateWristbandsEnabled([FromBody] UpdateWristbandsEnabledRequest request)
        {
            await _tenants.UpdateWristbandsEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("WristbandRequiredAtCheckin")]
        public async Task<IActionResult> UpdateWristbandRequiredAtCheckin([FromBody] UpdateWristbandRequiredAtCheckinRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            await _tenants.UpdateWristbandRequiredAtCheckin(_tenantContext.TenantId, request.Required);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("TracksideExportEnabled")]
        public async Task<IActionResult> UpdateTracksideExportEnabled([FromBody] UpdateTracksideExportEnabledRequest request)
        {
            await _tenants.UpdateTracksideExportEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        /// <summary>
        /// The standing season-pass-holder discount.
        /// of per-pass benefits, so switching this off never touches an employee pass's perks.
        /// </summary>
        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("SeasonPassDiscount")]
        public async Task<IActionResult> UpdateSeasonPassDiscount([FromBody] UpdateSeasonPassDiscountRequest request)
        {
            var kind = string.Equals(request.Kind?.Trim(), "amount", StringComparison.OrdinalIgnoreCase)
                ? "amount" : "percent";
            // Clamped rather than rejected: the DB constraint would 500 on an over-100% percent,
            // and the honest reading of "120% off" is "free", not "fail the request".
            var value = kind == "percent"
                ? Math.Clamp(request.Value, 0, 10_000)
                : Math.Max(0, request.Value);

            // Turning it ON with nothing to give is a switch that silently does nothing, which is
            // the failure a tenant would never think to look for. Same for on-with-no-surfaces.
            if (request.Enabled && value <= 0)
            {
                return new ApiResponses().BadRequestResult(
                    "Set how much the discount is worth before turning it on.");
            }
            if (request.Enabled
                && !request.AppliesConcession && !request.AppliesRetail && !request.AppliesRental)
            {
                return new ApiResponses().BadRequestResult(
                    "Pick at least one place the discount applies, or turn it off.");
            }

            await _tenants.UpdateSeasonPassDiscount(_tenantContext.TenantId, request.Enabled, kind, value,
                request.AppliesConcession, request.AppliesRetail, request.AppliesRental);
            InvalidateTenantCache();
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("ConcessionsEnabled")]
        public async Task<IActionResult> UpdateConcessionsEnabled([FromBody] UpdateConcessionsEnabledRequest request)
        {
            await _tenants.UpdateConcessionsEnabled(_tenantContext.TenantId, request.Enabled);
            // Starter content is opt-in: the tenant chooses to apply it via the "Load starter" action on
            // the Concessions admin page (POST Concession/SeedStarter), not automatically on enable.
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("BlogEnabled")]
        public async Task<IActionResult> UpdateBlogEnabled([FromBody] UpdateBlogEnabledRequest request)
        {
            await _tenants.UpdateBlogEnabled(_tenantContext.TenantId, request.Enabled);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("CancellationPolicy")]
        public async Task<IActionResult> UpdateCancellationPolicy([FromBody] UpdateCancellationPolicyRequest request)
        {
            await _tenants.UpdateCancellationPolicy(_tenantContext.TenantId, request.AllowSelfCancel,
                request.WaitlistConfirmWindowMinutes);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("GateLabels")]
        public async Task<IActionResult> UpdateGateLabels([FromBody] UpdateGateLabelsRequest request)
        {
            // Whitespace-only clears the override; NULL in the column = platform default.
            static string? Normalize(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            await _tenants.UpdateGateLabels(_tenantContext.TenantId,
                Normalize(request.RiderGateLabel), Normalize(request.SpectatorGateLabel));
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Location")]
        public async Task<IActionResult> UpdateLocation([FromBody] UpdateTenantLocationRequest request)
        {
            if (request.Latitude is < -90 or > 90)
            {
                return new ApiResponses().BadRequestResult("Latitude must be between -90 and 90.");
            }
            if (request.Longitude is < -180 or > 180)
            {
                return new ApiResponses().BadRequestResult("Longitude must be between -180 and 180.");
            }
            var hasOneCoord = request.Latitude.HasValue != request.Longitude.HasValue;
            if (hasOneCoord)
            {
                return new ApiResponses().BadRequestResult("Latitude and longitude must both be provided or both empty.");
            }

            await _tenants.UpdateLocation(
                _tenantContext.TenantId,
                Trim(request.ShippingName),
                Trim(request.AddressLine),
                Trim(request.City),
                Trim(request.Region),
                Trim(request.PostalCode),
                Trim(request.Country),
                request.Latitude,
                request.Longitude);
            return await GetBranding();
        }

        private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Home/Content")]
        public async Task<IActionResult> UpdateHomeContent([FromBody] UpdateTenantHomeContentRequest request)
        {
            // Empty whitelist arrays should be persisted as NULL so "show all" is the
            // unambiguous default state rather than "show none".
            var typeIds = request.HomeNextUpEventTypeIds is { Length: > 0 }
                ? request.HomeNextUpEventTypeIds : null;
            await _tenants.UpdateHomeContent(_tenantContext.TenantId,
                aboutHtml: Trim(request.AboutHtml),
                hoursJson: request.HoursJson,
                homeNextUpTitle: Trim(request.HomeNextUpTitle),
                homeNextUpEventTypeIds: typeIds,
                homeBenefitsHtml: Trim(request.HomeBenefitsHtml),
                homeSectionsJson: request.HomeSectionsJson);
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Home/DailyStatus")]
        public async Task<IActionResult> UpdateDailyStatus([FromBody] UpdateTenantDailyStatusRequest request)
        {
            await _tenants.UpdateDailyStatus(_tenantContext.TenantId, request.Open, Trim(request.Message));
            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Home/Footer")]
        public async Task<IActionResult> UpdateFooter([FromBody] UpdateTenantFooterRequest request)
        {
            // The From address must stay under the domain SendGrid signs for, at this tenant's own
            // subdomain (noreply@highland.ridepass.io). Anything else fails DMARC or impersonates
            // a platform mailbox, so it is refused here rather than silently corrected.
            var sendingDomain = Services.Email.EmailSendingPolicy.SendingDomain(_configuration);
            var fromAddress = Services.Email.EmailSendingPolicy.Normalize(request.EmailFromAddress);
            if (fromAddress is not null
                && !Services.Email.EmailSendingPolicy.IsValidTenantFromAddress(fromAddress, _tenantContext.Tenant.Subdomain, sendingDomain))
            {
                var allowed = Services.Email.EmailSendingPolicy.TenantDomain(_tenantContext.Tenant.Subdomain, sendingDomain);
                return new ApiResponses().BadRequestResult(
                    $"The sending address must be an address at @{allowed} (for example noreply@{allowed}). "
                    + $"Leave it blank to send as {_configuration["Email:FromAddress"]} with your track's name.");
            }

            await _tenants.UpdateFooter(_tenantContext.TenantId,
                contactEmail: Trim(request.ContactEmail),
                emailFromAddress: fromAddress,
                phone: Trim(request.Phone),
                facebook: Trim(request.SocialFacebookUrl),
                instagram: Trim(request.SocialInstagramUrl),
                tiktok: Trim(request.SocialTiktokUrl),
                youtube: Trim(request.SocialYoutubeUrl),
                refundPolicyHtml: Trim(request.RefundPolicyHtml),
                marketingEmailFooterHtml: Trim(request.MarketingEmailFooterHtml));
            return await GetBranding();
        }

        // Global embed allow-list, normalized + cached (shared 60s cache with the /embed
        // CSP endpoint; busted by the super-admin Misc settings save). Exposed on branding
        // so the client-side embed guard can allow our first-party properties.
        private async Task<string[]> ReadGlobalEmbedOrigins()
        {
            var origins = await _cache.GetOrCreateAsync(EmbedController.GlobalOriginsCacheKey, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                var raw = await _platformSettings.Get(PlatformSettingKeys.EmbedGlobalAllowedOrigins);
                return Services.Embed.EmbedPolicy.NormalizeList(Services.Embed.EmbedPolicy.ParseOrigins(raw));
            });
            return (origins ?? new List<string>()).ToArray();
        }

        [HttpGet("Branding")]
        public async Task<IActionResult> GetBranding()
        {
            if (!_tenantContext.IsResolved)
            {
                return new ApiResponses().BadRequestResult("No tenant resolved for this request.");
            }

            // The tenant setting/feature mutations all `return await GetBranding()`. When we
            // arrive here on a non-GET request, this tenant's row just changed, so evict the
            // cached tenant; the next request (e.g. public /Blog gating) reads the new value.
            if (!HttpMethods.IsGet(Request.Method))
            {
                InvalidateTenantCache();
            }

            var row = await _branding.GetByTenantId(_tenantContext.TenantId);
            if (row is null)
            {
                return new ApiResponses().NotFoundResult("Branding not found.");
            }

            // Re-read the tenant so settings written within this same request (timezone,
            // reservation toggle, location) are reflected back to the caller.
            var tenant = await _tenants.GetById(_tenantContext.TenantId) ?? _tenantContext.Tenant;

            var globalEmbedOrigins = await ReadGlobalEmbedOrigins();

            var navPages = await _pages.ListNavPages(_tenantContext.TenantId);

            var response = new GetBrandingResponse
            {
                TenantId = row.TenantId,
                Subdomain = tenant.Subdomain,
                DisplayName = tenant.DisplayName,
                TenantType = tenant.TenantType,
                Timezone = tenant.Timezone,
                PrimaryColor = row.PrimaryColor,
                SecondaryColor = row.SecondaryColor,
                AccentColor = row.AccentColor,
                Tagline = row.Tagline,
                ThemeMode = row.ThemeMode,
                LogoUrl = row.LogoUrl,
                LogoWhiteUrl = row.LogoWhiteUrl,
                FaviconUrl = row.FaviconUrl,
                HeroImageUrl = row.HeroImageUrl,
                SecondaryHeroUrl = row.SecondaryHeroUrl,
                HomeBenefitsImageUrl = row.HomeBenefitsImageUrl,
                NavBarColor = row.NavBarColor,
                NavBarTextColor = row.NavBarTextColor,
                StripePublishableKey = _configuration["Stripe:PublishableKey"],
                RequireReservationForPasses = tenant.RequireReservationForPasses,
                RequireEmergencyContact = tenant.RequireEmergencyContact,
                AllowEventSubscriptions = tenant.AllowEventSubscriptions,
                RequireIdAtCheckin = tenant.RequireIdAtCheckin,
                RequireIdForWristband = tenant.RequireIdForWristband,
                BirthdateVerifyMode = tenant.BirthdateVerifyMode,
                BirthdateVerifyValidDays = tenant.BirthdateVerifyValidDays,
                RiderPhotoMode = tenant.RiderPhotoMode,
                RefundsAdminOnly = tenant.RefundsAdminOnly,
                LessonRebookOnly = tenant.LessonRebookOnly,
                LessonChangeCutoffHours = tenant.LessonChangeCutoffHours,
                KioskHeightWeightMode = Services.Riders.RiderMeasurementRules.NormalizeMode(tenant.KioskHeightWeightMode),
                ShopBuyerPaidServiceChargeBps = tenant.ShopBuyerPaidServiceChargeBps,
                ShopTaxServiceChargeTaxable = tenant.ShopTaxServiceChargeTaxable,
                StripeConnectAccountId = tenant.StripeConnectAccountId,
                StripeConnectStatus = tenant.StripeConnectStatus,
                StripeChargeMode = tenant.StripeChargeMode,
                ServiceChargeBps = tenant.ServiceChargeBps,
                RentalRiderPaidServiceChargeBps = tenant.RentalRiderPaidServiceChargeBps,
                RentalTaxBps = tenant.RentalTaxBps,
                RentalTaxServiceChargeTaxable = tenant.RentalTaxServiceChargeTaxable,
                RentalInsuranceEnabled = tenant.RentalInsuranceEnabled,
                RentalInsuranceLabel = tenant.RentalInsuranceLabel,
                RentalInsuranceBps = tenant.RentalInsuranceBps,
                ShippingName = tenant.ShippingName,
                AboutHtml = tenant.AboutHtml,
                HoursJson = tenant.HoursJson,
                HomeNextUpTitle = tenant.HomeNextUpTitle,
                HomeNextUpEventTypeIds = tenant.HomeNextUpEventTypeIds,
                HomeBenefitsHtml = tenant.HomeBenefitsHtml,
                HomeSectionsJson = tenant.HomeSectionsJson,
                DailyStatusOpen = tenant.DailyStatusOpen,
                DailyStatusMessage = tenant.DailyStatusMessage,
                DailyStatusUpdatedAt = tenant.DailyStatusUpdatedAt,
                ContactEmail = tenant.ContactEmail,
                EmailFromAddress = tenant.EmailFromAddress,
                EmailSendingDomain = Services.Email.EmailSendingPolicy.TenantDomain(tenant.Subdomain,
                    Services.Email.EmailSendingPolicy.SendingDomain(_configuration)),
                PlatformFromAddress = _configuration["Email:FromAddress"],
                SocialFacebookUrl = tenant.SocialFacebookUrl,
                SocialInstagramUrl = tenant.SocialInstagramUrl,
                SocialTiktokUrl = tenant.SocialTiktokUrl,
                SocialYoutubeUrl = tenant.SocialYoutubeUrl,
                RefundPolicyHtml = tenant.RefundPolicyHtml,
                MarketingEmailFooterHtml = tenant.MarketingEmailFooterHtml,
                AddressLine = tenant.AddressLine,
                City = tenant.City,
                Region = tenant.Region,
                PostalCode = tenant.PostalCode,
                Country = tenant.Country,
                Latitude = tenant.Latitude,
                Longitude = tenant.Longitude,
                GiftCardsEnabled = tenant.GiftCardsEnabled,
                GiftCardMinCents = tenant.GiftCardMinCents,
                GiftCardMaxCents = tenant.GiftCardMaxCents,
                Phone = tenant.Phone,
                ExtrasEnabled = tenant.ExtrasEnabled,
                ShopServiceReminderDays = tenant.ShopServiceReminderDays,
                ShopReadyNotifyEmail = tenant.ShopReadyNotifyEmail,
                ShopReadyNotifySms = tenant.ShopReadyNotifySms,
                ShopSupplyFeeBps = tenant.ShopSupplyFeeBps,
                ShopSupplyFeeCapCents = tenant.ShopSupplyFeeCapCents,
                ShopSupplyFeeLabel = tenant.ShopSupplyFeeLabel,
                ShopLaborRateCents = tenant.ShopLaborRateCents,
                SeasonPassesEnabled = tenant.SeasonPassesEnabled,
                SeasonPassAdmissionTypeId = tenant.SeasonPassAdmissionTypeId,
                StaffAccessPolicyMode = tenant.StaffAccessPolicyMode,
                StaffAllowedCidrs = tenant.StaffAllowedCidrs ?? Array.Empty<string>(),
                StaffHoursStart = tenant.StaffHoursStart?.ToString(@"hh\:mm"),
                StaffHoursEnd = tenant.StaffHoursEnd?.ToString(@"hh\:mm"),
                StaffAlertsEnabled = tenant.StaffAlertsEnabled,
                StaffAlertRefundCents = tenant.StaffAlertRefundCents,
                AllowDiscountStacking = tenant.AllowDiscountStacking,
                ConcessionsEnabled = tenant.ConcessionsEnabled,
                SeasonPassDiscountEnabled = tenant.SeasonPassDiscountEnabled,
                SeasonPassDiscountKind = tenant.SeasonPassDiscountKind,
                SeasonPassDiscountValue = tenant.SeasonPassDiscountValue,
                SeasonPassDiscountAppliesConcession = tenant.SeasonPassDiscountAppliesConcession,
                SeasonPassDiscountAppliesRetail = tenant.SeasonPassDiscountAppliesRetail,
                SeasonPassDiscountAppliesRental = tenant.SeasonPassDiscountAppliesRental,
                BikeShopEnabled = tenant.BikeShopEnabled,
                WristbandsEnabled = tenant.WristbandsEnabled,
                WristbandRequiredAtCheckin = tenant.WristbandRequiredAtCheckin,
                TracksideExportEnabled = tenant.TracksideExportEnabled,
                SellsSpectatorPasses = await _tenants.HasSpectatorTiers(tenant.Id),
                BlogEnabled = tenant.BlogEnabled,
                DynamicPricingEnabled = tenant.DynamicPricingEnabled,
                BundledCouponsEnabled = tenant.BundledCouponsEnabled,
                LoampassMxEnabled = !string.IsNullOrWhiteSpace(tenant.LoampassMxDestinationId),
                EmbedEnabled = tenant.EmbedEnabled,
                EmbedAllowedOrigins = Services.Embed.EmbedPolicy.NormalizeList(tenant.EmbedAllowedOrigins).ToArray(),
                GlobalEmbedAllowedOrigins = globalEmbedOrigins,
                ClientType = tenant.ClientType,
                CustomDomain = tenant.CustomDomain,
                CustomDomainVerified = tenant.CustomDomainVerified,
                ExternalHomeUrl = tenant.ExternalHomeUrl,
                ExternalEventsUrl = tenant.ExternalEventsUrl,
                EmbedEventTarget = tenant.EmbedEventTarget,
                AllowSelfCancel = tenant.AllowSelfCancel,
                RiderGateLabel = tenant.RiderGateLabel,
                SpectatorGateLabel = tenant.SpectatorGateLabel,
                WaitlistEnabled = tenant.WaitlistEnabled,
                WaitlistPrepayEnabled = tenant.WaitlistPrepayEnabled,
                WaitlistConfirmWindowMinutes = tenant.WaitlistConfirmWindowMinutes,
                MembershipEnabled = tenant.MembershipEnabled,
                MembershipName = tenant.MembershipName,
                MembershipPriceCents = tenant.MembershipPriceCents,
                MembershipDurationKind = tenant.MembershipDurationKind,
                MembershipRequiredForRiders = tenant.MembershipRequiredForRiders,
                MembershipRequiredForSpectators = tenant.MembershipRequiredForSpectators,
                NavPages = navPages.Select(p => new NavPageItem
                {
                    Slug = p.Slug,
                    Label = string.IsNullOrWhiteSpace(p.NavLabel) ? p.Title : p.NavLabel!,
                }).ToList(),
                PaymentProcessor = PaymentProcessors.Normalize(tenant.PaymentProcessor),
                // Sent for every tenant while Finix is configured, so an fpi_ intent created before a
                // switch back to Stripe can still be confirmed.
                FinixApplicationId = _finixOptions.IsConfigured ? _finixOptions.ApplicationId : null,
                FinixEnvironment = _finixOptions.IsConfigured ? _finixOptions.Environment : null,
                CardPaymentsReady = tenant.IsFinix
                    ? _finixOptions.IsConfigured && tenant.FinixCardPaymentsReady && tenant.FinixEnvironment == _finixOptions.Environment
                    : !string.IsNullOrEmpty(_configuration["Stripe:PublishableKey"]) && !tenant.IsStripeDirectWithoutAccount,
            };

            return new ApiResponses().OkResult(response);
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Branding")]
        public async Task<IActionResult> UpdateBranding([FromBody] UpdateBrandingRequest request)
        {
            await _branding.UpdateMetadata(
                _tenantContext.TenantId,
                request.PrimaryColor,
                request.SecondaryColor,
                request.AccentColor,
                request.Tagline,
                request.ThemeMode,
                request.NavBarColor,
                request.NavBarTextColor);

            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("Branding/Image/{kind}")]
        [RequestSizeLimit(MaxUploadBytes)]
        public async Task<IActionResult> UploadBrandingImage(string kind, IFormFile file, CancellationToken ct)
        {
            if (!AllowedImageKinds.Contains(kind))
            {
                return new ApiResponses().BadRequestResult($"Invalid image kind: {kind}.");
            }

            if (file is null || file.Length == 0)
            {
                return new ApiResponses().BadRequestResult("File is required.");
            }

            if (file.Length > MaxUploadBytes)
            {
                return new ApiResponses().BadRequestResult("File exceeds 5 MB limit.");
            }

            if (!AllowedContentTypes.TryGetValue(file.ContentType, out var ext))
            {
                return new ApiResponses().BadRequestResult($"Unsupported content type: {file.ContentType}.");
            }

            var existing = await _branding.GetByTenantId(_tenantContext.TenantId);
            var oldUrl = existing is null ? null : kind switch
            {
                "logo"          => existing.LogoUrl,
                "logoWhite"     => existing.LogoWhiteUrl,
                "favicon"       => existing.FaviconUrl,
                "hero"          => existing.HeroImageUrl,
                "secondaryHero" => existing.SecondaryHeroUrl,
                "benefits"      => existing.HomeBenefitsImageUrl,
                _               => null
            };

            await using var stream = file.OpenReadStream();
            var newUrl = await _imageStorage.SaveAsync(stream, _tenantContext.TenantId, kind, ext, ct);
            await _branding.UpdateImageUrl(_tenantContext.TenantId, kind, newUrl);

            if (!string.IsNullOrEmpty(oldUrl))
            {
                await _imageStorage.DeleteAsync(oldUrl, ct);
            }

            return await GetBranding();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpDelete("Branding/Image/{kind}")]
        public async Task<IActionResult> DeleteBrandingImage(string kind, CancellationToken ct)
        {
            if (!AllowedImageKinds.Contains(kind))
            {
                return new ApiResponses().BadRequestResult($"Invalid image kind: {kind}.");
            }

            var existing = await _branding.GetByTenantId(_tenantContext.TenantId);
            var oldUrl = existing is null ? null : kind switch
            {
                "logo"          => existing.LogoUrl,
                "logoWhite"     => existing.LogoWhiteUrl,
                "favicon"       => existing.FaviconUrl,
                "hero"          => existing.HeroImageUrl,
                "secondaryHero" => existing.SecondaryHeroUrl,
                "benefits"      => existing.HomeBenefitsImageUrl,
                _               => null
            };

            await _branding.UpdateImageUrl(_tenantContext.TenantId, kind, null);
            if (!string.IsNullOrEmpty(oldUrl))
            {
                await _imageStorage.DeleteAsync(oldUrl, ct);
            }

            return await GetBranding();
        }

        // ── Gallery (multiple per tenant) ────────────────────────────────────────

        [HttpGet("Home/Gallery")]
        public async Task<IActionResult> ListGallery()
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var rows = await _homePage.ListGallery(_tenantContext.TenantId);
            return new ApiResponses().OkResult(rows);
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("Home/Gallery")]
        [RequestSizeLimit(MaxUploadBytes)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> AddGalleryImage(IFormFile file, [FromForm] string? caption, [FromForm] int sortOrder, CancellationToken ct)
        {
            if (file is null || file.Length == 0)
                return new ApiResponses().BadRequestResult("File is required.");
            if (file.Length > MaxUploadBytes)
                return new ApiResponses().BadRequestResult("File exceeds 5 MB limit.");
            if (!AllowedContentTypes.TryGetValue(file.ContentType, out var ext))
                return new ApiResponses().BadRequestResult($"Unsupported content type: {file.ContentType}.");

            await using var stream = file.OpenReadStream();
            var url = await _imageStorage.SaveAsync(stream, _tenantContext.TenantId, "gallery", ext, ct);
            var id = await _homePage.AddGalleryImage(_tenantContext.TenantId, url, Trim(caption), sortOrder);
            return new ApiResponses().OkResult(new { id, imageUrl = url });
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Home/Gallery/{id:guid}")]
        public async Task<IActionResult> UpdateGalleryImage(Guid id, [FromBody] UpdateGalleryImageRequest request)
        {
            await _homePage.UpdateGalleryImage(id, _tenantContext.TenantId, Trim(request.Caption), request.SortOrder);
            return new ApiResponses().OkResult();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpDelete("Home/Gallery/{id:guid}")]
        public async Task<IActionResult> DeleteGalleryImage(Guid id, CancellationToken ct)
        {
            // Look up the row first so we can clean up the underlying image file.
            var existing = (await _homePage.ListGallery(_tenantContext.TenantId)).FirstOrDefault(g => g.Id == id);
            await _homePage.DeleteGalleryImage(id, _tenantContext.TenantId);
            if (existing is not null) await _imageStorage.DeleteAsync(existing.ImageUrl, ct);
            return new ApiResponses().OkResult();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("Home/Gallery/Reorder")]
        public async Task<IActionResult> ReorderGallery([FromBody] ReorderGalleryRequest req)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (req.Items.Count == 0) return new ApiResponses().OkResult();
            var ids = req.Items.Select(i => i.Id).ToList();
            var orders = req.Items.Select(i => i.SortOrder).ToList();
            await _homePage.UpdateGallerySortOrders(_tenantContext.TenantId, ids, orders);
            return new ApiResponses().OkResult();
        }

        // ── Track graphics ───────────────────────────────────────────────────────

        [HttpGet("Home/TrackGraphics")]
        public async Task<IActionResult> ListTrackGraphics()
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var rows = await _homePage.ListTrackGraphics(_tenantContext.TenantId);
            return new ApiResponses().OkResult(rows);
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("Home/TrackGraphics")]
        [RequestSizeLimit(MaxUploadBytes)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> AddTrackGraphic(IFormFile file, [FromForm] string? title,
            [FromForm] string? description, [FromForm] int sortOrder, CancellationToken ct)
        {
            if (file is null || file.Length == 0)
                return new ApiResponses().BadRequestResult("File is required.");
            if (file.Length > MaxUploadBytes)
                return new ApiResponses().BadRequestResult("File exceeds 5 MB limit.");
            if (!AllowedContentTypes.TryGetValue(file.ContentType, out var ext))
                return new ApiResponses().BadRequestResult($"Unsupported content type: {file.ContentType}.");

            await using var stream = file.OpenReadStream();
            var url = await _imageStorage.SaveAsync(stream, _tenantContext.TenantId, "track", ext, ct);
            var id = await _homePage.AddTrackGraphic(_tenantContext.TenantId, url, Trim(title), Trim(description), sortOrder);
            return new ApiResponses().OkResult(new { id, imageUrl = url });
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPut("Home/TrackGraphics/{id:guid}")]
        public async Task<IActionResult> UpdateTrackGraphic(Guid id, [FromBody] UpdateTrackGraphicRequest request)
        {
            await _homePage.UpdateTrackGraphic(id, _tenantContext.TenantId,
                Trim(request.Title), Trim(request.Description), request.SortOrder);
            return new ApiResponses().OkResult();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpDelete("Home/TrackGraphics/{id:guid}")]
        public async Task<IActionResult> DeleteTrackGraphic(Guid id, CancellationToken ct)
        {
            var existing = (await _homePage.ListTrackGraphics(_tenantContext.TenantId)).FirstOrDefault(g => g.Id == id);
            await _homePage.DeleteTrackGraphic(id, _tenantContext.TenantId);
            if (existing is not null) await _imageStorage.DeleteAsync(existing.ImageUrl, ct);
            return new ApiResponses().OkResult();
        }

        [Authorize(Policy = TenantPermissions.Policy.SettingsManage)]
        [HttpPost("Home/TrackGraphics/Reorder")]
        public async Task<IActionResult> ReorderTrackGraphics([FromBody] ReorderTrackGraphicsRequest req)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (req.Items.Count == 0) return new ApiResponses().OkResult();
            var ids = req.Items.Select(i => i.Id).ToList();
            var orders = req.Items.Select(i => i.SortOrder).ToList();
            await _homePage.UpdateTrackGraphicSortOrders(_tenantContext.TenantId, ids, orders);
            return new ApiResponses().OkResult();
        }
    }
}
