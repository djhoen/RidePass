using System.Text.Json;
using Services.Notifications;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace webapi.Payments.Finix
{
    /// <summary>
    /// Acts on a verified Finix webhook delivery. The payload is only a poke: every money-bearing resource
    /// is re-fetched from the Finix API by id and that fresh copy is what gets applied, so deliveries that
    /// arrive out of order cannot move state backwards.
    ///
    /// Tenant audit: a webhook has no tenant context. Every lookup here is by a Finix id (transfer,
    /// reversal, authorization, dispute transfer, merchant, onboarding form) or a RidePass intent id that
    /// belongs to exactly one row, and every write that follows is keyed by that row's own tenant_id
    /// (refund rows by their id within the intent's tenant, disputes and notifications by the intent's
    /// tenant id). Nothing is listed across tenants.
    ///
    /// Any exception propagates to the controller, which marks the event failed and answers 500 so Finix
    /// retries. Every step is idempotent, so a retry is safe.
    /// </summary>
    public sealed class FinixWebhookProcessor
    {
        private const string RidepassIntentTag = "ridepass_intent";

        private readonly IFinixClient _client;
        private readonly IFinixIntentRepository _intents;
        private readonly FinixConfirmService _confirm;
        private readonly IStripePurchaseFinalizer _finalizer;
        private readonly FinixOnboardingService _onboarding;
        private readonly IDisputeRepository _disputes;
        private readonly INotificationService _notifications;
        private readonly ILogger<FinixWebhookProcessor> _log;

        public FinixWebhookProcessor(IFinixClient client, IFinixIntentRepository intents, FinixConfirmService confirm,
            IStripePurchaseFinalizer finalizer, FinixOnboardingService onboarding, IDisputeRepository disputes,
            INotificationService notifications, ILogger<FinixWebhookProcessor> log)
        {
            _client = client;
            _intents = intents;
            _confirm = confirm;
            _finalizer = finalizer;
            _onboarding = onboarding;
            _disputes = disputes;
            _notifications = notifications;
            _log = log;
        }

        public async Task ProcessAsync(FinixWebhookEnvelope envelope, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(envelope);
            var entity = (envelope.Entity ?? "").Trim().ToLowerInvariant();
            switch (entity)
            {
                case "transfer":
                    foreach (var id in EmbeddedIds(envelope.Embedded, "transfers"))
                        await HandleTransferAsync(id, ct);
                    break;
                case "authorization":
                    foreach (var id in EmbeddedIds(envelope.Embedded, "authorizations"))
                    {
                        var authorization = await _client.GetAuthorizationAsync(id, ct);
                        await _confirm.ApplyAuthorizationAsync(authorization, ct);
                    }
                    break;
                case "merchant":
                    foreach (var id in EmbeddedIds(envelope.Embedded, "merchants"))
                        await _onboarding.SyncMerchantAsync(id, ct);
                    break;
                case "onboarding_form":
                    foreach (var id in EmbeddedIds(envelope.Embedded, "onboarding_forms"))
                        await _onboarding.SyncFormAsync(id, ct);
                    break;
                case "dispute":
                    foreach (var id in EmbeddedIds(envelope.Embedded, "disputes"))
                        await HandleDisputeAsync(id, ct);
                    break;
                default:
                    _log.LogInformation("Finix webhook {EventId} for entity {Entity} type {Type}: no action.",
                        envelope.Id, envelope.Entity, envelope.Type);
                    break;
            }
        }

        // ---- transfers -------------------------------------------------------------------------------

        private async Task HandleTransferAsync(string transferId, CancellationToken ct)
        {
            var transfer = await _client.GetTransferAsync(transferId, ct);
            if (string.Equals(transfer.Type, "REVERSAL", StringComparison.OrdinalIgnoreCase))
            {
                await HandleReversalAsync(transfer);
                return;
            }

            var intent = await _confirm.ApplyTransferAsync(transfer, ct);
            if (intent != null && intent.Status == "succeeded" && intent.Mode == FinixPaymentIntent.ModeSale)
            {
                // Idempotent. Also covers a crash between the charge and its synchronous finalization.
                await _finalizer.ProcessPaymentIntentAsync(intent.Id, "payment_intent.succeeded", ct);
            }
        }

        // "Reversal events" in the design. The reversal has already been re-fetched from Finix.
        private async Task HandleReversalAsync(FinixTransfer reversal)
        {
            var state = (reversal.State ?? "").ToUpperInvariant();

            // 1. A refund row already holds this reversal (platform lookup by a reversal id unique to one row).
            var row = await _intents.GetRefundByReversalId(reversal.Id);
            if (row != null)
            {
                await ApplyToHeldRefundAsync(row, reversal, state);
                return;
            }

            // 2. Nobody holds it: the reversal of a send that never got an answer, or one made outside
            //    RidePass. Find the intent by the parent transfer (unique to one intent), else by tag.
            FinixPaymentIntent? intent = null;
            if (!string.IsNullOrEmpty(reversal.ParentTransfer))
            {
                intent = await _intents.GetByTransferId(reversal.ParentTransfer);
            }
            if (intent == null && reversal.Tags != null
                && reversal.Tags.TryGetValue(RidepassIntentTag, out var tagged) && FinixIds.IsFinixIntent(tagged))
            {
                var byTag = await _intents.GetById(tagged);
                if (byTag != null)
                {
                    // A tag is only a label: trust it only when the intent's own transfer is this
                    // reversal's parent, so a reversal of some other payment cannot land on this intent.
                    if (string.IsNullOrEmpty(reversal.ParentTransfer) || byTag.FinixTransferId != reversal.ParentTransfer)
                    {
                        _log.LogWarning("Finix reversal {ReversalId} is tagged with intent {IntentId} tenant {TenantId}, but its parent {Parent} is not that intent's transfer {Transfer}; ignored.",
                            reversal.Id, byTag.Id, byTag.TenantId, reversal.ParentTransfer ?? "(none)", byTag.FinixTransferId ?? "(none)");
                        return;
                    }
                    intent = byTag;
                }
            }
            if (intent == null)
            {
                _log.LogInformation("Finix reversal {ReversalId} of transfer {Parent} is not a RidePass payment; ignored.",
                    reversal.Id, reversal.ParentTransfer ?? "(none)");
                return;
            }

            // 3. A failed or canceled reversal moved no money. An open row, if any, is settled by the next retry.
            if (!FinixRefundMatcher.IsLive(reversal))
            {
                _log.LogInformation("Finix reversal {ReversalId} on intent {IntentId} tenant {TenantId} is {State} and held by no refund; no change.",
                    reversal.Id, intent.Id, intent.TenantId, state);
                return;
            }

            // 4. The same matcher the refund retry uses, over this intent's refund rows (scoped by its tenant).
            var refunds = await _intents.ListRefunds(intent.TenantId, intent.Id);
            var match = FinixRefundMatcher.Match(refunds, new[] { reversal })
                .FirstOrDefault(m => m.Reversal.Id == reversal.Id);
            if (match != null)
            {
                var status = state == "SUCCEEDED" ? FinixRefund.StatusSucceeded : FinixRefund.StatusPending;
                var attached = await _intents.CompleteRefund(match.RefundId, reversal.Id, status);
                if (attached)
                {
                    _log.LogInformation("Finix reversal {ReversalId} attached to refund {RefundId} on intent {IntentId} tenant {TenantId} by rule {Rule}, status {Status}.",
                        reversal.Id, match.RefundId, intent.Id, intent.TenantId, match.Rule, status);
                }
                else
                {
                    // Another delivery or the refund call attached it first.
                    var holder = await _intents.GetRefundByReversalId(reversal.Id);
                    _log.LogInformation("Finix reversal {ReversalId} on intent {IntentId} tenant {TenantId} was not attached to refund {RefundId}; now held by {Holder}.",
                        reversal.Id, intent.Id, intent.TenantId, match.RefundId, holder?.Id.ToString() ?? "(none)");
                }
                return;
            }

            // 5. Nothing RidePass sent explains this reversal: change nothing, raise it to super admins.
            var amount = FormatCents(reversal.Amount);
            _log.LogWarning("Unmatched Finix reversal {ReversalId} of {Amount} on intent {IntentId} tenant {TenantId}. Check for a double refund.",
                reversal.Id, amount, intent.Id, intent.TenantId);
            await _notifications.EmitToSuperAdmins(
                kind: "finix_refund_unmatched",
                title: $"Unmatched Finix refund: {amount}",
                body: $"A refund of {amount} appeared at Finix on payment {intent.Id} and does not match any refund RidePass sent. Check that the buyer was not refunded twice. Reversal {reversal.Id}.",
                linkUrl: "/SuperAdmin",
                tenantId: intent.TenantId);
        }

        private async Task ApplyToHeldRefundAsync(FinixRefund row, FinixTransfer reversal, string state)
        {
            switch (state)
            {
                case "SUCCEEDED":
                    if (row.Status != FinixRefund.StatusSucceeded)
                    {
                        await _intents.CompleteRefund(row.Id, reversal.Id, FinixRefund.StatusSucceeded);
                        _log.LogInformation("Finix refund {RefundId} tenant {TenantId} succeeded (reversal {ReversalId}).",
                            row.Id, row.TenantId, reversal.Id);
                    }
                    break;
                case "FAILED":
                case "CANCELED":
                    if (row.Status == FinixRefund.StatusFailed) break;   // already recorded and announced
                    var reason = string.IsNullOrWhiteSpace(reversal.FailureMessage)
                        ? $"Finix reported the refund {state.ToLowerInvariant()}."
                        : reversal.FailureMessage;
                    await _intents.FailRefund(row.Id, reason);
                    var amount = FormatCents(row.AmountCents);
                    _log.LogWarning("Finix refund {RefundId} of {Amount} on intent {IntentId} tenant {TenantId} ended {State} (reversal {ReversalId}, code {Code}).",
                        row.Id, amount, row.IntentId, row.TenantId, state, reversal.Id, reversal.FailureCode);
                    await _notifications.EmitToSuperAdmins(
                        kind: "finix_refund_failed",
                        title: $"Finix refund failed: {amount}",
                        body: $"A card refund of {amount} on payment {row.IntentId} ended {state} at Finix (reversal {reversal.Id}). The buyer has not been refunded.",
                        linkUrl: "/SuperAdmin",
                        tenantId: row.TenantId);
                    await _notifications.EmitToTenantAdmins(
                        tenantId: row.TenantId,
                        kind: "finix_refund_failed",
                        title: $"Refund did not go through: {amount}",
                        body: $"A card refund of {amount} did not go through at Finix. The buyer has not been refunded. Refund them another way or contact support.",
                        linkUrl: "/Admin/Purchases");
                    break;
                default:
                    // PENDING or UNKNOWN: nothing new to record.
                    break;
            }
        }

        // ---- disputes --------------------------------------------------------------------------------

        private async Task HandleDisputeAsync(string disputeId, CancellationToken ct)
        {
            var dispute = await _client.GetDisputeAsync(disputeId, ct);
            if (string.IsNullOrEmpty(dispute.Transfer))
            {
                _log.LogWarning("Finix dispute {DisputeId} has no transfer; cannot link it to a payment.", dispute.Id);
                return;
            }

            // Platform lookup by a transfer id that belongs to one intent; every write below uses its tenant.
            var intent = await _intents.GetByTransferId(dispute.Transfer);
            if (intent == null)
            {
                _log.LogWarning("Finix dispute {DisputeId} is on transfer {TransferId}, which is not a RidePass payment; skipped.",
                    dispute.Id, dispute.Transfer);
                return;
            }

            var status = string.IsNullOrWhiteSpace(dispute.State) ? "unknown" : dispute.State.Trim().ToLowerInvariant();
            var existing = await _disputes.GetByStripeDisputeId(dispute.Id);
            if (existing != null && existing.TenantId != intent.TenantId)
            {
                _log.LogError("Finix dispute {DisputeId} is stored for tenant {Stored} but its payment {IntentId} belongs to tenant {TenantId}; not changed.",
                    dispute.Id, existing.TenantId, intent.Id, intent.TenantId);
                return;
            }

            await _disputes.Upsert(new Dispute
            {
                TenantId = intent.TenantId,
                StripeDisputeId = dispute.Id,
                StripePaymentIntentId = intent.Id,
                StripeChargeId = dispute.Transfer,
                AmountCents = dispute.Amount,
                Currency = (intent.Currency ?? "usd").ToLowerInvariant(),
                Reason = dispute.Reason,
                Status = status,
                EvidenceDueBy = dispute.RespondBy?.UtcDateTime,
                StripeCreatedAt = (dispute.OccurredAt ?? DateTimeOffset.UtcNow).UtcDateTime,
            });

            var statusChanged = existing == null || existing.Status != status;
            if (!statusChanged) return;

            // No ledger entries: a Finix sale is merchant of record, so a chargeback debits the tenant's
            // own Finix balance. Notification kinds mirror PaymentController.HandleDispute.
            var amountStr = $"{FormatCents(dispute.Amount)} {(intent.Currency ?? "usd").ToUpperInvariant()}";
            if (status == "pending" || status == "inquiry")
            {
                var due = dispute.RespondBy.HasValue ? $" Evidence due {dispute.RespondBy.Value.UtcDateTime:yyyy-MM-dd}." : "";
                await _notifications.EmitToSuperAdmins(
                    kind: "dispute_opened",
                    title: $"Dispute filed: {amountStr}",
                    body: $"A new Finix dispute {dispute.Id} on payment {intent.Id} needs response.{due}",
                    linkUrl: "/SuperAdmin",
                    tenantId: intent.TenantId);
                await _notifications.EmitToTenantAdmins(
                    tenantId: intent.TenantId,
                    kind: "dispute_opened",
                    title: $"Dispute filed: {amountStr}",
                    body: $"A customer disputed a card payment.{due} Contact RidePass support if you have evidence for it.",
                    linkUrl: "/Admin/Purchases");
            }
            else if (status == "lost")
            {
                await _notifications.EmitToSuperAdmins(
                    kind: "dispute_lost",
                    title: $"Chargeback lost (Finix): {amountStr}",
                    body: $"Finix dispute {dispute.Id} on payment {intent.Id} was lost on the tenant's own Finix merchant account. No platform ledger impact.",
                    linkUrl: "/SuperAdmin",
                    tenantId: intent.TenantId);
                await _notifications.EmitToTenantAdmins(
                    tenantId: intent.TenantId,
                    kind: "dispute_lost",
                    title: $"Chargeback: {amountStr}",
                    body: "A customer dispute was lost. The amount and any dispute fee were deducted from your Finix balance.",
                    linkUrl: "/Admin/Purchases");
            }
        }

        // ---- helpers ---------------------------------------------------------------------------------

        // Ids of the resources a webhook names, read from _embedded.<name>[].id.
        internal static List<string> EmbeddedIds(JsonElement embedded, string name)
        {
            var ids = new List<string>();
            if (embedded.ValueKind != JsonValueKind.Object) return ids;
            if (!embedded.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return ids;
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String)
                {
                    var id = idElement.GetString();
                    if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
                }
            }
            return ids;
        }

        // Integer-cents money text, "$12.34". No floating point.
        internal static string FormatCents(long cents)
        {
            var sign = cents < 0 ? "-" : "";
            var abs = Math.Abs(cents);
            return $"{sign}${abs / 100}.{abs % 100:00}";
        }
    }
}
