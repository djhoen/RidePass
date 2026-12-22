using Services.Repositories.Data.PaymentData;

namespace Services.Repositories.Interfaces
{
    /// <summary>
    /// finix_payment_intent and finix_refund (Script0320). Lookups by an opaque Finix-side id (intent id,
    /// transfer id, authorization id, reversal id) are platform lookups: each id belongs to exactly one
    /// row, the same way the Stripe paths look a purchase up by its pi_ id, and every write that follows
    /// is keyed by that row's own tenant_id. Everything listed or counted per tenant takes the tenant id.
    /// </summary>
    public interface IFinixIntentRepository
    {
        Task Insert(FinixPaymentIntent intent);
        // Lookup by the opaque intent id, as the Stripe paths do with a pi_ id. Used by id-keyed provider calls.
        Task<FinixPaymentIntent?> GetById(string id);
        Task<FinixPaymentIntent?> GetForTenant(Guid tenantId, string id);
        Task<FinixPaymentIntent?> GetByTransferId(string transferId);
        Task<FinixPaymentIntent?> GetByAuthorizationId(string authorizationId);

        // Compare-and-set requires_payment_method -> processing, attempt_count + 1, processing_started_at = now(),
        // failure fields cleared. Only when attempt_count < maxAttempts. Null when the row was not in that state.
        Task<FinixPaymentIntent?> TryBeginAttempt(Guid tenantId, string id, int maxAttempts);
        // Compare-and-set on status. Returns false when the row was not in fromStatus.
        Task<bool> TryTransition(string id, string fromStatus, string toStatus, FinixIntentUpdate? update = null);
        Task SetBuyer(string id, string buyerIdentityId, string? paymentInstrumentId, string? cardBrand, string? cardLast4);

        // One transaction, intent row locked FOR UPDATE. quietSeconds is the send lease length
        // (FinixOptions.RefundQuietSeconds). The lease is stamped and compared with the database clock.
        // amountCents null means "everything still refundable". Throws InvalidOperationException when the
        // intent is missing, not refundable, or the amount is more than is still refundable.
        Task<FinixRefundReservation> ReserveRefund(string intentId, string idempotencyKey, long? amountCents, bool creditFee, int quietSeconds);
        // Attaches the reversal and sets status 'pending' or 'succeeded' (also revives a 'failed' row). Clears failure_message.
        // Returns false, changing nothing, when the row already holds a DIFFERENT reversal id or another row already holds this one.
        Task<bool> CompleteRefund(Guid refundId, string reversalId, string status);
        Task FailRefund(Guid refundId, string? failureMessage);
        Task<FinixRefund?> GetRefundByReversalId(string reversalId);
        // Every refund row of the intent in every status, oldest first.
        Task<List<FinixRefund>> ListRefunds(Guid tenantId, string intentId);

        // ProcessingIntents, OpenHolds, UnconfirmedRecent (created in the last 2 hours).
        Task<FinixInFlightCounts> CountInFlight(Guid tenantId);
        Task<long> OutstandingFeeCreditCents(Guid tenantId);
        // Marks this tenant's unsettled, succeeded fee credits settled. Returns rows changed.
        Task<int> SettleFeeCredits(Guid tenantId);
        Task<FinixTenantSummary> Summarize(Guid tenantId, DateTime fromUtc, DateTime toUtc);
    }
}
