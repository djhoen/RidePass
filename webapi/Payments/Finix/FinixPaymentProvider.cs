using System.Text.Json;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace webapi.Payments.Finix
{
    /// <summary>
    /// IPaymentProvider for tenants on Finix. Create makes no Finix call: it stores a local fpi_ intent
    /// that the browser confirms through FinixPaymentController. A Finix tenant without an approved
    /// merchant in this environment gets the setup message and never falls back to Stripe. Id-keyed
    /// calls reach this class only for fpi_ ids (RoutingPaymentProvider). Singleton.
    /// </summary>
    public sealed class FinixPaymentProvider : IPaymentProvider
    {
        public const string StripeOnlyMessage =
            "This track takes cards through Finix. Stripe card readers and Stripe account tools are not available for it.";
        public const string RefundStillSettlingMessage =
            "This payment is still settling at Finix, so it cannot be partly refunded yet. Nothing was refunded. Try the refund again in a minute.";
        public const string RefundUnknownMessage =
            "Finix did not confirm the refund, so it may or may not have gone through. Wait a minute and run the refund again. RidePass checks Finix for the first attempt before it sends anything.";
        public const string RefundInFlightMessage =
            "An earlier attempt at this refund has not been confirmed by Finix yet. Nothing new was sent. Try again in a minute.";
        public const string RefundCheckFailedMessage =
            "Finix could not be reached to check an earlier refund attempt on this payment. Nothing was sent. Try again in a minute.";
        public const string NoTrackMessage = "A Finix payment could not be started because no track was resolved for it.";
        public const string ForeignMerchantMessage = "The payment account on this sale does not belong to this track.";
        public const string PaymentNotFoundMessage = "This payment was not found on Finix.";
        public const string NotCapturedMessage = "This payment has not been captured, so there is nothing to refund.";
        public const string NoRecordOfRefundMessage = "Finix has no record of this refund attempt.";

        private const string RequiresPaymentMethod = "requires_payment_method";
        private const string Processing = "processing";
        private const string RequiresCapture = "requires_capture";
        private const string Succeeded = "succeeded";
        private const string Canceled = "canceled";

        private readonly IFinixClient _client;
        private readonly IFinixIntentRepository _intents;
        private readonly IFinixTenantStore _tenants;
        private readonly FinixConfirmService _confirm;
        private readonly IAmbientTenantAccessor _ambient;
        private readonly FinixOptions _options;
        private readonly ILogger<FinixPaymentProvider> _log;
        private readonly Func<DateTime> _utcNow;

        public FinixPaymentProvider(IFinixClient client, IFinixIntentRepository intents, IFinixTenantStore tenants,
            FinixConfirmService confirm, IAmbientTenantAccessor ambient, FinixOptions options,
            ILogger<FinixPaymentProvider> log, Func<DateTime>? utcNow = null)
        {
            _client = client;
            _intents = intents;
            _tenants = tenants;
            _confirm = confirm;
            _ambient = ambient;
            _options = options;
            _log = log;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        // ---- Create (no Finix call) ---------------------------------------------------------------

        public Task<PaymentIntentCreated> CreatePaymentIntentAsync(long amountCents, string currency,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            long? applicationFeeCents = null, CancellationToken ct = default) =>
            CreateIntentAsync(FinixPaymentIntent.ModeSale, amountCents, currency, metadata, receiptEmail, connectedAccountId, applicationFeeCents);

        public Task<PaymentIntentCreated> CreateHoldPaymentIntentAsync(long amountCents, string currency,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            CancellationToken ct = default) =>
            CreateIntentAsync(FinixPaymentIntent.ModeHold, amountCents, currency, metadata, receiptEmail, connectedAccountId, null);

        private async Task<PaymentIntentCreated> CreateIntentAsync(string mode, long amountCents, string currency,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail, string? connectedAccountId, long? applicationFeeCents)
        {
            var tenant = await ResolveTenantAsync(metadata);
            if (tenant == null) throw new InvalidOperationException(NoTrackMessage);

            if (!_options.IsConfigured)
                SetupIncomplete(tenant.TenantId, "Finix is not configured on this server (credentials, host or application id).");
            if (string.IsNullOrEmpty(tenant.FinixMerchantId))
                SetupIncomplete(tenant.TenantId, "the tenant has no Finix merchant.");
            if (tenant.FinixOnboardingState != "APPROVED")
                SetupIncomplete(tenant.TenantId, $"the Finix merchant state is {tenant.FinixOnboardingState ?? "unknown"}, not APPROVED.");
            if (!string.Equals(tenant.FinixEnvironment, _options.Environment, StringComparison.Ordinal))
                SetupIncomplete(tenant.TenantId, $"the Finix merchant belongs to environment {tenant.FinixEnvironment ?? "unknown"} but this server uses {_options.Environment}.");

            if (FinixIds.IsFinixMerchant(connectedAccountId)
                && !string.Equals(connectedAccountId, tenant.FinixMerchantId, StringComparison.Ordinal))
            {
                _log.LogWarning("Finix create refused for tenant {TenantId}: merchant {Given} on the sale is not the tenant's merchant.",
                    tenant.TenantId, connectedAccountId);
                throw new InvalidOperationException(ForeignMerchantMessage);
            }
            if (amountCents <= 0) throw new InvalidOperationException("Payment amount must be greater than zero.");

            long fee = 0;
            if (mode == FinixPaymentIntent.ModeSale && applicationFeeCents.HasValue)
            {
                fee = applicationFeeCents.Value < 0 ? 0 : applicationFeeCents.Value;
                if (fee > amountCents) fee = amountCents;
            }

            var id = FinixIds.NewIntentId();
            var secret = FinixIds.NewClientSecret(id);
            var intent = new FinixPaymentIntent
            {
                Id = id,
                TenantId = tenant.TenantId,
                Mode = mode,
                AmountCents = amountCents,
                Currency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.ToUpperInvariant(),
                SupplementalFeeCents = fee,
                MerchantId = tenant.FinixMerchantId!,
                Environment = _options.Environment,
                Status = RequiresPaymentMethod,
                ClientSecret = secret,
                ReceiptEmail = string.IsNullOrWhiteSpace(receiptEmail) ? null : receiptEmail,
                MetadataJson = JsonSerializer.Serialize(metadata ?? new Dictionary<string, string>()),
            };
            await _intents.Insert(intent);
            _log.LogInformation("Finix {Mode} intent {IntentId} created for tenant {TenantId}: {Amount} cents, fee {Fee} cents.",
                mode, id, tenant.TenantId, amountCents, fee);
            return new PaymentIntentCreated(id, secret);
        }

        private void SetupIncomplete(Guid tenantId, string reason)
        {
            _log.LogWarning("Finix card payment refused for tenant {TenantId}: {Reason}", tenantId, reason);
            throw new InvalidOperationException(PaymentProcessors.FinixSetupIncompleteMessage);
        }

        /// <summary>The request's tenant when there is one, else metadata["tenant_id"] loaded from the store.</summary>
        private async Task<FinixTenantAccount?> ResolveTenantAsync(IReadOnlyDictionary<string, string>? metadata)
        {
            var current = _ambient.Current;
            if (current != null)
            {
                if (metadata != null && metadata.TryGetValue("tenant_id", out var raw) && Guid.TryParse(raw, out var fromMetadata)
                    && fromMetadata != current.Id)
                {
                    _log.LogWarning("Finix create: metadata tenant {MetadataTenant} differs from the request tenant {TenantId}. The request tenant is used.",
                        fromMetadata, current.Id);
                }
                return new FinixTenantAccount
                {
                    TenantId = current.Id,
                    Subdomain = current.Subdomain,
                    DisplayName = current.DisplayName,
                    PaymentProcessor = current.PaymentProcessor,
                    StripeChargeMode = current.StripeChargeMode,
                    StripeConnectAccountId = current.StripeConnectAccountId,
                    FinixIdentityId = current.FinixIdentityId,
                    FinixMerchantId = current.FinixMerchantId,
                    FinixOnboardingState = current.FinixOnboardingState,
                    FinixOnboardingFormId = current.FinixOnboardingFormId,
                    FinixEnvironment = current.FinixEnvironment,
                };
            }
            if (metadata != null && metadata.TryGetValue("tenant_id", out var value) && Guid.TryParse(value, out var tenantId))
            {
                return await _tenants.Get(tenantId);
            }
            return null;
        }

        // ---- Id-keyed reads -----------------------------------------------------------------------

        public async Task<string?> GetPaymentIntentStatusAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default)
        {
            var intent = await LoadCurrentAsync(paymentIntentId, ct);
            return intent?.Status;
        }

        public async Task<PaymentIntentSnapshot?> GetPaymentIntentSnapshotAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default)
        {
            var intent = await LoadCurrentAsync(paymentIntentId, ct);
            return intent == null ? null : new PaymentIntentSnapshot(intent.Id, intent.Status, intent.ClientSecret, intent.AmountCents);
        }

        /// <summary>
        /// Loads the intent and brings it up to date: a processing row is resolved at Finix, and a hold
        /// past its authorization expiry reads as canceled. Null when the row is missing or the read
        /// fails, as the Stripe provider returns null when it cannot fetch the intent.
        /// </summary>
        private async Task<FinixPaymentIntent?> LoadCurrentAsync(string paymentIntentId, CancellationToken ct)
        {
            try
            {
                var intent = await _intents.GetById(paymentIntentId);
                if (intent == null) return null;
                if (intent.Status == Processing)
                {
                    intent = await _confirm.ResolveAsync(intent, ct);
                }
                if (intent.Status == RequiresCapture && intent.AuthorizationExpiresAt.HasValue
                    && AsUtc(intent.AuthorizationExpiresAt.Value) < _utcNow())
                {
                    await _intents.TryTransition(intent.Id, RequiresCapture, Canceled);
                    intent = await _intents.GetById(intent.Id) ?? intent;
                }
                return intent;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not read Finix intent {IntentId}.", paymentIntentId);
                return null;
            }
        }

        // A Finix sale is always booked direct (merchant of record), so the finalizer never asks for
        // the platform's processing fee on one. 0 is the safe answer: the platform pays none.
        public Task<int?> GetActualStripeFeeCentsAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default) =>
            Task.FromResult<int?>(0);

        public async Task<CardPresentDetails?> GetCardPresentDetailsAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default)
        {
            var intent = await LoadCurrentAsync(paymentIntentId, ct);
            if (intent == null) return null;
            var capturable = intent.Status == RequiresCapture ? intent.AmountCents - intent.CapturedCents : 0;
            return new CardPresentDetails(intent.Status, intent.CardBrand, intent.CardLast4, null, capturable < 0 ? 0 : capturable);
        }

        // Incremental authorization is not available on Finix in this build.
        public Task<bool> IncrementAuthorizationAsync(string paymentIntentId, long newAmountCents, string? connectedAccountId = null, CancellationToken ct = default) =>
            Task.FromResult(false);

        // ---- Holds: capture and cancel ------------------------------------------------------------

        public async Task<string?> CapturePaymentIntentAsync(string paymentIntentId, long amountToCaptureCents,
            string? connectedAccountId = null, CancellationToken ct = default)
        {
            var intent = await _intents.GetById(paymentIntentId);
            if (intent == null) return null;
            if (intent.Status == Succeeded) return Succeeded;
            if (intent.Status == Canceled) return Canceled;
            if (intent.Status != RequiresCapture) return intent.Status;
            if (string.IsNullOrEmpty(intent.FinixAuthorizationId))
                throw new InvalidOperationException("Finix could not capture the card hold: the hold has no authorization on record.");

            if (amountToCaptureCents <= 0)
            {
                return await VoidHoldAsync(intent) ?? throw new InvalidOperationException("Finix could not release the card hold. Try again in a minute.");
            }
            if (amountToCaptureCents > intent.AmountCents)
                throw new InvalidOperationException("Cannot capture more than the amount held on the card.");

            FinixAuthorization captured;
            try
            {
                captured = await _client.CaptureAuthorizationAsync(intent.FinixAuthorizationId, amountToCaptureCents, CancellationToken.None);
            }
            catch (Exception ex) when (ex is FinixApiException || ex is InvalidOperationException)
            {
                _log.LogWarning(ex, "Finix capture of {AuthorizationId} for intent {IntentId} tenant {TenantId} failed (status {Status}, logref {LogRef}). Re-reading the hold.",
                    intent.FinixAuthorizationId, intent.Id, intent.TenantId, (ex as FinixApiException)?.StatusCode, (ex as FinixApiException)?.LogRef);
                var recovered = await RecoverHoldAsync(intent);
                if (recovered != null) return recovered;
                throw new InvalidOperationException("Finix could not capture the card hold: " + ex.Message);
            }

            if (string.IsNullOrEmpty(captured.Transfer))
            {
                _log.LogWarning("Finix capture of {AuthorizationId} for intent {IntentId} returned no transfer id. Refunds need it; the next status read will not supply it.",
                    captured.Id, intent.Id);
            }
            var moved = await _intents.TryTransition(intent.Id, RequiresCapture, Succeeded, new FinixIntentUpdate
            {
                CapturedCents = amountToCaptureCents,
                FinixTransferId = string.IsNullOrEmpty(captured.Transfer) ? null : captured.Transfer,
                ClearFailure = true,
            });
            if (!moved)
            {
                var current = await _intents.GetById(intent.Id);
                return current?.Status;
            }
            return Succeeded;
        }

        public async Task<string?> CancelPaymentIntentAsync(string paymentIntentId, string? connectedAccountId = null, CancellationToken ct = default)
        {
            var intent = await _intents.GetById(paymentIntentId);
            if (intent == null) return null;

            if (intent.Status == Processing)
            {
                intent = await _confirm.ResolveAsync(intent, ct);
                if (intent.Status == Processing) return Processing;
            }

            switch (intent.Status)
            {
                case RequiresPaymentMethod:
                    if (await _intents.TryTransition(intent.Id, RequiresPaymentMethod, Canceled)) return Canceled;
                    return (await _intents.GetById(intent.Id))?.Status;
                case RequiresCapture:
                    return await VoidHoldAsync(intent);
                default:
                    return intent.Status;
            }
        }

        /// <summary>Voids a hold. Returns the resulting status, or null when Finix failed and the hold state is unknown.</summary>
        private async Task<string?> VoidHoldAsync(FinixPaymentIntent intent)
        {
            if (string.IsNullOrEmpty(intent.FinixAuthorizationId))
            {
                await _intents.TryTransition(intent.Id, RequiresCapture, Canceled);
                return Canceled;
            }
            try
            {
                await _client.VoidAuthorizationAsync(intent.FinixAuthorizationId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is FinixApiException || ex is InvalidOperationException)
            {
                _log.LogWarning(ex, "Finix void of {AuthorizationId} for intent {IntentId} tenant {TenantId} failed (status {Status}, logref {LogRef}). Re-reading the hold.",
                    intent.FinixAuthorizationId, intent.Id, intent.TenantId, (ex as FinixApiException)?.StatusCode, (ex as FinixApiException)?.LogRef);
                var recovered = await RecoverHoldAsync(intent);
                if (recovered != null) return recovered;
                _log.LogError("Finix hold {AuthorizationId} on intent {IntentId} tenant {TenantId} could not be released.",
                    intent.FinixAuthorizationId, intent.Id, intent.TenantId);
                return null;
            }
            if (await _intents.TryTransition(intent.Id, RequiresCapture, Canceled)) return Canceled;
            return (await _intents.GetById(intent.Id))?.Status;
        }

        /// <summary>
        /// After a capture or void error: re-read the authorization. A transfer on it means it was
        /// captured; void or expired means canceled. Null when neither can be shown.
        /// </summary>
        private async Task<string?> RecoverHoldAsync(FinixPaymentIntent intent)
        {
            try
            {
                var authorization = await _client.GetAuthorizationAsync(intent.FinixAuthorizationId!, CancellationToken.None);
                if (!string.IsNullOrEmpty(authorization.Transfer))
                {
                    var transfer = await _client.GetTransferAsync(authorization.Transfer, CancellationToken.None);
                    var moved = await _intents.TryTransition(intent.Id, RequiresCapture, Succeeded, new FinixIntentUpdate
                    {
                        CapturedCents = transfer.Amount,
                        FinixTransferId = transfer.Id,
                        ClearFailure = true,
                    });
                    return moved ? Succeeded : (await _intents.GetById(intent.Id))?.Status;
                }
                var expired = authorization.ExpiresAt.HasValue && authorization.ExpiresAt.Value.UtcDateTime < _utcNow();
                if (authorization.IsVoid || expired)
                {
                    var moved = await _intents.TryTransition(intent.Id, RequiresCapture, Canceled);
                    return moved ? Canceled : (await _intents.GetById(intent.Id))?.Status;
                }
                return null;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not re-read Finix hold {AuthorizationId} for intent {IntentId}.", intent.FinixAuthorizationId, intent.Id);
                return null;
            }
        }

        // ---- Refunds ------------------------------------------------------------------------------

        /// <summary>
        /// Refund (Finix reversal). Never trusts Finix to deduplicate: when a refund of this payment has
        /// an unknown outcome, the reversals Finix holds are listed and adopted first, nothing is sent
        /// while a previous send could still be landing, and one request at a time holds the send lease.
        /// connectedAccountId is ignored: the intent row knows its merchant.
        /// </summary>
        public async Task<RefundResult> RefundAsync(string paymentIntentId, long? amountCents = null,
            string? idempotencyKey = null, string? connectedAccountId = null, bool refundApplicationFee = false,
            CancellationToken ct = default)
        {
            var intent = await _intents.GetById(paymentIntentId) ?? throw new InvalidOperationException(PaymentNotFoundMessage);
            if (intent.Status != Succeeded || string.IsNullOrEmpty(intent.FinixTransferId))
                throw new InvalidOperationException(NotCapturedMessage);

            var key = idempotencyKey ?? "nokey-" + Guid.NewGuid().ToString("N");

            // (a) Reconcile first, before anything is reserved or sent.
            var listed = await ReconcileOpenRefundsAsync(intent, key, ct);

            // (b) Reserve.
            var reservation = await _intents.ReserveRefund(intent.Id, key, amountCents, refundApplicationFee, _options.RefundQuietSeconds);
            if (reservation.IsExisting) return Stored(reservation.Refund);
            if (!reservation.MaySend) throw new InvalidOperationException(RefundInFlightMessage);

            var refund = reservation.Refund;
            if (reservation.IsResend && !listed)
            {
                // A resend never goes out without a list in the same call.
                await ReconcileOpenRefundsAsync(intent, key, ct);
                var rows = await _intents.ListRefunds(intent.TenantId, intent.Id);
                var row = rows.FirstOrDefault(r => r.Id == refund.Id);
                if (row == null) throw new InvalidOperationException(RefundUnknownMessage);
                if (!row.IsOpen)
                {
                    if (!string.IsNullOrEmpty(row.FinixReversalId)) return Stored(row);
                    throw new InvalidOperationException(RefundUnknownMessage);
                }
                refund = row;
            }

            // (c) Send exactly one reversal.
            var tags = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ridepass_intent"] = intent.Id,
                ["tenant_id"] = intent.TenantId.ToString(),
                [FinixRefundMatcher.RefundKeyTag] = key,
            };
            var idempotencyId = FinixRefundMatcher.IdempotencyId(refund);
            FinixTransfer reversal;
            try
            {
                reversal = await _client.CreateReversalAsync(intent.FinixTransferId, refund.AmountCents, idempotencyId, tags, CancellationToken.None);
            }
            catch (FinixApiException ex) when (ex.IsDuplicate)
            {
                reversal = await AdoptDuplicateAsync(intent, refund, ex);
            }
            catch (FinixApiException ex) when (IsDefinitiveRefusal(ex))
            {
                // A 409 has two known meanings. Finix refuses a partial refund while the payment is still
                // settling (a just-captured hold stays PENDING for about a minute); nothing was created,
                // and the same refund goes through once it settles.
                var stillSettling = ex.StatusCode == 409
                    && ex.Message.Contains("PENDING state", StringComparison.OrdinalIgnoreCase);
                var message = stillSettling
                    ? RefundStillSettlingMessage
                    : ex.StatusCode == 409
                        ? "Finix would not refund this payment because it is disputed."
                        : "Finix declined the refund: " + ex.Message;
                _log.LogWarning("Finix refused refund {RefundId} on intent {IntentId} tenant {TenantId}: HTTP {Status}, logref {LogRef}.",
                    refund.Id, intent.Id, intent.TenantId, ex.StatusCode, ex.LogRef);
                await _intents.FailRefund(refund.Id, message);
                throw new InvalidOperationException(message);
            }
            catch (FinixApiException ex)
            {
                // Ambiguous: the row stays open and the send lease stamped by ReserveRefund stands.
                _log.LogWarning("Finix refund {RefundId} on intent {IntentId} tenant {TenantId} has an unknown outcome: HTTP {Status}, logref {LogRef}.",
                    refund.Id, intent.Id, intent.TenantId, ex.StatusCode, ex.LogRef);
                throw new InvalidOperationException(RefundUnknownMessage);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
            {
                // Raised by FinixClient before any request is created, so nothing reached Finix.
                _log.LogError(ex, "Finix refund {RefundId} on intent {IntentId} tenant {TenantId} was not sent.", refund.Id, intent.Id, intent.TenantId);
                var message = "Finix declined the refund: " + ex.Message;
                await _intents.FailRefund(refund.Id, message);
                throw new InvalidOperationException(message);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Unexpected error sending Finix refund {RefundId} on intent {IntentId} tenant {TenantId}. Left open.",
                    refund.Id, intent.Id, intent.TenantId);
                throw new InvalidOperationException(RefundUnknownMessage);
            }

            var state = (reversal.State ?? "").ToUpperInvariant();
            if (state == "FAILED" || state == "CANCELED")
            {
                var message = "Finix declined the refund: " + (reversal.FailureMessage ?? reversal.FailureCode ?? "the refund did not go through.");
                await _intents.FailRefund(refund.Id, message);
                throw new InvalidOperationException(message);
            }

            var status = state == "SUCCEEDED" ? FinixRefund.StatusSucceeded : FinixRefund.StatusPending;
            var attached = await _intents.CompleteRefund(refund.Id, reversal.Id, status);
            if (!attached)
            {
                var rows = await _intents.ListRefunds(intent.TenantId, intent.Id);
                var row = rows.FirstOrDefault(r => r.Id == refund.Id);
                _log.LogError("Finix reversal {ReversalId} could not be attached to refund {RefundId} on intent {IntentId} tenant {TenantId}, which holds reversal {StoredReversal}: possible duplicate refund.",
                    reversal.Id, refund.Id, intent.Id, intent.TenantId, row?.FinixReversalId);
                if (row != null && !string.IsNullOrEmpty(row.FinixReversalId)) return Stored(row);
                throw new InvalidOperationException(RefundUnknownMessage);
            }
            _log.LogInformation("Finix refund {RefundId} on intent {IntentId} tenant {TenantId}: reversal {ReversalId} {Status}, {Amount} cents.",
                refund.Id, intent.Id, intent.TenantId, reversal.Id, status, refund.AmountCents);
            return new RefundResult(reversal.Id, status);
        }

        /// <summary>
        /// Finix said the idempotency id already exists. The original is adopted only when it is a
        /// REVERSAL of this intent's transfer. Anything else leaves the row open.
        /// </summary>
        private async Task<FinixTransfer> AdoptDuplicateAsync(FinixPaymentIntent intent, FinixRefund refund, FinixApiException duplicate)
        {
            FinixTransfer original;
            try
            {
                original = await _client.GetTransferAsync(duplicate.DuplicateOfId!, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not fetch duplicate Finix reversal {DuplicateOf} for refund {RefundId} on intent {IntentId}.",
                    duplicate.DuplicateOfId, refund.Id, intent.Id);
                throw new InvalidOperationException(RefundUnknownMessage);
            }
            var isReversalOfThis = string.Equals(original.Type, "REVERSAL", StringComparison.OrdinalIgnoreCase)
                && string.Equals(original.ParentTransfer, intent.FinixTransferId, StringComparison.Ordinal);
            if (!isReversalOfThis)
            {
                _log.LogError("Finix reported refund {RefundId} on intent {IntentId} tenant {TenantId} as a duplicate of {DuplicateOf} ({Type}, parent {Parent}), which is not a reversal of this payment. Left open.",
                    refund.Id, intent.Id, intent.TenantId, original.Id, original.Type, original.ParentTransfer);
                throw new InvalidOperationException(RefundUnknownMessage);
            }
            return original;
        }

        /// <summary>
        /// When the intent has an open refund row (sent, outcome unknown): list the reversals Finix holds,
        /// attach each one the matcher assigns, and fail other-key open rows whose last send is older than
        /// the quiet period. Returns true when it listed. A failed list throws RefundCheckFailedMessage so
        /// nothing is ever sent blind.
        /// </summary>
        private async Task<bool> ReconcileOpenRefundsAsync(FinixPaymentIntent intent, string currentKey, CancellationToken ct)
        {
            var rows = await _intents.ListRefunds(intent.TenantId, intent.Id);
            if (!rows.Any(r => r.IsOpen)) return false;

            IReadOnlyList<FinixTransfer> reversals;
            try
            {
                reversals = await _client.ListReversalsAsync(intent.FinixTransferId!, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not list Finix reversals for intent {IntentId} tenant {TenantId} while checking an open refund.",
                    intent.Id, intent.TenantId);
                throw new InvalidOperationException(RefundCheckFailedMessage);
            }

            var settled = new HashSet<Guid>();
            foreach (var match in FinixRefundMatcher.Match(rows, reversals))
            {
                var status = string.Equals(match.Reversal.State, "SUCCEEDED", StringComparison.OrdinalIgnoreCase)
                    ? FinixRefund.StatusSucceeded
                    : FinixRefund.StatusPending;
                if (await _intents.CompleteRefund(match.RefundId, match.Reversal.Id, status))
                {
                    settled.Add(match.RefundId);
                    _log.LogInformation("Adopted Finix reversal {ReversalId} for refund {RefundId} on intent {IntentId} tenant {TenantId} by rule {Rule}.",
                        match.Reversal.Id, match.RefundId, intent.Id, intent.TenantId, match.Rule);
                }
                else
                {
                    _log.LogWarning("Finix reversal {ReversalId} matched refund {RefundId} on intent {IntentId} by rule {Rule} but another writer attached first. Row left open.",
                        match.Reversal.Id, match.RefundId, intent.Id, match.Rule);
                }
            }

            var cutoff = _utcNow() - TimeSpan.FromSeconds(_options.RefundQuietSeconds);
            foreach (var row in rows)
            {
                if (!row.IsOpen || settled.Contains(row.Id)) continue;
                if (string.Equals(row.IdempotencyKey, currentKey, StringComparison.Ordinal)) continue;
                if (AsUtc(row.SendStartedAt ?? row.CreatedAt) >= cutoff) continue;
                await _intents.FailRefund(row.Id, NoRecordOfRefundMessage);
                _log.LogWarning("Finix has no record of refund {RefundId} ({Amount} cents) on intent {IntentId} tenant {TenantId}; marked failed to free its amount.",
                    row.Id, row.AmountCents, intent.Id, intent.TenantId);
            }
            return true;
        }

        private static RefundResult Stored(FinixRefund refund) =>
            new(refund.FinixReversalId ?? refund.Id.ToString(), refund.Status);

        // 4xx answers that mean Finix did not create the reversal. 408 (timeout) is unknown.
        private static bool IsDefinitiveRefusal(FinixApiException ex) =>
            !ex.IsAmbiguous && !ex.IsDuplicate && ex.StatusCode >= 400 && ex.StatusCode < 500 && ex.StatusCode != 408;

        // ---- Extra members ------------------------------------------------------------------------

        /// <summary>Finix's own fees on one payment of this tenant (GET /fees?linked_to=transfer). Tenant scoped.</summary>
        public async Task<IReadOnlyList<FinixFee>> GetFeesAsync(Guid tenantId, string intentId, CancellationToken ct = default)
        {
            var intent = await _intents.GetForTenant(tenantId, intentId) ?? throw new InvalidOperationException("This payment was not found.");
            if (string.IsNullOrEmpty(intent.FinixTransferId)) return Array.Empty<FinixFee>();
            return await _client.ListFeesForTransferAsync(intent.FinixTransferId, ct);
        }

        // ---- Stripe-only members ------------------------------------------------------------------

        public Task<TransferResult> CreateTransferAsync(string connectAccountId, long amountCents, string currency,
            string? description = null, IReadOnlyDictionary<string, string>? metadata = null, string? idempotencyKey = null,
            CancellationToken ct = default) => throw StripeOnly();

        public PaymentWebhookEvent? VerifyAndParseWebhook(string rawBody, string signatureHeader, bool connect = false) => throw StripeOnly();

        public Task<string> CreateConnectAccountAsync(string tenantEmail, string tenantDisplayName, string accountType = "express",
            CancellationToken ct = default) => throw StripeOnly();

        public Task<string> CreateAccountLinkAsync(string accountId, string returnUrl, string refreshUrl, CancellationToken ct = default) =>
            throw StripeOnly();

        public Task<string> GetConnectAccountStatusAsync(string accountId, CancellationToken ct = default) => throw StripeOnly();

        public Task<ConnectTestResult> TestConnectAccountAsync(string accountId, CancellationToken ct = default) => throw StripeOnly();

        public Task<PlatformTestResult> TestPlatformAccountAsync(CancellationToken ct = default) => throw StripeOnly();

        public Task<BalanceSummary?> SummarizeBalanceTransactionsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
            throw StripeOnly();

        public Task<string> CreateTerminalConnectionTokenAsync(string? locationId = null, string? connectedAccountId = null,
            CancellationToken ct = default) => throw StripeOnly();

        public Task<string> CreateTerminalLocationAsync(string displayName, TerminalLocationAddress address,
            string? connectedAccountId = null, CancellationToken ct = default) => throw StripeOnly();

        public Task<PaymentIntentCreated> CreateCardPresentPaymentIntentAsync(long amountCents, string currency, string locationId,
            IReadOnlyDictionary<string, string> metadata, string? receiptEmail = null, string? connectedAccountId = null,
            long? applicationFeeCents = null, CancellationToken ct = default) => throw StripeOnly();

        public Task<PaymentIntentCreated> CreateCardPresentHoldPaymentIntentAsync(long amountCents, string currency, string locationId,
            IReadOnlyDictionary<string, string> metadata, string? connectedAccountId = null, CancellationToken ct = default) =>
            throw StripeOnly();

        private static InvalidOperationException StripeOnly() => new(StripeOnlyMessage);

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }
}
