using NUnit.Framework;
using Services.Payments;
using webapi.Payments;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// RoutingPaymentProvider over two recording stand-ins. The Stripe provider is never constructed,
    /// so these prove which side each call reaches and that its arguments arrive unchanged.
    /// </summary>
    [TestFixture]
    public class FinixRoutingPaymentProviderTests
    {
        private FinixHarness _h = null!;
        private IPaymentProvider _stripe = null!;
        private IPaymentProvider _finix = null!;
        private FinixRecordingProxy _stripeCalls = null!;
        private FinixRecordingProxy _finixCalls = null!;
        private RoutingPaymentProvider _router = null!;

        [SetUp]
        public void SetUp()
        {
            _h = new FinixHarness();
            (_stripe, _stripeCalls) = FinixRecordingProxy.Create<IPaymentProvider>();
            (_finix, _finixCalls) = FinixRecordingProxy.Create<IPaymentProvider>();
            _router = _h.Router(_stripe, _finix);
        }

        private FinixRecordedCall Only(FinixRecordingProxy reached, FinixRecordingProxy untouched)
        {
            Assert.That(untouched.Calls, Is.Empty, "the other provider must not be reached");
            Assert.That(reached.Calls, Has.Count.EqualTo(1));
            return reached.Calls.Single();
        }

        // ---- id-keyed --------------------------------------------------------------------------------

        private static IEnumerable<TestCaseData> IdKeyedCalls()
        {
            yield return new TestCaseData("CapturePaymentIntentAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.CapturePaymentIntentAsync(id, 1_234, "acct_X", CancellationToken.None)), new object?[] { 1_234L, "acct_X" });
            yield return new TestCaseData("RefundAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.RefundAsync(id, 500, "refund-pass-1-500", "acct_X", true)), new object?[] { 500L, "refund-pass-1-500", "acct_X", true });
            yield return new TestCaseData("GetActualStripeFeeCentsAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.GetActualStripeFeeCentsAsync(id, "acct_X")), new object?[] { "acct_X" });
            yield return new TestCaseData("GetPaymentIntentStatusAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.GetPaymentIntentStatusAsync(id, "acct_X")), new object?[] { "acct_X" });
            yield return new TestCaseData("GetPaymentIntentSnapshotAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.GetPaymentIntentSnapshotAsync(id, null)), new object?[] { null });
            yield return new TestCaseData("CancelPaymentIntentAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.CancelPaymentIntentAsync(id, "acct_X")), new object?[] { "acct_X" });
            yield return new TestCaseData("GetCardPresentDetailsAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.GetCardPresentDetailsAsync(id, "acct_X")), new object?[] { "acct_X" });
            yield return new TestCaseData("IncrementAuthorizationAsync", (Func<IPaymentProvider, string, Task>)((p, id) => p.IncrementAuthorizationAsync(id, 9_000, "acct_X")), new object?[] { 9_000L, "acct_X" });
        }

        [TestCaseSource(nameof(IdKeyedCalls))]
        public async Task IdKeyed_FinixIdGoesToFinix_StripeIdGoesToStripe_ArgumentsUnchanged(string method, Func<IPaymentProvider, string, Task> call, object?[] expectedTail)
        {
            // A Finix ambient tenant must not pull a pi_ id to Finix, and a Stripe one must not pull fpi_ to Stripe.
            _h.Ambient.Current = FinixTestData.FinixTenant();
            await call(_router, "pi_3OldStripeSale");
            var s = Only(_stripeCalls, _finixCalls);
            Assert.That(s.Method, Is.EqualTo(method));
            Assert.That(s.Args[0], Is.EqualTo("pi_3OldStripeSale"));
            Assert.That(s.Args.Skip(1).Take(expectedTail.Length), Is.EqualTo(expectedTail));

            SetUp();
            _h.Ambient.Current = FinixTestData.StripeTenant();
            await call(_router, "fpi_0123456789abcdef0123456789abcdef");
            var f = Only(_finixCalls, _stripeCalls);
            Assert.That(f.Method, Is.EqualTo(method));
            Assert.That(f.Args[0], Is.EqualTo("fpi_0123456789abcdef0123456789abcdef"));
            Assert.That(f.Args.Skip(1).Take(expectedTail.Length), Is.EqualTo(expectedTail));
        }

        [Test]
        public async Task Refund_OfAStripeSale_StaysOnStripe_AfterTheTenantSwitchedToFinix()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            await _router.RefundAsync("pi_3TakenBeforeSwitch", 2_500, "refund-pass-7-2500", "acct_1Track", true);
            var call = Only(_stripeCalls, _finixCalls);
            Assert.That(call.Args, Is.EqualTo(new object?[] { "pi_3TakenBeforeSwitch", 2_500L, "refund-pass-7-2500", "acct_1Track", true, CancellationToken.None }));
        }

        [Test]
        public async Task Refund_OfAFinixSale_StaysOnFinix_AfterTheTenantSwitchedBackToStripe()
        {
            _h.Ambient.Current = FinixTestData.StripeTenant();
            await _router.RefundAsync("fpi_0123456789abcdef0123456789abcdef", 2_500, "k");
            Only(_finixCalls, _stripeCalls);
        }

        // ---- create ----------------------------------------------------------------------------------

        [Test]
        public async Task Create_WithAnMuAccount_GoesToFinix()
        {
            _h.Ambient.Current = FinixTestData.StripeTenant();
            await _router.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId, 30);
            Only(_finixCalls, _stripeCalls);
        }

        [Test]
        public async Task Create_AmbientFinixTenant_WithNullAccount_GoesToFinix()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            await _router.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, null, null);
            await _router.CreateHoldPaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, null);
            Assert.That(_stripeCalls.Calls, Is.Empty);
            Assert.That(_finixCalls.Calls.Select(c => c.Method), Is.EqualTo(new[] { "CreatePaymentIntentAsync", "CreateHoldPaymentIntentAsync" }));
        }

        [Test]
        public async Task Create_FinixTenantNotReady_StillGoesToFinix_NeverToStripe()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant(merchant: null, state: null);
            await _router.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string>(), null, null, null);
            Only(_finixCalls, _stripeCalls);
        }

        [TestCase("platform", null)]
        [TestCase("direct", "acct_1Track")]
        public async Task Create_AmbientStripeTenant_GoesToStripe_WithIdenticalArguments(string mode, string? account)
        {
            _h.Ambient.Current = FinixTestData.StripeTenant(mode: mode, account: account);
            var md = new Dictionary<string, string> { ["purchase_kind"] = "ticket", ["tenant_id"] = FinixTestData.TenantA.ToString() };
            await _router.CreatePaymentIntentAsync(4_321, "usd", md, "a@b.c", account, 130);
            var call = Only(_stripeCalls, _finixCalls);
            Assert.That(call.Method, Is.EqualTo("CreatePaymentIntentAsync"));
            Assert.That(call.Args[0], Is.EqualTo(4_321L));
            Assert.That(call.Args[1], Is.EqualTo("usd"));
            Assert.That(call.Args[2], Is.SameAs(md), "the metadata object is forwarded, not copied or changed");
            Assert.That(call.Args[3], Is.EqualTo("a@b.c"));
            Assert.That(call.Args[4], Is.EqualTo(account));
            Assert.That(call.Args[5], Is.EqualTo(130L));
            Assert.That(md.Keys, Is.EquivalentTo(new[] { "purchase_kind", "tenant_id" }), "no Finix information is added for Stripe");
        }

        [Test]
        public async Task Create_NoAmbient_MetadataTenantOnFinix_GoesToFinix()
        {
            _h.Ambient.Current = null;
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, processor: "finix"));
            await _router.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string> { ["tenant_id"] = FinixTestData.TenantB.ToString() });
            Only(_finixCalls, _stripeCalls);
        }

        [TestCase("stripe")]
        public async Task Create_NoAmbient_MetadataTenantOnStripe_GoesToStripe(string processor)
        {
            _h.Ambient.Current = null;
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, processor: processor));
            await _router.CreatePaymentIntentAsync(1_000, "usd", new Dictionary<string, string> { ["tenant_id"] = FinixTestData.TenantB.ToString() });
            Only(_stripeCalls, _finixCalls);
        }

        [TestCase(null)]
        [TestCase("not-a-guid")]
        [TestCase("cccccccc-0000-0000-0000-000000000009")]
        public async Task Create_NoTenantInformation_DefaultsToStripe(string? tenantValue)
        {
            _h.Ambient.Current = null;
            var md = tenantValue == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["tenant_id"] = tenantValue };
            await _router.CreatePaymentIntentAsync(1_000, "usd", md);
            Only(_stripeCalls, _finixCalls);
        }

        [Test]
        public async Task UseFinixForCreate_ProcessorValueRules()
        {
            _h.Ambient.Current = FinixTestData.StripeTenant();
            _h.Ambient.Current.PaymentProcessor = "FINIX";
            Assert.That(await _router.UseFinixForCreate(null, null), Is.False, "an unrecognized value resolves to stripe");
            _h.Ambient.Current.PaymentProcessor = "finix";
            Assert.That(await _router.UseFinixForCreate("acct_1Track", null), Is.True, "a Finix tenant never charges a Stripe account");
        }

        // ---- Stripe Terminal and Stripe-only ----------------------------------------------------------

        [Test]
        public async Task TerminalMethods_ForAFinixTenant_ReachFinix_NeverStripe()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            var md = new Dictionary<string, string>();
            await _router.CreateTerminalConnectionTokenAsync("tml_1", null);
            await _router.CreateTerminalLocationAsync("Front", new TerminalLocationAddress("1 Main", "Town", "US", "80000"), null);
            await _router.CreateCardPresentPaymentIntentAsync(1_000, "usd", "tml_1", md);
            await _router.CreateCardPresentHoldPaymentIntentAsync(1_000, "usd", "tml_1", md);
            Assert.That(_stripeCalls.Calls, Is.Empty);
            Assert.That(_finixCalls.Calls, Has.Count.EqualTo(4));
        }

        [Test]
        public void TerminalMethods_ForAFinixTenant_ThroughTheRealProvider_ThrowStripeOnly()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            var router = _h.Router(_stripe, _h.Provider);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => router.CreateTerminalConnectionTokenAsync());
            Assert.That(ex!.Message, Is.EqualTo(FinixPaymentProvider.StripeOnlyMessage));
            Assert.ThrowsAsync<InvalidOperationException>(() => router.CreateCardPresentPaymentIntentAsync(100, "usd", "tml_1", new Dictionary<string, string>()));
            Assert.That(_stripeCalls.Calls, Is.Empty);
        }

        [Test]
        public async Task TerminalMethods_ForAStripeTenant_ReachStripe_Unchanged()
        {
            _h.Ambient.Current = FinixTestData.StripeTenant(mode: "direct", account: "acct_1Track");
            await _router.CreateTerminalConnectionTokenAsync("tml_1", "acct_1Track");
            var call = Only(_stripeCalls, _finixCalls);
            Assert.That(call.Args, Is.EqualTo(new object?[] { "tml_1", "acct_1Track", CancellationToken.None }));
        }

        [Test]
        public async Task StripeOnlyMethods_AlwaysReachStripe_EvenForAFinixTenant()
        {
            _h.Ambient.Current = FinixTestData.FinixTenant();
            await _router.CreateTransferAsync("acct_1Track", 500, "usd", "payout", null, "idem");
            _router.VerifyAndParseWebhook("{}", "t=1,v1=x", true);
            await _router.CreateConnectAccountAsync("a@b.c", "Track");
            await _router.CreateAccountLinkAsync("acct_1", "r", "f");
            await _router.GetConnectAccountStatusAsync("acct_1");
            await _router.TestConnectAccountAsync("acct_1");
            await _router.TestPlatformAccountAsync();
            await _router.SummarizeBalanceTransactionsAsync(DateTime.UnixEpoch, DateTime.UnixEpoch);

            Assert.That(_finixCalls.Calls, Is.Empty);
            Assert.That(_stripeCalls.Calls.Select(c => c.Method), Is.EqualTo(new[]
            {
                "CreateTransferAsync", "VerifyAndParseWebhook", "CreateConnectAccountAsync", "CreateAccountLinkAsync",
                "GetConnectAccountStatusAsync", "TestConnectAccountAsync", "TestPlatformAccountAsync", "SummarizeBalanceTransactionsAsync",
            }));
            Assert.That(_stripeCalls.Named("CreateTransferAsync").Single().Args.Take(6),
                Is.EqualTo(new object?[] { "acct_1Track", 500L, "usd", "payout", null, "idem" }));
        }
    }
}
