using Microsoft.Extensions.Caching.Memory;
using NUnit.Framework;
using Services.Payments.Finix;
using webapi.Controllers;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    [TestFixture]
    public class FinixOnboardingServiceTests
    {
        private FinixHarness _h = null!;
        private FinixOnboardingService _svc = null!;
        private FinixRecordingProxy _notifications = null!;
        private MemoryCache _cache = null!;

        [SetUp]
        public void SetUp()
        {
            _h = new FinixHarness();
            _svc = _h.Onboarding(out _notifications, out _cache);
        }

        [TearDown]
        public void TearDown() => _cache.Dispose();

        private void NewTenant(string? formId = null, string? env = null, string? merchant = null, string? state = null, string? identity = null)
        {
            var a = FinixTestData.Account(FinixTestData.TenantA, merchant: merchant, state: state, environment: env);
            a.FinixOnboardingFormId = formId;
            a.FinixIdentityId = identity;
            _h.Tenants.Add(a);
        }

        [Test]
        public async Task NewForm_IsCreated_WithTenantReturnUrls_AndStored()
        {
            NewTenant();
            _cache.Set("tenant:tracka", "stale");
            _h.Client.OnCreateOnboardingForm = req => new FinixOnboardingForm { Id = "obf_new0000001", OnboardingLink = new FinixOnboardingLink { LinkUrl = "https://finix.link/onb1" } };
            var link = await _svc.StartOrContinueAsync(FinixTestData.TenantA);

            Assert.That(link.LinkUrl, Is.EqualTo("https://finix.link/onb1"));
            var req = (FinixOnboardingFormRequest)_h.Client.Named(nameof(IFinixClient.CreateOnboardingFormAsync)).Single().Args[0]!;
            Assert.That(req.ReturnUrl, Is.EqualTo("https://tracka.ridepass.io/Admin/Settings/Payments?finix=complete"));
            Assert.That(req.ExpiredSessionUrl, Is.EqualTo("https://tracka.ridepass.io/Admin/Settings/Payments?finix=expired"));
            Assert.That(req.BusinessName, Is.EqualTo("Track tracka"));
            Assert.That(req.Processor, Is.EqualTo("DUMMY_V1"));
            Assert.That(req.MaxTransactionAmountCents, Is.EqualTo(1_000_000));
            var stored = _h.Tenants.Accounts[FinixTestData.TenantA];
            Assert.That(stored.FinixOnboardingFormId, Is.EqualTo("obf_new0000001"));
            Assert.That(stored.FinixEnvironment, Is.EqualTo("sandbox"));
            Assert.That(_cache.TryGetValue("tenant:tracka", out _), Is.False, "the tenant cache is evicted after a write");
        }

        [Test]
        public async Task ExistingForm_GetsANewLink_NoNewForm()
        {
            NewTenant(formId: "obf_existing0001", env: "sandbox");
            _h.Client.OnCreateOnboardingLink = (form, _) => new FinixOnboardingLink { LinkUrl = "https://finix.link/again", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
            var link = await _svc.StartOrContinueAsync(FinixTestData.TenantA);
            Assert.That(link.LinkUrl, Is.EqualTo("https://finix.link/again"));
            Assert.That(_h.Client.Named(nameof(IFinixClient.CreateOnboardingLinkAsync)).Single().Args[0], Is.EqualTo("obf_existing0001"));
            Assert.That(_h.Client.Count(nameof(IFinixClient.CreateOnboardingFormAsync)), Is.EqualTo(0));
        }

        [Test]
        public async Task FormFromTheOtherEnvironment_IsReplaced_AndTheOldMerchantCleared()
        {
            NewTenant(formId: "obf_live00000001", env: "live", merchant: "MUliveMerchant001", state: "APPROVED");
            _h.Client.OnCreateOnboardingForm = _ => new FinixOnboardingForm { Id = "obf_sandbox00001", OnboardingLink = new FinixOnboardingLink { LinkUrl = "https://x" } };
            await _svc.StartOrContinueAsync(FinixTestData.TenantA);
            var stored = _h.Tenants.Accounts[FinixTestData.TenantA];
            Assert.That(stored.FinixMerchantId, Is.Null);
            Assert.That(stored.FinixOnboardingState, Is.Null);
            Assert.That(stored.FinixOnboardingFormId, Is.EqualTo("obf_sandbox00001"));
            Assert.That(stored.ReadyFor("sandbox"), Is.False);
        }

        [Test]
        public void AlreadyApproved_IsRefused()
        {
            NewTenant(env: "sandbox", merchant: FinixTestData.MerchantId, state: "APPROVED");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.StartOrContinueAsync(FinixTestData.TenantA));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.AlreadyCompleteMessage));
        }

        [TestCase(null, "https://f")]
        [TestCase("https://t", null)]
        public void MissingOnboardingConfig_Refuses_WithNoFinixCall(string? terms, string? fees)
        {
            _h = new FinixHarness(FinixTestData.Options(terms: terms, fees: fees));
            _svc = _h.Onboarding(out _, out _cache);
            NewTenant();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.StartOrContinueAsync(FinixTestData.TenantA));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.NotSetUpMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public void MissingCredentials_Refuses()
        {
            _h = new FinixHarness(FinixTestData.Options(user: null));
            _svc = _h.Onboarding(out _, out _cache);
            NewTenant();
            Assert.ThrowsAsync<InvalidOperationException>(() => _svc.StartOrContinueAsync(FinixTestData.TenantA));
            Assert.That(_h.Client.Calls, Is.Empty);
        }

        [Test]
        public void Finix403_BecomesTheFormRefusedMessage()
        {
            NewTenant();
            _h.Client.OnCreateOnboardingForm = _ => throw FinixApiException.FromResponse(403, "{\"_embedded\":{\"errors\":[{\"message\":\"Forbidden\",\"logref\":\"lr9\"}]}}");
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.StartOrContinueAsync(FinixTestData.TenantA));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.FormRefusedMessage));
        }

        [Test]
        public void NoLinkReturned_Refuses()
        {
            NewTenant();
            _h.Client.OnCreateOnboardingForm = _ => new FinixOnboardingForm { Id = "obf_nolink00001" };
            _h.Client.OnCreateOnboardingLink = (_, _) => new FinixOnboardingLink();
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.StartOrContinueAsync(FinixTestData.TenantA));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.NoLinkMessage));
        }

        [Test]
        public async Task Refresh_ResolvesIdentityFromTheForm_ThenTheMerchant()
        {
            NewTenant(formId: "obf_submitted001", env: "sandbox");
            _h.Client.OnGetOnboardingForm = id => new FinixOnboardingForm { Id = id, IdentityId = "IDfromform00001" };
            _h.Client.OnListMerchantsForIdentity = identity => new[]
            {
                new FinixMerchant { Id = "MUotherproc0001", Identity = identity, Processor = "FINIX_V1", OnboardingState = "PROVISIONING" },
                new FinixMerchant { Id = "MUdummy00000001", Identity = identity, Processor = "DUMMY_V1", OnboardingState = "APPROVED" },
            };
            var account = await _svc.RefreshAsync(FinixTestData.TenantA);

            Assert.That(_h.Client.Named(nameof(IFinixClient.ListMerchantsForIdentityAsync)).Single().Args[0], Is.EqualTo("IDfromform00001"));
            Assert.That(account.FinixIdentityId, Is.EqualTo("IDfromform00001"));
            Assert.That(account.FinixMerchantId, Is.EqualTo("MUdummy00000001"), "the configured processor's merchant is preferred");
            Assert.That(account.FinixOnboardingState, Is.EqualTo("APPROVED"));
            Assert.That(_notifications.Calls, Is.Empty, "an admin-triggered refresh does not notify");
        }

        [Test]
        public async Task Refresh_NoMerchantYet_KeepsTheIdentity()
        {
            NewTenant(formId: "obf_submitted002", env: "sandbox");
            _h.Client.OnGetOnboardingForm = id => new FinixOnboardingForm { Id = id, IdentityId = "IDpending000001" };
            _h.Client.OnListMerchantsForIdentity = _ => Array.Empty<FinixMerchant>();
            var account = await _svc.RefreshAsync(FinixTestData.TenantA);
            Assert.That(account.FinixIdentityId, Is.EqualTo("IDpending000001"));
            Assert.That(account.FinixMerchantId, Is.Null);
        }

        [Test]
        public void Refresh_MerchantOwnedByAnotherTenant_IsRefused()
        {
            NewTenant(formId: "obf_submitted003", env: "sandbox");
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, merchant: "MUtaken00000001", subdomain: "trackb"));
            _h.Client.OnGetOnboardingForm = id => new FinixOnboardingForm { Id = id, IdentityId = "IDx" };
            _h.Client.OnListMerchantsForIdentity = _ => new[] { new FinixMerchant { Id = "MUtaken00000001", Processor = "DUMMY_V1", OnboardingState = "APPROVED" } };
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.RefreshAsync(FinixTestData.TenantA));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.MerchantTakenMessage));
            Assert.That(_h.Tenants.Accounts[FinixTestData.TenantA].FinixMerchantId, Is.Null);
        }

        [Test]
        public async Task LinkMerchant_StoresIt()
        {
            NewTenant();
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, Identity = "IDlinked000001", OnboardingState = "APPROVED" };
            var account = await _svc.LinkMerchantAsync(FinixTestData.TenantA, "MUlinked0000001");
            Assert.That(account.FinixMerchantId, Is.EqualTo("MUlinked0000001"));
            Assert.That(account.ReadyFor("sandbox"), Is.True);
        }

        [Test]
        public void LinkMerchant_OwnedByAnotherTenant_IsRefused()
        {
            NewTenant();
            _h.Tenants.Add(FinixTestData.Account(FinixTestData.TenantB, merchant: "MUtaken00000002", subdomain: "trackb"));
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, OnboardingState = "APPROVED" };
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => _svc.LinkMerchantAsync(FinixTestData.TenantA, "MUtaken00000002"));
            Assert.That(ex!.Message, Is.EqualTo(FinixOnboardingService.MerchantTakenMessage));
            Assert.That(_h.Tenants.Writes, Is.Empty);
        }

        [Test]
        public void LinkMerchant_NotAnMuId_OrUnknownAtFinix_IsRefused()
        {
            NewTenant();
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => _svc.LinkMerchantAsync(FinixTestData.TenantA, "acct_1Stripe"))!.Message,
                Is.EqualTo(FinixOnboardingService.NoSuchMerchantMessage));
            Assert.That(_h.Client.Calls, Is.Empty);
            _h.Client.OnGetMerchant = _ => throw FinixApiException.FromResponse(404, "{}");
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => _svc.LinkMerchantAsync(FinixTestData.TenantA, "MUnope000000001"))!.Message,
                Is.EqualTo(FinixOnboardingService.NoSuchMerchantMessage));
        }

        [TestCase("REJECTED", "finix_merchant_rejected")]
        [TestCase("UPDATE_REQUESTED", "finix_merchant_update_requested")]
        public async Task SyncMerchant_StateChange_Notifies(string state, string kind)
        {
            NewTenant(env: "sandbox", merchant: FinixTestData.MerchantId, state: "PROVISIONING");
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, OnboardingState = state };
            await _svc.SyncMerchantAsync(FinixTestData.MerchantId);
            Assert.That(_notifications.Named("EmitToTenantAdmins").Single().Args[1], Is.EqualTo(kind));
        }

        [Test]
        public async Task SyncMerchant_SameState_DoesNotNotify()
        {
            NewTenant(env: "sandbox", merchant: FinixTestData.MerchantId, state: "APPROVED");
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, OnboardingState = "APPROVED" };
            await _svc.SyncMerchantAsync(FinixTestData.MerchantId);
            Assert.That(_notifications.Calls, Is.Empty);
        }

        [Test]
        public async Task SyncMerchant_OtherEnvironmentTenant_IsIgnored()
        {
            NewTenant(env: "live", merchant: FinixTestData.MerchantId, state: "PROVISIONING");
            _h.Client.OnGetMerchant = id => new FinixMerchant { Id = id, OnboardingState = "APPROVED" };
            await _svc.SyncMerchantAsync(FinixTestData.MerchantId);
            Assert.That(_h.Tenants.Writes, Is.Empty);
        }

        // ---- status sentence (FinixTenantController.StatusMessage) ------------------------------------

        [TestCase(null, null, null, "Finish Finix payment setup to take card payments.")]
        [TestCase(FinixTestData.MerchantId, "APPROVED", "sandbox", "Finix is ready. Card payments settle to your bank account.")]
        [TestCase(FinixTestData.MerchantId, "PROVISIONING", "sandbox", "Finix is reviewing your account. This usually takes a few minutes.")]
        [TestCase(FinixTestData.MerchantId, "UPDATE_REQUESTED", "sandbox", "Finix needs more information. Continue onboarding to provide it.")]
        [TestCase(FinixTestData.MerchantId, "REJECTED", "sandbox", "Finix did not approve this account. Contact RidePass support.")]
        [TestCase(FinixTestData.MerchantId, "APPROVED", "live", "The stored Finix account belongs to another environment. Contact RidePass support.")]
        public void StatusMessage(string? merchant, string? state, string? env, string expected)
        {
            var account = FinixTestData.Account(FinixTestData.TenantA, merchant: merchant, state: state, environment: env);
            Assert.That(FinixTenantController.StatusMessage(account, FinixTestData.Options()), Is.EqualTo(expected));
        }

        [Test]
        public void StatusMessage_ServerNotConfigured() =>
            Assert.That(FinixTenantController.StatusMessage(FinixTestData.Account(FinixTestData.TenantA), FinixTestData.Options(applicationId: null)),
                Is.EqualTo("Finix is not set up on this server yet."));
    }
}
