using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace webapi.Payments.Finix
{
    /// <summary>
    /// Confirms a local Finix intent (fpi_) by charging the card: token, saved instrument, reuse of the
    /// card that just paid, or a PAX terminal. One attempt at a time per intent (compare-and-set
    /// requires_payment_method to processing), and an attempt number only advances after the previous
    /// attempt reached a definitive result, so a retry after an unknown outcome never issues a second
    /// charge. Money calls use CancellationToken.None: a buyer closing the tab must not abort a charge in
    /// flight; the client timeout bounds it. Singleton.
    /// </summary>
    public sealed class FinixConfirmService
    {
        public const string StillCheckingMessage = "A payment attempt is still being checked. Please wait a moment before trying again.";
        public const string OutcomeUnknownMessage = "We could not confirm this payment yet. Do not pay again. We are checking it and will update your order shortly.";
        public const string SessionExpiredMessage = "This payment session has expired. Start checkout again.";
        public const string AttemptsExhaustedMessage = "Too many card attempts on this order. Start checkout again.";
        public const string CardNotVerifiedMessage = "The card details could not be verified. Re-enter the card and try again.";
        public const string NoResponseNotChargedMessage = "The payment processor did not respond. No charge was made. Please try again.";
        public const string ProcessorRefusedMessage = "The payment processor did not accept this request. No charge was made. Please try again in a moment.";
        public const string ReuseExpiredMessage = "The card from the first payment can no longer be reused. Enter the card again.";
        public const string TerminalHoldUnsupportedMessage = "Card holds on a terminal are not supported yet.";
        public const string NotChargedRetryMessage = "The card was not charged. Check the details and try again.";
        public const string CardPresentDebit = "CARD_PRESENT_DEBIT";

        private const string RequiresPaymentMethod = "requires_payment_method";
        private const string Processing = "processing";
        private const string RequiresCapture = "requires_capture";
        private const string Succeeded = "succeeded";
        private const string Canceled = "canceled";
        private const int MaxTags = 20;
        private const int MaxTagKeyLength = 40;
        private const int MaxTagValueLength = 500;
        private static readonly TimeSpan ReuseWindow = TimeSpan.FromMinutes(30);

        private readonly IFinixClient _client;
        private readonly IFinixIntentRepository _intents;
        private readonly FinixOptions _options;
        private readonly ILogger<FinixConfirmService> _log;
        private readonly Func<DateTime> _utcNow;

        public FinixConfirmService(IFinixClient client, IFinixIntentRepository intents, FinixOptions options,
            ILogger<FinixConfirmService> log, Func<DateTime>? utcNow = null)
        {
            _client = client;
            _intents = intents;
            _options = options;
            _log = log;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        // ---- Public confirm entry points -----------------------------------------------------------

        public async Task<FinixConfirmResult> ConfirmWithTokenAsync(Guid tenantId, string clientSecret, string token, string? fraudSessionId, CancellationToken ct = default)
        {
            var intent = await LoadBySecretAsync(tenantId, clientSecret);
            if (intent == null) return NotFound(FinixIds.IntentIdFromClientSecret(clientSecret));

            var early = await CheckCurrentStatusAsync(intent, ct);
            if (early != null) return early;

            var (begun, blocked) = await BeginAttemptAsync(tenantId, intent);
            if (blocked != null) return blocked;
            intent = begun!;

            // Buyer identity and payment instrument. Neither call can move money, so any failure here
            // puts the row back to requires_payment_method and the buyer may simply try again.
            string instrumentId;
            try
            {
                var identityId = intent.BuyerIdentityId;
                if (string.IsNullOrEmpty(identityId))
                {
                    var identity = await _client.CreateBuyerIdentityAsync(intent.ReceiptEmail, BaseTags(intent), ct);
                    identityId = identity.Id;
                    await _intents.SetBuyer(intent.Id, identityId, null, null, null);
                    intent.BuyerIdentityId = identityId;
                }
                var instrument = await _client.CreateTokenInstrumentAsync(token, identityId, ct);
                await _intents.SetBuyer(intent.Id, identityId, instrument.Id, instrument.Brand, instrument.LastFour);
                intent.PaymentInstrumentId = instrument.Id;
                intent.CardBrand = instrument.Brand ?? intent.CardBrand;
                intent.CardLast4 = instrument.LastFour ?? intent.CardLast4;
                instrumentId = instrument.Id;
            }
            catch (Exception ex)
            {
                var clientError = ex is FinixApiException api && api.StatusCode >= 400 && api.StatusCode < 500;
                _log.LogWarning(ex, "Finix card setup failed before any charge for intent {IntentId} tenant {TenantId} (status {Status}, logref {LogRef}).",
                    intent.Id, intent.TenantId, (ex as FinixApiException)?.StatusCode, (ex as FinixApiException)?.LogRef);
                var reverted = await _intents.TryTransition(intent.Id, Processing, RequiresPaymentMethod,
                    new FinixIntentUpdate { FailureCode = "CARD_SETUP_FAILED", FailureMessage = Truncate(ex.Message, 500) });
                if (!reverted) return await MapCurrentAsync(intent.Id, intent.Mode);
                return new FinixConfirmResult
                {
                    PaymentIntentId = intent.Id,
                    Mode = intent.Mode,
                    Status = FinixConfirmResult.StatusFailed,
                    Error = clientError ? CardNotVerifiedMessage : NoResponseNotChargedMessage,
                    CanRetry = true,
                };
            }

            return await ChargeAsync(intent, instrumentId, fraudSessionId);
        }

        public async Task<FinixConfirmResult> ConfirmWithInstrumentAsync(Guid tenantId, string clientSecret, string paymentInstrumentId, string? fraudSessionId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(paymentInstrumentId)) throw new ArgumentException("Payment instrument is required.", nameof(paymentInstrumentId));
            var intent = await LoadBySecretAsync(tenantId, clientSecret);
            if (intent == null) return NotFound(FinixIds.IntentIdFromClientSecret(clientSecret));

            var early = await CheckCurrentStatusAsync(intent, ct);
            if (early != null) return early;

            var (begun, blocked) = await BeginAttemptAsync(tenantId, intent);
            if (blocked != null) return blocked;
            intent = begun!;

            // The instrument is stored only when the buyer identity is known (the store requires one).
            if (!string.IsNullOrEmpty(intent.BuyerIdentityId))
            {
                await _intents.SetBuyer(intent.Id, intent.BuyerIdentityId, paymentInstrumentId, null, null);
                intent.PaymentInstrumentId = paymentInstrumentId;
            }
            return await ChargeAsync(intent, paymentInstrumentId, fraudSessionId);
        }

        public async Task<FinixConfirmResult> ConfirmReusingAsync(Guid tenantId, string clientSecret, string sourceClientSecret, CancellationToken ct = default)
        {
            var intent = await LoadBySecretAsync(tenantId, clientSecret);
            if (intent == null) return NotFound(FinixIds.IntentIdFromClientSecret(clientSecret));

            var early = await CheckCurrentStatusAsync(intent, ct);
            if (early != null) return early;

            var source = await LoadBySecretAsync(tenantId, sourceClientSecret);
            var now = _utcNow();
            var sourceUsable = source != null
                && source.Id != intent.Id
                && (source.Status == Succeeded || source.Status == RequiresCapture)
                && !string.IsNullOrEmpty(source.PaymentInstrumentId)
                && !string.IsNullOrEmpty(source.BuyerIdentityId)
                && string.Equals(source.MerchantId, intent.MerchantId, StringComparison.Ordinal)
                && source.ConfirmedAt.HasValue
                && now - AsUtc(source.ConfirmedAt.Value) <= ReuseWindow;
            if (!sourceUsable)
            {
                return new FinixConfirmResult
                {
                    PaymentIntentId = intent.Id,
                    Mode = intent.Mode,
                    Status = FinixConfirmResult.StatusFailed,
                    Error = ReuseExpiredMessage,
                    CanRetry = false,
                };
            }

            var (begun, blocked) = await BeginAttemptAsync(tenantId, intent);
            if (blocked != null) return blocked;
            intent = begun!;

            await _intents.SetBuyer(intent.Id, source!.BuyerIdentityId!, source.PaymentInstrumentId, source.CardBrand, source.CardLast4);
            intent.BuyerIdentityId = source.BuyerIdentityId;
            intent.PaymentInstrumentId = source.PaymentInstrumentId;
            return await ChargeAsync(intent, source.PaymentInstrumentId!, null);
        }

        public async Task<FinixConfirmResult> ConfirmOnDeviceAsync(Guid tenantId, string intentId, string finixDeviceId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(finixDeviceId)) throw new ArgumentException("Device is required.", nameof(finixDeviceId));
            var intent = FinixIds.IsFinixIntent(intentId) ? await _intents.GetForTenant(tenantId, intentId) : null;
            if (intent == null) return NotFound(intentId);

            if (intent.Mode != FinixPaymentIntent.ModeSale)
            {
                return new FinixConfirmResult
                {
                    PaymentIntentId = intent.Id,
                    Mode = intent.Mode,
                    Status = FinixConfirmResult.StatusFailed,
                    Error = TerminalHoldUnsupportedMessage,
                    CanRetry = false,
                };
            }

            var early = await CheckCurrentStatusAsync(intent, ct);
            if (early != null) return early;

            var (begun, blocked) = await BeginAttemptAsync(tenantId, intent);
            if (blocked != null) return blocked;
            intent = begun!;

            // Record the device before the charge so ResolveAsync uses the terminal timeout window.
            await _intents.TryTransition(intent.Id, Processing, Processing, new FinixIntentUpdate { DeviceId = finixDeviceId });
            intent.DeviceId = finixDeviceId;

            var request = new FinixTransferRequest
            {
                Amount = intent.AmountCents,
                Currency = intent.Currency,
                // FinixClient requires a merchant on every transfer. The device is registered to this
                // same merchant, so sending it is consistent with the device.
                Merchant = intent.MerchantId,
                Device = finixDeviceId,
                OperationKey = CardPresentDebit,
                IdempotencyId = AttemptIdempotencyId(intent),
                SupplementalFee = intent.SupplementalFeeCents > 0 ? intent.SupplementalFeeCents : null,
                Tags = BuildTags(intent),
            };

            FinixTransfer transfer;
            try
            {
                transfer = await _client.CreateTransferAsync(request, _options.TerminalTimeoutSeconds, CancellationToken.None);
            }
            catch (Exception ex)
            {
                return await HandleChargeExceptionAsync(intent, ex);
            }
            return await ApplyTransferStateAsync(intent, transfer);
        }

        // ---- Resolution of a row left in processing ---------------------------------------------

        /// <summary>
        /// For a row in processing: look the attempt up at Finix and apply what it shows. When Finix has
        /// no record and the attempt is older than twice the timeout plus 30 seconds, the intent is
        /// canceled (never made retryable, so a second charge can never land on top of a first one that
        /// Finix did receive). Any error is logged and the intent is returned unchanged.
        /// </summary>
        public async Task<FinixPaymentIntent> ResolveAsync(FinixPaymentIntent intent, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(intent);
            if (intent.Status != Processing) return intent;
            try
            {
                // A processing row never holds the Finix id of its own attempt (ids are stored only with
                // a definitive success), so the attempt is always found by its idempotency id.
                var found = false;
                if (intent.Mode == FinixPaymentIntent.ModeHold)
                {
                    var authorization = await _client.FindAuthorizationByIdempotencyIdAsync(AttemptIdempotencyId(intent), ct);
                    if (authorization != null)
                    {
                        found = true;
                        if (ChargeMatches(intent, authorization.Merchant, authorization.Amount))
                            await ApplyAuthorizationStateAsync(intent, authorization);
                    }
                }
                else
                {
                    var transfer = await _client.FindTransferByIdempotencyIdAsync(AttemptIdempotencyId(intent), ct);
                    if (transfer != null)
                    {
                        found = true;
                        if (ChargeMatches(intent, transfer.Merchant, transfer.Amount))
                            await ApplyTransferStateAsync(intent, transfer);
                    }
                }

                if (!found)
                {
                    var timeout = !string.IsNullOrEmpty(intent.DeviceId) ? _options.TerminalTimeoutSeconds : _options.TimeoutSeconds;
                    var window = TimeSpan.FromSeconds(2 * timeout + 30);
                    var started = AsUtc(intent.ProcessingStartedAt ?? intent.UpdatedAt);
                    if (_utcNow() - started > window)
                    {
                        var canceled = await _intents.TryTransition(intent.Id, Processing, Canceled, new FinixIntentUpdate
                        {
                            FailureCode = "NO_RESPONSE",
                            FailureMessage = "Finix did not answer and has no record of this payment attempt.",
                        });
                        if (canceled)
                        {
                            _log.LogWarning("Finix intent {IntentId} tenant {TenantId} canceled: no answer and no record at Finix after {Seconds} seconds.",
                                intent.Id, intent.TenantId, (int)window.TotalSeconds);
                        }
                    }
                }

                return await _intents.GetById(intent.Id) ?? intent;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not resolve processing Finix intent {IntentId} tenant {TenantId} (status {Status}, logref {LogRef}).",
                    intent.Id, intent.TenantId, (ex as FinixApiException)?.StatusCode, (ex as FinixApiException)?.LogRef);
                return intent;
            }
        }

        // ---- Webhook and late results -------------------------------------------------------------

        /// <summary>
        /// Applies a transfer seen later (webhook or poll). The intent is found by finix_transfer_id,
        /// else by the ridepass_intent tag; a lookup by an opaque Finix id that belongs to one intent,
        /// and every write after it is keyed by that intent. Returns the intent after the change, or
        /// null when the transfer is not a RidePass payment or does not match its intent.
        /// </summary>
        public async Task<FinixPaymentIntent?> ApplyTransferAsync(FinixTransfer transfer, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(transfer);
            if (string.Equals(transfer.Type, "REVERSAL", StringComparison.OrdinalIgnoreCase)) return null;

            var intent = await _intents.GetByTransferId(transfer.Id);
            if (intent == null && transfer.Tags != null && transfer.Tags.TryGetValue("ridepass_intent", out var tagged) && FinixIds.IsFinixIntent(tagged))
            {
                intent = await _intents.GetById(tagged);
            }
            if (intent == null) return null;

            if (intent.Mode == FinixPaymentIntent.ModeHold)
            {
                // A transfer on a hold is its capture; CapturePaymentIntentAsync owns that state.
                return intent;
            }
            if (!ChargeMatches(intent, transfer.Merchant, transfer.Amount)) return null;
            if (!string.IsNullOrEmpty(intent.FinixTransferId) && intent.FinixTransferId != transfer.Id)
            {
                _log.LogError("Finix transfer {TransferId} carries intent {IntentId} tenant {TenantId}, which already holds transfer {Existing}. Check for a second charge.",
                    transfer.Id, intent.Id, intent.TenantId, intent.FinixTransferId);
                return null;
            }

            var state = (transfer.State ?? "").ToUpperInvariant();
            switch (state)
            {
                case "SUCCEEDED":
                    if (intent.Status == Processing)
                    {
                        await ApplyTransferStateAsync(intent, transfer);
                    }
                    else if (intent.Status == Canceled || intent.Status == RequiresPaymentMethod)
                    {
                        // A late success after the intent was given up on. Mirror Stripe: the payment
                        // succeeded, so the intent is succeeded and the caller finalizes (the finalizer
                        // revives what it can and refunds what it cannot book).
                        var revived = await _intents.TryTransition(intent.Id, intent.Status, Succeeded, SucceededUpdate(transfer));
                        if (revived)
                        {
                            _log.LogWarning("Late Finix success: intent {IntentId} tenant {TenantId} moved from {From} to succeeded by transfer {TransferId}.",
                                intent.Id, intent.TenantId, intent.Status, transfer.Id);
                        }
                    }
                    break;
                case "FAILED":
                case "CANCELED":
                    // Only the current attempt may be failed: a late failure of an earlier attempt must
                    // not knock out the attempt now in flight.
                    if (intent.Status == Processing && IsCurrentAttempt(intent, transfer.IdempotencyId))
                    {
                        await ApplyTransferStateAsync(intent, transfer);
                    }
                    break;
                default:
                    // PENDING or UNKNOWN: nothing to record; ResolveAsync finds the attempt by idempotency id.
                    break;
            }
            return await _intents.GetById(intent.Id);
        }

        /// <summary>Applies an authorization seen later. Same lookup rules as ApplyTransferAsync.</summary>
        public async Task<FinixPaymentIntent?> ApplyAuthorizationAsync(FinixAuthorization authorization, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(authorization);
            var intent = await _intents.GetByAuthorizationId(authorization.Id);
            if (intent == null && authorization.Tags != null && authorization.Tags.TryGetValue("ridepass_intent", out var tagged) && FinixIds.IsFinixIntent(tagged))
            {
                intent = await _intents.GetById(tagged);
            }
            if (intent == null) return null;
            if (intent.Mode != FinixPaymentIntent.ModeHold)
            {
                _log.LogWarning("Finix authorization {AuthorizationId} points at sale intent {IntentId} tenant {TenantId}. Ignored.",
                    authorization.Id, intent.Id, intent.TenantId);
                return null;
            }
            if (!ChargeMatches(intent, authorization.Merchant, authorization.Amount)) return null;
            if (!string.IsNullOrEmpty(intent.FinixAuthorizationId) && intent.FinixAuthorizationId != authorization.Id)
            {
                _log.LogError("Finix authorization {AuthorizationId} carries intent {IntentId} tenant {TenantId}, which already holds authorization {Existing}. Check for a second hold.",
                    authorization.Id, intent.Id, intent.TenantId, intent.FinixAuthorizationId);
                return null;
            }

            var state = (authorization.State ?? "").ToUpperInvariant();
            var expired = authorization.ExpiresAt.HasValue && authorization.ExpiresAt.Value.UtcDateTime < _utcNow();
            if (state == "SUCCEEDED" && !authorization.IsVoid && !expired)
            {
                if (intent.Status == Processing)
                {
                    await ApplyAuthorizationStateAsync(intent, authorization);
                }
                else if (intent.Status == Canceled || intent.Status == RequiresPaymentMethod)
                {
                    // A late hold on an intent nobody will capture: release it so the buyer's funds are freed.
                    try
                    {
                        await _client.VoidAuthorizationAsync(authorization.Id, CancellationToken.None);
                        _log.LogWarning("Voided late Finix authorization {AuthorizationId} on {Status} intent {IntentId} tenant {TenantId}.",
                            authorization.Id, intent.Status, intent.Id, intent.TenantId);
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Could not void late Finix authorization {AuthorizationId} on intent {IntentId} tenant {TenantId}. Release it in the Finix dashboard.",
                            authorization.Id, intent.Id, intent.TenantId);
                        throw;
                    }
                }
            }
            else if (state == "FAILED" || state == "CANCELED")
            {
                if (intent.Status == Processing && IsCurrentAttempt(intent, authorization.IdempotencyId))
                {
                    await ApplyAuthorizationStateAsync(intent, authorization);
                }
            }
            else if ((authorization.IsVoid || expired) && intent.Status == RequiresCapture
                && string.Equals(intent.FinixAuthorizationId, authorization.Id, StringComparison.Ordinal))
            {
                await _intents.TryTransition(intent.Id, RequiresCapture, Canceled);
            }
            return await _intents.GetById(intent.Id);
        }

        // ---- Charge -------------------------------------------------------------------------------

        private async Task<FinixConfirmResult> ChargeAsync(FinixPaymentIntent intent, string source, string? fraudSessionId)
        {
            var idempotencyId = AttemptIdempotencyId(intent);
            var tags = BuildTags(intent);
            if (intent.Mode == FinixPaymentIntent.ModeHold)
            {
                FinixAuthorization authorization;
                try
                {
                    authorization = await _client.CreateAuthorizationAsync(new FinixAuthorizationRequest
                    {
                        Amount = intent.AmountCents,
                        Currency = intent.Currency,
                        Merchant = intent.MerchantId,
                        Source = source,
                        IdempotencyId = idempotencyId,
                        FraudSessionId = string.IsNullOrWhiteSpace(fraudSessionId) ? null : fraudSessionId,
                        Tags = tags,
                    }, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    return await HandleChargeExceptionAsync(intent, ex);
                }
                return await ApplyAuthorizationStateAsync(intent, authorization);
            }

            FinixTransfer transfer;
            try
            {
                transfer = await _client.CreateTransferAsync(new FinixTransferRequest
                {
                    Amount = intent.AmountCents,
                    Currency = intent.Currency,
                    Merchant = intent.MerchantId,
                    Source = source,
                    IdempotencyId = idempotencyId,
                    SupplementalFee = intent.SupplementalFeeCents > 0 ? intent.SupplementalFeeCents : null,
                    FraudSessionId = string.IsNullOrWhiteSpace(fraudSessionId) ? null : fraudSessionId,
                    Tags = tags,
                }, null, CancellationToken.None);
            }
            catch (Exception ex)
            {
                return await HandleChargeExceptionAsync(intent, ex);
            }
            return await ApplyTransferStateAsync(intent, transfer);
        }

        /// <summary>
        /// A money call threw. Only the call itself is inside the try, so a database error after a
        /// successful charge never lands here. Duplicate: fetch and apply the original. Ambiguous or
        /// unknown: stay processing. Definitive 4xx: decline path. A local error before the request
        /// (not configured, bad argument) moved no money.
        /// </summary>
        private async Task<FinixConfirmResult> HandleChargeExceptionAsync(FinixPaymentIntent intent, Exception ex)
        {
            if (ex is FinixApiException api)
            {
                if (api.IsDuplicate)
                {
                    try
                    {
                        if (intent.Mode == FinixPaymentIntent.ModeHold)
                        {
                            var original = await _client.GetAuthorizationAsync(api.DuplicateOfId!, CancellationToken.None);
                            if (ChargeMatches(intent, original.Merchant, original.Amount))
                                return await ApplyAuthorizationStateAsync(intent, original);
                        }
                        else
                        {
                            var original = await _client.GetTransferAsync(api.DuplicateOfId!, CancellationToken.None);
                            if (ChargeMatches(intent, original.Merchant, original.Amount))
                                return await ApplyTransferStateAsync(intent, original);
                        }
                    }
                    catch (Exception fetchEx)
                    {
                        _log.LogWarning(fetchEx, "Could not fetch the original of duplicate Finix charge {DuplicateOf} for intent {IntentId} tenant {TenantId}.",
                            api.DuplicateOfId, intent.Id, intent.TenantId);
                    }
                    return Unknown(intent);
                }

                if (IsDefinitiveRefusal(api))
                {
                    _log.LogInformation("Finix refused the charge for intent {IntentId} tenant {TenantId}: HTTP {Status}, code {Code}, logref {LogRef}.",
                        intent.Id, intent.TenantId, api.StatusCode, api.Code, api.LogRef);
                    var serverSide = api.StatusCode == 401 || api.StatusCode == 403 || api.StatusCode == 429;
                    if (serverSide)
                    {
                        _log.LogError("Finix refused a charge for a server-side reason (HTTP {Status}, logref {LogRef}). Check the Finix credentials and limits.",
                            api.StatusCode, api.LogRef);
                    }
                    return await DeclineAsync(intent, api.FailureCode ?? api.Code ?? ("HTTP_" + api.StatusCode), api.Message,
                        serverSide ? ProcessorRefusedMessage : null);
                }

                _log.LogWarning("Finix charge outcome unknown for intent {IntentId} tenant {TenantId}: HTTP {Status}, logref {LogRef}. Left processing.",
                    intent.Id, intent.TenantId, api.StatusCode, api.LogRef);
                return Unknown(intent);
            }

            if (ex is InvalidOperationException || ex is ArgumentException)
            {
                // Raised by FinixClient before any request is created.
                _log.LogError(ex, "Finix charge for intent {IntentId} tenant {TenantId} was not sent.", intent.Id, intent.TenantId);
                var reverted = await _intents.TryTransition(intent.Id, Processing, RequiresPaymentMethod,
                    new FinixIntentUpdate { FailureCode = "NOT_SENT", FailureMessage = Truncate(ex.Message, 500) });
                if (!reverted) return await MapCurrentAsync(intent.Id, intent.Mode);
                return new FinixConfirmResult
                {
                    PaymentIntentId = intent.Id,
                    Mode = intent.Mode,
                    Status = FinixConfirmResult.StatusFailed,
                    Error = NoResponseNotChargedMessage,
                    CanRetry = true,
                };
            }

            _log.LogError(ex, "Unexpected error during the Finix charge for intent {IntentId} tenant {TenantId}. Left processing.", intent.Id, intent.TenantId);
            return Unknown(intent);
        }

        private async Task<FinixConfirmResult> ApplyTransferStateAsync(FinixPaymentIntent intent, FinixTransfer transfer)
        {
            var state = (transfer.State ?? "").ToUpperInvariant();
            if (state == "SUCCEEDED")
            {
                var moved = await _intents.TryTransition(intent.Id, Processing, Succeeded, SucceededUpdate(transfer));
                if (!moved) return await MapCurrentAsync(intent.Id, intent.Mode);
                return new FinixConfirmResult { PaymentIntentId = intent.Id, Mode = intent.Mode, Status = FinixConfirmResult.StatusSucceeded };
            }
            if (state == "FAILED" || state == "CANCELED")
            {
                return await DeclineAsync(intent, transfer.FailureCode ?? state, transfer.FailureMessage, null);
            }

            // PENDING or UNKNOWN: the row stays processing. The transfer id is deliberately not stored
            // here (see AttemptIdempotencyId): ResolveAsync finds this attempt by its idempotency id.
            _log.LogInformation("Finix transfer {TransferId} for intent {IntentId} tenant {TenantId} is {State}. Left processing.",
                transfer.Id, intent.Id, intent.TenantId, state);
            return Unknown(intent);
        }

        private async Task<FinixConfirmResult> ApplyAuthorizationStateAsync(FinixPaymentIntent intent, FinixAuthorization authorization)
        {
            var state = (authorization.State ?? "").ToUpperInvariant();
            if (state == "SUCCEEDED" && !authorization.IsVoid)
            {
                var moved = await _intents.TryTransition(intent.Id, Processing, RequiresCapture, new FinixIntentUpdate
                {
                    FinixAuthorizationId = authorization.Id,
                    AuthorizationExpiresAt = authorization.ExpiresAt?.UtcDateTime,
                    ConfirmedAt = _utcNow(),
                    ClearFailure = true,
                });
                if (!moved) return await MapCurrentAsync(intent.Id, intent.Mode);
                return new FinixConfirmResult { PaymentIntentId = intent.Id, Mode = intent.Mode, Status = FinixConfirmResult.StatusRequiresCapture };
            }
            if (state == "FAILED" || state == "CANCELED" || authorization.IsVoid)
            {
                return await DeclineAsync(intent, authorization.FailureCode ?? (state.Length > 0 ? state : "VOID"), authorization.FailureMessage, null);
            }

            _log.LogInformation("Finix authorization {AuthorizationId} for intent {IntentId} tenant {TenantId} is {State}. Left processing.",
                authorization.Id, intent.Id, intent.TenantId, state);
            return Unknown(intent);
        }

        // True when a Finix charge is the current attempt of this intent, judged by the idempotency id
        // Finix echoes. A charge without an echoed id cannot be placed and is not used to fail an attempt.
        private static bool IsCurrentAttempt(FinixPaymentIntent intent, string? idempotencyId) =>
            !string.IsNullOrEmpty(idempotencyId) && string.Equals(idempotencyId, AttemptIdempotencyId(intent), StringComparison.Ordinal);

        /// <summary>
        /// Decline path: store the failure; cancel when the attempt cap is reached, else back to
        /// requires_payment_method so the buyer can try another card.
        /// </summary>
        private async Task<FinixConfirmResult> DeclineAsync(FinixPaymentIntent intent, string? failureCode, string? failureMessage, string? messageOverride)
        {
            var exhausted = intent.AttemptCount >= _options.MaxConfirmAttempts;
            var update = new FinixIntentUpdate
            {
                FailureCode = Truncate(string.IsNullOrWhiteSpace(failureCode) ? "DECLINED" : failureCode, 200),
                FailureMessage = Truncate(failureMessage, 500),
            };
            var moved = await _intents.TryTransition(intent.Id, Processing, exhausted ? Canceled : RequiresPaymentMethod, update);
            if (!moved) return await MapCurrentAsync(intent.Id, intent.Mode);

            var friendly = messageOverride ?? FinixFailures.FriendlyMessage(failureCode, failureMessage);
            return new FinixConfirmResult
            {
                PaymentIntentId = intent.Id,
                Mode = intent.Mode,
                Status = FinixConfirmResult.StatusFailed,
                Error = exhausted ? friendly + " " + AttemptsExhaustedMessage : friendly,
                FailureCode = update.FailureCode,
                CanRetry = !exhausted,
                AttemptsExhausted = exhausted,
            };
        }

        // ---- State machine helpers ----------------------------------------------------------------

        private async Task<FinixPaymentIntent?> LoadBySecretAsync(Guid tenantId, string? clientSecret)
        {
            var intentId = FinixIds.IntentIdFromClientSecret(clientSecret);
            if (intentId == null) return null;
            var intent = await _intents.GetForTenant(tenantId, intentId);
            if (intent == null) return null;
            var stored = Encoding.UTF8.GetBytes(intent.ClientSecret ?? "");
            var given = Encoding.UTF8.GetBytes(clientSecret!);
            return CryptographicOperations.FixedTimeEquals(stored, given) ? intent : null;
        }

        /// <summary>Step 2: a row that is not waiting for a card answers from its current state.</summary>
        private async Task<FinixConfirmResult?> CheckCurrentStatusAsync(FinixPaymentIntent intent, CancellationToken ct)
        {
            switch (intent.Status)
            {
                case RequiresPaymentMethod:
                    return null;
                case Processing:
                    var resolved = await ResolveAsync(intent, ct);
                    return Map(resolved);
                default:
                    return Map(intent);
            }
        }

        /// <summary>Step 3: compare-and-set into processing. Returns the begun row, or the answer when another request holds it.</summary>
        private async Task<(FinixPaymentIntent? Begun, FinixConfirmResult? Blocked)> BeginAttemptAsync(Guid tenantId, FinixPaymentIntent intent)
        {
            var begun = await _intents.TryBeginAttempt(tenantId, intent.Id, _options.MaxConfirmAttempts);
            if (begun != null) return (begun, null);

            var current = await _intents.GetForTenant(tenantId, intent.Id);
            if (current == null) return (null, NotFound(intent.Id));
            if (current.Status == RequiresPaymentMethod && current.AttemptCount >= _options.MaxConfirmAttempts)
            {
                await _intents.TryTransition(current.Id, RequiresPaymentMethod, Canceled);
                return (null, new FinixConfirmResult
                {
                    PaymentIntentId = current.Id,
                    Mode = current.Mode,
                    Status = FinixConfirmResult.StatusFailed,
                    Error = AttemptsExhaustedMessage,
                    CanRetry = false,
                    AttemptsExhausted = true,
                });
            }
            if (current.Status == RequiresPaymentMethod)
            {
                // Lost a race that has already finished; tell the buyer to try again.
                return (null, new FinixConfirmResult
                {
                    PaymentIntentId = current.Id,
                    Mode = current.Mode,
                    Status = FinixConfirmResult.StatusProcessing,
                    Error = StillCheckingMessage,
                });
            }
            return (null, Map(current));
        }

        private async Task<FinixConfirmResult> MapCurrentAsync(string intentId, string mode)
        {
            var current = await _intents.GetById(intentId);
            if (current == null) return NotFound(intentId);
            return Map(current);
        }

        private static FinixConfirmResult Map(FinixPaymentIntent intent)
        {
            switch (intent.Status)
            {
                case Succeeded:
                    return new FinixConfirmResult { PaymentIntentId = intent.Id, Mode = intent.Mode, Status = FinixConfirmResult.StatusSucceeded };
                case RequiresCapture:
                    return new FinixConfirmResult { PaymentIntentId = intent.Id, Mode = intent.Mode, Status = FinixConfirmResult.StatusRequiresCapture };
                case Processing:
                    return new FinixConfirmResult { PaymentIntentId = intent.Id, Mode = intent.Mode, Status = FinixConfirmResult.StatusProcessing, Error = StillCheckingMessage };
                case Canceled:
                    return new FinixConfirmResult
                    {
                        PaymentIntentId = intent.Id,
                        Mode = intent.Mode,
                        Status = FinixConfirmResult.StatusFailed,
                        Error = SessionExpiredMessage,
                        FailureCode = intent.FailureCode,
                        CanRetry = false,
                    };
                default:
                    return new FinixConfirmResult
                    {
                        PaymentIntentId = intent.Id,
                        Mode = intent.Mode,
                        Status = FinixConfirmResult.StatusFailed,
                        Error = string.IsNullOrEmpty(intent.FailureCode)
                            ? NotChargedRetryMessage
                            : FinixFailures.FriendlyMessage(intent.FailureCode, intent.FailureMessage),
                        FailureCode = intent.FailureCode,
                        CanRetry = true,
                    };
            }
        }

        private static FinixConfirmResult Unknown(FinixPaymentIntent intent) => new()
        {
            PaymentIntentId = intent.Id,
            Mode = intent.Mode,
            Status = FinixConfirmResult.StatusProcessing,
            Error = OutcomeUnknownMessage,
        };

        private static FinixConfirmResult NotFound(string? intentId) => new()
        {
            PaymentIntentId = intentId ?? "",
            Status = FinixConfirmResult.StatusNotFound,
            Error = "This payment session was not found. Start checkout again.",
        };

        private FinixIntentUpdate SucceededUpdate(FinixTransfer transfer)
        {
            var update = new FinixIntentUpdate
            {
                FinixTransferId = transfer.Id,
                ConfirmedAt = _utcNow(),
                ClearFailure = true,
            };
            var present = transfer.CardPresentDetails;
            if (present != null)
            {
                if (!string.IsNullOrWhiteSpace(present.Brand)) update.CardBrand = Truncate(present.Brand, 50);
                var masked = present.MaskedAccountNumber?.Trim();
                if (!string.IsNullOrEmpty(masked) && masked.Length >= 4) update.CardLast4 = masked.Substring(masked.Length - 4);
            }
            return update;
        }

        /// <summary>
        /// The charge Finix reports must be this intent's: same merchant (when Finix names one) and the
        /// same amount. Anything else is logged and never applied.
        /// </summary>
        private bool ChargeMatches(FinixPaymentIntent intent, string? merchant, long amount)
        {
            var merchantOk = string.IsNullOrEmpty(merchant) || string.Equals(merchant, intent.MerchantId, StringComparison.Ordinal);
            var amountOk = amount == intent.AmountCents;
            if (merchantOk && amountOk) return true;
            _log.LogWarning("Finix charge for intent {IntentId} tenant {TenantId} does not match it (merchant {Merchant}, amount {Amount} vs {Expected}). Ignored.",
                intent.Id, intent.TenantId, merchant, amount, intent.AmountCents);
            return false;
        }

        // 4xx answers that mean Finix did not take the charge. 408 (timeout) and anything else is unknown.
        private static bool IsDefinitiveRefusal(FinixApiException ex) =>
            !ex.IsAmbiguous && !ex.IsDuplicate && ex.StatusCode >= 400 && ex.StatusCode < 500 && ex.StatusCode != 408 && ex.StatusCode != 409;

        public static string AttemptIdempotencyId(FinixPaymentIntent intent) =>
            intent.Id + "-a" + intent.AttemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static Dictionary<string, string> BaseTags(FinixPaymentIntent intent) => new(StringComparer.Ordinal)
        {
            ["ridepass_intent"] = intent.Id,
            ["tenant_id"] = intent.TenantId.ToString(),
        };

        /// <summary>
        /// ridepass_intent and tenant_id, then metadata entries in insertion order while the total stays
        /// at or under 20, keys truncated to 40 characters and values to 500.
        /// </summary>
        public static Dictionary<string, string> BuildTags(FinixPaymentIntent intent)
        {
            var tags = BaseTags(intent);
            if (string.IsNullOrWhiteSpace(intent.MetadataJson)) return tags;
            try
            {
                using var doc = JsonDocument.Parse(intent.MetadataJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return tags;
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (tags.Count >= MaxTags) break;
                    var key = Truncate(property.Name, MaxTagKeyLength)!;
                    if (key.Length == 0 || tags.ContainsKey(key)) continue;
                    var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.GetRawText();
                    tags[key] = Truncate(value, MaxTagValueLength)!;
                }
            }
            catch (JsonException)
            {
                // Metadata is written by this server as a JSON object; anything else is skipped.
            }
            return tags;
        }

        private static string? Truncate(string? value, int max) =>
            value == null ? null : (value.Length <= max ? value : value.Substring(0, max));

        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }
}
