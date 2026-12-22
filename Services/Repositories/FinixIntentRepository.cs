using System.Data;
using Dapper;
using Npgsql;
using Services.Helpers.Interfaces;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace Services.Repositories
{
    /// <summary>
    /// finix_payment_intent and finix_refund (Script0320). Money is integer cents throughout.
    ///
    /// Tenant audit: GetById, GetByTransferId, GetByAuthorizationId, TryTransition, SetBuyer,
    /// ReserveRefund, CompleteRefund, FailRefund and GetRefundByReversalId are platform lookups keyed by an
    /// opaque id that belongs to exactly one row (a random 'fpi_' intent id, a Finix TR/AU/reversal id, or
    /// a refund row uuid), the same way the Stripe paths act on a purchase found by its pi_ id. Each write
    /// they make touches only that row and rows of the same intent, which share its tenant_id (refund rows
    /// copy the intent's tenant_id on insert). Lists, counts and totals are scoped by tenant_id.
    ///
    /// Lock order: every transaction that touches refunds locks the intent row first (FOR UPDATE), so
    /// reservations and refunded_cents recomputation on one payment are serialized.
    /// </summary>
    public class FinixIntentRepository : IFinixIntentRepository
    {
        private const string IntentColumns = @"
            id AS Id, tenant_id AS TenantId, mode AS Mode, amount_cents AS AmountCents, currency AS Currency,
            supplemental_fee_cents AS SupplementalFeeCents, merchant_id AS MerchantId, environment AS Environment,
            status AS Status, client_secret AS ClientSecret, receipt_email AS ReceiptEmail,
            metadata::text AS MetadataJson, buyer_identity_id AS BuyerIdentityId,
            payment_instrument_id AS PaymentInstrumentId, finix_transfer_id AS FinixTransferId,
            finix_authorization_id AS FinixAuthorizationId, attempt_count AS AttemptCount,
            captured_cents AS CapturedCents, refunded_cents AS RefundedCents, card_brand AS CardBrand,
            card_last4 AS CardLast4, failure_code AS FailureCode, failure_message AS FailureMessage,
            device_id AS DeviceId, processing_started_at AS ProcessingStartedAt,
            authorization_expires_at AS AuthorizationExpiresAt, confirmed_at AS ConfirmedAt,
            created_at AS CreatedAt, updated_at AS UpdatedAt";

        private const string RefundColumns = @"
            id AS Id, tenant_id AS TenantId, intent_id AS IntentId, idempotency_key AS IdempotencyKey,
            amount_cents AS AmountCents, attempt_count AS AttemptCount, finix_reversal_id AS FinixReversalId,
            status AS Status, failure_message AS FailureMessage, fee_credit_cents AS FeeCreditCents,
            fee_credit_settled_at AS FeeCreditSettledAt, send_started_at AS SendStartedAt,
            created_at AS CreatedAt, updated_at AS UpdatedAt";

        // Sum of what the open and succeeded refunds of one intent hold. A failed row holds nothing.
        private const string HeldRefundsSql = @"
            SELECT COALESCE(SUM(amount_cents), 0)::bigint AS HeldCents,
                   COALESCE(SUM(fee_credit_cents), 0)::bigint AS HeldFeeCreditCents
            FROM finix_refund
            WHERE intent_id = @intentId AND status IN ('pending', 'succeeded')";

        private const string RecomputeRefundedSql = @"
            UPDATE finix_payment_intent
            SET refunded_cents = (
                SELECT COALESCE(SUM(amount_cents), 0)::bigint
                FROM finix_refund
                WHERE intent_id = @intentId AND status IN ('pending', 'succeeded'))
            WHERE id = @intentId";

        private static readonly string[] Statuses = { "requires_payment_method", "processing", "requires_capture", "succeeded", "canceled" };

        private readonly IDbHelper _db;

        public FinixIntentRepository(IDbHelper db) => _db = db;

        // ---- Intents ---------------------------------------------------------------------------

        public async Task Insert(FinixPaymentIntent intent)
        {
            ArgumentNullException.ThrowIfNull(intent);
            if (intent.TenantId == Guid.Empty) throw new ArgumentException("Intent tenant is required.", nameof(intent));
            await _db.Execute(@"
                INSERT INTO finix_payment_intent
                    (id, tenant_id, mode, amount_cents, currency, supplemental_fee_cents, merchant_id, environment,
                     status, client_secret, receipt_email, metadata, buyer_identity_id, payment_instrument_id,
                     finix_transfer_id, finix_authorization_id, attempt_count, captured_cents, refunded_cents,
                     card_brand, card_last4, failure_code, failure_message, device_id)
                VALUES
                    (@Id, @TenantId, @Mode, @AmountCents, @Currency, @SupplementalFeeCents, @MerchantId, @Environment,
                     @Status, @ClientSecret, @ReceiptEmail, @MetadataJson::jsonb, @BuyerIdentityId, @PaymentInstrumentId,
                     @FinixTransferId, @FinixAuthorizationId, @AttemptCount, @CapturedCents, @RefundedCents,
                     @CardBrand, @CardLast4, @FailureCode, @FailureMessage, @DeviceId)",
                new
                {
                    intent.Id,
                    intent.TenantId,
                    intent.Mode,
                    intent.AmountCents,
                    intent.Currency,
                    intent.SupplementalFeeCents,
                    intent.MerchantId,
                    intent.Environment,
                    intent.Status,
                    intent.ClientSecret,
                    intent.ReceiptEmail,
                    MetadataJson = string.IsNullOrWhiteSpace(intent.MetadataJson) ? "{}" : intent.MetadataJson,
                    intent.BuyerIdentityId,
                    intent.PaymentInstrumentId,
                    intent.FinixTransferId,
                    intent.FinixAuthorizationId,
                    intent.AttemptCount,
                    intent.CapturedCents,
                    intent.RefundedCents,
                    intent.CardBrand,
                    intent.CardLast4,
                    intent.FailureCode,
                    intent.FailureMessage,
                    intent.DeviceId,
                });
        }

        // Platform lookup by the opaque intent id (see the class comment).
        public async Task<FinixPaymentIntent?> GetById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var rows = await _db.Query<FinixPaymentIntent>(
                $"SELECT {IntentColumns} FROM finix_payment_intent WHERE id = @id", new { id });
            return rows.FirstOrDefault();
        }

        public async Task<FinixPaymentIntent?> GetForTenant(Guid tenantId, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var rows = await _db.Query<FinixPaymentIntent>(
                $"SELECT {IntentColumns} FROM finix_payment_intent WHERE id = @id AND tenant_id = @tenantId",
                new { id, tenantId });
            return rows.FirstOrDefault();
        }

        // Platform lookup by Finix transfer id (unique, uk_finix_payment_intent_transfer).
        public async Task<FinixPaymentIntent?> GetByTransferId(string transferId)
        {
            if (string.IsNullOrEmpty(transferId)) return null;
            var rows = await _db.Query<FinixPaymentIntent>(
                $"SELECT {IntentColumns} FROM finix_payment_intent WHERE finix_transfer_id = @transferId",
                new { transferId });
            return rows.FirstOrDefault();
        }

        // Platform lookup by Finix authorization id (unique, uk_finix_payment_intent_authorization).
        public async Task<FinixPaymentIntent?> GetByAuthorizationId(string authorizationId)
        {
            if (string.IsNullOrEmpty(authorizationId)) return null;
            var rows = await _db.Query<FinixPaymentIntent>(
                $"SELECT {IntentColumns} FROM finix_payment_intent WHERE finix_authorization_id = @authorizationId",
                new { authorizationId });
            return rows.FirstOrDefault();
        }

        public async Task<FinixPaymentIntent?> TryBeginAttempt(Guid tenantId, string id, int maxAttempts)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var rows = await _db.Query<FinixPaymentIntent>($@"
                UPDATE finix_payment_intent
                SET status = 'processing',
                    attempt_count = attempt_count + 1,
                    processing_started_at = now(),
                    failure_code = NULL,
                    failure_message = NULL
                WHERE id = @id AND tenant_id = @tenantId
                  AND status = 'requires_payment_method'
                  AND attempt_count < @maxAttempts
                RETURNING {IntentColumns}",
                new { id, tenantId, maxAttempts });
            return rows.FirstOrDefault();
        }

        // Platform write keyed by the opaque intent id; compare-and-set on status.
        public async Task<bool> TryTransition(string id, string fromStatus, string toStatus, FinixIntentUpdate? update = null)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (!Statuses.Contains(fromStatus)) throw new ArgumentException("Unknown intent status.", nameof(fromStatus));
            if (!Statuses.Contains(toStatus)) throw new ArgumentException("Unknown intent status.", nameof(toStatus));

            var sets = new List<string> { "status = @toStatus" };
            var p = new DynamicParameters();
            p.Add("id", id);
            p.Add("fromStatus", fromStatus);
            p.Add("toStatus", toStatus);

            if (update != null)
            {
                AddSet(sets, p, "finix_transfer_id", "transferId", update.FinixTransferId);
                AddSet(sets, p, "finix_authorization_id", "authorizationId", update.FinixAuthorizationId);
                AddSet(sets, p, "card_brand", "cardBrand", update.CardBrand);
                AddSet(sets, p, "card_last4", "cardLast4", update.CardLast4);
                AddSet(sets, p, "device_id", "deviceId", update.DeviceId);
                if (update.CapturedCents.HasValue)
                {
                    if (update.CapturedCents.Value < 0) throw new ArgumentException("Captured amount cannot be negative.", nameof(update));
                    sets.Add("captured_cents = @capturedCents");
                    p.Add("capturedCents", update.CapturedCents.Value);
                }
                if (update.AuthorizationExpiresAt.HasValue)
                {
                    sets.Add("authorization_expires_at = @authorizationExpiresAt");
                    p.Add("authorizationExpiresAt", AsUtc(update.AuthorizationExpiresAt.Value));
                }
                if (update.ConfirmedAt.HasValue)
                {
                    sets.Add("confirmed_at = @confirmedAt");
                    p.Add("confirmedAt", AsUtc(update.ConfirmedAt.Value));
                }

                if (update.FailureCode != null) AddSet(sets, p, "failure_code", "failureCode", update.FailureCode);
                else if (update.ClearFailure) sets.Add("failure_code = NULL");
                if (update.FailureMessage != null) AddSet(sets, p, "failure_message", "failureMessage", update.FailureMessage);
                else if (update.ClearFailure) sets.Add("failure_message = NULL");
            }

            var sql = $"UPDATE finix_payment_intent SET {string.Join(", ", sets)} WHERE id = @id AND status = @fromStatus";
            var changed = await _db.Execute(sql, p);
            return changed == 1;
        }

        // Platform write keyed by the opaque intent id. Null instrument, brand or last four keep what is stored.
        public async Task SetBuyer(string id, string buyerIdentityId, string? paymentInstrumentId, string? cardBrand, string? cardLast4)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("Intent id is required.", nameof(id));
            if (string.IsNullOrEmpty(buyerIdentityId)) throw new ArgumentException("Buyer identity id is required.", nameof(buyerIdentityId));
            await _db.Execute(@"
                UPDATE finix_payment_intent
                SET buyer_identity_id = @buyerIdentityId,
                    payment_instrument_id = COALESCE(@paymentInstrumentId, payment_instrument_id),
                    card_brand = COALESCE(@cardBrand, card_brand),
                    card_last4 = COALESCE(@cardLast4, card_last4)
                WHERE id = @id",
                new { id, buyerIdentityId, paymentInstrumentId, cardBrand, cardLast4 });
        }

        // ---- Refunds ---------------------------------------------------------------------------

        public Task<FinixRefundReservation> ReserveRefund(string intentId, string idempotencyKey, long? amountCents, bool creditFee, int quietSeconds)
        {
            if (string.IsNullOrEmpty(intentId)) throw new ArgumentException("Intent id is required.", nameof(intentId));
            if (string.IsNullOrEmpty(idempotencyKey)) throw new ArgumentException("Refund key is required.", nameof(idempotencyKey));
            if (quietSeconds < 0) throw new ArgumentOutOfRangeException(nameof(quietSeconds));

            return _db.WithTransaction(async (conn, tx) =>
            {
                var intent = (await conn.QueryAsync<FinixPaymentIntent>(
                    $"SELECT {IntentColumns} FROM finix_payment_intent WHERE id = @intentId FOR UPDATE",
                    new { intentId }, tx)).FirstOrDefault();
                if (intent == null)
                {
                    throw new InvalidOperationException("This payment was not found on Finix.");
                }
                if (intent.Status != "succeeded" || string.IsNullOrEmpty(intent.FinixTransferId))
                {
                    throw new InvalidOperationException("This payment has not been captured, so there is nothing to refund.");
                }

                var existing = (await conn.QueryAsync<FinixRefund>(
                    $"SELECT {RefundColumns} FROM finix_refund WHERE intent_id = @intentId AND idempotency_key = @idempotencyKey FOR UPDATE",
                    new { intentId, idempotencyKey }, tx)).FirstOrDefault();

                if (existing != null)
                {
                    if (existing.Status == FinixRefund.StatusSucceeded
                        || (existing.Status == FinixRefund.StatusPending && existing.FinixReversalId != null))
                    {
                        return new FinixRefundReservation { Refund = existing, IsExisting = true };
                    }

                    if (existing.Status == FinixRefund.StatusPending)
                    {
                        // Open row: an earlier send has an unknown outcome. Grant the lease only when it was
                        // never stamped or the last send is older than the quiet period, by the database clock.
                        var leased = (await conn.QueryAsync<FinixRefund>($@"
                            UPDATE finix_refund
                            SET send_started_at = now()
                            WHERE id = @id AND status = 'pending' AND finix_reversal_id IS NULL
                              AND (send_started_at IS NULL OR send_started_at <= now() - (@quietSeconds * interval '1 second'))
                            RETURNING {RefundColumns}",
                            new { id = existing.Id, quietSeconds }, tx)).FirstOrDefault();
                        return leased != null
                            ? new FinixRefundReservation { Refund = leased, MaySend = true, IsResend = true }
                            : new FinixRefundReservation { Refund = existing };
                    }

                    // Failed row: it holds no amount, so re-check what is refundable now and re-arm it as a
                    // new attempt (new attempt number, so a new Finix idempotency id).
                    var (retryAmount, retryCredit) = await SizeRefund(conn, tx, intent, amountCents, creditFee);
                    var rearmed = (await conn.QueryAsync<FinixRefund>($@"
                        UPDATE finix_refund
                        SET attempt_count = attempt_count + 1,
                            status = 'pending',
                            finix_reversal_id = NULL,
                            failure_message = NULL,
                            send_started_at = now(),
                            amount_cents = @amount,
                            fee_credit_cents = @feeCredit
                        WHERE id = @id AND status = 'failed'
                        RETURNING {RefundColumns}",
                        new { id = existing.Id, amount = retryAmount, feeCredit = retryCredit }, tx)).Single();
                    await conn.ExecuteAsync(RecomputeRefundedSql, new { intentId }, tx);
                    return new FinixRefundReservation { Refund = rearmed, MaySend = true };
                }

                var (amount, feeCredit) = await SizeRefund(conn, tx, intent, amountCents, creditFee);
                var inserted = (await conn.QueryAsync<FinixRefund>($@"
                    INSERT INTO finix_refund
                        (tenant_id, intent_id, idempotency_key, amount_cents, attempt_count, status, fee_credit_cents, send_started_at)
                    VALUES
                        (@tenantId, @intentId, @idempotencyKey, @amount, 1, 'pending', @feeCredit, now())
                    RETURNING {RefundColumns}",
                    new { tenantId = intent.TenantId, intentId, idempotencyKey, amount, feeCredit }, tx)).Single();
                await conn.ExecuteAsync(RecomputeRefundedSql, new { intentId }, tx);
                return new FinixRefundReservation { Refund = inserted, MaySend = true };
            });
        }

        // Platform write keyed by the refund row id (see the class comment).
        public async Task<bool> CompleteRefund(Guid refundId, string reversalId, string status)
        {
            if (string.IsNullOrEmpty(reversalId)) throw new ArgumentException("Reversal id is required.", nameof(reversalId));
            if (status != FinixRefund.StatusPending && status != FinixRefund.StatusSucceeded)
            {
                throw new ArgumentException("A completed refund is 'pending' or 'succeeded'.", nameof(status));
            }

            try
            {
                return await _db.WithTransaction(async (conn, tx) =>
                {
                    var intentId = await LockIntentOfRefund(conn, tx, refundId);
                    if (intentId == null) return false;

                    // A succeeded row never goes back to pending when the same reversal is attached again
                    // (a late "PENDING" answer arriving after the webhook saw SUCCEEDED).
                    var changed = await conn.ExecuteAsync(@"
                        UPDATE finix_refund
                        SET finix_reversal_id = @reversalId,
                            status = CASE WHEN status = 'succeeded' AND finix_reversal_id = @reversalId THEN 'succeeded' ELSE @status END,
                            failure_message = NULL
                        WHERE id = @refundId
                          AND (finix_reversal_id IS NULL OR finix_reversal_id = @reversalId)",
                        new { refundId, reversalId, status }, tx);
                    if (changed == 0) return false;

                    await conn.ExecuteAsync(RecomputeRefundedSql, new { intentId }, tx);
                    return true;
                });
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // Another refund row already holds this reversal (uk_finix_refund_reversal). The
                // transaction was rolled back, so nothing changed.
                return false;
            }
        }

        // Platform write keyed by the refund row id (see the class comment).
        public async Task FailRefund(Guid refundId, string? failureMessage)
        {
            await _db.WithTransaction(async (conn, tx) =>
            {
                var intentId = await LockIntentOfRefund(conn, tx, refundId);
                if (intentId == null) return 0;
                var changed = await conn.ExecuteAsync(@"
                    UPDATE finix_refund
                    SET status = 'failed',
                        failure_message = @failureMessage
                    WHERE id = @refundId",
                    new { refundId, failureMessage }, tx);
                await conn.ExecuteAsync(RecomputeRefundedSql, new { intentId }, tx);
                return changed;
            });
        }

        // Platform lookup by Finix reversal id (unique, uk_finix_refund_reversal).
        public async Task<FinixRefund?> GetRefundByReversalId(string reversalId)
        {
            if (string.IsNullOrEmpty(reversalId)) return null;
            var rows = await _db.Query<FinixRefund>(
                $"SELECT {RefundColumns} FROM finix_refund WHERE finix_reversal_id = @reversalId",
                new { reversalId });
            return rows.FirstOrDefault();
        }

        public async Task<List<FinixRefund>> ListRefunds(Guid tenantId, string intentId)
        {
            if (string.IsNullOrEmpty(intentId)) return new List<FinixRefund>();
            var rows = await _db.Query<FinixRefund>($@"
                SELECT {RefundColumns} FROM finix_refund
                WHERE tenant_id = @tenantId AND intent_id = @intentId
                ORDER BY created_at, id",
                new { tenantId, intentId });
            return rows.ToList();
        }

        // ---- Tenant totals ---------------------------------------------------------------------

        public async Task<FinixInFlightCounts> CountInFlight(Guid tenantId)
        {
            var rows = await _db.Query<FinixInFlightCounts>(@"
                SELECT
                    (COUNT(*) FILTER (WHERE status = 'processing'))::int AS ProcessingIntents,
                    (COUNT(*) FILTER (WHERE status = 'requires_capture'))::int AS OpenHolds,
                    (COUNT(*) FILTER (WHERE status = 'requires_payment_method' AND created_at > now() - interval '2 hours'))::int AS UnconfirmedRecent
                FROM finix_payment_intent
                WHERE tenant_id = @tenantId",
                new { tenantId });
            return rows.FirstOrDefault() ?? new FinixInFlightCounts();
        }

        public async Task<long> OutstandingFeeCreditCents(Guid tenantId)
        {
            var rows = await _db.Query<long>(@"
                SELECT COALESCE(SUM(fee_credit_cents), 0)::bigint
                FROM finix_refund
                WHERE tenant_id = @tenantId AND status = 'succeeded' AND fee_credit_settled_at IS NULL",
                new { tenantId });
            return rows.FirstOrDefault();
        }

        public Task<int> SettleFeeCredits(Guid tenantId) =>
            _db.Execute(@"
                UPDATE finix_refund
                SET fee_credit_settled_at = now()
                WHERE tenant_id = @tenantId AND status = 'succeeded'
                  AND fee_credit_settled_at IS NULL AND fee_credit_cents > 0",
                new { tenantId });

        public async Task<FinixTenantSummary> Summarize(Guid tenantId, DateTime fromUtc, DateTime toUtc)
        {
            var rows = await _db.Query<FinixTenantSummary>(@"
                WITH sales AS (
                    SELECT id, CASE WHEN mode = 'hold' THEN captured_cents ELSE amount_cents END AS charged_cents,
                           supplemental_fee_cents, refunded_cents
                    FROM finix_payment_intent
                    WHERE tenant_id = @tenantId AND status = 'succeeded'
                      AND confirmed_at >= @fromUtc AND confirmed_at < @toUtc
                )
                SELECT
                    (SELECT COUNT(*) FROM sales)::int AS SaleCount,
                    (SELECT COALESCE(SUM(charged_cents), 0) FROM sales)::bigint AS GrossCents,
                    (SELECT COALESCE(SUM(supplemental_fee_cents), 0) FROM sales)::bigint AS SupplementalFeeCents,
                    (SELECT COALESCE(SUM(refunded_cents), 0) FROM sales)::bigint AS RefundedCents,
                    (SELECT COALESCE(SUM(r.fee_credit_cents), 0)
                       FROM finix_refund r JOIN sales s ON s.id = r.intent_id
                       WHERE r.tenant_id = @tenantId AND r.status IN ('pending', 'succeeded'))::bigint AS FeeCreditCents,
                    (SELECT COALESCE(SUM(fee_credit_cents), 0)
                       FROM finix_refund
                       WHERE tenant_id = @tenantId AND status = 'succeeded' AND fee_credit_settled_at IS NULL)::bigint AS OutstandingFeeCreditCents",
                new { tenantId, fromUtc = AsUtc(fromUtc), toUtc = AsUtc(toUtc) });
            return rows.FirstOrDefault() ?? new FinixTenantSummary();
        }

        // ---- Helpers ---------------------------------------------------------------------------

        /// <summary>
        /// Amount and platform fee credit for a refund of <paramref name="intent"/>, given what the other
        /// open and succeeded refunds already hold. Runs inside the caller's transaction with the intent
        /// row locked. Throws InvalidOperationException when nothing or not enough is refundable.
        /// </summary>
        private static async Task<(long Amount, long FeeCredit)> SizeRefund(IDbConnection conn, IDbTransaction tx, FinixPaymentIntent intent, long? amountCents, bool creditFee)
        {
            var held = (await conn.QueryAsync<HeldRefunds>(HeldRefundsSql, new { intentId = intent.Id }, tx)).Single();
            var charged = intent.ChargedCents;
            var refundable = charged - held.HeldCents;
            var amount = amountCents ?? refundable;

            if (refundable <= 0 && amountCents == null)
            {
                throw new InvalidOperationException("This payment has already been fully refunded.");
            }
            if (amount <= 0)
            {
                throw new InvalidOperationException("Refund amount must be greater than zero.");
            }
            if (amount > refundable)
            {
                throw new InvalidOperationException($"Refund of {amount} cents is more than the {(refundable < 0 ? 0 : refundable)} cents still refundable on this payment.");
            }

            long feeCredit = 0;
            if (creditFee && intent.SupplementalFeeCents > 0 && charged > 0)
            {
                var remainingFee = intent.SupplementalFeeCents - held.HeldFeeCreditCents;
                if (remainingFee < 0) remainingFee = 0;
                if (amount == refundable)
                {
                    feeCredit = remainingFee;
                }
                else
                {
                    // Integer division, widened so fee * amount cannot overflow.
                    var proportional = (long)((Int128)intent.SupplementalFeeCents * amount / charged);
                    feeCredit = Math.Min(remainingFee, proportional);
                }
            }
            return (amount, feeCredit);
        }

        /// <summary>Locks the intent of a refund row (FOR UPDATE) and returns its id, or null when the refund does not exist.</summary>
        private static async Task<string?> LockIntentOfRefund(IDbConnection conn, IDbTransaction tx, Guid refundId)
        {
            var intentId = (await conn.QueryAsync<string>(
                "SELECT intent_id FROM finix_refund WHERE id = @refundId", new { refundId }, tx)).FirstOrDefault();
            if (intentId == null) return null;
            await conn.ExecuteAsync("SELECT 1 FROM finix_payment_intent WHERE id = @intentId FOR UPDATE", new { intentId }, tx);
            return intentId;
        }

        private static void AddSet(List<string> sets, DynamicParameters p, string column, string parameter, string? value)
        {
            if (value == null) return;
            sets.Add($"{column} = @{parameter}");
            p.Add(parameter, value);
        }

        // Npgsql requires UTC for timestamptz parameters; an Unspecified value is taken to be UTC.
        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        private sealed class HeldRefunds
        {
            public long HeldCents { get; set; }
            public long HeldFeeCreditCents { get; set; }
        }
    }
}
