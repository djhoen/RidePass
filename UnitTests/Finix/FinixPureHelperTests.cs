using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Services.Payments.Finix;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixWebhookSignatureTests
    {
        private const string Secret = "whsec-fake-signing-secret";
        private const string Body = "{\"id\":\"EVabc\",\"entity\":\"transfer\",\"type\":\"updated\"}";
        private static readonly DateTimeOffset Now = new(2026, 12, 21, 18, 0, 0, TimeSpan.Zero);

        private static string Header(long ts, string sig) => $"timestamp={ts}, sig={sig}";

        [Test]
        public void ValidSignature_Verifies()
        {
            var ts = Now.ToUnixTimeSeconds();
            Assert.That(FinixWebhookSignature.Verify(Header(ts, FinixWebhookSignature.Compute(Secret, ts, Body)), Body, Secret, Now), Is.True);
        }

        [Test]
        public void UppercaseHex_IsAccepted()
        {
            var ts = Now.ToUnixTimeSeconds();
            var sig = FinixWebhookSignature.Compute(Secret, ts, Body).ToUpperInvariant();
            Assert.That(FinixWebhookSignature.Verify(Header(ts, sig), Body, Secret, Now), Is.True);
        }

        [Test]
        public void WrongSecret_Fails()
        {
            var ts = Now.ToUnixTimeSeconds();
            Assert.That(FinixWebhookSignature.Verify(Header(ts, FinixWebhookSignature.Compute("other-secret", ts, Body)), Body, Secret, Now), Is.False);
        }

        [Test]
        public void TamperedBody_Fails()
        {
            var ts = Now.ToUnixTimeSeconds();
            var sig = FinixWebhookSignature.Compute(Secret, ts, Body);
            Assert.That(FinixWebhookSignature.Verify(Header(ts, sig), Body.Replace("updated", "created"), Secret, Now), Is.False);
            Assert.That(FinixWebhookSignature.Verify(Header(ts, sig), Body + " ", Secret, Now), Is.False);
        }

        [Test]
        public void TamperedTimestamp_Fails()
        {
            var ts = Now.ToUnixTimeSeconds();
            var sig = FinixWebhookSignature.Compute(Secret, ts, Body);
            Assert.That(FinixWebhookSignature.Verify(Header(ts - 1, sig), Body, Secret, Now), Is.False);
        }

        [Test]
        public void Replay_StaleTimestamp_Fails_EvenWithAValidSignature()
        {
            var ts = Now.AddSeconds(-301).ToUnixTimeSeconds();
            var sig = FinixWebhookSignature.Compute(Secret, ts, Body);
            Assert.That(FinixWebhookSignature.Verify(Header(ts, sig), Body, Secret, Now), Is.False);
            var edge = Now.AddSeconds(-300).ToUnixTimeSeconds();
            Assert.That(FinixWebhookSignature.Verify(Header(edge, FinixWebhookSignature.Compute(Secret, edge, Body)), Body, Secret, Now), Is.True);
        }

        [Test]
        public void FutureTimestamp_BeyondTolerance_Fails()
        {
            var ts = Now.AddSeconds(301).ToUnixTimeSeconds();
            Assert.That(FinixWebhookSignature.Verify(Header(ts, FinixWebhookSignature.Compute(Secret, ts, Body)), Body, Secret, Now), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("sig=abcd")]
        [TestCase("timestamp=123")]
        [TestCase("timestamp=abc, sig=00")]
        [TestCase("timestamp=-5, sig=00")]
        [TestCase("timestamp=1798000000, sig=not-hex")]
        [TestCase("garbage")]
        public void MissingOrMalformedHeader_Fails(string? header)
        {
            Assert.That(FinixWebhookSignature.Verify(header, Body, Secret, Now), Is.False);
        }

        [Test]
        public void EmptySecret_NeverVerifies()
        {
            var ts = Now.ToUnixTimeSeconds();
            Assert.That(FinixWebhookSignature.Verify(Header(ts, FinixWebhookSignature.Compute("x", ts, Body)), Body, "", Now), Is.False);
        }

        [Test]
        public void Compute_IsLowercaseHexHmacSha256_OfTimestampColonBody()
        {
            using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes(Secret));
            var expected = Convert.ToHexString(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes("1700000000:" + Body))).ToLowerInvariant();
            Assert.That(FinixWebhookSignature.Compute(Secret, 1_700_000_000, Body), Is.EqualTo(expected));
        }
    }

    [TestFixture]
    public class FinixIdsTests
    {
        [Test]
        public void NewIntentId_HasPrefix_AndIsUnique()
        {
            var a = FinixIds.NewIntentId();
            var b = FinixIds.NewIntentId();
            Assert.That(a, Does.Match("^fpi_[0-9a-f]{32}$"));
            Assert.That(a, Is.Not.EqualTo(b));
            Assert.That(FinixIds.IsFinixIntent(a), Is.True);
        }

        [TestCase("pi_3Nabc", false)]
        [TestCase("FPI_abc", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        [TestCase("fpi_x", true)]
        public void IsFinixIntent(string? id, bool expected) => Assert.That(FinixIds.IsFinixIntent(id), Is.EqualTo(expected));

        [TestCase("MUabc", true)]
        [TestCase("acct_1Abc", false)]
        [TestCase("mu_lower", false)]
        [TestCase(null, false)]
        public void IsFinixMerchant(string? id, bool expected) => Assert.That(FinixIds.IsFinixMerchant(id), Is.EqualTo(expected));

        [Test]
        public void ClientSecret_RoundTrips_AndIsRandom()
        {
            var id = FinixIds.NewIntentId();
            var s1 = FinixIds.NewClientSecret(id);
            var s2 = FinixIds.NewClientSecret(id);
            Assert.That(s1, Does.Match("^" + id + "_secret_[0-9a-f]{48}$"));
            Assert.That(s1, Is.Not.EqualTo(s2));
            Assert.That(FinixIds.IntentIdFromClientSecret(s1), Is.EqualTo(id));
            Assert.That(FinixIds.IsFinixClientSecret(s1), Is.True);
        }

        [Test]
        public void ClientSecret_ForNonFinixId_Throws() =>
            Assert.Throws<ArgumentException>(() => FinixIds.NewClientSecret("pi_123"));

        [TestCase(null)]
        [TestCase("")]
        [TestCase("pi_123_secret_abc")]
        [TestCase("fpi__secret_abc")]
        [TestCase("fpi_abc_secret_")]
        [TestCase("fpi_abc")]
        public void IntentIdFromClientSecret_RejectsBadShapes(string? secret) =>
            Assert.That(FinixIds.IntentIdFromClientSecret(secret), Is.Null);

        [TestCase("https://x/transfers/TR123", "TR123")]
        [TestCase("https://x/transfers/TR123/", "TR123")]
        [TestCase("https://x/transfers/TR123?x=1#f", "TR123")]
        [TestCase("TR9", "TR9")]
        [TestCase("", null)]
        [TestCase(null, null)]
        public void LastPathSegment(string? href, string? expected) => Assert.That(FinixIds.LastPathSegment(href), Is.EqualTo(expected));
    }

    [TestFixture]
    public class FinixOptionsTests
    {
        private static FinixOptions From(Dictionary<string, string?> values) =>
            FinixOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        [Test]
        public void Defaults_AreSandbox_AndNotConfigured()
        {
            var o = From(new Dictionary<string, string?>());
            Assert.That(o.Environment, Is.EqualTo("sandbox"));
            Assert.That(o.BaseUrl, Is.EqualTo("https://finix.sandbox-payments-api.com"));
            Assert.That(o.ApiVersion, Is.EqualTo("2022-02-01"));
            Assert.That(o.Processor, Is.EqualTo("DUMMY_V1"));
            Assert.That(o.TimeoutSeconds, Is.EqualTo(30));
            Assert.That(o.TerminalTimeoutSeconds, Is.EqualTo(120));
            Assert.That(o.MaxConfirmAttempts, Is.EqualTo(5));
            Assert.That(o.TerminalEnabled, Is.False);
            Assert.That(o.AllowLive, Is.False);
            Assert.That(o.HostAllowed, Is.True);
            Assert.That(o.IsApiConfigured, Is.False);
            Assert.That(o.IsConfigured, Is.False);
        }

        [Test]
        public void Configured_NeedsCredentials_ForApi_AndApplicationId_ForCheckout()
        {
            var api = From(new() { ["Finix:Username"] = "u", ["Finix:Password"] = "p" });
            Assert.That(api.IsApiConfigured, Is.True);
            Assert.That(api.IsConfigured, Is.False);
            var full = From(new() { ["Finix:Username"] = "u", ["Finix:Password"] = "p", ["Finix:ApplicationId"] = "AP1" });
            Assert.That(full.IsConfigured, Is.True);
        }

        [Test]
        public void Live_RequiresAllowLive_AndTheLiveHost()
        {
            Assert.That(From(new() { ["Finix:Environment"] = "LIVE" }).HostAllowed, Is.False);
            var live = From(new() { ["Finix:Environment"] = "live", ["Finix:AllowLive"] = "true" });
            Assert.That(live.BaseUrl, Is.EqualTo("https://finix.live-payments-api.com"));
            Assert.That(live.HostAllowed, Is.True);
            var mixed = From(new() { ["Finix:Environment"] = "live", ["Finix:AllowLive"] = "true", ["Finix:BaseUrl"] = "https://finix.sandbox-payments-api.com" });
            Assert.That(mixed.HostAllowed, Is.False);
        }

        [TestCase("https://finix.sandbox-payments-api.com/", true)]
        [TestCase("https://FINIX.SANDBOX-PAYMENTS-API.COM", true)]
        [TestCase("http://finix.sandbox-payments-api.com", false)]
        [TestCase("https://finix.sandbox-payments-api.com:444", false)]
        [TestCase("https://localhost", false)]
        [TestCase("not a url", false)]
        public void SandboxHostRules(string baseUrl, bool allowed) =>
            Assert.That(From(new() { ["Finix:BaseUrl"] = baseUrl }).HostAllowed, Is.EqualTo(allowed));

        [Test]
        public void UnknownEnvironment_IsNeverAllowed() =>
            Assert.That(From(new() { ["Finix:Environment"] = "staging" }).HostAllowed, Is.False);

        [Test]
        public void BadNumbers_FallBackToDefaults()
        {
            var o = From(new() { ["Finix:TimeoutSeconds"] = "-3", ["Finix:MaxConfirmAttempts"] = "abc", ["Finix:TerminalTimeoutSeconds"] = "0" });
            Assert.That(o.TimeoutSeconds, Is.EqualTo(30));
            Assert.That(o.MaxConfirmAttempts, Is.EqualTo(5));
            Assert.That(o.TerminalTimeoutSeconds, Is.EqualTo(120));
        }

        [Test]
        public void RefundQuietSeconds_IsTwiceTimeoutPlus30()
        {
            Assert.That(FinixTestData.Options(timeoutSeconds: 30).RefundQuietSeconds, Is.EqualTo(90));
            Assert.That(FinixTestData.Options(timeoutSeconds: 10).RefundQuietSeconds, Is.EqualTo(50));
        }

        [Test]
        public void ToString_NeverContainsSecrets()
        {
            var o = From(new()
            {
                ["Finix:Username"] = "USsecretuser",
                ["Finix:Password"] = "super-secret-pw",
                ["Finix:WebhookSigningSecret"] = "whsec-secret",
                ["Finix:WebhookBasicPassword"] = "basic-secret",
                ["Finix:ApplicationId"] = "AP1",
            });
            var text = o.ToString();
            Assert.That(text, Does.Not.Contain("USsecretuser"));
            Assert.That(text, Does.Not.Contain("super-secret-pw"));
            Assert.That(text, Does.Not.Contain("whsec-secret"));
            Assert.That(text, Does.Not.Contain("basic-secret"));
            Assert.That(text, Does.Contain("CredentialsSet=True"));
        }
    }

    [TestFixture]
    public class FinixFailuresTests
    {
        [TestCase(null, FinixFailures.GenericDecline)]
        [TestCase("", FinixFailures.GenericDecline)]
        [TestCase("SOMETHING_NEW", FinixFailures.GenericDecline)]
        [TestCase("insufficient_funds", "The card has insufficient funds. Try a different card.")]
        [TestCase("EXPIRED_CARD", "The card has expired. Try a different card.")]
        [TestCase("INVALID_CVV", "The card security code did not match. Check it and try again.")]
        [TestCase("AVS_MISMATCH", "The billing postal code did not match the card. Check it and try again.")]
        [TestCase("INVALID_CARD_NUMBER", "The card number is not valid. Check it and try again.")]
        [TestCase("SUSPECTED_FRAUD", "This payment could not be approved. Please use a different payment method.")]
        [TestCase("CANCELLATION_VIA_DEVICE", "The payment was canceled on the terminal.")]
        [TestCase("DEVICE_UNREACHABLE", "The card terminal is not reachable. Check that it is powered on and online.")]
        public void FriendlyMessage(string? code, string expected) =>
            Assert.That(FinixFailures.FriendlyMessage(code, "processor jargon 05"), Is.EqualTo(expected));

        [Test]
        public void ProcessorText_IsNeverShownToTheBuyer() =>
            Assert.That(FinixFailures.FriendlyMessage("DECLINED", "ISO 8583 response 05 do not honor"), Does.Not.Contain("8583"));
    }
}
