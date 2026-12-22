using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Interfaces;

namespace webapi.Payments
{
    /// <summary>
    /// The registered IPaymentProvider. It owns no payment logic: it picks the Stripe provider or the
    /// Finix provider and forwards every call with its arguments unchanged.
    ///
    /// Id-keyed calls go by the id's own prefix (fpi_ is Finix, anything else Stripe), so a capture,
    /// cancel or refund of an old payment always reaches the processor that took it, even after the
    /// tenant switched. Creates go by the tenant: an MU merchant id, else the request's tenant, else the
    /// tenant named in the metadata, else Stripe. Stripe account tools always go to Stripe. A tenant on
    /// Stripe takes the Stripe branch with identical arguments, so its behaviour does not change.
    /// </summary>
    public sealed class RoutingPaymentProvider : IPaymentProvider
    {
        private readonly IPaymentProvider _stripe;
        private readonly IPaymentProvider _finix;
        private readonly IAmbientTenantAccessor _ambient;
        private readonly IFinixTenantStore _tenants;

        public RoutingPaymentProvider(IPaymentProvider stripe, IPaymentProvider finix,
            IAmbientTenantAccessor ambient, IFinixTenantStore tenants)
        {
            _stripe = stripe;
            _finix = finix;
            _ambient = ambient;
            _tenants = tenants;
        }

        private IPaymentProvider ById(string? paymentIntentId) => FinixIds.IsFinixIntent(paymentIntentId) ? _finix : _stripe;

        /// <summary>True when a create (or a Stripe Terminal call) belongs to a Finix tenant.</summary>
        public async Task<bool> UseFinixForCreate(string? connectedAccountId, IReadOnlyDictionary<string, string>? metadata)
        {
            if (FinixIds.IsFinixMerchant(connectedAccountId)) return true;
            // The guard that matters: call sites that do not go through ChargeRouter (concessions, card
            // present) pass a null account for a Finix tenant; without this they would charge the
            // Stripe platform account.
            var current = _ambient.Current;
            if (current != null) return current.IsFinix;
            if (metadata != null && metadata.TryGetValue("tenant_id", out var raw) && Guid.TryParse(raw, out var tenantId))
            {
                var account = await _tenants.Get(tenantId);
                return account?.IsFinix == true;
            }
            return false;
        }

        private async Task<IPaymentProvider> ForCreate(string? connectedAccountId, IReadOnlyDictionary<string, string>? metadata) =>
            await UseFinixForCreate(connectedAccountId, metadata) ? _finix : _stripe;

        // ---- Create ---------------------------------------------------------------------------------

        public async Task<PaymentIntentCreated> CreatePaymentIntentAsync(long amountCents, string currency,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            long? applicationFeeCents = null, CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, metadata))
                .CreatePaymentIntentAsync(amountCents, currency, metadata, receiptEmail, connectedAccountId, applicationFeeCents, ct);

