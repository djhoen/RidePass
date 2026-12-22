using System.Reflection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// The reviewer's scenario: a reversal POST whose answer never arrives. Every case starts with that
    /// ambiguous first call, then proves the retry never sends a second refund Finix already made.
    /// </summary>
    [TestFixture]
    public class FinixRefundRetryTests
    {
        private const string Key = "refund-pass-42-8000";
        private const long Amount = 8_000;

        private FinixHarness _h = null!;
        private FinixPaymentIntent _sale = null!;
        private FinixRefund _row = null!;
        private string _firstIdempotencyId = null!;
        private readonly List<string> _messages = new();

        [SetUp]
        public async Task StartWithAnAmbiguousFirstCall()
        {
            _messages.Clear();
            _h = new FinixHarness();
            _h.Ambient.Current = FinixTestData.FinixTenant();
            _sale = _h.PutSucceededSale(amount: 10_000);

            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixTestData.Ambiguous();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            _messages.Add(ex!.Message);
            Assert.That(ex.Message, Is.EqualTo(FinixPaymentProvider.RefundUnknownMessage));

            _row = _h.Intents.AllRefunds().Single();
            Assert.That(_row.IsOpen, Is.True, "an unknown outcome leaves the row open");
            Assert.That(_h.Intents.Raw(_sale.Id).RefundedCents, Is.EqualTo(Amount), "an open row keeps holding its amount");
            _firstIdempotencyId = (string)_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Single().Args[2]!;
            Assert.That(_firstIdempotencyId, Is.EqualTo(FinixRefundMatcher.IdempotencyId(_row)));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
        }

        private FinixRefund Row() => _h.Intents.AllRefunds().Single(r => r.Id == _row.Id);

        private async Task<Exception?> Try(Func<Task> call)
        {
            try
            {
                await call();
                return null;
            }
            catch (Exception ex)
            {
                _messages.Add(ex.Message);
                return ex;
            }
        }

        private void ListReturns(params FinixTransfer[] reversals) => _h.Client.OnListReversals = _ => reversals;

        private void PastQuietPeriod() => _h.Clock.Advance(TimeSpan.FromSeconds(_h.Options.RefundQuietSeconds + 1));

        [TearDown]
        public void NoMessagePromisesDeduplication()
        {
            foreach (var m in _messages) Assert.That(m, Does.Not.Contain("not be sent twice"));
        }

        // 1
        [Test]
        public async Task Case01_FinixEchoesTheIdempotencyId_RetryAdoptsIt_NoFurtherPost()
        {
            ListReturns(FinixTestData.Reversal("TRcreated000001", Amount, idempotencyId: _firstIdempotencyId, createdAt: _h.Clock.Now));
            var r = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            Assert.That(r.RefundId, Is.EqualTo("TRcreated000001"));
            Assert.That(r.Status, Is.EqualTo("succeeded"));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(_h.ProviderLog.Has(LogLevel.Information, "by rule idempotency_id"), Is.True);
        }

        // 2
        [Test]
        public async Task Case02_FinixEchoesOnlyTheRefundKeyTag_RetryAdoptsIt_NoFurtherPost()
        {
            ListReturns(FinixTestData.Reversal("TRcreated000002", Amount, refundKey: Key, createdAt: _h.Clock.Now));
            var r = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            Assert.That(r.RefundId, Is.EqualTo("TRcreated000002"));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(_h.ProviderLog.Has(LogLevel.Information, "by rule refund_key"), Is.True);
        }

        // 3
        [Test]
        public async Task Case03_FinixEchoesNoLabel_AdoptedByAmountAndTime_ExactlyOnePostInTotal()
        {
            PastQuietPeriod();   // even after the quiet period, a listed reversal wins over a resend
            ListReturns(FinixTestData.Reversal("TRunlabeled0001", Amount, state: "PENDING", createdAt: new DateTimeOffset(_row.CreatedAt).AddSeconds(3)));
            var r = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            Assert.That(r.RefundId, Is.EqualTo("TRunlabeled0001"));
            Assert.That(r.Status, Is.EqualTo("pending"));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1), "the $80 refund must reach the buyer exactly once");
            Assert.That(_h.ProviderLog.Has(LogLevel.Information, "by rule amount_and_time"), Is.True);
        }

        // 4
        [Test]
        public async Task Case04_NotCreated_RetryInsideTheQuietPeriod_InFlight_NoPost()
        {
            ListReturns();
            _h.Clock.Advance(TimeSpan.FromSeconds(_h.Options.RefundQuietSeconds - 1));
            var ex = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundInFlightMessage));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(Row().IsOpen, Is.True);
        }

        // 5
        [Test]
        public async Task Case05_NotCreated_RetryAfterTheQuietPeriod_OneResend_WithTheSameIdempotencyId()
        {
            ListReturns();
            PastQuietPeriod();
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(FinixTestData.Reversal("TRresent0000001", amount));
            var r = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);

            var posts = _h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).ToList();
            Assert.That(posts, Has.Count.EqualTo(2));
            Assert.That(posts[1].Args[2], Is.EqualTo(_firstIdempotencyId));
            Assert.That(posts[1].Args[1], Is.EqualTo(Amount));
            Assert.That(r.RefundId, Is.EqualTo("TRresent0000001"));
            Assert.That(_h.Client.Count(nameof(IFinixClient.ListReversalsAsync)), Is.EqualTo(1), "a resend always lists first");
            var listIndex = _h.Client.Calls.ToList().FindIndex(c => c.Method == nameof(IFinixClient.ListReversalsAsync));
            var resendIndex = _h.Client.Calls.ToList().FindLastIndex(c => c.Method == nameof(IFinixClient.CreateReversalAsync));
            Assert.That(listIndex, Is.LessThan(resendIndex));
        }

        // 6
        [Test]
        public async Task Case06_ListFails_CheckFailed_NoPost_RowStillOpen()
        {
            _h.Client.OnListReversals = _ => throw FinixTestData.Ambiguous();
            PastQuietPeriod();
            var ex = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundCheckFailedMessage));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(Row().IsOpen, Is.True);

            _h.Client.OnListReversals = _ => throw new InvalidOperationException(FinixClient.TooManyRefundsMessage);
            var tooMany = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(tooMany!.Message, Is.EqualTo(FinixPaymentProvider.RefundCheckFailedMessage));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
        }

        // 7
        [Test]
        public async Task Case07_TwoRetriesAtOnce_AfterTheQuietPeriod_OnePost()
        {
            ListReturns();
            PastQuietPeriod();
            var gate = new TaskCompletionSource<FinixTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _h.Client.OnCreateReversal = (_, _, _, _) => gate.Task;

            var a = _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(2), "retry A holds the lease and is sending");
            var b = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(b!.Message, Is.EqualTo(FinixPaymentProvider.RefundInFlightMessage));

            gate.SetResult(FinixTestData.Reversal("TRresent0000002", Amount));
            var result = await a;
            Assert.That(result.RefundId, Is.EqualTo("TRresent0000002"));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(2), "one further POST in total");
        }

        // 8
        [Test]
        public async Task Case08_TwoFirstCallsAtOnce_SameKey_OnePost()
        {
            var sale = _h.PutSucceededSale(amount: 5_000);
            ListReturns();
            var gate = new TaskCompletionSource<FinixTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _h.Client.OnCreateReversal = (_, _, _, _) => gate.Task;
            var before = _h.Client.ReversalPosts;

            var a = _h.Provider.RefundAsync(sale.Id, 5_000, "refund-ticket-9-5000");
            var b = await Try(() => _h.Provider.RefundAsync(sale.Id, 5_000, "refund-ticket-9-5000"));
            Assert.That(b!.Message, Is.EqualTo(FinixPaymentProvider.RefundInFlightMessage));

            gate.SetResult(new FinixTransfer { Id = "TRonce00000001", Type = "REVERSAL", State = "SUCCEEDED", Amount = 5_000 });
            await a;
            Assert.That(_h.Client.ReversalPosts - before, Is.EqualTo(1));
        }

        // 9a
        [Test]
        public async Task Case09_OpenRowUnderAnotherKey_IsAdoptedWhenListed()
        {
            ListReturns(FinixTestData.Reversal("TRk1landed00001", Amount, idempotencyId: _firstIdempotencyId, createdAt: _h.Clock.Now));
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(FinixTestData.Reversal("TRk2new0000001", amount));
            await _h.Provider.RefundAsync(_sale.Id, null, "refund-other-key");

            Assert.That(Row().FinixReversalId, Is.EqualTo("TRk1landed00001"));
            Assert.That(Row().Status, Is.EqualTo("succeeded"));
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Last().Args[1], Is.EqualTo(2_000L),
                "the new refund's refundable amount reflects the adopted one");
            Assert.That(_h.Intents.Raw(_sale.Id).RefundedCents, Is.EqualTo(10_000));
        }

        // 9b
        [Test]
        public async Task Case09_OpenRowUnderAnotherKey_FailedAndFreed_WhenNotListedAfterTheQuietPeriod()
        {
            ListReturns();
            PastQuietPeriod();
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(FinixTestData.Reversal("TRk2new0000002", amount));
            await _h.Provider.RefundAsync(_sale.Id, null, "refund-other-key");

            Assert.That(Row().Status, Is.EqualTo("failed"));
            Assert.That(Row().FailureMessage, Is.EqualTo(FinixPaymentProvider.NoRecordOfRefundMessage));
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Last().Args[1], Is.EqualTo(10_000L));
        }

        // 9c
        [Test]
        public async Task Case09_OpenRowUnderAnotherKey_KeepsItsAmount_InsideTheQuietPeriod()
        {
            ListReturns();
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(FinixTestData.Reversal("TRk2new0000003", amount));
            var over = await Try(() => _h.Provider.RefundAsync(_sale.Id, 10_000, "refund-other-key"));
            Assert.That(over!.Message, Does.Contain("2000 cents still refundable"));
            await _h.Provider.RefundAsync(_sale.Id, null, "refund-other-key-2");

            Assert.That(Row().IsOpen, Is.True);
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Last().Args[1], Is.EqualTo(2_000L));
        }

        // 10
        [Test]
        public async Task Case10_OnlyAFailedReversalListed_IsNotAdopted()
        {
            ListReturns(FinixTestData.Reversal("TRdead000000001", Amount, state: "FAILED", idempotencyId: _firstIdempotencyId, refundKey: Key, createdAt: _h.Clock.Now));
            var ex = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundInFlightMessage));
            Assert.That(Row().FinixReversalId, Is.Null);
            Assert.That(Row().IsOpen, Is.True);
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
        }

        // 11
        [Test]
        public async Task Case11_AReversalHeldByAnotherRow_IsNotAdopted()
        {
            _h.Intents.PutRefund(new FinixRefund
            {
                TenantId = FinixTestData.TenantA,
                IntentId = _sale.Id,
                IdempotencyKey = "earlier-refund",
                AmountCents = 1_000,
                Status = FinixRefund.StatusSucceeded,
                FinixReversalId = "TRheld000000001",
            });
            ListReturns(FinixTestData.Reversal("TRheld000000001", Amount, refundKey: Key, createdAt: _h.Clock.Now));
            var ex = await Try(() => _h.Provider.RefundAsync(_sale.Id, Amount, Key));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundInFlightMessage));
            Assert.That(Row().FinixReversalId, Is.Null);
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
        }

        // 12
        [Test]
        public async Task Case12_CompleteRefundFalseAfterASuccessfulPost_ReturnsTheStoredReversal_AndLogsError()
        {
            ListReturns();
            PastQuietPeriod();
            _h.Client.OnCreateReversal = (_, amount, _, _) =>
            {
                // While this POST is in flight the webhook attaches another reversal to the same row.
                _h.Intents.CompleteRefund(_row.Id, "TRwebhook000001", FinixRefund.StatusSucceeded).GetAwaiter().GetResult();
                return Task.FromResult(FinixTestData.Reversal("TRsecond0000001", amount));
            };
            var r = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);

            Assert.That(r.RefundId, Is.EqualTo("TRwebhook000001"));
            Assert.That(r.Status, Is.EqualTo("succeeded"));
            Assert.That(_h.ProviderLog.Has(LogLevel.Error, "possible duplicate refund"), Is.True);
            Assert.That(_h.ProviderLog.AllText(), Does.Contain("TRsecond0000001").And.Contain("TRwebhook000001"));
        }

        // 13
        [Test]
        public void Case13_NoProviderMessage_PromisesThatARefundCannotBeSentTwice()
        {
            var constants = typeof(FinixPaymentProvider).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Concat(typeof(FinixConfirmService).GetFields(BindingFlags.Public | BindingFlags.Static))
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue()!)
                .ToList();
            Assert.That(constants, Is.Not.Empty);
            foreach (var c in constants) Assert.That(c, Does.Not.Contain("not be sent twice"));
        }

        [Test]
        public async Task RetryAfterAdoption_IsStoredResult_NoFinixCalls()
        {
            ListReturns(FinixTestData.Reversal("TRcreated000003", Amount, idempotencyId: _firstIdempotencyId, createdAt: _h.Clock.Now));
            var first = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            var callsBefore = _h.Client.Calls.Count;
            var again = await _h.Provider.RefundAsync(_sale.Id, Amount, Key);
            Assert.That(again, Is.EqualTo(first));
            Assert.That(_h.Client.Calls.Count, Is.EqualTo(callsBefore), "a settled row costs no Finix call");
        }
    }
}
