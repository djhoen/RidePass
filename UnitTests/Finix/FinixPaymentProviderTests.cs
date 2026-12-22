using System.Text.Json;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixPaymentProviderTests
    {
        private FinixHarness _h = null!;

        [SetUp]
        public void SetUp()
        {
            _h = new FinixHarness();
            _h.Ambient.Current = FinixTestData.FinixTenant();
        }

        private static FinixTransfer Succeeded(string id, long amount) => new() { Id = id, Type = "REVERSAL", State = "SUCCEEDED", Amount = amount, ParentTransfer = FinixTestData.TransferId };

        private void ReversalsSucceed()
        {
            var n = 0;
            _h.Client.OnCreateReversal = (transfer, amount, idem, tags) => Task.FromResult(Succeeded("TRrev" + (++n).ToString("D10"), amount));
        }

        private FinixPaymentIntent PutHold(string status = "requires_capture", long amount = 5_000, string? auth = "AUhold0000000001", DateTime? expires = null)
        {
            var id = FinixIds.NewIntentId();
            _h.Intents.Put(new FinixPaymentIntent
            {
                Id = id,
                TenantId = FinixTestData.TenantA,
                Mode = FinixPaymentIntent.ModeHold,
                AmountCents = amount,
                MerchantId = FinixTestData.MerchantId,
                Environment = "sandbox",
                Status = status,
                ClientSecret = FinixIds.NewClientSecret(id),
                FinixAuthorizationId = auth,
                AuthorizationExpiresAt = expires,
                AttemptCount = 1,
                ProcessingStartedAt = _h.Clock.Now,
            });
            return _h.Intents.Raw(id);
        }

        // ---- create --------------------------------------------------------------------------------

        [Test]
        public async Task Create_MakesNoFinixCall_StoresAnFpiIntent()
        {
            var md = new Dictionary<string, string> { ["purchase_kind"] = "pass", ["tenant_id"] = FinixTestData.TenantA.ToString() };
            var created = await _h.Provider.CreatePaymentIntentAsync(12_345, "usd", md, "rider@example.com", FinixTestData.MerchantId, 300);

            Assert.That(_h.Client.Calls, Is.Empty, "create must not call Finix");
            Assert.That(created.IntentId, Does.Match("^fpi_[0-9a-f]{32}$"));
            Assert.That(created.ClientSecret, Does.StartWith(created.IntentId + "_secret_"));
            Assert.That(FinixIds.IntentIdFromClientSecret(created.ClientSecret), Is.EqualTo(created.IntentId));
            var row = _h.Intents.Raw(created.IntentId);
            Assert.That(row.TenantId, Is.EqualTo(FinixTestData.TenantA));
            Assert.That(row.Mode, Is.EqualTo("sale"));
            Assert.That(row.AmountCents, Is.EqualTo(12_345));
            Assert.That(row.Currency, Is.EqualTo("USD"));
            Assert.That(row.SupplementalFeeCents, Is.EqualTo(300));
            Assert.That(row.MerchantId, Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(row.Environment, Is.EqualTo("sandbox"));
            Assert.That(row.Status, Is.EqualTo("requires_payment_method"));
            Assert.That(row.ClientSecret, Is.EqualTo(created.ClientSecret));
            Assert.That(row.ReceiptEmail, Is.EqualTo("rider@example.com"));
            Assert.That(JsonDocument.Parse(row.MetadataJson).RootElement.GetProperty("purchase_kind").GetString(), Is.EqualTo("pass"));
        }

        [TestCase(300L, 10_000L, 300L)]
        [TestCase(-50L, 10_000L, 0L)]
        [TestCase(10_001L, 10_000L, 10_000L)]
        [TestCase(null, 10_000L, 0L)]
        [TestCase(0L, 1L, 0L)]
        public async Task Create_ClampsTheFee(long? fee, long amount, long expected)
        {
            var created = await _h.Provider.CreatePaymentIntentAsync(amount, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId, fee);
            Assert.That(_h.Intents.Raw(created.IntentId).SupplementalFeeCents, Is.EqualTo(expected));
        }

        [Test]
        public async Task CreateHold_StoresHoldMode_AndNoFee()
        {
            var created = await _h.Provider.CreateHoldPaymentIntentAsync(5_000, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId);
            var row = _h.Intents.Raw(created.IntentId);
            Assert.That(row.Mode, Is.EqualTo("hold"));
            Assert.That(row.SupplementalFeeCents, Is.EqualTo(0));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task Create_StripeAccountIdOnAFinixTenant_IsIgnored_TenantMerchantUsed()
        {
            var created = await _h.Provider.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, "acct_1OldStripe", 10);
            Assert.That(_h.Intents.Raw(created.IntentId).MerchantId, Is.EqualTo(FinixTestData.MerchantId));
        }

        [Test]
        public void Create_ForeignMerchant_IsRefused()
        {
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                _h.Provider.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, FinixTestData.OtherMerchantId, 10));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.ForeignMerchantMessage));
            Assert.That(_h.Intents.AllRefunds(), Is.Empty);
        }

        [TestCase(0L)]
        [TestCase(-100L)]
        public void Create_NonPositiveAmount_IsRefused(long amount)
        {
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                _h.Provider.CreatePaymentIntentAsync(amount, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId, 0));
        }

        [TestCase(null, "APPROVED", "sandbox", "no Finix merchant")]
        [TestCase(FinixTestData.MerchantId, "PROVISIONING", "sandbox", "not APPROVED")]
        [TestCase(FinixTestData.MerchantId, null, "sandbox", "not APPROVED")]
        [TestCase(FinixTestData.MerchantId, "APPROVED", "live", "belongs to environment live")]
        [TestCase(FinixTestData.MerchantId, "APPROVED", null, "environment unknown")]
        public void Create_SetupGaps_ThrowTheSetupMessage_AndLogTheReason(string? merchant, string? state, string? env, string reason)
        {
            _h.Ambient.Current = FinixTestData.FinixTenant(merchant: merchant, state: state, environment: env);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                _h.Provider.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, merchant, 10));
            Assert.That(ex!.Message, Is.EqualTo(PaymentProcessors.FinixSetupIncompleteMessage));
            Assert.That(_h.ProviderLog.Has(LogLevel.Warning, reason), Is.True, _h.ProviderLog.AllText());
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public void Create_ServerNotConfigured_ThrowsTheSetupMessage()
        {
            var h = new FinixHarness(FinixTestData.Options(applicationId: null));
            h.Ambient.Current = FinixTestData.FinixTenant();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                h.Provider.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId, 10));
            Assert.That(ex!.Message, Is.EqualTo(PaymentProcessors.FinixSetupIncompleteMessage));
        }

        [Test]
        public async Task Create_NoAmbientTenant_UsesMetadataTenant()
        {
            _h.Ambient.Current = null;
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, merchant: FinixTestData.OtherMerchantId));
            var md = new Dictionary<string, string> { ["tenant_id"] = FinixTestData.TenantB.ToString() };
            var created = await _h.Provider.CreatePaymentIntentAsync(1_000, "usd", md, null, null, 10);
            var row = _h.Intents.Raw(created.IntentId);
            Assert.That(row.TenantId, Is.EqualTo(FinixTestData.TenantB));
            Assert.That(row.MerchantId, Is.EqualTo(FinixTestData.OtherMerchantId));
        }

        [Test]
        public async Task Create_AmbientTenantWins_OverMetadataTenant()
        {
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, merchant: FinixTestData.OtherMerchantId));
            var md = new Dictionary<string, string> { ["tenant_id"] = FinixTestData.TenantB.ToString() };
            var created = await _h.Provider.CreatePaymentIntentAsync(1_000, "usd", md, null, null, 10);
            Assert.That(_h.Intents.Raw(created.IntentId).TenantId, Is.EqualTo(FinixTestData.TenantA));
            Assert.That(_h.ProviderLog.Has(LogLevel.Warning, "differs from the request tenant"), Is.True);
        }

        [Test]
        public void Create_NoTenantAnywhere_IsRefused()
        {
            _h.Ambient.Current = null;
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                _h.Provider.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, null, 0));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.NoTrackMessage));
        }

        // ---- reads ---------------------------------------------------------------------------------

        [Test]
        public async Task StatusRead_ResolvesAProcessingRow()
        {
            var sale = await _h.NewSaleAsync();
            await _h.Intents.TryBeginAttempt(sale.TenantId, sale.Id, 5);
            _h.Client.OnFindTransferByIdempotencyId = idem => idem == sale.Id + "-a1"
                ? new FinixTransfer { Id = "TRfound000001", State = "SUCCEEDED", Amount = sale.AmountCents, Merchant = FinixTestData.MerchantId, IdempotencyId = idem }
                : null;

            var status = await _h.Provider.GetPaymentIntentStatusAsync(sale.Id);
            Assert.That(status, Is.EqualTo("succeeded"));
            Assert.That(_h.Intents.Raw(sale.Id).FinixTransferId, Is.EqualTo("TRfound000001"));
        }

        [Test]
        public async Task Snapshot_ReportsAmountAndSecret()
        {
            var sale = await _h.NewSaleAsync(4_321);
            var snap = await _h.Provider.GetPaymentIntentSnapshotAsync(sale.Id);
            Assert.That(snap, Is.EqualTo(new PaymentIntentSnapshot(sale.Id, "requires_payment_method", sale.ClientSecret, 4_321)));
        }

        [Test]
        public async Task ExpiredHold_ReadsAsCanceled()
        {
            var hold = PutHold(expires: _h.Clock.Now.AddMinutes(-1));
            Assert.That(await _h.Provider.GetPaymentIntentStatusAsync(hold.Id), Is.EqualTo("canceled"));
            Assert.That(_h.Intents.Raw(hold.Id).Status, Is.EqualTo("canceled"));
        }

        [Test]
        public async Task UnexpiredHold_ReadsAsRequiresCapture_WithCapturableAmount()
        {
            var hold = PutHold(expires: _h.Clock.Now.AddDays(6));
            var details = await _h.Provider.GetCardPresentDetailsAsync(hold.Id);
            Assert.That(details!.Status, Is.EqualTo("requires_capture"));
            Assert.That(details.AmountCapturableCents, Is.EqualTo(5_000));
        }

        [Test]
        public async Task UnknownId_ReadsNull()
        {
            Assert.That(await _h.Provider.GetPaymentIntentStatusAsync("fpi_missing"), Is.Null);
            Assert.That(await _h.Provider.CapturePaymentIntentAsync("fpi_missing", 100), Is.Null);
            Assert.That(await _h.Provider.CancelPaymentIntentAsync("fpi_missing"), Is.Null);
        }

        [Test]
        public async Task FeeLookup_IsZero_AndIncrementalAuthIsUnsupported()
        {
            Assert.That(await _h.Provider.GetActualStripeFeeCentsAsync("fpi_any"), Is.EqualTo(0));
            Assert.That(await _h.Provider.IncrementAuthorizationAsync("fpi_any", 9_999), Is.False);
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        // ---- capture and cancel --------------------------------------------------------------------

        [TestCase(5_000L)]
        [TestCase(3_000L)]
        [TestCase(1L)]
        public async Task Capture_FullOrPartial(long amount)
        {
            var hold = PutHold();
            _h.Client.OnCaptureAuthorization = (auth, cents) => new FinixAuthorization { Id = auth, State = "SUCCEEDED", Amount = 5_000, Transfer = "TRcapture0000001" };
            var status = await _h.Provider.CapturePaymentIntentAsync(hold.Id, amount);

            Assert.That(status, Is.EqualTo("succeeded"));
            var call = _h.Client.Named(nameof(IFinixClient.CaptureAuthorizationAsync)).Single();
            Assert.That(call.Args[0], Is.EqualTo("AUhold0000000001"));
            Assert.That(call.Args[1], Is.EqualTo(amount));
            Assert.That(call.Args[2], Is.EqualTo(CancellationToken.None), "money calls never take the caller's token");
            var row = _h.Intents.Raw(hold.Id);
            Assert.That(row.CapturedCents, Is.EqualTo(amount));
            Assert.That(row.FinixTransferId, Is.EqualTo("TRcapture0000001"));
            Assert.That(row.ChargedCents, Is.EqualTo(amount));
        }

        [Test]
        public void Capture_OverTheHold_IsRefused_WithNoFinixCall()
        {
            var hold = PutHold();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.CapturePaymentIntentAsync(hold.Id, 5_001));
            Assert.That(ex!.Message, Is.EqualTo("Cannot capture more than the amount held on the card."));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [TestCase("succeeded")]
        [TestCase("canceled")]
        [TestCase("requires_payment_method")]
        public async Task Capture_NotCapturable_ReturnsStatus_NoFinixCall(string status)
        {
            var hold = PutHold(status: status);
            Assert.That(await _h.Provider.CapturePaymentIntentAsync(hold.Id, 1_000), Is.EqualTo(status));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [TestCase(0L)]
        [TestCase(-1L)]
        public async Task Capture_ZeroOrLess_VoidsTheHold(long amount)
        {
            var hold = PutHold();
            _h.Client.OnVoidAuthorization = auth => new FinixAuthorization { Id = auth, State = "SUCCEEDED", IsVoid = true };
            Assert.That(await _h.Provider.CapturePaymentIntentAsync(hold.Id, amount), Is.EqualTo("canceled"));
            Assert.That(_h.Client.Count(nameof(IFinixClient.VoidAuthorizationAsync)), Is.EqualTo(1));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CaptureAuthorizationAsync)), Is.EqualTo(0));
        }

        [Test]
        public async Task Capture_FinixErrors_ButTheHoldShowsATransfer_IsCaptured()
        {
            var hold = PutHold();
            _h.Client.OnCaptureAuthorization = (_, _) => throw FinixTestData.Ambiguous();
            _h.Client.OnGetAuthorization = auth => new FinixAuthorization { Id = auth, State = "SUCCEEDED", Transfer = "TRlate000000001" };
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, State = "SUCCEEDED", Amount = 2_000 };

            Assert.That(await _h.Provider.CapturePaymentIntentAsync(hold.Id, 2_000), Is.EqualTo("succeeded"));
            var row = _h.Intents.Raw(hold.Id);
            Assert.That(row.CapturedCents, Is.EqualTo(2_000), "the captured amount comes from Finix's transfer");
            Assert.That(row.FinixTransferId, Is.EqualTo("TRlate000000001"));
        }

        [Test]
        public async Task Capture_FinixErrors_AndTheHoldIsVoid_IsCanceled()
        {
            var hold = PutHold();
            _h.Client.OnCaptureAuthorization = (_, _) => throw FinixApiException.FromResponse(422, "{\"_embedded\":{\"errors\":[{\"message\":\"voided\"}]}}");
            _h.Client.OnGetAuthorization = auth => new FinixAuthorization { Id = auth, State = "SUCCEEDED", IsVoid = true };
            Assert.That(await _h.Provider.CapturePaymentIntentAsync(hold.Id, 2_000), Is.EqualTo("canceled"));
        }

        [Test]
        public void Capture_FinixErrors_AndTheHoldIsUnchanged_Throws()
        {
            var hold = PutHold();
            _h.Client.OnCaptureAuthorization = (_, _) => throw FinixTestData.Ambiguous();
            _h.Client.OnGetAuthorization = auth => new FinixAuthorization { Id = auth, State = "SUCCEEDED" };
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.CapturePaymentIntentAsync(hold.Id, 2_000));
            Assert.That(ex!.Message, Does.StartWith("Finix could not capture the card hold: "));
            Assert.That(_h.Intents.Raw(hold.Id).Status, Is.EqualTo("requires_capture"));
        }

        [Test]
        public async Task Cancel_RequiresPaymentMethod_CancelsLocally()
        {
            var sale = await _h.NewSaleAsync();
            Assert.That(await _h.Provider.CancelPaymentIntentAsync(sale.Id), Is.EqualTo("canceled"));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task Cancel_Hold_VoidsAtFinix()
        {
            var hold = PutHold();
            _h.Client.OnVoidAuthorization = auth => new FinixAuthorization { Id = auth, IsVoid = true };
            Assert.That(await _h.Provider.CancelPaymentIntentAsync(hold.Id), Is.EqualTo("canceled"));
            Assert.That(_h.Client.Named(nameof(IFinixClient.VoidAuthorizationAsync)).Single().Args[0], Is.EqualTo("AUhold0000000001"));
        }

        [Test]
        public async Task Cancel_Hold_VoidFails_AndStateUnknown_ReturnsNull()
        {
            var hold = PutHold();
            _h.Client.OnVoidAuthorization = _ => throw FinixTestData.Ambiguous();
            _h.Client.OnGetAuthorization = _ => throw FinixTestData.Ambiguous();
            Assert.That(await _h.Provider.CancelPaymentIntentAsync(hold.Id), Is.Null);
            Assert.That(_h.Intents.Raw(hold.Id).Status, Is.EqualTo("requires_capture"));
        }

        [TestCase("succeeded")]
        [TestCase("canceled")]
        public async Task Cancel_Terminal_ReturnsAsIs(string status)
        {
            var hold = PutHold(status: status);
            Assert.That(await _h.Provider.CancelPaymentIntentAsync(hold.Id), Is.EqualTo(status));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task Cancel_Processing_ThatStillCannotBeResolved_StaysProcessing()
        {
            var sale = await _h.NewSaleAsync();
            await _h.Intents.TryBeginAttempt(sale.TenantId, sale.Id, 5);
            _h.Client.OnFindTransferByIdempotencyId = _ => null;
            Assert.That(await _h.Provider.CancelPaymentIntentAsync(sale.Id), Is.EqualTo("processing"));
        }

        // ---- refunds -------------------------------------------------------------------------------

        [Test]
        public async Task Refund_Full_SendsOneReversal_WithTheRightBody()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            ReversalsSucceed();
            var result = await _h.Provider.RefundAsync(sale.Id, null, "refund-pass-1-10000");

            var post = _h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Single();
            Assert.That(post.Args[0], Is.EqualTo(FinixTestData.TransferId));
            Assert.That(post.Args[1], Is.EqualTo(10_000L));
            var row = _h.Intents.AllRefunds().Single();
            Assert.That(post.Args[2], Is.EqualTo("rfd_" + row.Id.ToString("N") + "_1"));
            var tags = (IReadOnlyDictionary<string, string>)post.Args[3]!;
            Assert.That(tags["refund_key"], Is.EqualTo("refund-pass-1-10000"));
            Assert.That(tags["ridepass_intent"], Is.EqualTo(sale.Id));
            Assert.That(tags["tenant_id"], Is.EqualTo(FinixTestData.TenantA.ToString()));
            Assert.That(post.Args[4], Is.EqualTo(CancellationToken.None));

            Assert.That(result.Status, Is.EqualTo("succeeded"));
            Assert.That(result.RefundId, Is.EqualTo(row.FinixReversalId));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(10_000));
            Assert.That(_h.Client.Count(nameof(IFinixClient.ListReversalsAsync)), Is.EqualTo(0), "a first refund lists nothing");
        }

        [Test]
        public async Task Refund_PartialThenRemainder()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, 2_500, "k-part");
            await _h.Provider.RefundAsync(sale.Id, null, "k-rest");

            var amounts = _h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Select(c => (long)c.Args[1]!).ToList();
            Assert.That(amounts, Is.EqualTo(new[] { 2_500L, 7_500L }));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(10_000));
        }

        [Test]
        public async Task Refund_OverRefund_IsRefused_WithNoFinixCall()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, 6_000, "k1");

            var over = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 4_001, "k2"));
            Assert.That(over!.Message, Is.EqualTo("Refund of 4001 cents is more than the 4000 cents still refundable on this payment."));
            await _h.Provider.RefundAsync(sale.Id, null, "k3");
            var done = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, null, "k4"));
            Assert.That(done!.Message, Is.EqualTo("This payment has already been fully refunded."));
            var zero = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 0, "k5"));
            Assert.That(zero!.Message, Is.EqualTo("Refund amount must be greater than zero."));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(2));
        }

        [Test]
        public async Task Refund_SameKey_SendsOneReversal()
        {
            var sale = _h.PutSucceededSale();
            ReversalsSucceed();
            var first = await _h.Provider.RefundAsync(sale.Id, 1_000, "refund-ticket-7-1000");
            var second = await _h.Provider.RefundAsync(sale.Id, 1_000, "refund-ticket-7-1000");
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(second, Is.EqualTo(first));
        }

        [Test]
        public async Task Refund_PendingReversal_IsStoredAsPending_AndReturnedOnRepeat()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(new FinixTransfer { Id = "TRpending00001", Type = "REVERSAL", State = "PENDING", Amount = amount });
            var r = await _h.Provider.RefundAsync(sale.Id, 1_000, "k");
            Assert.That(r, Is.EqualTo(new RefundResult("TRpending00001", "pending")));
            Assert.That(await _h.Provider.RefundAsync(sale.Id, 1_000, "k"), Is.EqualTo(r));
            Assert.That(_h.Client.ReversalPosts, Is.EqualTo(1));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(1_000), "a pending refund holds its amount");
        }

        [Test]
        public void Refund_NotCaptured_OrMissing_IsRefused()
        {
            var hold = PutHold();
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(hold.Id, 100, "k"))!.Message,
                Is.EqualTo(FinixPaymentProvider.NotCapturedMessage));
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync("fpi_missing", 100, "k"))!.Message,
                Is.EqualTo(FinixPaymentProvider.PaymentNotFoundMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task Refund_OfACapturedHold_IsBoundByTheCapturedAmount()
        {
            var hold = PutHold(status: "succeeded");
            await _h.Intents.TryTransition(hold.Id, "succeeded", "succeeded", new FinixIntentUpdate { CapturedCents = 3_000, FinixTransferId = "TRholdcap000001" });
            ReversalsSucceed();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(hold.Id, 3_001, "k1"));
            Assert.That(ex!.Message, Does.Contain("3000 cents still refundable"));
            await _h.Provider.RefundAsync(hold.Id, null, "k2");
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Single().Args[1], Is.EqualTo(3_000L));
        }

        [Test]
        public async Task Refund_DuplicateOfAReversalOfThisTransfer_IsAdopted()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(422,
                "{\"_embedded\":{\"errors\":[{\"message\":\"Reversal already exists with idempotency id\",\"transfer\":\"TRorigrev000001\"}]}}");
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, Type = "REVERSAL", State = "SUCCEEDED", Amount = 1_000, ParentTransfer = FinixTestData.TransferId };

            var r = await _h.Provider.RefundAsync(sale.Id, 1_000, "k");
            Assert.That(r, Is.EqualTo(new RefundResult("TRorigrev000001", "succeeded")));
            Assert.That(_h.Intents.AllRefunds().Single().FinixReversalId, Is.EqualTo("TRorigrev000001"));
        }

        [TestCase("DEBIT", FinixTestData.TransferId)]
        [TestCase("REVERSAL", "TRsomeOtherSale01")]
        [TestCase("REVERSAL", null)]
        public void Refund_DuplicateThatIsNotAReversalOfThisTransfer_IsNotAdopted(string type, string? parent)
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(422,
                "{\"_embedded\":{\"errors\":[{\"message\":\"already exists with idempotency id\",\"transfer\":\"TRstranger00001\"}]}}");
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, Type = type, State = "SUCCEEDED", Amount = 1_000, ParentTransfer = parent };

            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 1_000, "k"));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundUnknownMessage));
            var row = _h.Intents.AllRefunds().Single();
            Assert.That(row.IsOpen, Is.True, "the row stays open for the retry to settle");
            Assert.That(_h.ProviderLog.Has(LogLevel.Error, "not a reversal of this payment"), Is.True);
        }

        [Test]
        public async Task Refund_FailedReversal_MarksFailed_AndFreesTheAmount()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(new FinixTransfer { Id = "TRfail00000001", Type = "REVERSAL", State = "FAILED", Amount = amount, FailureMessage = "Insufficient merchant balance" });
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 10_000, "k1"));
            Assert.That(ex!.Message, Is.EqualTo("Finix declined the refund: Insufficient merchant balance"));
            Assert.That(_h.Intents.AllRefunds().Single().Status, Is.EqualTo("failed"));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(0));

            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, null, "k2");
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Last().Args[1], Is.EqualTo(10_000L), "the failed row holds nothing");
        }

        [Test]
        public void Refund_Definitive422_Fails_And409_SaysDisputed()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(422, "{\"_embedded\":{\"errors\":[{\"message\":\"refund_amount exceeds the remaining amount\"}]}}");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 500, "k1"));
            Assert.That(ex!.Message, Is.EqualTo("Finix declined the refund: refund_amount exceeds the remaining amount"));

            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(409, "{}");
            var disputed = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 500, "k2"));
            Assert.That(disputed!.Message, Is.EqualTo("Finix would not refund this payment because it is disputed."));
            Assert.That(_h.Intents.AllRefunds().All(r => r.Status == "failed"), Is.True);
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(0));
        }

        [Test]
        public void Refund_409WhilePaymentIsPending_SaysStillSettling_NotDisputed()
        {
            var sale = _h.PutSucceededSale();
            // The body Finix sent in the sandbox for a partial refund of a just-captured hold.
            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(409,
                "{\"_embedded\":{\"errors\":[{\"code\":\"CONFLICT\",\"message\":\"Transfer TRpending1 is in the PENDING state, please reattempt to reverse with full amount or wait until Transfer has succeeded to refund with partial amount.\"}]}}");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 500, "k1"));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundStillSettlingMessage));
            Assert.That(_h.Intents.AllRefunds().Single().Status, Is.EqualTo("failed"));
            Assert.That(_h.Intents.Raw(sale.Id).RefundedCents, Is.EqualTo(0));
        }

        [Test]
        public void Refund_408_IsUnknown_NotDefinitive()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, _, _, _) => throw FinixApiException.FromResponse(408, "{}");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 500, "k1"));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.RefundUnknownMessage));
            Assert.That(_h.Intents.AllRefunds().Single().IsOpen, Is.True);
        }

        [Test]
        public void Refund_ClientRefusesBeforeSending_FailsTheRow()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnCreateReversal = (_, _, _, _) => throw new InvalidOperationException(FinixClient.NotConfiguredMessage);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 500, "k1"));
            Assert.That(ex!.Message, Is.EqualTo("Finix declined the refund: " + FinixClient.NotConfiguredMessage));
            Assert.That(_h.Intents.AllRefunds().Single().Status, Is.EqualTo("failed"));
        }

        [Test]
        public async Task Refund_FailedRowRetried_UsesAttempt2_ClearedReversal_AndRechecksTheAmount()
        {
            var sale = _h.PutSucceededSale(amount: 10_000);
            _h.Client.OnCreateReversal = (_, amount, _, _) => Task.FromResult(new FinixTransfer { Id = "TRfail00000001", Type = "REVERSAL", State = "FAILED", Amount = amount });
            Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 6_000, "k-retry"));

            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, 7_000, "k-other");

            var over = Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.RefundAsync(sale.Id, 6_000, "k-retry"));
            Assert.That(over!.Message, Is.EqualTo("Refund of 6000 cents is more than the 3000 cents still refundable on this payment."));

            var r = await _h.Provider.RefundAsync(sale.Id, null, "k-retry");
            var row = _h.Intents.AllRefunds().Single(x => x.IdempotencyKey == "k-retry");
            Assert.That(row.AttemptCount, Is.EqualTo(2));
            Assert.That(row.AmountCents, Is.EqualTo(3_000));
            Assert.That(row.Status, Is.EqualTo("succeeded"));
            Assert.That(r.RefundId, Is.EqualTo(row.FinixReversalId));
            var lastPost = _h.Client.Named(nameof(IFinixClient.CreateReversalAsync)).Last();
            Assert.That(lastPost.Args[2], Is.EqualTo("rfd_" + row.Id.ToString("N") + "_2"), "a new attempt gets a new Finix idempotency id");
            Assert.That(lastPost.Args[1], Is.EqualTo(3_000L));
        }

        // Fee credit math lives in FinixIntentRepository.SizeRefund (SQL transaction). The in-memory
        // repository mirrors it line for line, so these pin the provider's wiring and the documented
        // math; the SQL itself is covered only by the sandbox and review.
        [Test]
        public async Task FeeCredit_IsProportional_AndExactOnTheFinalRefund()
        {
            var sale = _h.PutSucceededSale(amount: 10_000, fee: 300);
            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, 2_500, "k1", refundApplicationFee: true);
            await _h.Provider.RefundAsync(sale.Id, 3_333, "k2", refundApplicationFee: true);
            await _h.Provider.RefundAsync(sale.Id, null, "k3", refundApplicationFee: true);

            var credits = _h.Intents.AllRefunds().Select(r => r.FeeCreditCents).ToList();
            Assert.That(credits, Is.EqualTo(new[] { 75L, 99L, 126L }), "2500 -> 75, 3333 -> 99 (floored), the last refund takes the exact rest");
            Assert.That(credits.Sum(), Is.EqualTo(300));
            Assert.That(await _h.Intents.OutstandingFeeCreditCents(FinixTestData.TenantA), Is.EqualTo(300));
        }

        [Test]
        public async Task FeeCredit_IsZero_WithoutTheFlag_OrWithoutAFee()
        {
            var withFee = _h.PutSucceededSale(amount: 10_000, fee: 300);
            var noFee = _h.PutSucceededSale(id: FinixIds.NewIntentId(), amount: 10_000, fee: 0);
            _h.Intents.Put(new FinixPaymentIntent
            {
                Id = noFee.Id, TenantId = noFee.TenantId, Mode = "sale", AmountCents = 10_000, MerchantId = FinixTestData.MerchantId,
                Environment = "sandbox", Status = "succeeded", ClientSecret = noFee.ClientSecret, FinixTransferId = "TRnofee0000001", AttemptCount = 1,
            });
            ReversalsSucceed();
            await _h.Provider.RefundAsync(withFee.Id, 5_000, "k1", refundApplicationFee: false);
            await _h.Provider.RefundAsync(noFee.Id, 5_000, "k2", refundApplicationFee: true);
            Assert.That(_h.Intents.AllRefunds().Select(r => r.FeeCreditCents), Is.All.EqualTo(0L));
        }

        [TestCase(1L, 3L, 0L)]
        [TestCase(9_999L, 300L, 299L)]
        [TestCase(1L, 10_000L, 1L)]
        public async Task FeeCredit_RoundingEdges_FloorTowardZero(long refund, long fee, long expected)
        {
            var sale = _h.PutSucceededSale(amount: 10_000, fee: fee);
            ReversalsSucceed();
            await _h.Provider.RefundAsync(sale.Id, refund, "k", refundApplicationFee: true);
            Assert.That(_h.Intents.AllRefunds().Single().FeeCreditCents, Is.EqualTo(expected));
        }

        [Test]
        public async Task GetFees_IsTenantScoped()
        {
            var sale = _h.PutSucceededSale();
            _h.Client.OnListFees = _ => new[] { new FinixFee { Id = "FE1", Amount = 59 } };
            var fees = await _h.Provider.GetFeesAsync(FinixTestData.TenantA, sale.Id);
            Assert.That(fees.Single().Amount, Is.EqualTo(59));
            Assert.ThrowsAsync<InvalidOperationException>(() => _h.Provider.GetFeesAsync(FinixTestData.TenantB, sale.Id));
            Assert.That(_h.Client.Count(nameof(IFinixClient.ListFeesForTransferAsync)), Is.EqualTo(1));
        }

        // ---- Stripe-only members -------------------------------------------------------------------

        private static IEnumerable<TestCaseData> StripeOnlyCalls()
        {
            var md = new Dictionary<string, string>();
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateTransferAsync("acct_1", 100, "usd"))).SetName("CreateTransfer");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => Task.FromResult(p.VerifyAndParseWebhook("{}", "sig")))).SetName("VerifyAndParseWebhook");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateConnectAccountAsync("a@b.c", "T"))).SetName("CreateConnectAccount");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateAccountLinkAsync("acct_1", "r", "f"))).SetName("CreateAccountLink");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.GetConnectAccountStatusAsync("acct_1"))).SetName("GetConnectAccountStatus");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.TestConnectAccountAsync("acct_1"))).SetName("TestConnectAccount");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.TestPlatformAccountAsync())).SetName("TestPlatformAccount");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.SummarizeBalanceTransactionsAsync(DateTime.UtcNow, DateTime.UtcNow))).SetName("SummarizeBalance");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateTerminalConnectionTokenAsync())).SetName("TerminalConnectionToken");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateTerminalLocationAsync("T", new TerminalLocationAddress("1", "c", "US", "1")))).SetName("TerminalLocation");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateCardPresentPaymentIntentAsync(100, "usd", "tml_1", md))).SetName("CardPresentPaymentIntent");
            yield return new TestCaseData((Func<FinixPaymentProvider, Task>)(p => p.CreateCardPresentHoldPaymentIntentAsync(100, "usd", "tml_1", md))).SetName("CardPresentHold");
        }

        [TestCaseSource(nameof(StripeOnlyCalls))]
        public void FinixStripeOnlyMethod_Throws(Func<FinixPaymentProvider, Task> call)
        {
            var ex = Assert.CatchAsync<InvalidOperationException>(async () => await call(_h.Provider));
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.StripeOnlyMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
        }
    }
}
