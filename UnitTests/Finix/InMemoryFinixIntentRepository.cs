using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace UnitTests.Finix
{
    /// <summary>
    /// In-memory IFinixIntentRepository that mirrors the SQL semantics of FinixIntentRepository
    /// (compare-and-set transitions, the refund reservation and send lease, the unique reversal id,
    /// refunded_cents recomputation, the refund sizing and fee credit math). The send lease uses the
    /// same clock the test gives the provider, so a test can step past RefundQuietSeconds. Every read
    /// returns a copy, the way a database read does.
    /// </summary>
    public sealed class InMemoryFinixIntentRepository : IFinixIntentRepository
    {
        private static readonly string[] Statuses = { "requires_payment_method", "processing", "requires_capture", "succeeded", "canceled" };

        private readonly object _gate = new();
        private readonly Func<DateTime> _clock;
        private readonly Dictionary<string, FinixPaymentIntent> _intents = new(StringComparer.Ordinal);
        private readonly List<FinixRefund> _refunds = new();
        private long _sequence;

        // Optional random first 8 bytes of every generated id. The sandbox tests need ids that are unique
        // across runs, because Finix idempotency ids (built from refund ids) are global to the application.
        private readonly byte[]? _idPrefix;

        public InMemoryFinixIntentRepository(Func<DateTime> clock, bool randomIdPrefix = false)
        {
            _clock = clock;
            if (randomIdPrefix) _idPrefix = Guid.NewGuid().ToByteArray().Take(8).ToArray();
        }

        public int CompleteRefundCalls { get; private set; }
        public int FailRefundCalls { get; private set; }
        public int ReserveRefundCalls { get; private set; }

        /// <summary>Runs inside CompleteRefund before it changes anything (to simulate a racing writer).</summary>
        public Action<Guid, string>? BeforeCompleteRefund { get; set; }

        // ---- test helpers --------------------------------------------------------------------------

        public FinixPaymentIntent Raw(string id)
        {
            lock (_gate) return Copy(_intents[id]);
        }

        public List<FinixRefund> AllRefunds()
        {
            lock (_gate) return _refunds.Select(Copy).ToList();
        }

        public void Put(FinixPaymentIntent intent)
        {
            lock (_gate)
            {
                if (intent.CreatedAt == default) intent.CreatedAt = _clock();
                if (intent.UpdatedAt == default) intent.UpdatedAt = intent.CreatedAt;
                _intents[intent.Id] = Copy(intent);
            }
        }

        public void PutRefund(FinixRefund refund)
        {
            lock (_gate)
            {
                if (refund.Id == Guid.Empty) refund.Id = NextGuid();
                if (refund.CreatedAt == default) refund.CreatedAt = _clock();
                _refunds.Add(Copy(refund));
                Recompute(refund.IntentId);
            }
        }

        // ---- intents -------------------------------------------------------------------------------

        public Task Insert(FinixPaymentIntent intent)
        {
            ArgumentNullException.ThrowIfNull(intent);
            if (intent.TenantId == Guid.Empty) throw new ArgumentException("Intent tenant is required.", nameof(intent));
            lock (_gate)
            {
                if (_intents.ContainsKey(intent.Id)) throw new InvalidOperationException("duplicate key value violates unique constraint");
                var copy = Copy(intent);
                copy.CreatedAt = _clock();
                copy.UpdatedAt = copy.CreatedAt;
                _intents[copy.Id] = copy;
            }
            return Task.CompletedTask;
        }

        public Task<FinixPaymentIntent?> GetById(string id)
        {
            lock (_gate) return Task.FromResult(id != null && _intents.TryGetValue(id, out var i) ? Copy(i) : null);
        }

        public Task<FinixPaymentIntent?> GetForTenant(Guid tenantId, string id)
        {
            lock (_gate) return Task.FromResult(id != null && _intents.TryGetValue(id, out var i) && i.TenantId == tenantId ? Copy(i) : null);
        }

        public Task<FinixPaymentIntent?> GetByTransferId(string transferId)
        {
            lock (_gate) return Task.FromResult(_intents.Values.Where(i => i.FinixTransferId == transferId && transferId != null).Select(Copy).FirstOrDefault());
        }

        public Task<FinixPaymentIntent?> GetByAuthorizationId(string authorizationId)
        {
            lock (_gate) return Task.FromResult(_intents.Values.Where(i => i.FinixAuthorizationId == authorizationId && authorizationId != null).Select(Copy).FirstOrDefault());
        }

        public Task<FinixPaymentIntent?> TryBeginAttempt(Guid tenantId, string id, int maxAttempts)
        {
            lock (_gate)
            {
                if (!_intents.TryGetValue(id, out var i) || i.TenantId != tenantId || i.Status != "requires_payment_method" || i.AttemptCount >= maxAttempts)
                {
                    return Task.FromResult<FinixPaymentIntent?>(null);
                }
                i.Status = "processing";
                i.AttemptCount++;
                i.ProcessingStartedAt = _clock();
                i.FailureCode = null;
                i.FailureMessage = null;
                i.UpdatedAt = _clock();
                return Task.FromResult<FinixPaymentIntent?>(Copy(i));
            }
        }

        public Task<bool> TryTransition(string id, string fromStatus, string toStatus, FinixIntentUpdate? update = null)
        {
            if (!Statuses.Contains(fromStatus)) throw new ArgumentException("Unknown intent status.", nameof(fromStatus));
            if (!Statuses.Contains(toStatus)) throw new ArgumentException("Unknown intent status.", nameof(toStatus));
            lock (_gate)
            {
                if (!_intents.TryGetValue(id, out var i) || i.Status != fromStatus) return Task.FromResult(false);
                i.Status = toStatus;
                if (update != null)
                {
                    if (update.FinixTransferId != null)
                    {
                        if (_intents.Values.Any(o => o.Id != i.Id && o.FinixTransferId == update.FinixTransferId))
                            throw new InvalidOperationException("duplicate key value violates unique constraint uk_finix_payment_intent_transfer");
                        i.FinixTransferId = update.FinixTransferId;
                    }
                    if (update.FinixAuthorizationId != null) i.FinixAuthorizationId = update.FinixAuthorizationId;
                    if (update.CardBrand != null) i.CardBrand = update.CardBrand;
                    if (update.CardLast4 != null) i.CardLast4 = update.CardLast4;
                    if (update.DeviceId != null) i.DeviceId = update.DeviceId;
                    if (update.CapturedCents.HasValue) i.CapturedCents = update.CapturedCents.Value;
                    if (update.AuthorizationExpiresAt.HasValue) i.AuthorizationExpiresAt = update.AuthorizationExpiresAt;
                    if (update.ConfirmedAt.HasValue) i.ConfirmedAt = update.ConfirmedAt;
                    if (update.FailureCode != null) i.FailureCode = update.FailureCode;
                    else if (update.ClearFailure) i.FailureCode = null;
                    if (update.FailureMessage != null) i.FailureMessage = update.FailureMessage;
                    else if (update.ClearFailure) i.FailureMessage = null;
                }
                i.UpdatedAt = _clock();
                return Task.FromResult(true);
            }
        }

        public Task SetBuyer(string id, string buyerIdentityId, string? paymentInstrumentId, string? cardBrand, string? cardLast4)
        {
            if (string.IsNullOrEmpty(buyerIdentityId)) throw new ArgumentException("Buyer identity id is required.", nameof(buyerIdentityId));
            lock (_gate)
            {
                if (_intents.TryGetValue(id, out var i))
                {
                    i.BuyerIdentityId = buyerIdentityId;
                    i.PaymentInstrumentId = paymentInstrumentId ?? i.PaymentInstrumentId;
                    i.CardBrand = cardBrand ?? i.CardBrand;
                    i.CardLast4 = cardLast4 ?? i.CardLast4;
                }
            }
            return Task.CompletedTask;
        }

        // ---- refunds -------------------------------------------------------------------------------

        public Task<FinixRefundReservation> ReserveRefund(string intentId, string idempotencyKey, long? amountCents, bool creditFee, int quietSeconds)
        {
            if (string.IsNullOrEmpty(idempotencyKey)) throw new ArgumentException("Refund key is required.", nameof(idempotencyKey));
            lock (_gate)
            {
                ReserveRefundCalls++;
                if (!_intents.TryGetValue(intentId, out var intent)) throw new InvalidOperationException("This payment was not found on Finix.");
                if (intent.Status != "succeeded" || string.IsNullOrEmpty(intent.FinixTransferId))
                    throw new InvalidOperationException("This payment has not been captured, so there is nothing to refund.");

                var now = _clock();
                var existing = _refunds.FirstOrDefault(r => r.IntentId == intentId && r.IdempotencyKey == idempotencyKey);
                if (existing != null)
                {
                    if (existing.Status == FinixRefund.StatusSucceeded || (existing.Status == FinixRefund.StatusPending && existing.FinixReversalId != null))
                        return Task.FromResult(new FinixRefundReservation { Refund = Copy(existing), IsExisting = true });

                    if (existing.Status == FinixRefund.StatusPending)
                    {
                        if (existing.SendStartedAt == null || existing.SendStartedAt.Value <= now.AddSeconds(-quietSeconds))
                        {
                            existing.SendStartedAt = now;
                            return Task.FromResult(new FinixRefundReservation { Refund = Copy(existing), MaySend = true, IsResend = true });
                        }
                        return Task.FromResult(new FinixRefundReservation { Refund = Copy(existing) });
                    }

                    var (retryAmount, retryCredit) = SizeRefund(intent, amountCents, creditFee);
                    existing.AttemptCount++;
                    existing.Status = FinixRefund.StatusPending;
                    existing.FinixReversalId = null;
                    existing.FailureMessage = null;
                    existing.SendStartedAt = now;
                    existing.AmountCents = retryAmount;
                    existing.FeeCreditCents = retryCredit;
                    Recompute(intentId);
                    return Task.FromResult(new FinixRefundReservation { Refund = Copy(existing), MaySend = true });
                }

                var (amount, feeCredit) = SizeRefund(intent, amountCents, creditFee);
                var row = new FinixRefund
                {
                    Id = NextGuid(),
                    TenantId = intent.TenantId,
                    IntentId = intentId,
                    IdempotencyKey = idempotencyKey,
                    AmountCents = amount,
                    AttemptCount = 1,
                    Status = FinixRefund.StatusPending,
                    FeeCreditCents = feeCredit,
                    SendStartedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                _refunds.Add(row);
                Recompute(intentId);
                return Task.FromResult(new FinixRefundReservation { Refund = Copy(row), MaySend = true });
            }
        }

        public Task<bool> CompleteRefund(Guid refundId, string reversalId, string status)
        {
            if (string.IsNullOrEmpty(reversalId)) throw new ArgumentException("Reversal id is required.", nameof(reversalId));
            if (status != FinixRefund.StatusPending && status != FinixRefund.StatusSucceeded)
                throw new ArgumentException("A completed refund is 'pending' or 'succeeded'.", nameof(status));
            BeforeCompleteRefund?.Invoke(refundId, reversalId);
            lock (_gate)
            {
                CompleteRefundCalls++;
                var row = _refunds.FirstOrDefault(r => r.Id == refundId);
                if (row == null) return Task.FromResult(false);
                if (row.FinixReversalId != null && row.FinixReversalId != reversalId) return Task.FromResult(false);
                if (_refunds.Any(r => r.Id != refundId && r.FinixReversalId == reversalId)) return Task.FromResult(false);   // unique violation
                var keepSucceeded = row.Status == FinixRefund.StatusSucceeded && row.FinixReversalId == reversalId;
                row.FinixReversalId = reversalId;
                row.Status = keepSucceeded ? FinixRefund.StatusSucceeded : status;
                row.FailureMessage = null;
                row.UpdatedAt = _clock();
                Recompute(row.IntentId);
                return Task.FromResult(true);
            }
        }

        public Task FailRefund(Guid refundId, string? failureMessage)
        {
            lock (_gate)
            {
                FailRefundCalls++;
                var row = _refunds.FirstOrDefault(r => r.Id == refundId);
                if (row != null)
                {
                    row.Status = FinixRefund.StatusFailed;
                    row.FailureMessage = failureMessage;
                    row.UpdatedAt = _clock();
                    Recompute(row.IntentId);
                }
            }
            return Task.CompletedTask;
        }

        public Task<FinixRefund?> GetRefundByReversalId(string reversalId)
        {
            lock (_gate) return Task.FromResult(_refunds.Where(r => r.FinixReversalId == reversalId && reversalId != null).Select(Copy).FirstOrDefault());
        }

        public Task<List<FinixRefund>> ListRefunds(Guid tenantId, string intentId)
        {
            lock (_gate)
            {
                return Task.FromResult(_refunds
                    .Where(r => r.TenantId == tenantId && r.IntentId == intentId)
                    .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
                    .Select(Copy).ToList());
            }
        }

        public Task<FinixInFlightCounts> CountInFlight(Guid tenantId)
        {
            lock (_gate)
            {
                var rows = _intents.Values.Where(i => i.TenantId == tenantId).ToList();
                return Task.FromResult(new FinixInFlightCounts
                {
                    ProcessingIntents = rows.Count(i => i.Status == "processing"),
                    OpenHolds = rows.Count(i => i.Status == "requires_capture"),
                    UnconfirmedRecent = rows.Count(i => i.Status == "requires_payment_method" && i.CreatedAt > _clock().AddHours(-2)),
                });
            }
        }

        public Task<long> OutstandingFeeCreditCents(Guid tenantId)
        {
            lock (_gate)
            {
                return Task.FromResult(_refunds
                    .Where(r => r.TenantId == tenantId && r.Status == FinixRefund.StatusSucceeded && r.FeeCreditSettledAt == null)
                    .Sum(r => r.FeeCreditCents));
            }
        }

        public Task<int> SettleFeeCredits(Guid tenantId)
        {
            lock (_gate)
            {
                var n = 0;
                foreach (var r in _refunds.Where(r => r.TenantId == tenantId && r.Status == FinixRefund.StatusSucceeded && r.FeeCreditSettledAt == null && r.FeeCreditCents > 0))
                {
                    r.FeeCreditSettledAt = _clock();
                    n++;
                }
                return Task.FromResult(n);
            }
        }

        public Task<FinixTenantSummary> Summarize(Guid tenantId, DateTime fromUtc, DateTime toUtc) =>
            throw new NotSupportedException("Summarize is SQL only and is not unit tested.");

        // ---- helpers (mirror FinixIntentRepository.SizeRefund) --------------------------------------

        private (long Amount, long FeeCredit) SizeRefund(FinixPaymentIntent intent, long? amountCents, bool creditFee)
        {
            var heldRows = _refunds.Where(r => r.IntentId == intent.Id && (r.Status == FinixRefund.StatusPending || r.Status == FinixRefund.StatusSucceeded)).ToList();
            var heldCents = heldRows.Sum(r => r.AmountCents);
            var heldFee = heldRows.Sum(r => r.FeeCreditCents);
            var charged = intent.ChargedCents;
            var refundable = charged - heldCents;
            var amount = amountCents ?? refundable;
            if (refundable <= 0 && amountCents == null) throw new InvalidOperationException("This payment has already been fully refunded.");
            if (amount <= 0) throw new InvalidOperationException("Refund amount must be greater than zero.");
            if (amount > refundable)
                throw new InvalidOperationException($"Refund of {amount} cents is more than the {(refundable < 0 ? 0 : refundable)} cents still refundable on this payment.");
            long feeCredit = 0;
            if (creditFee && intent.SupplementalFeeCents > 0 && charged > 0)
            {
                var remainingFee = intent.SupplementalFeeCents - heldFee;
                if (remainingFee < 0) remainingFee = 0;
                feeCredit = amount == refundable
                    ? remainingFee
                    : Math.Min(remainingFee, (long)((Int128)intent.SupplementalFeeCents * amount / charged));
            }
            return (amount, feeCredit);
        }

        private void Recompute(string intentId)
        {
            if (_intents.TryGetValue(intentId, out var i))
            {
                i.RefundedCents = _refunds.Where(r => r.IntentId == intentId && (r.Status == FinixRefund.StatusPending || r.Status == FinixRefund.StatusSucceeded)).Sum(r => r.AmountCents);
            }
        }

        // Increasing ids so "oldest first, then id" ordering is deterministic when the clock is frozen.
        private Guid NextGuid()
        {
            var n = Interlocked.Increment(ref _sequence);
            var bytes = new byte[16];
            _idPrefix?.CopyTo(bytes, 0);
            BitConverter.GetBytes(n).CopyTo(bytes, 8);
            Array.Reverse(bytes, 8, 8);
            return new Guid(bytes);
        }

        private static FinixPaymentIntent Copy(FinixPaymentIntent i) => (FinixPaymentIntent)MemberwiseCopy(i);
        private static FinixRefund Copy(FinixRefund r) => (FinixRefund)MemberwiseCopy(r);

        private static object MemberwiseCopy(object o) =>
            typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(o, null)!;
    }
}
