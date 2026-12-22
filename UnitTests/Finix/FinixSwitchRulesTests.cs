using NUnit.Framework;
using Services.Payments;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixSwitchRulesTests
    {
        private static ProcessorSwitchInput ToFinixReady(Action<ProcessorSwitchInputBuilder>? edit = null)
        {
            var b = new ProcessorSwitchInputBuilder
            {
                Current = "stripe",
                Target = "finix",
                FinixConfigured = true,
                FinixMerchantId = FinixTestData.MerchantId,
                FinixOnboardingState = "APPROVED",
                FinixMerchantEnvironment = "sandbox",
                StripeConfigured = true,
            };
            edit?.Invoke(b);
            return b.Build();
        }

        private static ProcessorSwitchInput ToStripeReady(Action<ProcessorSwitchInputBuilder>? edit = null)
        {
            var b = new ProcessorSwitchInputBuilder { Current = "finix", Target = "stripe", FinixConfigured = true, StripeConfigured = true };
            edit?.Invoke(b);
            return b.Build();
        }

        [Test]
        public void StripeToFinix_Ready_IsAllowed_WithStandingWarnings()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady());
            Assert.That(v.Allowed, Is.True);
            Assert.That(v.Blockers, Is.Empty);
            Assert.That(v.Warnings, Has.Some.Contains("Refunds of sales already taken stay on Stripe"));
            Assert.That(v.Warnings, Has.Some.Contains("Stripe card readers stop working"));
            Assert.That(v.Warnings, Has.Some.Contains("Gift cards sold before the switch were collected by RidePass"));
        }

        [Test]
        public void ToFinix_NotConfigured_Blocks() =>
            Assert.That(PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.FinixConfigured = false)).Blockers,
                Has.Member("Finix is not configured on this server."));

        [Test]
        public void ToFinix_NoMerchant_Blocks()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.FinixMerchantId = null));
            Assert.That(v.Blockers, Has.Member("This track has no Finix merchant yet. Finish Finix onboarding first."));
            Assert.That(v.Allowed, Is.False);
        }

        [TestCase("PROVISIONING", "The Finix merchant is PROVISIONING, not APPROVED. Card payments would fail.")]
        [TestCase("REJECTED", "The Finix merchant is REJECTED, not APPROVED. Card payments would fail.")]
        [TestCase(null, "The Finix merchant is in an unknown state, not APPROVED. Card payments would fail.")]
        public void ToFinix_NotApproved_Blocks(string? state, string blocker) =>
            Assert.That(PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.FinixOnboardingState = state)).Blockers, Has.Member(blocker));

        [Test]
        public void ToFinix_WrongEnvironment_Blocks()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.FinixMerchantEnvironment = "live"));
            Assert.That(v.Blockers, Has.Member("The Finix merchant belongs to the live environment but this server uses sandbox."));
            var unknown = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.FinixMerchantEnvironment = null));
            Assert.That(unknown.Blockers, Has.Some.Contains("an unknown environment"));
        }

        [Test]
        public void ToStripe_NotConfigured_Blocks() =>
            Assert.That(PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => b.StripeConfigured = false)).Blockers,
                Has.Member("Stripe is not configured on this server."));

        [Test]
        public void ToStripe_DirectWithoutAccount_Blocks()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => { b.StripeChargeMode = "direct"; b.StripeConnectAccountId = null; }));
            Assert.That(v.Blockers, Has.Member("This track is in Stripe direct mode but has no connected Stripe account."));
            var ok = PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => { b.StripeChargeMode = "direct"; b.StripeConnectAccountId = "acct_1"; }));
            Assert.That(ok.Allowed, Is.True);
        }

        [Test]
        public void ToStripe_DoesNotNeedAFinixMerchant()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => { b.FinixMerchantId = null; b.FinixConfigured = false; }));
            Assert.That(v.Allowed, Is.True, "switching back to Stripe must always be possible when Stripe works");
        }

        [Test]
        public void FinixToStripe_Warnings()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b =>
            {
                b.PendingPurchasesOnCurrent = 3;
                b.ProcessingFinixIntents = 2;
                b.OpenHoldsOnCurrent = 1;
                b.OutstandingFeeCreditCents = 123_456;
            }));
            Assert.That(v.Allowed, Is.True);
            Assert.That(v.Warnings, Has.Member("3 checkout(s) started on Finix are still pending. They will finish or expire on Finix."));
            Assert.That(v.Warnings, Has.Member("2 Finix payment(s) are still being confirmed."));
            Assert.That(v.Warnings, Has.Member("1 card hold(s) on Finix are still open. They can still be captured or released, on Finix."));
            Assert.That(v.Warnings, Has.Member("Refunds of sales already taken stay on Finix. Keep Finix configured on this server."));
            Assert.That(v.Warnings, Has.Member("RidePass owes this track $1,234.56 in service fees on refunded Finix sales."));
            Assert.That(v.Warnings, Has.Some.Contains("collected by the track, through its Finix merchant"));
            Assert.That(v.Warnings, Has.None.Contains("Stripe card readers stop working"));
        }

        [TestCase(1L, "$0.01")]
        [TestCase(100L, "$1.00")]
        [TestCase(5L, "$0.05")]
        [TestCase(100_000_00L, "$100,000.00")]
        public void FeeCreditWarning_FormatsCentsWithIntegerMath(long cents, string text)
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => b.OutstandingFeeCreditCents = cents));
            Assert.That(v.Warnings, Has.Some.Contains("owes this track " + text + " in service fees"));
        }

        [Test]
        public void StripeToFinix_OutstandingFeeCredit_IsNotAWarning()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => b.OutstandingFeeCreditCents = 500));
            Assert.That(v.Warnings, Has.None.Contains("owes this track"));
        }

        [Test]
        public void StripeToFinix_InFlightWarnings_NameStripe()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => { b.PendingPurchasesOnCurrent = 4; b.OpenHoldsOnCurrent = 2; }));
            Assert.That(v.Warnings, Has.Member("4 checkout(s) started on Stripe are still pending. They will finish or expire on Stripe."));
            Assert.That(v.Warnings, Has.Member("2 card hold(s) on Stripe are still open. They can still be captured or released, on Stripe."));
            Assert.That(v.Allowed, Is.True, "work in flight warns, never blocks");
        }

        [Test]
        public void DirectModeStripe_NoGiftCardWarning_EitherDirection()
        {
            Assert.That(PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => { b.StripeChargeMode = "direct"; b.StripeConnectAccountId = "acct_1"; })).Warnings,
                Has.None.Contains("Gift cards"));
            Assert.That(PaymentProcessorSwitchRules.Evaluate(ToStripeReady(b => { b.StripeChargeMode = "direct"; b.StripeConnectAccountId = "acct_1"; })).Warnings,
                Has.None.Contains("Gift cards"));
        }

        [TestCase("stripe", "stripe", "This track already uses Stripe.")]
        [TestCase("finix", "finix", "This track already uses Finix.")]
        [TestCase(null, "stripe", "This track already uses Stripe.")]
        [TestCase("garbage", "stripe", "This track already uses Stripe.")]
        public void SameValue_IsBlocked_WithNoWarnings(string? current, string target, string blocker)
        {
            var v = PaymentProcessorSwitchRules.Evaluate(new ProcessorSwitchInputBuilder { Current = current!, Target = target }.Build());
            Assert.That(v.Blockers, Is.EqualTo(new[] { blocker }));
            Assert.That(v.Warnings, Is.Empty);
        }

        [TestCase("")]
        [TestCase("FINIX")]
        [TestCase("square")]
        public void UnknownTarget_Blocks(string target)
        {
            var v = PaymentProcessorSwitchRules.Evaluate(new ProcessorSwitchInputBuilder { Target = target }.Build());
            Assert.That(v.Blockers, Is.EqualTo(new[] { "Unknown payment processor." }));
        }

        [Test]
        public void AllFinixBlockers_AreReportedTogether()
        {
            var v = PaymentProcessorSwitchRules.Evaluate(ToFinixReady(b => { b.FinixConfigured = false; b.FinixOnboardingState = "PROVISIONING"; b.FinixMerchantEnvironment = "live"; }));
            Assert.That(v.Blockers, Has.Count.EqualTo(3));
        }

        /// <summary>Mutable stand-in so tests can tweak one field of the init-only input.</summary>
        public sealed class ProcessorSwitchInputBuilder
        {
            public string Current { get; set; } = "stripe";
            public string Target { get; set; } = "finix";
            public bool FinixConfigured { get; set; }
            public string FinixServerEnvironment { get; set; } = "sandbox";
            public string? FinixMerchantId { get; set; }
            public string? FinixOnboardingState { get; set; }
            public string? FinixMerchantEnvironment { get; set; }
            public bool StripeConfigured { get; set; }
            public string StripeChargeMode { get; set; } = "platform";
            public string? StripeConnectAccountId { get; set; }
            public int PendingPurchasesOnCurrent { get; set; }
            public int ProcessingFinixIntents { get; set; }
            public int OpenHoldsOnCurrent { get; set; }
            public long OutstandingFeeCreditCents { get; set; }

            public ProcessorSwitchInput Build() => new()
            {
                Current = Current,
                Target = Target,
                FinixConfigured = FinixConfigured,
                FinixServerEnvironment = FinixServerEnvironment,
                FinixMerchantId = FinixMerchantId,
                FinixOnboardingState = FinixOnboardingState,
                FinixMerchantEnvironment = FinixMerchantEnvironment,
                StripeConfigured = StripeConfigured,
                StripeChargeMode = StripeChargeMode,
                StripeConnectAccountId = StripeConnectAccountId,
                PendingPurchasesOnCurrent = PendingPurchasesOnCurrent,
                ProcessingFinixIntents = ProcessingFinixIntents,
                OpenHoldsOnCurrent = OpenHoldsOnCurrent,
                OutstandingFeeCreditCents = OutstandingFeeCreditCents,
            };
        }
    }
}