        public async Task<PaymentIntentCreated> CreateHoldPaymentIntentAsync(long amountCents, string currency,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, metadata))
                .CreateHoldPaymentIntentAsync(amountCents, currency, metadata, receiptEmail, connectedAccountId, ct);

        // ---- Id-keyed ---------------------------------------------------------------------------------

        public Task<string?> CapturePaymentIntentAsync(string paymentIntentId, long amountToCaptureCents,
            string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).CapturePaymentIntentAsync(paymentIntentId, amountToCaptureCents, connectedAccountId, ct);

        public Task<RefundResult> RefundAsync(string paymentIntentId, long? amountCents = null, string? idempotencyKey = null,
            string? connectedAccountId = null, bool refundApplicationFee = false, CancellationToken ct = default) =>
            ById(paymentIntentId).RefundAsync(paymentIntentId, amountCents, idempotencyKey, connectedAccountId, refundApplicationFee, ct);

        public Task<int?> GetActualStripeFeeCentsAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).GetActualStripeFeeCentsAsync(paymentIntentId, connectedAccountId, ct);

        public Task<string?> GetPaymentIntentStatusAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).GetPaymentIntentStatusAsync(paymentIntentId, connectedAccountId, ct);

        public Task<PaymentIntentSnapshot?> GetPaymentIntentSnapshotAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).GetPaymentIntentSnapshotAsync(paymentIntentId, connectedAccountId, ct);

        public Task<string?> CancelPaymentIntentAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).CancelPaymentIntentAsync(paymentIntentId, connectedAccountId, ct);

        public Task<CardPresentDetails?> GetCardPresentDetailsAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).GetCardPresentDetailsAsync(paymentIntentId, connectedAccountId, ct);

        public Task<bool> IncrementAuthorizationAsync(string paymentIntentId, long newAmountCents, string? connectedAccountId = null, CancellationToken ct = default) =>
            ById(paymentIntentId).IncrementAuthorizationAsync(paymentIntentId, newAmountCents, connectedAccountId, ct);

        // ---- Stripe Terminal: a Finix tenant reaches the Finix provider, which refuses clearly -------

        public async Task<string> CreateTerminalConnectionTokenAsync(string? locationId = null, string? connectedAccountId = null,
            CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, null)).CreateTerminalConnectionTokenAsync(locationId, connectedAccountId, ct);

        public async Task<string> CreateTerminalLocationAsync(string displayName, TerminalLocationAddress address,
            string? connectedAccountId = null, CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, null)).CreateTerminalLocationAsync(displayName, address, connectedAccountId, ct);

        public async Task<PaymentIntentCreated> CreateCardPresentPaymentIntentAsync(long amountCents, string currency, string locationId,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            long? applicationFeeCents = null, CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, metadata))
                .CreateCardPresentPaymentIntentAsync(amountCents, currency, locationId, metadata, receiptEmail, connectedAccountId, applicationFeeCents, ct);

        public async Task<PaymentIntentCreated> CreateCardPresentHoldPaymentIntentAsync(long amountCents, string currency, string locationId,
            IReadOnlyDictionary<string, string> metadata, string? connectedAccountId = null, CancellationToken ct = default) =>
            await (await ForCreate(connectedAccountId, metadata))
                .CreateCardPresentHoldPaymentIntentAsync(amountCents, currency, locationId, metadata, connectedAccountId, ct);

        // ---- Stripe only --------------------------------------------------------------------------

        public Task<TransferResult> CreateTransferAsync(string connectAccountId, long amountCents, string currency,
            string? description = null, IReadOnlyDictionary<string, string>? metadata = null, string? idempotencyKey = null,
            CancellationToken ct = default) =>
            _stripe.CreateTransferAsync(connectAccountId, amountCents, currency, description, metadata, idempotencyKey, ct);

        public PaymentWebhookEvent? VerifyAndParseWebhook(string rawBody, string signatureHeader, bool connect = false) =>
            _stripe.VerifyAndParseWebhook(rawBody, signatureHeader, connect);

        public Task<string> CreateConnectAccountAsync(string tenantEmail, string tenantDisplayName, string accountType = "express",
            CancellationToken ct = default) =>
            _stripe.CreateConnectAccountAsync(tenantEmail, tenantDisplayName, accountType, ct);

        public Task<string> CreateAccountLinkAsync(string accountId, string returnUrl, string refreshUrl, CancellationToken ct = default) =>
            _stripe.CreateAccountLinkAsync(accountId, returnUrl, refreshUrl, ct);

        public Task<string> GetConnectAccountStatusAsync(string accountId, CancellationToken ct = default) =>
            _stripe.GetConnectAccountStatusAsync(accountId, ct);

        public Task<ConnectTestResult> TestConnectAccountAsync(string accountId, CancellationToken ct = default) =>
            _stripe.TestConnectAccountAsync(accountId, ct);

        public Task<PlatformTestResult> TestPlatformAccountAsync(CancellationToken ct = default) =>
            _stripe.TestPlatformAccountAsync(ct);

        public Task<BalanceSummary?> SummarizeBalanceTransactionsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
            _stripe.SummarizeBalanceTransactionsAsync(fromUtc, toUtc, ct);
    }
}
