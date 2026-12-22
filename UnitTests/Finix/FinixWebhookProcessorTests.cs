using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;
using webapi.Controllers;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixWebhookProcessorTests
    {
        private FinixHarness _h = null!;
        private FinixWebhookProcessor _processor = null!;
        private FinixRecordingProxy _finalizer = null!;
        private FinixRecordingProxy _notifications = null!;
        private FinixRecordingProxy _disputes = null!;

        [SetUp]
        public void SetUp()
        {
            _h = new FinixHarness();
            _h.Ambient.Current = FinixTestData.FinixTenant();
            _processor = _h.Webhook(out _finalizer, out _notifications, out _disputes);
        }

        internal static FinixWebhookEnvelope Envelope(string entity, string collection, params string[] ids) =>
            JsonSerializer.Deserialize<FinixWebhookEnvelope>(
                "{\"id\":\"EV" + Guid.NewGuid().ToString("N") + "\",\"type\":\"updated\",\"entity\":\"" + entity + "\",\"_embedded\":{\"" + collection + "\":[" +
                string.Join(",", ids.Select(i => "{\"id\":\"" + i + "\"}")) + "]}}",
                FinixClient.ReadJsonOptions)!;

        private FinixRefund OpenRow(FinixPaymentIntent sale, string key, long amount)
        {
            _h.Intents.PutRefund(new FinixRefund { TenantId = sale.TenantId, IntentId = sale.Id, IdempotencyKey = key, AmountCents = amount, SendStartedAt = _h.Clock.Now });
            return _h.Intents.AllRefunds().Single(r => r.IdempotencyKey == key);
        }

        private void FinixHas(FinixTransfer transfer) => _h.Client.OnGetTransfer = id => id == transfer.Id ? transfer : throw new InvalidOperationException("unknown " + id);

        // ---- sales ------------------------------------------------------------------------------------

        [Test]
        public async Task TransferSucceeded_MovesTheIntent_AndFinalizesOnce()
        {
            var sale = await _h.NewSaleAsync();
            await _h.Intents.TryBeginAttempt(sale.TenantId, sale.Id, 5);
            FinixHas(new FinixTransfer
            {
                Id = "TRwebhook000001", Type = "DEBIT", State = "SUCCEEDED", Amount = sale.AmountCents, Merchant = FinixTestData.MerchantId,
                Tags = new Dictionary<string, string> { ["ridepass_intent"] = sale.Id },
            });
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRwebhook000001"));

            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("succeeded"));
            var call = _finalizer.Calls.Single();
            Assert.That(call.Method, Is.EqualTo("ProcessPaymentIntentAsync"));
            Assert.That(call.Args[0], Is.EqualTo(sale.Id));
            Assert.That(call.Args[1], Is.EqualTo("payment_intent.succeeded"));
        }

        [Test]
        public async Task TransferForAHold_IsNotFinalized()
        {
            var hold = await _h.NewHoldAsync();
            FinixHas(new FinixTransfer { Id = "TRcap000000001", Type = "DEBIT", State = "SUCCEEDED", Amount = 1, Tags = new Dictionary<string, string> { ["ridepass_intent"] = hold.Id } });
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRcap000000001"));
            Assert.That(_finalizer.Calls, Is.Empty);
        }

        [Test]
        public async Task TransferNotARidePassPayment_DoesNothing()
        {
            FinixHas(new FinixTransfer { Id = "TRstranger00001", Type = "DEBIT", State = "SUCCEEDED", Amount = 100 });
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRstranger00001"));
            Assert.That(_finalizer.Calls, Is.Empty);
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task EveryResource_IsRefetchedFromFinix_ThePayloadIsOnlyAPoke()
        {
            FinixHas(new FinixTransfer { Id = "TRpoke00000001", Type = "DEBIT", State = "PENDING", Amount = 1 });
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRpoke00000001", "TRpoke00000001"));
            Assert.That(_h.Client.Named(nameof(IFinixClient.GetTransferAsync)).Select(c => c.Args[0]), Is.EqualTo(new[] { "TRpoke00000001" }),
                "duplicate ids in one delivery are fetched once");
        }

        // ---- reversals held by a row -------------------------------------------------------------------

        [Test]
        public async Task ReversalFailed_FreesTheRefund_AndNotifiesOnce()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            OpenRow(sale, "refund-k", 4_000);
            var row = _h.Intents.AllRefunds().Single();
            await _h.Intents.CompleteRefund(row.Id, "TRrevfail00001", FinixRefund.StatusPending);
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(4_000));

            FinixHas(FinixTestData.Reversal("TRrevfail00001", 4_000, state: "FAILED"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRrevfail00001"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRrevfail00001"));

            Assert.That(_h.Intents.AllRefunds().Single().Status, Is.EqualTo("failed"));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(0));
            var superAdmin = _notifications.Named("EmitToSuperAdmins").Single();
            Assert.That(superAdmin.Args[0], Is.EqualTo("finix_refund_failed"));
            Assert.That(superAdmin.Args[4], Is.EqualTo(sale.TenantId));
            var tenantAdmin = _notifications.Named("EmitToTenantAdmins").Single();
            Assert.That(tenantAdmin.Args[0], Is.EqualTo(sale.TenantId));
            Assert.That(tenantAdmin.Args[3], Is.EqualTo("A card refund of $40.00 did not go through at Finix. The buyer has not been refunded. Refund them another way or contact support."));
        }

        [Test]
        public async Task ReversalSucceeded_OnAPendingRow_MarksSucceeded()
        {
            var sale = _h.PutSucceededSale();
            var row = OpenRow(sale, "k", 1_000);
            await _h.Intents.CompleteRefund(row.Id, "TRrevpend00001", FinixRefund.StatusPending);
            FinixHas(FinixTestData.Reversal("TRrevpend00001", 1_000));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRrevpend00001"));
            Assert.That(_h.Intents.AllRefunds().Single().Status, Is.EqualTo("succeeded"));
        }

        // ---- reversals no row holds ------------------------------------------------------------------

        [Test]
        public async Task UnheldReversal_AttachedByIdempotencyId()
        {
            var sale = _h.PutSucceededSale();
            var row = OpenRow(sale, "k", 3_000);
            FinixHas(FinixTestData.Reversal("TRunheld000001", 9_999, idempotencyId: FinixRefundMatcher.IdempotencyId(row)));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRunheld000001"));
            var after = _h.Intents.AllRefunds().Single();
            Assert.That(after.FinixReversalId, Is.EqualTo("TRunheld000001"));
            Assert.That(after.Status, Is.EqualTo("succeeded"));
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task UnheldReversal_AttachedByRefundKeyTag()
        {
            var sale = _h.PutSucceededSale();
            OpenRow(sale, "refund-concession-77", 3_000);
            FinixHas(FinixTestData.Reversal("TRunheld000002", 3_000, state: "PENDING", refundKey: "refund-concession-77"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRunheld000002"));
            var after = _h.Intents.AllRefunds().Single();
            Assert.That(after.FinixReversalId, Is.EqualTo("TRunheld000002"));
            Assert.That(after.Status, Is.EqualTo("pending"));
        }

        [Test]
        public async Task UnheldReversal_AttachedByAmountAndTime()
        {
            var sale = _h.PutSucceededSale();
            var row = OpenRow(sale, "k", 3_000);
            FinixHas(FinixTestData.Reversal("TRunheld000003", 3_000, createdAt: new DateTimeOffset(row.CreatedAt).AddSeconds(2)));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRunheld000003"));
            Assert.That(_h.Intents.AllRefunds().Single().FinixReversalId, Is.EqualTo("TRunheld000003"));
        }

        [Test]
        public async Task SameDeliveryTwice_AttachesOnce()
        {
            var sale = _h.PutSucceededSale();
            OpenRow(sale, "k", 3_000);
            FinixHas(FinixTestData.Reversal("TRtwice0000001", 3_000, refundKey: "k"));
            var env = Envelope("transfer", "transfers", "TRtwice0000001");
            await _processor.ProcessAsync(env);
            await _processor.ProcessAsync(env);
            Assert.That(_h.Intents.CompleteRefundCalls, Is.EqualTo(1));
            Assert.That(_h.Intents.AllRefunds().Single().FinixReversalId, Is.EqualTo("TRtwice0000001"));
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task LiveReversalMatchingNothing_ChangesNoRow_AndRaisesUnmatched()
        {
            var sale = _h.PutSucceededSale();
            var row = OpenRow(sale, "k", 3_000);
            FinixHas(FinixTestData.Reversal("TRdashboard0001", 1_234, refundKey: "keyed-in-the-finix-dashboard"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRdashboard0001"));

            var after = _h.Intents.AllRefunds().Single();
            Assert.That(after.FinixReversalId, Is.Null);
            Assert.That(after.Status, Is.EqualTo("pending"));
            Assert.That(_h.Intents.CompleteRefundCalls, Is.EqualTo(0));
            var alert = _notifications.Named("EmitToSuperAdmins").Single();
            Assert.That(alert.Args[0], Is.EqualTo("finix_refund_unmatched"));
            Assert.That(alert.Args[1], Is.EqualTo("Unmatched Finix refund: $12.34"));
            Assert.That((string)alert.Args[2]!, Does.Contain(sale.Id).And.Contain("TRdashboard0001"));
            Assert.That(alert.Args[4], Is.EqualTo(sale.TenantId));
            Assert.That(_notifications.Named("EmitToTenantAdmins"), Is.Empty);
        }

        [Test]
        public async Task FailedReversalNoRowHolds_ChangesAndEmitsNothing()
        {
            var sale = _h.PutSucceededSale();
            OpenRow(sale, "k", 3_000);
            FinixHas(FinixTestData.Reversal("TRdeadunheld01", 3_000, state: "FAILED", refundKey: "k"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRdeadunheld01"));
            Assert.That(_h.Intents.AllRefunds().Single().IsOpen, Is.True);
            Assert.That(_h.Intents.CompleteRefundCalls + _h.Intents.FailRefundCalls, Is.EqualTo(0));
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task ReversalOfANonRidePassPayment_IsIgnored()
        {
            FinixHas(FinixTestData.Reversal("TRforeign00001", 500, parent: "TRnotOurs000001"));
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRforeign00001"));
            Assert.That(_notifications.Calls, Is.Empty);
            Assert.That(_h.Intents.CompleteRefundCalls, Is.EqualTo(0));
        }

        [Test]
        public async Task ReversalTaggedWithAnIntent_ButParentIsAnotherTransfer_IsIgnored()
        {
            var sale = _h.PutSucceededSale();
            OpenRow(sale, "k", 500);
            var rev = FinixTestData.Reversal("TRspoof0000001", 500, refundKey: "k", parent: "TRnotOurs000002");
            rev.Tags!["ridepass_intent"] = sale.Id;
            FinixHas(rev);
            await _processor.ProcessAsync(Envelope("transfer", "transfers", "TRspoof0000001"));
            Assert.That(_h.Intents.AllRefunds().Single().FinixReversalId, Is.Null);
            Assert.That(_notifications.Calls, Is.Empty);
        }

        // ---- other entities --------------------------------------------------------------------------

        [Test]
        public async Task MerchantApproved_UpdatesTheTenantStore_AndNotifiesTenantAdmins()
        {
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantA, state: "PROVISIONING"));
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, Identity = "IDtenant000001", OnboardingState = "APPROVED" };
            await _processor.ProcessAsync(Envelope("merchant", "merchants", FinixTestData.MerchantId));

            var account = _h.Tenants.Accounts[FinixTestData.TenantA];
            Assert.That(account.FinixOnboardingState, Is.EqualTo("APPROVED"));
            Assert.That(account.FinixEnvironment, Is.EqualTo("sandbox"));
            var n = _notifications.Named("EmitToTenantAdmins").Single();
            Assert.That(n.Args[0], Is.EqualTo(FinixTestData.TenantA));
            Assert.That(n.Args[1], Is.EqualTo("finix_merchant_approved"));
        }

        [Test]
        public async Task MerchantOfNoTenant_IsIgnored()
        {
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, OnboardingState = "APPROVED" };
            await _processor.ProcessAsync(Envelope("merchant", "merchants", "MUnobody0000001"));
            Assert.That(_h.Tenants.Writes, Is.Empty);
        }

        [TestCase("settlement")]
        [TestCase("")]
        [TestCase("payment_instrument")]
        public async Task UnknownEntity_IsANoOp(string entity)
        {
            await _processor.ProcessAsync(Envelope(entity, "things", "X1"));
            Assert.That(_h.Client.Calls, Is.Empty);
            Assert.That(_finalizer.Calls, Is.Empty);
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task Authorization_IsRefetched_AndApplied()
        {
            var hold = await _h.NewHoldAsync();
            await _h.Intents.TryBeginAttempt(hold.TenantId, hold.Id, 5);
            _h.Client.OnGetAuthorization = id => new FinixAuthorization
            {
                Id = id, State = "SUCCEEDED", Amount = hold.AmountCents, Tags = new Dictionary<string, string> { ["ridepass_intent"] = hold.Id },
            };
            await _processor.ProcessAsync(Envelope("authorization", "authorizations", "AUwebhook000001"));
            Assert.That(_h.Intents.Raw(hold.Id).Status, Is.EqualTo("requires_capture"));
        }

        [Test]
        public async Task Dispute_IsStoredUnderTheIntentsTenant_AndNotifies()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnGetDispute = id => new FinixDispute { Id = id, Amount = 10_000, State = "PENDING", Reason = "FRAUD", Transfer = FinixTestData.TransferId };
            await _processor.ProcessAsync(Envelope("dispute", "disputes", "DIdispute00001"));

            var upsert = (Dispute)_disputes.Named("Upsert").Single().Args[0]!;
            Assert.That(upsert.TenantId, Is.EqualTo(sale.TenantId));
            Assert.That(upsert.StripePaymentIntentId, Is.EqualTo(sale.Id));
            Assert.That(upsert.AmountCents, Is.EqualTo(10_000));
            Assert.That(upsert.Status, Is.EqualTo("pending"));
            Assert.That(_notifications.Named("EmitToSuperAdmins").Single().Args[0], Is.EqualTo("dispute_opened"));
        }

        [Test]
        public async Task Dispute_StoredUnderAnotherTenant_IsLeftAlone()
        {
            _h.PutSucceededSale();
            _disputes.Results["GetByStripeDisputeId"] = _ => new Dispute { TenantId = FinixTestData.TenantB, StripeDisputeId = "DIdispute00002", Status = "pending" };
            _h.Client.OnGetDispute = id => new FinixDispute { Id = id, Amount = 1, State = "LOST", Transfer = FinixTestData.TransferId };
            await _processor.ProcessAsync(Envelope("dispute", "disputes", "DIdispute00002"));
            Assert.That(_disputes.Named("Upsert"), Is.Empty);
            Assert.That(_notifications.Calls, Is.Empty);
        }
    }

    /// <summary>FinixWebhookController: Basic auth, signature, replay and dedupe, over a DefaultHttpContext.</summary>
    [TestFixture]
    public class FinixWebhookControllerTests
    {
        private const string Secret = "whsec-unit-test-secret";

        private sealed class InMemoryFinixWebhookEvents : IFinixWebhookEventRepository
        {
            public Dictionary<string, bool> Processed { get; } = new();
            public List<string> Failed { get; } = new();

            public Task<bool> TryBegin(string id, string? entity, string? eventType)
            {
                if (Processed.TryGetValue(id, out var done) && done) return Task.FromResult(false);
                Processed[id] = false;
                return Task.FromResult(true);
            }

            public Task MarkProcessed(string id) { Processed[id] = true; return Task.CompletedTask; }
            public Task MarkFailed(string id, string error) { Failed.Add(id); return Task.CompletedTask; }
        }

        private FinixHarness _h = null!;
        private InMemoryFinixWebhookEvents _events = null!;

        [SetUp]
        public void SetUp()
        {
            _events = new InMemoryFinixWebhookEvents();
        }

        private FinixWebhookController Controller(FinixOptions options, string body, string? signature, string? authorization = null)
        {
            _h = new FinixHarness(options);
            var processor = _h.Webhook(out _, out _, out _);
            var controller = new FinixWebhookController(options, _events, processor, new FinixListLogger<FinixWebhookController>());
            var http = new DefaultHttpContext();
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            if (signature != null) http.Request.Headers["Finix-Signature"] = signature;
            if (authorization != null) http.Request.Headers.Authorization = authorization;
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            return controller;
        }

        private static FinixOptions WithSecret(string? secret = Secret, string? basicUser = null, string? basicPassword = null)
        {
            var o = FinixTestData.Options();
            return new FinixOptions
            {
                Environment = o.Environment, BaseUrl = o.BaseUrl, Username = o.Username, Password = o.Password, ApplicationId = o.ApplicationId,
                WebhookSigningSecret = secret, WebhookBasicUsername = basicUser, WebhookBasicPassword = basicPassword,
            };
        }

        private static string Sign(string body, string secret = Secret, DateTimeOffset? at = null)
        {
            var ts = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            return $"timestamp={ts}, sig={FinixWebhookSignature.Compute(secret, ts, body)}";
        }

        private const string UnknownEntityBody = "{\"id\":\"EVctrl000001\",\"entity\":\"settlement\",\"type\":\"created\",\"_embedded\":{}}";

        private static int Status(IActionResult r) => r switch
        {
            StatusCodeResult s => s.StatusCode,
            ObjectResult o => o.StatusCode ?? 200,
            _ => throw new InvalidOperationException(r.GetType().Name),
        };

        [Test]
        public async Task ValidSignature_Processes_AndMarksProcessed()
        {
            var r = await Controller(WithSecret(), UnknownEntityBody, Sign(UnknownEntityBody)).Webhook();
            Assert.That(Status(r), Is.EqualTo(200));
            Assert.That(_events.Processed["EVctrl000001"], Is.True);
        }

        [Test]
        public async Task TamperedBody_Is400_AndNotRecorded()
        {
            var tampered = UnknownEntityBody.Replace("created", "updated");
            var r = await Controller(WithSecret(), tampered, Sign(UnknownEntityBody)).Webhook();
            Assert.That(Status(r), Is.EqualTo(400));
            Assert.That(_events.Processed, Is.Empty);
        }

        [Test]
        public async Task WrongSecret_Is400()
        {
            var r = await Controller(WithSecret(), UnknownEntityBody, Sign(UnknownEntityBody, "someone-else")).Webhook();
            Assert.That(Status(r), Is.EqualTo(400));
        }

        [Test]
        public async Task MissingHeader_Is400()
        {
            var r = await Controller(WithSecret(), UnknownEntityBody, null).Webhook();
            Assert.That(Status(r), Is.EqualTo(400));
        }

        [Test]
        public async Task ReplayOfAnOldSignedDelivery_Is400()
        {
            var r = await Controller(WithSecret(), UnknownEntityBody, Sign(UnknownEntityBody, at: DateTimeOffset.UtcNow.AddMinutes(-10))).Webhook();
            Assert.That(Status(r), Is.EqualTo(400));
        }

        [Test]
        public async Task SameEventTwice_IsProcessedOnce()
        {
            var sale = FinixTestData.SucceededSale(FinixIds.NewIntentId());
            var body = "{\"id\":\"EVreplay00001\",\"entity\":\"transfer\",\"type\":\"updated\",\"_embedded\":{\"transfers\":[{\"id\":\"TRreplay00001\"}]}}";
            var first = Controller(WithSecret(), body, Sign(body));
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, Type = "DEBIT", State = "PENDING", Amount = 1 };
            Assert.That(Status(await first.Webhook()), Is.EqualTo(200));
            var fetches = _h.Client.Count(nameof(IFinixClient.GetTransferAsync));

            var second = new FinixWebhookController(WithSecret(), _events, _h.Webhook(out _, out _, out _), new FinixListLogger<FinixWebhookController>());
            var http = new DefaultHttpContext();
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Request.Headers["Finix-Signature"] = Sign(body);
            second.ControllerContext = new ControllerContext { HttpContext = http };
            Assert.That(Status(await second.Webhook()), Is.EqualTo(200));
            Assert.That(_h.Client.Count(nameof(IFinixClient.GetTransferAsync)), Is.EqualTo(fetches), "an already processed event is not processed again");
            Assert.That(fetches, Is.EqualTo(1));
            _ = sale;
        }

        [Test]
        public async Task NoSigningSecret_Is503()
        {
            var r = await Controller(WithSecret(secret: null), UnknownEntityBody, Sign(UnknownEntityBody)).Webhook();
            Assert.That(Status(r), Is.EqualTo(503));
        }

        [TestCase("")]
        [TestCase("not json")]
        [TestCase("{\"hello\":\"world\"}")]
        public async Task TestDelivery_WithNoEvent_Is200_WithoutProcessing(string body)
        {
            var r = await Controller(WithSecret(secret: null), body, null).Webhook();
            Assert.That(Status(r), Is.EqualTo(200));
            Assert.That(_events.Processed, Is.Empty);
        }

        [Test]
        public async Task BasicAuth_Mismatch_Is401_AndMatchPasses()
        {
            var options = WithSecret(basicUser: "finix-hook", basicPassword: "hook-pw");
            var bad = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("finix-hook:wrong"));
            Assert.That(Status(await Controller(options, UnknownEntityBody, Sign(UnknownEntityBody), bad).Webhook()), Is.EqualTo(401));
            Assert.That(Status(await Controller(options, UnknownEntityBody, Sign(UnknownEntityBody), null).Webhook()), Is.EqualTo(401));
            var good = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("finix-hook:hook-pw"));
            Assert.That(Status(await Controller(options, UnknownEntityBody, Sign(UnknownEntityBody), good).Webhook()), Is.EqualTo(200));
        }

        [Test]
        public async Task ProcessorFailure_Is500_AndMarkedFailed_SoFinixRetries()
        {
            var body = "{\"id\":\"EVfail0000001\",\"entity\":\"transfer\",\"type\":\"updated\",\"_embedded\":{\"transfers\":[{\"id\":\"TRboom00000001\"}]}}";
            var controller = Controller(WithSecret(), body, Sign(body));
            _h.Client.OnGetTransfer = _ => throw FinixTestData.Ambiguous();
            Assert.That(Status(await controller.Webhook()), Is.EqualTo(500));
            Assert.That(_events.Failed, Is.EqualTo(new[] { "EVfail0000001" }));
            Assert.That(_events.Processed["EVfail0000001"], Is.False, "a failed delivery is processed again on retry");
        }
    }
}
