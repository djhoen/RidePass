using NUnit.Framework;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;

namespace UnitTests.Finix
{
    /// <summary>FinixRefundMatcher is pure: these tests pin which reversal belongs to which refund row.</summary>
    [TestFixture]
    public class FinixRefundMatcherTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);

        private static FinixRefund Row(string key, long amount, DateTime? created = null, string status = FinixRefund.StatusPending,
            string? reversal = null, int attempt = 1, Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            TenantId = FinixTestData.TenantA,
            IntentId = "fpi_x",
            IdempotencyKey = key,
            AmountCents = amount,
            AttemptCount = attempt,
            Status = status,
            FinixReversalId = reversal,
            CreatedAt = created ?? T0,
        };

        private static FinixTransfer Rev(string id, long amount, string state = "SUCCEEDED", string? idem = null, string? key = null, DateTime? created = null) =>
            FinixTestData.Reversal(id, amount, state, idem, key, created.HasValue ? new DateTimeOffset(created.Value) : new DateTimeOffset(T0));

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(7)]
        public void IdempotencyPrefix_MatchesAnyAttempt(int attempt)
        {
            var row = Row("k1", 500, attempt: attempt);
            var matches = FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 999, idem: FinixRefundMatcher.IdempotencyPrefix(row.Id) + "3") });
            Assert.That(matches.Single().RefundId, Is.EqualTo(row.Id));
            Assert.That(matches.Single().Rule, Is.EqualTo(FinixRefundMatcher.RuleIdempotencyId));
        }

        [Test]
        public void IdempotencyId_Format()
        {
            var id = Guid.Parse("12345678-1234-1234-1234-1234567890ab");
            var row = Row("k", 1, id: id, attempt: 2);
            Assert.That(FinixRefundMatcher.IdempotencyId(row), Is.EqualTo("rfd_123456781234123412341234567890ab_2"));
        }

        [Test]
        public void RefundKeyTag_Matches()
        {
            var row = Row("refund-pass-9-500", 500);
            var matches = FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 123, key: "refund-pass-9-500") });
            Assert.That(matches.Single().Rule, Is.EqualTo(FinixRefundMatcher.RuleRefundKey));
        }

        [Test]
        public void IdempotencyId_WinsOverTag()
        {
            var row = Row("k1", 500);
            var byTag = Rev("TRtag", 500, key: "k1");
            var byId = Rev("TRid", 500, idem: FinixRefundMatcher.IdempotencyId(row));
            var matches = FinixRefundMatcher.Match(new[] { row }, new[] { byTag, byId });
            Assert.That(matches.Single().Reversal.Id, Is.EqualTo("TRid"));
            Assert.That(matches.Single().Rule, Is.EqualTo(FinixRefundMatcher.RuleIdempotencyId));
        }

        [Test]
        public void AmountAndTime_UnlabeledPendingEqualAmount_Matches()
        {
            var row = Row("k1", 500);
            var matches = FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 500, created: T0.AddSeconds(5)) });
            Assert.That(matches.Single().Rule, Is.EqualTo(FinixRefundMatcher.RuleAmountAndTime));
        }

        [Test]
        public void AmountAndTime_AllowsTwoMinutesOfClockSkew_NotMore()
        {
            var row = Row("k1", 500);
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 500, created: T0.AddMinutes(-2)) }), Has.Count.EqualTo(1));
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 500, created: T0.AddMinutes(-2).AddSeconds(-1)) }), Is.Empty);
        }

        [Test]
        public void AmountAndTime_DifferentAmount_NeverMatches()
        {
            var row = Row("k1", 500);
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 499) }), Is.Empty);
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 501) }), Is.Empty);
        }

        [Test]
        public void AmountAndTime_OnlyForPendingRows_NotFailed()
        {
            var failed = Row("k1", 500, status: FinixRefund.StatusFailed);
            Assert.That(FinixRefundMatcher.Match(new[] { failed }, new[] { Rev("TRa", 500) }), Is.Empty);
        }

        [Test]
        public void FailedRow_IsRevivedByLabel()
        {
            var failed = Row("k1", 500, status: FinixRefund.StatusFailed);
            var byKey = FinixRefundMatcher.Match(new[] { failed }, new[] { Rev("TRa", 500, key: "k1") });
            Assert.That(byKey.Single().RefundId, Is.EqualTo(failed.Id));
            var byId = FinixRefundMatcher.Match(new[] { failed }, new[] { Rev("TRb", 500, idem: FinixRefundMatcher.IdempotencyId(failed)) });
            Assert.That(byId.Single().RefundId, Is.EqualTo(failed.Id));
        }

        [Test]
        public void ReversalLabeledForAnotherRow_IsNeverTakenByAmountAndTime()
        {
            var row = Row("k1", 500);
            var foreignKey = Rev("TRa", 500, key: "some-other-key");
            var foreignId = Rev("TRb", 500, idem: "rfd_" + Guid.NewGuid().ToString("N") + "_1");
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { foreignKey, foreignId }), Is.Empty);
        }

        [TestCase("FAILED")]
        [TestCase("CANCELED")]
        [TestCase("failed")]
        public void DeadReversal_NeverMatches(string state)
        {
            var row = Row("k1", 500);
            var matches = FinixRefundMatcher.Match(new[] { row }, new[]
            {
                Rev("TRa", 500, state, idem: FinixRefundMatcher.IdempotencyId(row)),
                Rev("TRb", 500, state, key: "k1"),
                Rev("TRc", 500, state),
            });
            Assert.That(matches, Is.Empty);
        }

        [TestCase("PENDING")]
        [TestCase("UNKNOWN")]
        [TestCase(null)]
        public void PendingOrUnknownReversal_IsLive(string? state)
        {
            Assert.That(FinixRefundMatcher.IsLive(new FinixTransfer { Id = "x", State = state }), Is.True);
        }

        [Test]
        public void ReversalAlreadyHeld_NeverMatches()
        {
            var holder = Row("k0", 500, status: FinixRefund.StatusSucceeded, reversal: "TRa");
            var open = Row("k1", 500);
            var matches = FinixRefundMatcher.Match(new[] { holder, open }, new[] { Rev("TRa", 500, key: "k1") });
            Assert.That(matches, Is.Empty);
        }

        [Test]
        public void OneReversal_ServesOneRow()
        {
            var a = Row("ka", 500, T0);
            var b = Row("kb", 500, T0.AddSeconds(1));
            var matches = FinixRefundMatcher.Match(new[] { a, b }, new[] { Rev("TRa", 500, created: T0.AddSeconds(2)) });
            Assert.That(matches.Single().RefundId, Is.EqualTo(a.Id));
        }

        [Test]
        public void SameReversalListedTwice_IsOneCandidate()
        {
            var a = Row("ka", 500, T0);
            var b = Row("kb", 500, T0.AddSeconds(1));
            var rev = Rev("TRa", 500, created: T0.AddSeconds(2));
            var matches = FinixRefundMatcher.Match(new[] { a, b }, new[] { rev, rev });
            Assert.That(matches, Has.Count.EqualTo(1));
        }

        [Test]
        public void TwoOpenRowsSameAmount_OldestPairsWithOldest()
        {
            var older = Row("k-old", 500, T0);
            var newer = Row("k-new", 500, T0.AddSeconds(30));
            var first = Rev("TRfirst", 500, created: T0.AddSeconds(1));
            var second = Rev("TRsecond", 500, created: T0.AddSeconds(31));
            var matches = FinixRefundMatcher.Match(new[] { newer, older }, new[] { second, first });
            Assert.That(matches.Single(m => m.RefundId == older.Id).Reversal.Id, Is.EqualTo("TRfirst"));
            Assert.That(matches.Single(m => m.RefundId == newer.Id).Reversal.Id, Is.EqualTo("TRsecond"));
        }

        [Test]
        public void NullCreatedAt_DoesNotQualifyForAmountAndTime()
        {
            var row = Row("k1", 500);
            var rev = new FinixTransfer { Id = "TRa", Type = "REVERSAL", State = "SUCCEEDED", Amount = 500, CreatedAt = null };
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { rev }), Is.Empty);
        }

        [Test]
        public void RowWithAReversal_IsNeverRelabeled()
        {
            var settled = Row("k1", 500, status: FinixRefund.StatusPending, reversal: "TRheld");
            var matches = FinixRefundMatcher.Match(new[] { settled }, new[] { Rev("TRnew", 500, key: "k1") });
            Assert.That(matches, Is.Empty);
        }

        [Test]
        public void UnspecifiedKindRowTime_IsTreatedAsUtc()
        {
            var row = Row("k1", 500, DateTime.SpecifyKind(T0, DateTimeKind.Unspecified));
            Assert.That(FinixRefundMatcher.Match(new[] { row }, new[] { Rev("TRa", 500, created: T0) }), Has.Count.EqualTo(1));
        }

        [Test]
        public void EmptyInputs_NoMatches()
        {
            Assert.That(FinixRefundMatcher.Match(Array.Empty<FinixRefund>(), new[] { Rev("TRa", 1) }), Is.Empty);
            Assert.That(FinixRefundMatcher.Match(new[] { Row("k", 1) }, Array.Empty<FinixTransfer>()), Is.Empty);
        }
    }
}
