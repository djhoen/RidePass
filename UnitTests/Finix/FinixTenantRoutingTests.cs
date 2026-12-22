using NUnit.Framework;
using Services.Payments;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Data.TenantData;

namespace UnitTests.Finix
{
    /// <summary>ChargeRouter: Stripe tenants are byte-for-byte unchanged; Finix tenants never yield a Stripe account.</summary>
    [TestFixture]
    public class FinixChargeRouterTests
    {
        private readonly ChargeRouter _router = new();
        private const string DirectSetupMessage =
            "This track is set to charge on its own Stripe account but no connected account is linked yet. Connect the account in Settings before taking payments.";

        [Test]
        public void StripePlatform_ReturnsPlatformPlan_Unchanged()
        {
            var plan = _router.Plan(FinixTestData.StripeTenant(), 300, 10_000);
            Assert.That(plan, Is.SameAs(ChargePlan.Platform));
            Assert.That(plan.ConnectedAccountId, Is.Null);
            Assert.That(plan.ApplicationFeeCents, Is.Null);
            Assert.That(plan.IsDirect, Is.False);
        }

        [Test]
        public void StripePlatform_WithFinixFieldsPresent_StillPlatform()
        {
            var t = FinixTestData.StripeTenant();
            t.FinixMerchantId = FinixTestData.MerchantId;
            t.FinixOnboardingState = "APPROVED";
            Assert.That(_router.Plan(t, 300, 10_000), Is.SameAs(ChargePlan.Platform));
        }

        [TestCase(300L, 10_000L, 300L)]
        [TestCase(0L, 10_000L, 0L)]
        [TestCase(-5L, 10_000L, 0L)]
        [TestCase(20_000L, 10_000L, 10_000L)]
        [TestCase(300L, 0L, 0L)]
        public void StripeDirect_ReturnsAccountAndClampedFee_Unchanged(long fee, long charge, long expectedFee)
        {
            var plan = _router.Plan(FinixTestData.StripeTenant(mode: "direct", account: "acct_1Track"), fee, charge);
            Assert.That(plan.ConnectedAccountId, Is.EqualTo("acct_1Track"));
            Assert.That(plan.ApplicationFeeCents, Is.EqualTo(expectedFee));
        }

