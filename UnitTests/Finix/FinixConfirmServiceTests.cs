using System.Text.Json;
using NUnit.Framework;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixConfirmServiceTests
    {
        private FinixHarness _h = null!;
        private int _transfers;

        [SetUp]
        public void SetUp()
        {
            _h = new FinixHarness();
            _h.Ambient.Current = FinixTestData.FinixTenant();
            _transfers = 0;
            _h.Client.OnCreateBuyerIdentity = (_, _) => new FinixIdentity { Id = "IDbuyer00000001" };
            _h.Client.OnCreateTokenInstrument = (token, identity) => new FinixPaymentInstrument { Id = "PI" + token, Brand = "VISA", LastFour = "4242", Identity = identity };
        }

        private void TransfersSucceed() =>
            _h.Client.OnCreateTransfer = (req, _) => Task.FromResult(new FinixTransfer
            {
                Id = "TRsale" + (++_transfers).ToString("D9"),
                State = "SUCCEEDED",
                Amount = req.Amount,
                Merchant = req.Merchant,
                IdempotencyId = req.IdempotencyId,
            });

        private void TransfersDecline(string code = "INSUFFICIENT_FUNDS") =>
            _h.Client.OnCreateTransfer = (req, _) => Task.FromResult(new FinixTransfer
            {
                Id = "TRfail" + (++_transfers).ToString("D9"),
                State = "FAILED",
                Amount = req.Amount,
                FailureCode = code,
                FailureMessage = "Card declined by issuer",
                IdempotencyId = req.IdempotencyId,
            });

        private List<FinixTransferRequest> TransferRequests() =>
            _h.Client.Named(nameof(IFinixClient.CreateTransferAsync)).Select(c => (FinixTransferRequest)c.Args[0]!).ToList();

        private void MakeProcessing(FinixPaymentIntent intent) => _h.Intents.TryBeginAttempt(intent.TenantId, intent.Id, 5).GetAwaiter().GetResult();

        // ---- token sale ----------------------------------------------------------------------------

        [Test]
        public async Task SaleSuccess_SendsExactlyOneTransfer_WithTheRightFields()
        {
            var sale = await _h.NewSaleAsync(amount: 12_345, fee: 370);
            TransfersSucceed();
            var result = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TKcard1", "fs_123");

            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            var req = TransferRequests().Single();
            Assert.That(req.Amount, Is.EqualTo(12_345));
            Assert.That(req.Currency, Is.EqualTo("USD"));
            Assert.That(req.Merchant, Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(req.Source, Is.EqualTo("PITKcard1"));
            Assert.That(req.SupplementalFee, Is.EqualTo(370));
            Assert.That(req.IdempotencyId, Is.EqualTo(sale.Id + "-a1"));
            Assert.That(req.FraudSessionId, Is.EqualTo("fs_123"));
            Assert.That(req.Device, Is.Null);
            Assert.That(req.Tags!["ridepass_intent"], Is.EqualTo(sale.Id));
            Assert.That(req.Tags["tenant_id"], Is.EqualTo(FinixTestData.TenantA.ToString()));
            Assert.That(req.Tags["purchase_kind"], Is.EqualTo("pass"));

            var row = _h.Intents.Raw(sale.Id);
            Assert.That(row.Status, Is.EqualTo("succeeded"));
            Assert.That(row.FinixTransferId, Is.EqualTo("TRsale000000001"));
            Assert.That(row.BuyerIdentityId, Is.EqualTo("IDbuyer00000001"));
            Assert.That(row.PaymentInstrumentId, Is.EqualTo("PITKcard1"));
            Assert.That(row.CardLast4, Is.EqualTo("4242"));
            Assert.That(row.ConfirmedAt, Is.EqualTo(_h.Clock.Now));
        }

        [Test]
        public async Task SaleWithoutFee_SendsNoSupplementalFee()
        {
            var sale = await _h.NewSaleAsync(fee: 0);
            TransfersSucceed();
            await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(TransferRequests().Single().SupplementalFee, Is.Null);
            Assert.That(TransferRequests().Single().FraudSessionId, Is.Null);
        }

        [Test]
        public async Task AlreadySucceeded_ReturnsSucceeded_WithNoFinixCall()
        {
            var sale = await _h.NewSaleAsync();
            TransfersSucceed();
            await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            var calls = _h.Client.Calls.Count;
            var again = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK2", null);
            Assert.That(again.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            Assert.That(_h.Client.Calls.Count, Is.EqualTo(calls));
            Assert.That(TransferRequests(), Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Hold_SendsAnAuthorization_WithNoFee()
        {
            var hold = await _h.NewHoldAsync(5_000);
            var expires = new DateTimeOffset(_h.Clock.Now.AddDays(7));
            _h.Client.OnCreateAuthorization = req => new FinixAuthorization { Id = "AUhold0000000009", State = "SUCCEEDED", Amount = req.Amount, ExpiresAt = expires, Merchant = req.Merchant };
            var result = await _h.Confirm.ConfirmWithTokenAsync(hold.TenantId, hold.ClientSecret, "TK1", null);

            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusRequiresCapture));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CreateTransferAsync)), Is.EqualTo(0));
            var req = (FinixAuthorizationRequest)_h.Client.Named(nameof(IFinixClient.CreateAuthorizationAsync)).Single().Args[0]!;
            Assert.That(req.Amount, Is.EqualTo(5_000));
            Assert.That(req.IdempotencyId, Is.EqualTo(hold.Id + "-a1"));
            Assert.That(typeof(FinixAuthorizationRequest).GetProperty("SupplementalFee"), Is.Null, "a hold has no fee field at all");
            var row = _h.Intents.Raw(hold.Id);
            Assert.That(row.Status, Is.EqualTo("requires_capture"));
            Assert.That(row.FinixAuthorizationId, Is.EqualTo("AUhold0000000009"));
            Assert.That(row.AuthorizationExpiresAt, Is.EqualTo(expires.UtcDateTime));
        }

        // ---- declines and attempts ------------------------------------------------------------------

        [Test]
        public async Task Decline_As201Failed_IsFailed_AndRetryable()
        {
            var sale = await _h.NewSaleAsync();
            TransfersDecline();
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusFailed));
            Assert.That(r.CanRetry, Is.True);
            Assert.That(r.Error, Is.EqualTo("The card has insufficient funds. Try a different card."));
            Assert.That(r.FailureCode, Is.EqualTo("INSUFFICIENT_FUNDS"));
            var row = _h.Intents.Raw(sale.Id);
            Assert.That(row.Status, Is.EqualTo("requires_payment_method"));
            Assert.That(row.FailureMessage, Is.EqualTo("Card declined by issuer"));
        }

        [Test]
        public async Task Decline_As402_IsFailed_AndRetryable()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (_, _) => throw FinixApiException.FromResponse(402,
                "{\"failure_code\":\"EXPIRED_CARD\",\"_embedded\":{\"errors\":[{\"code\":\"DECLINED\",\"message\":\"Expired\"}]}}");
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusFailed));
            Assert.That(r.CanRetry, Is.True);
            Assert.That(r.Error, Is.EqualTo("The card has expired. Try a different card."));
            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("requires_payment_method"));
        }

        [TestCase(401)]
        [TestCase(403)]
        [TestCase(429)]
        public async Task ServerSideRefusal_SaysTheProcessorRefused(int status)
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (_, _) => throw FinixApiException.FromResponse(status, "{}");
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.ProcessorRefusedMessage));
            Assert.That(r.CanRetry, Is.True);
        }

        [Test]
        public async Task SecondAttempt_UsesA2_AndReusesTheBuyer()
        {
            var sale = await _h.NewSaleAsync();
            TransfersDecline();
            await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            TransfersSucceed();
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK2", null);

            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            Assert.That(TransferRequests().Select(t => t.IdempotencyId), Is.EqualTo(new[] { sale.Id + "-a1", sale.Id + "-a2" }));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CreateBuyerIdentityAsync)), Is.EqualTo(1));
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateTokenInstrumentAsync)).Last().Args[1], Is.EqualTo("IDbuyer00000001"));
        }

        [Test]
        public async Task AttemptCap_CancelsTheIntent()
        {
            _h = new FinixHarness(FinixTestData.Options(maxAttempts: 2));
            SetUpClient();
            var sale = await _h.NewSaleAsync();
            TransfersDecline();
            var first = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            var second = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK2", null);
            var third = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK3", null);

            Assert.That(first.CanRetry, Is.True);
            Assert.That(second.AttemptsExhausted, Is.True);
            Assert.That(second.CanRetry, Is.False);
            Assert.That(second.Error, Does.EndWith(FinixConfirmService.AttemptsExhaustedMessage));
            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("canceled"));
            Assert.That(third.Error, Is.EqualTo(FinixConfirmService.SessionExpiredMessage));
            Assert.That(TransferRequests(), Has.Count.EqualTo(2));
        }

        private void SetUpClient()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            _h.Client.OnCreateBuyerIdentity = (_, _) => new FinixIdentity { Id = "IDbuyer00000001" };
            _h.Client.OnCreateTokenInstrument = (token, identity) => new FinixPaymentInstrument { Id = "PI" + token, Identity = identity };
        }

        [Test]
        public async Task TwoConcurrentConfirms_ProduceOneTransfer()
        {
            var sale = await _h.NewSaleAsync();
            var gate = new TaskCompletionSource<FinixTransfer>(TaskCreationOptions.RunContinuationsAsynchronously);
            _h.Client.OnCreateTransfer = (req, _) => gate.Task;
            _h.Client.OnFindTransferByIdempotencyId = _ => null;

            var a = _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            var b = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK2", null);
            Assert.That(b.Status, Is.EqualTo(FinixConfirmResult.StatusProcessing));
            Assert.That(b.Error, Is.EqualTo(FinixConfirmService.StillCheckingMessage));

            gate.SetResult(new FinixTransfer { Id = "TRonly00000001", State = "SUCCEEDED", Amount = sale.AmountCents, Merchant = FinixTestData.MerchantId });
            Assert.That((await a).Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            Assert.That(TransferRequests(), Has.Count.EqualTo(1));
        }

        [Test]
        public async Task TokenInstrument4xx_RevertsAndIsRetryable_NoCharge()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTokenInstrument = (_, _) => throw FinixApiException.FromResponse(422, "{\"_embedded\":{\"errors\":[{\"message\":\"token expired\"}]}}");
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TKbad", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusFailed));
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.CardNotVerifiedMessage));
            Assert.That(r.CanRetry, Is.True);
            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("requires_payment_method"));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CreateTransferAsync)), Is.EqualTo(0));
        }

        [Test]
        public async Task TokenInstrumentNoAnswer_RevertsWithNotChargedMessage()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTokenInstrument = (_, _) => throw FinixTestData.Ambiguous();
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.NoResponseNotChargedMessage));
            Assert.That(r.CanRetry, Is.True);
        }

        [TestCase(500)]
        [TestCase(408)]
        [TestCase(409)]
        public async Task AmbiguousTransfer_LeavesProcessing(int status)
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (_, _) => throw FinixApiException.FromResponse(status, "{}");
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusProcessing));
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.OutcomeUnknownMessage));
            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("processing"));
        }

        [Test]
        public async Task PendingTransfer_LeavesProcessing_WithoutStoringItsId()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (req, _) => Task.FromResult(new FinixTransfer { Id = "TRpend00000001", State = "PENDING", Amount = req.Amount });
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusProcessing));
            Assert.That(_h.Intents.Raw(sale.Id).FinixTransferId, Is.Null);
        }

        [Test]
        public async Task DuplicateTransfer_FetchesAndAppliesTheOriginal()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (_, _) => throw FinixApiException.FromResponse(422,
                "{\"_embedded\":{\"errors\":[{\"message\":\"Transfer already exists with idempotency id\",\"transfer\":\"TRoriginal00001\"}]}}");
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, State = "SUCCEEDED", Amount = sale.AmountCents, Merchant = FinixTestData.MerchantId };
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            Assert.That(_h.Intents.Raw(sale.Id).FinixTransferId, Is.EqualTo("TRoriginal00001"));
        }

        [Test]
        public async Task DuplicateTransfer_ThatDoesNotMatchTheIntent_IsNotApplied()
        {
            var sale = await _h.NewSaleAsync(amount: 10_000);
            _h.Client.OnCreateTransfer = (_, _) => throw FinixApiException.FromResponse(422,
                "{\"_embedded\":{\"errors\":[{\"message\":\"Transfer already exists with idempotency id\",\"transfer\":\"TRoriginal00002\"}]}}");
            _h.Client.OnGetTransfer = id => new FinixTransfer { Id = id, State = "SUCCEEDED", Amount = 9_999, Merchant = FinixTestData.MerchantId };
            var r = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusProcessing));
            Assert.That(_h.Intents.Raw(sale.Id).FinixTransferId, Is.Null);
        }

        // ---- resolve ---------------------------------------------------------------------------------

        [Test]
        public async Task Resolve_ByIdempotencyId_AppliesTheTransfer()
        {
            var sale = await _h.NewSaleAsync();
            MakeProcessing(sale);
            _h.Client.OnFindTransferByIdempotencyId = idem => new FinixTransfer { Id = "TRresolved00001", State = "SUCCEEDED", Amount = sale.AmountCents, IdempotencyId = idem };
            var resolved = await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id));
            Assert.That(resolved.Status, Is.EqualTo("succeeded"));
            Assert.That(_h.Client.Named(nameof(IFinixClient.FindTransferByIdempotencyIdAsync)).Single().Args[0], Is.EqualTo(sale.Id + "-a1"));
        }

        [Test]
        public async Task Resolve_Hold_ByIdempotencyId_AppliesTheAuthorization()
        {
            var hold = await _h.NewHoldAsync();
            MakeProcessing(hold);
            _h.Client.OnFindAuthorizationByIdempotencyId = idem => new FinixAuthorization { Id = "AUres0000000001", State = "SUCCEEDED", Amount = hold.AmountCents, IdempotencyId = idem };
            var resolved = await _h.Confirm.ResolveAsync(_h.Intents.Raw(hold.Id));
            Assert.That(resolved.Status, Is.EqualTo("requires_capture"));
            Assert.That(resolved.FinixAuthorizationId, Is.EqualTo("AUres0000000001"));
        }

        [Test]
        public async Task Resolve_CancelsOnlyAfterTheWindow()
        {
            var sale = await _h.NewSaleAsync();
            MakeProcessing(sale);
            _h.Client.OnFindTransferByIdempotencyId = _ => null;
            var window = 2 * _h.Options.TimeoutSeconds + 30;

            _h.Clock.Advance(TimeSpan.FromSeconds(window - 1));
            Assert.That((await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id))).Status, Is.EqualTo("processing"));
            _h.Clock.Advance(TimeSpan.FromSeconds(2));
            var canceled = await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id));
            Assert.That(canceled.Status, Is.EqualTo("canceled"));
            Assert.That(canceled.FailureCode, Is.EqualTo("NO_RESPONSE"));
        }

        [Test]
        public async Task Resolve_FinixUnreachable_LeavesTheRowAlone_EvenAfterTheWindow()
        {
            var sale = await _h.NewSaleAsync();
            MakeProcessing(sale);
            _h.Client.OnFindTransferByIdempotencyId = _ => throw FinixTestData.Ambiguous();
            _h.Clock.Advance(TimeSpan.FromHours(1));
            Assert.That((await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id))).Status, Is.EqualTo("processing"));
        }

        [Test]
        public async Task WrongTenantOrSecret_IsNotFound()
        {
            var sale = await _h.NewSaleAsync();
            TransfersSucceed();
            var wrongTenant = await _h.Confirm.ConfirmWithTokenAsync(FinixTestData.TenantB, sale.ClientSecret, "TK1", null);
            var wrongSecret = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.Id + "_secret_" + new string('0', 48), "TK1", null);
            var garbage = await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, "pi_123_secret_abc", "TK1", null);
            Assert.That(wrongTenant.Status, Is.EqualTo(FinixConfirmResult.StatusNotFound));
            Assert.That(wrongSecret.Status, Is.EqualTo(FinixConfirmResult.StatusNotFound));
            Assert.That(garbage.Status, Is.EqualTo(FinixConfirmResult.StatusNotFound));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        // ---- reuse -----------------------------------------------------------------------------------

        private async Task<FinixPaymentIntent> PaidSource()
        {
            var source = await _h.NewSaleAsync(amount: 2_000);
            TransfersSucceed();
            await _h.Confirm.ConfirmWithTokenAsync(source.TenantId, source.ClientSecret, "TKfirst", null);
            return _h.Intents.Raw(source.Id);
        }

        [Test]
        public async Task Reuse_CopiesTheInstrument_AndCharges()
        {
            var source = await PaidSource();
            var target = await _h.NewSaleAsync(amount: 3_000);
            var r = await _h.Confirm.ConfirmReusingAsync(target.TenantId, target.ClientSecret, source.ClientSecret);
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            var req = TransferRequests().Last();
            Assert.That(req.Source, Is.EqualTo("PITKfirst"));
            Assert.That(req.Amount, Is.EqualTo(3_000));
            Assert.That(req.IdempotencyId, Is.EqualTo(target.Id + "-a1"));
            Assert.That(_h.Intents.Raw(target.Id).BuyerIdentityId, Is.EqualTo(source.BuyerIdentityId));
        }

        [Test]
        public async Task Reuse_StaleSource_IsRejected()
        {
            var source = await PaidSource();
            var target = await _h.NewSaleAsync();
            _h.Clock.Advance(TimeSpan.FromMinutes(31));
            var calls = _h.Client.Calls.Count;
            var r = await _h.Confirm.ConfirmReusingAsync(target.TenantId, target.ClientSecret, source.ClientSecret);
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.ReuseExpiredMessage));
            Assert.That(r.CanRetry, Is.False);
            Assert.That(_h.Client.Calls.Count, Is.EqualTo(calls));
            Assert.That(_h.Intents.Raw(target.Id).Status, Is.EqualTo("requires_payment_method"));
        }

        [Test]
        public async Task Reuse_UnconfirmedSource_OrItself_IsRejected()
        {
            var unpaid = await _h.NewSaleAsync();
            var target = await _h.NewSaleAsync();
            Assert.That((await _h.Confirm.ConfirmReusingAsync(target.TenantId, target.ClientSecret, unpaid.ClientSecret)).Error,
                Is.EqualTo(FinixConfirmService.ReuseExpiredMessage));
            Assert.That((await _h.Confirm.ConfirmReusingAsync(target.TenantId, target.ClientSecret, target.ClientSecret)).Error,
                Is.EqualTo(FinixConfirmService.ReuseExpiredMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task Reuse_SourceFromAnotherTenant_IsRejected()
        {
            var source = await PaidSource();
            var target = await _h.NewSaleAsync();
            var raw = _h.Intents.Raw(target.Id);
            raw.TenantId = FinixTestData.TenantB;
            _h.Intents.Put(raw);
            var r = await _h.Confirm.ConfirmReusingAsync(FinixTestData.TenantB, target.ClientSecret, source.ClientSecret);
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.ReuseExpiredMessage));
        }

        // ---- device (PAX) ----------------------------------------------------------------------------

        [Test]
        public async Task DeviceConfirm_SendsDeviceAndOperationKey_NoSource_WithTheTerminalTimeout()
        {
            var sale = await _h.NewSaleAsync(amount: 4_200, fee: 126);
            _h.Client.OnCreateTransfer = (req, _) => Task.FromResult(new FinixTransfer
            {
                Id = "TRcp0000000001",
                State = "SUCCEEDED",
                Amount = req.Amount,
                CardPresentDetails = new FinixCardPresentDetails { Brand = "MASTERCARD", MaskedAccountNumber = "*****5454" },
            });
            var r = await _h.Confirm.ConfirmOnDeviceAsync(sale.TenantId, sale.Id, "DVpax000000001");

            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            var call = _h.Client.Named(nameof(IFinixClient.CreateTransferAsync)).Single();
            var req = (FinixTransferRequest)call.Args[0]!;
            Assert.That(req.Device, Is.EqualTo("DVpax000000001"));
            Assert.That(req.OperationKey, Is.EqualTo("CARD_PRESENT_DEBIT"));
            Assert.That(req.Source, Is.Null);
            // Deviation from the design text ("no merchant"): FinixClient requires a merchant on every
            // transfer, so the device sale sends the intent's own merchant. Pinned so a change is noticed.
            Assert.That(req.Merchant, Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(req.SupplementalFee, Is.EqualTo(126));
            Assert.That(req.IdempotencyId, Is.EqualTo(sale.Id + "-a1"));
            Assert.That(call.Args[1], Is.EqualTo(_h.Options.TerminalTimeoutSeconds));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CreateBuyerIdentityAsync)), Is.EqualTo(0));
            var row = _h.Intents.Raw(sale.Id);
            Assert.That(row.DeviceId, Is.EqualTo("DVpax000000001"));
            Assert.That(row.CardBrand, Is.EqualTo("MASTERCARD"));
            Assert.That(row.CardLast4, Is.EqualTo("5454"));
        }

        [Test]
        public async Task DeviceConfirm_OnAHold_IsRefused()
        {
            var hold = await _h.NewHoldAsync();
            var r = await _h.Confirm.ConfirmOnDeviceAsync(hold.TenantId, hold.Id, "DV1");
            Assert.That(r.Error, Is.EqualTo(FinixConfirmService.TerminalHoldUnsupportedMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public async Task DeviceConfirm_OtherTenantsIntent_IsNotFound()
        {
            var sale = await _h.NewSaleAsync();
            var r = await _h.Confirm.ConfirmOnDeviceAsync(FinixTestData.TenantB, sale.Id, "DV1");
            Assert.That(r.Status, Is.EqualTo(FinixConfirmResult.StatusNotFound));
        }

        [Test]
        public async Task DeviceTimeout_ResolvesWithTheTerminalWindow()
        {
            var sale = await _h.NewSaleAsync();
            _h.Client.OnCreateTransfer = (_, _) => throw FinixTestData.Ambiguous();
            await _h.Confirm.ConfirmOnDeviceAsync(sale.TenantId, sale.Id, "DV1");
            _h.Client.OnFindTransferByIdempotencyId = _ => null;

            _h.Clock.Advance(TimeSpan.FromSeconds(2 * _h.Options.TimeoutSeconds + 31));
            Assert.That((await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id))).Status, Is.EqualTo("processing"), "a terminal gets the longer window");
            _h.Clock.Advance(TimeSpan.FromSeconds(2 * _h.Options.TerminalTimeoutSeconds));
            Assert.That((await _h.Confirm.ResolveAsync(_h.Intents.Raw(sale.Id))).Status, Is.EqualTo("canceled"));
        }

        // ---- late results ----------------------------------------------------------------------------

        [Test]
        public async Task LateSuccess_OnACanceledSale_BecomesSucceeded()
        {
            var sale = await _h.NewSaleAsync();
            await _h.Intents.TryTransition(sale.Id, "requires_payment_method", "canceled");
            var transfer = new FinixTransfer
            {
                Id = "TRlate000000002",
                Type = "DEBIT",
                State = "SUCCEEDED",
                Amount = sale.AmountCents,
                Merchant = FinixTestData.MerchantId,
                Tags = new Dictionary<string, string> { ["ridepass_intent"] = sale.Id },
            };
            var after = await _h.Confirm.ApplyTransferAsync(transfer);
            Assert.That(after!.Status, Is.EqualTo("succeeded"));
            Assert.That(after.FinixTransferId, Is.EqualTo("TRlate000000002"));
        }

        [Test]
        public async Task LateAuthorization_OnACanceledHold_IsVoided()
        {
            var hold = await _h.NewHoldAsync();
            await _h.Intents.TryTransition(hold.Id, "requires_payment_method", "canceled");
            _h.Client.OnVoidAuthorization = id => new FinixAuthorization { Id = id, IsVoid = true };
            var auth = new FinixAuthorization
            {
                Id = "AUlate000000001",
                State = "SUCCEEDED",
                Amount = hold.AmountCents,
                Tags = new Dictionary<string, string> { ["ridepass_intent"] = hold.Id },
            };
            var after = await _h.Confirm.ApplyAuthorizationAsync(auth);
            Assert.That(_h.Client.Named(nameof(IFinixClient.VoidAuthorizationAsync)).Single().Args[0], Is.EqualTo("AUlate000000001"));
            Assert.That(after!.Status, Is.EqualTo("canceled"));
        }

        [Test]
        public async Task LateFailure_OfAnEarlierAttempt_DoesNotFailTheCurrentOne()
        {
            var sale = await _h.NewSaleAsync();
            TransfersDecline();
            await _h.Confirm.ConfirmWithTokenAsync(sale.TenantId, sale.ClientSecret, "TK1", null);
            MakeProcessing(_h.Intents.Raw(sale.Id));   // attempt 2 in flight
            var stale = new FinixTransfer
            {
                Id = "TRfail000000001", State = "FAILED", Amount = sale.AmountCents, IdempotencyId = sale.Id + "-a1",
                Tags = new Dictionary<string, string> { ["ridepass_intent"] = sale.Id },
            };
            var after = await _h.Confirm.ApplyTransferAsync(stale);
            Assert.That(after!.Status, Is.EqualTo("processing"));
        }

        [Test]
        public async Task LateTransfer_WithAnotherAmount_IsIgnored()
        {
            var sale = await _h.NewSaleAsync(amount: 10_000);
            await _h.Intents.TryTransition(sale.Id, "requires_payment_method", "canceled");
            var wrong = new FinixTransfer
            {
                Id = "TRwrong00000001", State = "SUCCEEDED", Amount = 1, Tags = new Dictionary<string, string> { ["ridepass_intent"] = sale.Id },
            };
            Assert.That(await _h.Confirm.ApplyTransferAsync(wrong), Is.Null);
            Assert.That(_h.Intents.Raw(sale.Id).Status, Is.EqualTo("canceled"));
        }

        [Test]
        public void BuildTags_CapsAt20_AndTruncates()
        {
            var md = new Dictionary<string, string>();
            for (var i = 0; i < 30; i++) md["k" + i] = new string('v', 600);
            md[new string('x', 60)] = "long key";
            var intent = FinixTestData.SucceededSale("fpi_tags");
            intent.MetadataJson = JsonSerializer.Serialize(md);
            var tags = FinixConfirmService.BuildTags(intent);
            Assert.That(tags.Count, Is.EqualTo(20));
            Assert.That(tags["ridepass_intent"], Is.EqualTo("fpi_tags"));
            Assert.That(tags.Values.Max(v => v.Length), Is.LessThanOrEqualTo(500));
            Assert.That(tags.Keys.Max(k => k.Length), Is.LessThanOrEqualTo(40));
        }

        // ---- end to end through the real FinixClient ------------------------------------------------

        [Test]
        public async Task EndToEnd_ThroughTheRealClient_TransferJson_AndStableIdempotencyIdOnRetry()
        {
            var handler = new FakeFinixHandler();
            var clock = new FinixFakeClock();
            var options = FinixTestData.Options();
            var repo = new InMemoryFinixIntentRepository(clock.Func);
            var client = new FinixClient(() => new HttpClient(handler, disposeHandler: false), options);
            var confirm = new FinixConfirmService(client, repo, options, new FinixListLogger<FinixConfirmService>(), clock.Func);
            var ambient = new FinixFakeAmbientTenant { Current = FinixTestData.FinixTenant() };
            var provider = new FinixPaymentProvider(client, repo, new InMemoryFinixTenantStore(), confirm, ambient, options, new FinixListLogger<FinixPaymentProvider>(), clock.Func);

            var created = await provider.CreatePaymentIntentAsync(9_900, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId, 297);
            handler
                .Respond(201, "{\"id\":\"IDbuyer1\"}")
                .Respond(201, "{\"id\":\"PIcard1\",\"brand\":\"VISA\",\"last_four\":\"1111\"}")
                .Respond(504, "{}")
                .Respond(200, "{\"_embedded\":{\"transfers\":[{\"id\":\"TRfound1\",\"state\":\"SUCCEEDED\",\"amount\":9900,\"merchant\":\"" + FinixTestData.MerchantId + "\",\"idempotency_id\":\"" + created.IntentId + "-a1\"}]}}");

            var first = await confirm.ConfirmWithTokenAsync(FinixTestData.TenantA, created.ClientSecret, "TKx", null);
            Assert.That(first.Status, Is.EqualTo(FinixConfirmResult.StatusProcessing));

            var transferPost = handler.Requests[2];
            Assert.That(transferPost.Path, Is.EqualTo("/transfers"));
            var body = JsonDocument.Parse(transferPost.Body!).RootElement;
            Assert.That(body.GetProperty("amount").GetInt64(), Is.EqualTo(9_900));
            Assert.That(body.GetProperty("supplemental_fee").GetInt64(), Is.EqualTo(297));
            Assert.That(body.GetProperty("source").GetString(), Is.EqualTo("PIcard1"));
            Assert.That(body.GetProperty("merchant").GetString(), Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(body.GetProperty("idempotency_id").GetString(), Is.EqualTo(created.IntentId + "-a1"));

            var status = await provider.GetPaymentIntentStatusAsync(created.IntentId);
            Assert.That(status, Is.EqualTo("succeeded"));
            Assert.That(handler.Requests[3].PathAndQuery, Is.EqualTo("/transfers?idempotency_id=" + created.IntentId + "-a1&limit=1"),
                "the retry looks up the same attempt id; it never sends a second charge");
            Assert.That(handler.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/transfers"), Is.EqualTo(1));
        }
    }
}
