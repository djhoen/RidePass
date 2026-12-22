using Services.Repositories.Data.PaymentData;

namespace Services.Payments.Finix
{
    /// <summary>
    /// The one place that decides which reversal at Finix belongs to which local refund row. The refund
    /// retry path and the webhook both use it, so they can never disagree. Pure: no I/O, no clock.
    ///
    /// Rules, in order: (1) candidates are live reversals (not FAILED or CANCELED) whose id is not already
    /// held by any row passed in, each used at most once; (2) labels: rows with no reversal in pending or
    /// failed, oldest first, take the first candidate whose idempotency_id starts with the row's prefix,
    /// else whose refund_key tag equals the row's key; (3) amount and time: rows still unmatched in
    /// pending ONLY, oldest first, take the oldest UNLABELED candidate with the same amount created no
    /// earlier than the row minus ClockSkew. Pass 3 can at worst record a refund the buyer really
    /// received as done; it can never cause a second one to be sent.
    /// </summary>
    public static class FinixRefundMatcher
    {
        public const string RefundKeyTag = "refund_key";
        public const string RuleIdempotencyId = "idempotency_id";
        public const string RuleRefundKey = "refund_key";
        public const string RuleAmountAndTime = "amount_and_time";
        public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

        public static string IdempotencyId(FinixRefund refund)
        {
            ArgumentNullException.ThrowIfNull(refund);
            return IdempotencyPrefix(refund.Id) + refund.AttemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string IdempotencyPrefix(Guid refundId) => "rfd_" + refundId.ToString("N") + "_";

        public static bool IsLive(FinixTransfer reversal)
        {
            ArgumentNullException.ThrowIfNull(reversal);
            var state = reversal.State?.ToUpperInvariant();
            return state != "FAILED" && state != "CANCELED";
        }

        /// <param name="refundsOfIntent">Every finix_refund row of ONE intent.</param>
        /// <param name="reversals">Reversals of that intent's transfer, as listed by Finix.</param>
        public static IReadOnlyList<FinixRefundMatch> Match(IReadOnlyList<FinixRefund> refundsOfIntent, IReadOnlyList<FinixTransfer> reversals)
        {
            ArgumentNullException.ThrowIfNull(refundsOfIntent);
            ArgumentNullException.ThrowIfNull(reversals);

            var held = new HashSet<string>(
                refundsOfIntent.Where(r => !string.IsNullOrEmpty(r.FinixReversalId)).Select(r => r.FinixReversalId!),
                StringComparer.Ordinal);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<FinixTransfer>();
            foreach (var reversal in reversals)
            {
                if (reversal == null || string.IsNullOrEmpty(reversal.Id)) continue;
                if (!IsLive(reversal)) continue;
                if (held.Contains(reversal.Id)) continue;
                if (!seen.Add(reversal.Id)) continue;   // the same reversal listed twice is one candidate
                candidates.Add(reversal);
            }

            var matches = new List<FinixRefundMatch>();
            if (candidates.Count == 0) return matches;
            var used = new HashSet<string>(StringComparer.Ordinal);
            var matchedRows = new HashSet<Guid>();

            // Pass 1: labels.
            var labelRows = refundsOfIntent
                .Where(r => r.FinixReversalId == null && (r.Status == FinixRefund.StatusPending || r.Status == FinixRefund.StatusFailed))
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .ToList();
            foreach (var row in labelRows)
            {
                var prefix = IdempotencyPrefix(row.Id);
                var byId = candidates.FirstOrDefault(c => !used.Contains(c.Id)
                    && !string.IsNullOrEmpty(c.IdempotencyId)
                    && c.IdempotencyId.StartsWith(prefix, StringComparison.Ordinal));
                if (byId != null)
                {
                    used.Add(byId.Id);
                    matchedRows.Add(row.Id);
                    matches.Add(new FinixRefundMatch { RefundId = row.Id, Reversal = byId, Rule = RuleIdempotencyId });
                    continue;
                }
                var byKey = candidates.FirstOrDefault(c => !used.Contains(c.Id)
                    && RefundKeyOf(c) is { } key
                    && string.Equals(key, row.IdempotencyKey, StringComparison.Ordinal));
                if (byKey != null)
                {
                    used.Add(byKey.Id);
                    matchedRows.Add(row.Id);
                    matches.Add(new FinixRefundMatch { RefundId = row.Id, Reversal = byKey, Rule = RuleRefundKey });
                }
            }

            // Pass 2: amount and time, for reversals Finix returned with neither label.
            var unlabeledByAge = candidates
                .Where(c => string.IsNullOrEmpty(c.IdempotencyId) && RefundKeyOf(c) == null && c.CreatedAt.HasValue)
                .OrderBy(c => c.CreatedAt!.Value)
                .ToList();
            var timeRows = refundsOfIntent
                .Where(r => r.FinixReversalId == null && r.Status == FinixRefund.StatusPending && !matchedRows.Contains(r.Id))
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .ToList();
            foreach (var row in timeRows)
            {
                var earliest = AsUtc(row.CreatedAt) - ClockSkew;
                var hit = unlabeledByAge.FirstOrDefault(c => !used.Contains(c.Id)
                    && c.Amount == row.AmountCents
                    && c.CreatedAt!.Value.UtcDateTime >= earliest);
                if (hit != null)
                {
                    used.Add(hit.Id);
                    matchedRows.Add(row.Id);
                    matches.Add(new FinixRefundMatch { RefundId = row.Id, Reversal = hit, Rule = RuleAmountAndTime });
                }
            }

            return matches;
        }

        private static string? RefundKeyOf(FinixTransfer reversal)
        {
            if (reversal.Tags == null) return null;
            return reversal.Tags.TryGetValue(RefundKeyTag, out var key) && !string.IsNullOrEmpty(key) ? key : null;
        }

        // Npgsql returns timestamptz as UTC; an Unspecified value from a test fake is treated as UTC too.
        private static DateTime AsUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }
}