        [Test]
        public void StripeDirect_WithoutAccount_ThrowsTheOriginalMessage()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _router.Plan(FinixTestData.StripeTenant(mode: "direct"), 300, 10_000));
            Assert.That(ex!.Message, Is.EqualTo(DirectSetupMessage));
        }

        [TestCase(300L, 10_000L, 300L)]
        [TestCase(0L, 10_000L, 0L)]
        [TestCase(-1L, 10_000L, 0L)]
        [TestCase(10_001L, 10_000L, 10_000L)]
        [TestCase(1L, 1L, 1L)]
        public void FinixApproved_ReturnsMerchantAndClampedFee(long fee, long charge, long expectedFee)
        {
            var plan = _router.Plan(FinixTestData.FinixTenant(), fee, charge);
            Assert.That(plan.ConnectedAccountId, Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(plan.ApplicationFeeCents, Is.EqualTo(expectedFee));
            Assert.That(plan.IsDirect, Is.True);
        }

        [TestCase(null, "APPROVED")]
        [TestCase("", "APPROVED")]
        [TestCase(FinixTestData.MerchantId, null)]
        [TestCase(FinixTestData.MerchantId, "PROVISIONING")]
        [TestCase(FinixTestData.MerchantId, "REJECTED")]
        [TestCase(FinixTestData.MerchantId, "UPDATE_REQUESTED")]
        [TestCase(FinixTestData.MerchantId, "approved")]
        public void FinixNotReady_ThrowsSetupMessage_NeverFallsBackToStripe(string? merchant, string? state)
        {
            var t = FinixTestData.FinixTenant(merchant: merchant, state: state);
            // Even with a working Stripe account on the row, a Finix tenant must not be routed there.
            t.StripeChargeMode = "direct";
            t.StripeConnectAccountId = "acct_1Track";
            var ex = Assert.Throws<InvalidOperationException>(() => _router.Plan(t, 300, 10_000));
            Assert.That(ex!.Message, Is.EqualTo(PaymentProcessors.FinixSetupIncompleteMessage));
        }

        [TestCase("platform", null)]
        [TestCase("direct", "acct_1Track")]
        [TestCase("direct", null)]
        public void FinixTenant_NeverYieldsAStripeAccount(string mode, string? account)
        {
            var t = FinixTestData.FinixTenant();
            t.StripeChargeMode = mode;
            t.StripeConnectAccountId = account;
            var plan = _router.Plan(t, 300, 10_000);
            Assert.That(plan.ConnectedAccountId, Does.StartWith("MU"));
            Assert.That(plan.ConnectedAccountId, Does.Not.StartWith("acct_"));
        }

        [TestCase(10_000, 300, 10_000, 300)]
        [TestCase(10_000, 0, 10_000, 0)]
        [TestCase(1, 300, 10_000, 0)]
        [TestCase(333, 300, 10_000, 9)]
        [TestCase(10_000, 10_000, 10_000, 10_000)]
        [TestCase(0, 500, 10_000, 0)]
        public void ServiceChargeBps_FeedsTheFinixSupplementalFee(int baseCents, int bps, int customerBps, long expectedFee)
        {
            // ServiceChargeSplit floors the charge; ChargeRouter passes it through for a Finix tenant.
            var split = ServiceChargeSplit.Compute(baseCents, bps, customerBps);
            var charge = baseCents + split.CustomerPaidCents;
            var plan = _router.Plan(FinixTestData.FinixTenant(), split.ServiceChargeCents, charge);
            Assert.That(plan.ApplicationFeeCents, Is.EqualTo(expectedFee));
            Assert.That(plan.ApplicationFeeCents, Is.LessThanOrEqualTo(charge));
        }

        [Test]
        public void GiftCardReducedCharge_ClampsTheFinixFee()
        {
            // $100 base at 3% = $3.00 fee, but a gift card leaves only $2.00 on the card.
            var split = ServiceChargeSplit.Compute(10_000, 300, 10_000);
            var plan = _router.Plan(FinixTestData.FinixTenant(), split.ServiceChargeCents, 200);
            Assert.That(plan.ApplicationFeeCents, Is.EqualTo(200));
        }
    }

    [TestFixture]
    public class FinixTenantModelTests
    {
        [Test]
        public void DefaultProcessor_IsStripe() => Assert.That(new Tenant().PaymentProcessor, Is.EqualTo("stripe"));

        [Test]
        public void DefaultAccountProcessor_IsStripe() => Assert.That(new FinixTenantAccount().PaymentProcessor, Is.EqualTo("stripe"));

        [Test]
        public void StripePlatform()
        {
            var t = FinixTestData.StripeTenant();
            Assert.That(t.IsFinix, Is.False);
            Assert.That(t.FinixCardPaymentsReady, Is.False);
            Assert.That(t.IsMerchantOfRecord, Is.False);
            Assert.That(t.MerchantOfRecordAccountId, Is.Null);
            Assert.That(t.IsStripeDirectWithoutAccount, Is.False);
        }

        [Test]
        public void StripeDirect_WithAndWithoutAccount()
        {
            var withAccount = FinixTestData.StripeTenant(mode: "direct", account: "acct_1Track");
            Assert.That(withAccount.IsMerchantOfRecord, Is.True);
            Assert.That(withAccount.MerchantOfRecordAccountId, Is.EqualTo("acct_1Track"));
            Assert.That(withAccount.IsStripeDirectWithoutAccount, Is.False);

            var without = FinixTestData.StripeTenant(mode: "direct");
            Assert.That(without.IsMerchantOfRecord, Is.True);
            Assert.That(without.MerchantOfRecordAccountId, Is.Null);
            Assert.That(without.IsStripeDirectWithoutAccount, Is.True);
        }

        [Test]
        public void FinixReady()
        {
            var t = FinixTestData.FinixTenant();
            t.StripeChargeMode = "direct";
            t.StripeConnectAccountId = null;
            Assert.That(t.IsFinix, Is.True);
            Assert.That(t.FinixCardPaymentsReady, Is.True);
            Assert.That(t.IsMerchantOfRecord, Is.True);
            Assert.That(t.MerchantOfRecordAccountId, Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(t.IsStripeDirectWithoutAccount, Is.False, "never true for a Finix tenant");
        }

        [Test]
        public void FinixNotReady()
        {
            var t = FinixTestData.FinixTenant(state: "PROVISIONING");
            t.StripeConnectAccountId = "acct_1Track";
            Assert.That(t.IsFinix, Is.True);
            Assert.That(t.FinixCardPaymentsReady, Is.False);
            Assert.That(t.IsMerchantOfRecord, Is.True);
            Assert.That(t.MerchantOfRecordAccountId, Is.Null, "never the Stripe account");
        }

        [TestCase("FINIX")]
        [TestCase("Finix")]
        [TestCase("square")]
        [TestCase("")]
        public void UnknownProcessorValue_IsNotFinix(string value)
        {
            var t = FinixTestData.StripeTenant();
            t.PaymentProcessor = value;
            Assert.That(t.IsFinix, Is.False);
            Assert.That(new ChargeRouter().Plan(t, 300, 10_000), Is.SameAs(ChargePlan.Platform));
        }

        [Test]
        public void AccountReadyFor_RequiresMerchantApprovedAndEnvironment()
        {
            var a = FinixTestData.Account(FinixTestData.TenantA);
            Assert.That(a.ReadyFor("sandbox"), Is.True);
            Assert.That(a.ReadyFor("live"), Is.False);
            a.FinixOnboardingState = "PROVISIONING";
            Assert.That(a.ReadyFor("sandbox"), Is.False);
        }
    }

    /// <summary>
    /// Processor resolution. New tenants get 'finix' from the column default (Script0320) and from
    /// tenant creation; existing tenants are backfilled to 'stripe'; an unreadable value resolves to stripe.
    /// </summary>
    [TestFixture]
    public class FinixProcessorResolutionTests
    {
        [TestCase("finix", "finix")]
        [TestCase("stripe", "stripe")]
        [TestCase(null, "stripe")]
        [TestCase("", "stripe")]
        [TestCase("FINIX", "stripe")]
        [TestCase("paypal", "stripe")]
        public void Normalize(string? stored, string expected) => Assert.That(PaymentProcessors.Normalize(stored), Is.EqualTo(expected));

        [TestCase("finix", true)]
        [TestCase("stripe", true)]
        [TestCase("Stripe", false)]
        [TestCase(null, false)]
        public void IsValid(string? value, bool expected) => Assert.That(PaymentProcessors.IsValid(value), Is.EqualTo(expected));

        private static string RepoFile(params string[] parts)
        {
            var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "RidePass.Migrator"))) dir = dir.Parent;
            Assert.That(dir, Is.Not.Null, "repo root not found");
            return File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray()));
        }

        [Test]
        public void Migration_BackfillsExistingTenantsToStripe_BeforeDefaultingNewOnesToFinix()
        {
            var sql = RepoFile("RidePass.Migrator", "Scripts", "Script0320_FinixProcessor.sql");
            var add = sql.IndexOf("ADD COLUMN IF NOT EXISTS payment_processor text NULL", StringComparison.Ordinal);
            // Existing rows go to stripe, except Highland (stage and production subdomains), which moves to finix.
            var backfill = sql.IndexOf("SET payment_processor = CASE WHEN lower(subdomain) IN ('highland', 'highland-bike-park') THEN 'finix' ELSE 'stripe' END\n WHERE payment_processor IS NULL;", StringComparison.Ordinal);
            if (backfill < 0) backfill = sql.IndexOf("SET payment_processor = CASE WHEN lower(subdomain) IN ('highland', 'highland-bike-park') THEN 'finix' ELSE 'stripe' END\r\n WHERE payment_processor IS NULL;", StringComparison.Ordinal);
            var setDefault = sql.IndexOf("ALTER COLUMN payment_processor SET DEFAULT 'finix'", StringComparison.Ordinal);
            var notNull = sql.IndexOf("ALTER COLUMN payment_processor SET NOT NULL", StringComparison.Ordinal);
            Assert.That(add, Is.GreaterThanOrEqualTo(0), "column added nullable with no default");
            Assert.That(backfill, Is.GreaterThan(add), "existing rows backfilled to stripe after the add");
            Assert.That(setDefault, Is.GreaterThan(backfill), "the finix default is set only after existing rows are stripe");
            Assert.That(notNull, Is.GreaterThan(setDefault));
            Assert.That(sql, Does.Contain("CHECK (payment_processor IN ('stripe', 'finix'))"));
        }

        [Test]
        public void TenantRead_ResolvesStripe_WhenTheColumnIsMissing()
        {
            // The tolerant read: before Script0320 the key is absent from to_jsonb(tenant) and COALESCE gives stripe.
            var repo = RepoFile("Services", "Repositories", "TenantRepository.cs");
            Assert.That(repo, Does.Contain("COALESCE(to_jsonb(tenant) ->> 'payment_processor', 'stripe') AS PaymentProcessor"));
        }

        [Test]
        public void TenantCreation_SetsFinix()
        {
            var create = RepoFile("webapi", "Controllers", "SuperAdminController.cs");
            Assert.That(create, Does.Contain("TrySetPaymentProcessorOnCreate(tenant.Id, PaymentProcessors.Finix)"));
            var promote = RepoFile("webapi", "Sync", "TenantPromotionService.cs");
            Assert.That(promote, Does.Contain("t[\"payment_processor\"] = \"finix\";"));
        }
    }
}
