using Microsoft.Extensions.Caching.Memory;
using Services.Notifications;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace webapi.Payments.Finix
{
    /// <summary>
    /// Links a tenant to its Finix merchant: the hosted onboarding form, polling the merchant state, a
    /// super admin linking an existing merchant by id, and the webhook syncs. Onboarding never changes
    /// tenant.payment_processor: a Stripe tenant can onboard to Finix first and be switched afterwards.
    ///
    /// Tenant audit: the tenant-facing methods take the tenant id from the caller (ITenantContext in the
    /// controller). The two Sync methods are platform-level webhook paths: they find the tenant by a Finix
    /// id (merchant, identity, onboarding form) that belongs to exactly one tenant, and every write after
    /// that is keyed by that tenant's own id.
    /// </summary>
    public sealed class FinixOnboardingService
    {
        public const string NotSetUpMessage = "Finix onboarding is not set up on this server yet. Contact RidePass support.";
        public const string AlreadyCompleteMessage = "Finix payment setup is already complete for this track.";
        public const string FormRefusedMessage = "Finix refused to create the onboarding form. RidePass support needs to enable onboarding forms for this application.";
        public const string NoSuchMerchantMessage = "Finix has no merchant with that id in this environment.";
        public const string MerchantTakenMessage = "That Finix merchant is already linked to another track.";
        public const string TrackNotFoundMessage = "This track was not found.";
        public const string NoLinkMessage = "Finix did not return an onboarding link. Try again in a minute.";

        private const int LinkExpirationMinutes = 60;

        private readonly IFinixClient _client;
        private readonly IFinixTenantStore _tenants;
        private readonly FinixOptions _options;
        private readonly IConfiguration _configuration;
        private readonly IMemoryCache _cache;
        private readonly INotificationService _notifications;
        private readonly ILogger<FinixOnboardingService> _log;

        public FinixOnboardingService(IFinixClient client, IFinixTenantStore tenants, FinixOptions options,
            IConfiguration configuration, IMemoryCache cache, INotificationService notifications, ILogger<FinixOnboardingService> log)
        {
            _client = client;
            _tenants = tenants;
            _options = options;
            _configuration = configuration;
            _cache = cache;
            _notifications = notifications;
            _log = log;
        }

        /// <summary>
        /// Returns a link to the hosted onboarding form, creating the form on first use (or when the stored
        /// form belongs to another Finix environment) and otherwise asking Finix for a fresh link.
        /// </summary>
        public async Task<FinixOnboardingLink> StartOrContinueAsync(Guid tenantId, CancellationToken ct = default)
        {
            if (!_options.IsApiConfigured
                || string.IsNullOrWhiteSpace(_options.OnboardingTermsUrl)
                || string.IsNullOrWhiteSpace(_options.OnboardingFeeDetailsUrl))
            {
                throw new InvalidOperationException(NotSetUpMessage);
            }

            var account = await _tenants.Get(tenantId) ?? throw new InvalidOperationException(TrackNotFoundMessage);
            if (account.ReadyFor(_options.Environment))
            {
                throw new InvalidOperationException(AlreadyCompleteMessage);
            }

            var apex = _configuration["App:RootDomain"] ?? "ridepass.io";
            var baseUrl = $"https://{account.Subdomain}.{apex}/Admin/Settings/Payments";
            var request = new FinixOnboardingFormRequest
            {
                Processor = _options.Processor,
                BusinessName = account.DisplayName,
                MaxTransactionAmountCents = _options.OnboardingMaxTransactionAmountCents,
                ReturnUrl = $"{baseUrl}?finix=complete",
                ExpiredSessionUrl = $"{baseUrl}?finix=expired",
                FeeDetailsUrl = _options.OnboardingFeeDetailsUrl,
                TermsOfServiceUrl = _options.OnboardingTermsUrl,
                ExpirationInMinutes = LinkExpirationMinutes,
            };

            try
            {
                var otherEnvironment = !string.IsNullOrEmpty(account.FinixEnvironment)
                    && account.FinixEnvironment != _options.Environment;
                if (string.IsNullOrEmpty(account.FinixOnboardingFormId) || otherEnvironment)
                {
                    if (otherEnvironment)
                    {
                        // The stored identity, merchant and state belong to the other Finix environment and
                        // mean nothing here. Clear them so the new form's environment stamp cannot make a
                        // merchant from the other environment look ready.
                        _log.LogInformation("Finix onboarding for tenant {TenantId}: clearing {OldEnvironment} merchant link before starting in {Environment}.",
                            tenantId, account.FinixEnvironment, _options.Environment);
                        await _tenants.SetMerchant(tenantId, null, null, null, _options.Environment);
                    }

                    var form = await _client.CreateOnboardingFormAsync(request, ct);
                    await _tenants.SetOnboardingForm(tenantId, form.Id, _options.Environment);
                    EvictTenantCache(account.Subdomain);
                    _log.LogInformation("Finix onboarding form {FormId} created for tenant {TenantId}.", form.Id, tenantId);

                    if (!string.IsNullOrEmpty(form.OnboardingLink?.LinkUrl)) return form.OnboardingLink!;
                    return RequireLink(await _client.CreateOnboardingLinkAsync(form.Id, request, ct));
                }

                return RequireLink(await _client.CreateOnboardingLinkAsync(account.FinixOnboardingFormId!, request, ct));
            }
            catch (FinixApiException ex) when (ex.StatusCode == 403)
            {
                _log.LogError("Finix refused an onboarding form for tenant {TenantId} (HTTP 403, logref {LogRef}).", tenantId, ex.LogRef);
                throw new InvalidOperationException(FormRefusedMessage, ex);
            }
        }

        /// <summary>Re-reads the tenant's onboarding form and merchant from Finix and stores the result.</summary>
        public async Task<FinixTenantAccount> RefreshAsync(Guid tenantId, CancellationToken ct = default)
        {
            var account = await _tenants.Get(tenantId) ?? throw new InvalidOperationException(TrackNotFoundMessage);
            if (!SameEnvironment(account))
            {
                // Everything stored belongs to the other Finix environment; this server cannot look it up.
                return account;
            }

            var identityId = account.FinixIdentityId;
            if (string.IsNullOrEmpty(identityId) && string.IsNullOrEmpty(account.FinixMerchantId)
                && !string.IsNullOrEmpty(account.FinixOnboardingFormId))
            {
                var form = await _client.GetOnboardingFormAsync(account.FinixOnboardingFormId, ct);
                identityId = form.IdentityId;
            }

            await ResolveAndStoreAsync(account, identityId, notify: false, throwOnConflict: true, ct);
            return await _tenants.Get(tenantId) ?? account;
        }

        /// <summary>Super admin: links an existing Finix merchant to the tenant.</summary>
        public async Task<FinixTenantAccount> LinkMerchantAsync(Guid tenantId, string merchantId, CancellationToken ct = default)
        {
            if (!FinixIds.IsFinixMerchant(merchantId))
            {
                throw new InvalidOperationException(NoSuchMerchantMessage);
            }
            var account = await _tenants.Get(tenantId) ?? throw new InvalidOperationException(TrackNotFoundMessage);

            FinixMerchant merchant;
            try
            {
                merchant = await _client.GetMerchantAsync(merchantId, ct);
            }
            catch (FinixApiException ex) when (ex.StatusCode == 404)
            {
                throw new InvalidOperationException(NoSuchMerchantMessage, ex);
            }

            // Platform lookup by a merchant id unique to one tenant: refuse when another tenant holds it.
            var owner = await _tenants.GetByMerchantId(merchant.Id);
            if (owner != null && owner.TenantId != tenantId)
            {
                throw new InvalidOperationException(MerchantTakenMessage);
            }

            await _tenants.SetMerchant(tenantId, merchant.Identity, merchant.Id, merchant.OnboardingState, _options.Environment);
            EvictTenantCache(account.Subdomain);
            _log.LogInformation("Finix merchant {MerchantId} linked to tenant {TenantId} with state {State}.",
                merchant.Id, tenantId, merchant.OnboardingState);
            return await _tenants.Get(tenantId) ?? account;
        }

        /// <summary>Webhook: a merchant changed at Finix. Stores its state on the tenant that owns it.</summary>
        public async Task SyncMerchantAsync(string merchantId, CancellationToken ct = default)
        {
            var merchant = await _client.GetMerchantAsync(merchantId, ct);

            // Platform lookups by a Finix id unique to one tenant (see the class comment).
            var account = await _tenants.GetByMerchantId(merchant.Id);
            if (account == null && !string.IsNullOrEmpty(merchant.Identity))
            {
                account = await _tenants.GetByIdentityId(merchant.Identity);
            }
            if (account == null)
            {
                _log.LogInformation("Finix merchant {MerchantId} does not belong to any track; webhook ignored.", merchant.Id);
                return;
            }
            if (!SameEnvironment(account))
            {
                _log.LogWarning("Finix merchant {MerchantId} webhook for tenant {TenantId}, whose link is for {Environment}; ignored.",
                    merchant.Id, account.TenantId, account.FinixEnvironment);
                return;
            }
            if (!string.IsNullOrEmpty(account.FinixMerchantId) && account.FinixMerchantId != merchant.Id)
            {
                // The tenant is already linked to a different merchant (same identity, another processor,
                // for example). Keep the linked one; a super admin can relink on purpose.
                _log.LogInformation("Finix merchant {MerchantId} belongs to the identity of tenant {TenantId}, which is linked to {Linked}; not changed.",
                    merchant.Id, account.TenantId, account.FinixMerchantId);
                return;
            }

            await StoreMerchantAsync(account, merchant, merchant.Identity ?? account.FinixIdentityId, notify: true);
        }

        /// <summary>Webhook: an onboarding form changed. Once it has an identity, resolves the merchant.</summary>
        public async Task SyncFormAsync(string formId, CancellationToken ct = default)
        {
            // Platform lookup by a form id unique to one tenant (see the class comment).
            var account = await _tenants.GetByOnboardingFormId(formId);
            if (account == null)
            {
                _log.LogInformation("Finix onboarding form {FormId} does not belong to any track; webhook ignored.", formId);
                return;
            }
            if (!SameEnvironment(account)) return;

            var form = await _client.GetOnboardingFormAsync(formId, ct);
            if (string.IsNullOrEmpty(form.IdentityId)) return;

            await ResolveAndStoreAsync(account, form.IdentityId, notify: true, throwOnConflict: false, ct);
        }

        // ---- helpers ---------------------------------------------------------------------------------

        private bool SameEnvironment(FinixTenantAccount account) =>
            string.IsNullOrEmpty(account.FinixEnvironment) || account.FinixEnvironment == _options.Environment;

        private static FinixOnboardingLink RequireLink(FinixOnboardingLink? link)
        {
            if (link == null || string.IsNullOrEmpty(link.LinkUrl))
            {
                throw new InvalidOperationException(NoLinkMessage);
            }
            return link;
        }

        // The merchant resolution RefreshAsync and SyncFormAsync share: the stored merchant when there is
        // one, else the identity's merchant on the configured processor, else its first merchant.
        private async Task ResolveAndStoreAsync(FinixTenantAccount account, string? identityId, bool notify, bool throwOnConflict, CancellationToken ct)
        {
            FinixMerchant? merchant = null;
            if (!string.IsNullOrEmpty(account.FinixMerchantId))
            {
                merchant = await _client.GetMerchantAsync(account.FinixMerchantId, ct);
            }
            else if (!string.IsNullOrEmpty(identityId))
            {
                var merchants = await _client.ListMerchantsForIdentityAsync(identityId, ct);
                merchant = merchants.FirstOrDefault(m => string.Equals(m.Processor, _options.Processor, StringComparison.OrdinalIgnoreCase))
                    ?? merchants.FirstOrDefault();
            }

            if (merchant == null)
            {
                // The form was submitted but Finix has not provisioned a merchant yet: keep the identity.
                if (!string.IsNullOrEmpty(identityId) && identityId != account.FinixIdentityId)
                {
                    await _tenants.SetMerchant(account.TenantId, identityId, account.FinixMerchantId, account.FinixOnboardingState, _options.Environment);
                    EvictTenantCache(account.Subdomain);
                }
                return;
            }

            // Platform lookup by a merchant id unique to one tenant: never attach another tenant's merchant.
            var owner = await _tenants.GetByMerchantId(merchant.Id);
            if (owner != null && owner.TenantId != account.TenantId)
            {
                _log.LogError("Finix merchant {MerchantId} resolved for tenant {TenantId} is already linked to tenant {Owner}; not attached.",
                    merchant.Id, account.TenantId, owner.TenantId);
                if (throwOnConflict) throw new InvalidOperationException(MerchantTakenMessage);
                return;
            }

            await StoreMerchantAsync(account, merchant, merchant.Identity ?? identityId ?? account.FinixIdentityId, notify);
        }

        private async Task StoreMerchantAsync(FinixTenantAccount account, FinixMerchant merchant, string? identityId, bool notify)
        {
            var previousState = account.FinixOnboardingState;
            var previousMerchant = account.FinixMerchantId;
            await _tenants.SetMerchant(account.TenantId, identityId, merchant.Id, merchant.OnboardingState, _options.Environment);
            EvictTenantCache(account.Subdomain);

            var changed = previousMerchant != merchant.Id || !string.Equals(previousState, merchant.OnboardingState, StringComparison.Ordinal);
            if (changed)
            {
                _log.LogInformation("Finix merchant {MerchantId} for tenant {TenantId}: state {From} -> {To}.",
                    merchant.Id, account.TenantId, previousState ?? "(none)", merchant.OnboardingState ?? "(none)");
            }
            if (notify && changed)
            {
                await NotifyStateAsync(account.TenantId, merchant.OnboardingState);
            }
        }

        private async Task NotifyStateAsync(Guid tenantId, string? state)
        {
            string? title = null;
            string? body = null;
            switch ((state ?? "").ToUpperInvariant())
            {
                case "APPROVED":
                    title = "Payment account approved";
                    body = "Finix approved your payment account. You can now take card payments.";
                    break;
                case "REJECTED":
                    title = "Payment account not approved";
                    body = "Finix did not approve your payment account. Contact RidePass support.";
                    break;
                case "UPDATE_REQUESTED":
                    title = "Payment account needs more information";
                    body = "Finix needs more information to finish your payment account. Open Settings, Payments to continue.";
                    break;
            }
            if (title == null || body == null) return;

            await _notifications.EmitToTenantAdmins(
                tenantId: tenantId,
                kind: "finix_merchant_" + state!.ToLowerInvariant(),
                title: title,
                body: body,
                linkUrl: "/Admin/Settings/Payments");
        }

        // The key TenantResolutionMiddleware caches the resolved tenant under, so the next request sees
        // the new Finix fields instead of a stale copy.
        private void EvictTenantCache(string? subdomain)
        {
            if (string.IsNullOrEmpty(subdomain)) return;
            _cache.Remove($"tenant:{subdomain.ToLowerInvariant()}");
        }
    }
}
