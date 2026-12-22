using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Services.Notifications;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Data.TenantData;
using Services.Repositories.Interfaces;
using webapi.Payments;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>Builders shared by the Finix tests. Fake credentials only; nothing here is a real secret.</summary>
    public static class FinixTestData
    {
        public const string FakeUser = "USfakeUserForUnitTests";
        public const string FakePassword = "fake-password-7f3a9c-unit-tests-only";
        public const string MerchantId = "MUmerchantTenantA000001";
        public const string OtherMerchantId = "MUmerchantTenantB000002";
        public const string TransferId = "TRsaleTransfer0000000001";

        public static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        public static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

        public static FinixOptions Options(string environment = "sandbox", string? baseUrl = null, bool allowLive = false,
            string? user = FakeUser, string? password = FakePassword, string? applicationId = "APfakeApplication01",
            int timeoutSeconds = 30, int maxAttempts = 5, string? terms = "https://ridepass.io/terms", string? fees = "https://ridepass.io/fees") => new()
        {
            Environment = environment,
            AllowLive = allowLive,
            BaseUrl = baseUrl ?? (environment == "live" ? "https://" + FinixOptions.LiveHost : "https://" + FinixOptions.SandboxHost),
            Username = user,
            Password = password,
            ApplicationId = applicationId,
            TimeoutSeconds = timeoutSeconds,
            MaxConfirmAttempts = maxAttempts,
            OnboardingTermsUrl = terms,
            OnboardingFeeDetailsUrl = fees,
        };

        public static Tenant FinixTenant(Guid? id = null, string? merchant = MerchantId, string? state = "APPROVED", string? environment = "sandbox") => new()
        {
            Id = id ?? TenantA,
            Subdomain = "tracka",
            DisplayName = "Track A",
            Status = "active",
            PaymentProcessor = "finix",
            FinixMerchantId = merchant,
            FinixOnboardingState = state,
            FinixEnvironment = environment,
            FinixIdentityId = merchant == null ? null : "IDtenantIdentity0001",
        };

        public static Tenant StripeTenant(Guid? id = null, string mode = "platform", string? account = null) => new()
        {
            Id = id ?? TenantA,
            Subdomain = "tracka",
            DisplayName = "Track A",
            Status = "active",
            StripeChargeMode = mode,
            StripeConnectAccountId = account,
        };

        public static FinixTenantAccount Account(Guid tenantId, string processor = "finix", string? merchant = MerchantId,
            string? state = "APPROVED", string? environment = "sandbox", string subdomain = "tracka") => new()
        {
            TenantId = tenantId,
            Subdomain = subdomain,
            DisplayName = "Track " + subdomain,
            PaymentProcessor = processor,
            FinixMerchantId = merchant,
            FinixOnboardingState = state,
            FinixEnvironment = environment,
        };

        public static FinixPaymentIntent SucceededSale(string id, long amount = 10_000, long fee = 0, Guid? tenantId = null, string transferId = TransferId) => new()
        {
            Id = id,
            TenantId = tenantId ?? TenantA,
            Mode = FinixPaymentIntent.ModeSale,
            AmountCents = amount,
            SupplementalFeeCents = fee,
            MerchantId = MerchantId,
            Environment = "sandbox",
            Status = "succeeded",
            ClientSecret = FinixIds.NewClientSecret(id),
            FinixTransferId = transferId,
            AttemptCount = 1,
        };

        public static FinixTransfer Reversal(string id, long amount, string state = "SUCCEEDED", string? idempotencyId = null,
            string? refundKey = null, DateTimeOffset? createdAt = null, string parent = TransferId) => new()
        {
            Id = id,
            Type = "REVERSAL",
            State = state,
            Amount = amount,
            IdempotencyId = idempotencyId,
            Tags = refundKey == null ? null : new Dictionary<string, string> { ["refund_key"] = refundKey },
            CreatedAt = createdAt,
            ParentTransfer = parent,
        };

        public static FinixApiException Ambiguous() => FinixApiException.NoResponse("Finix did not answer in time.");
    }

    /// <summary>Wires the real Finix provider, confirm service and router over test doubles.</summary>
    public sealed class FinixHarness
    {
        public FinixFakeClock Clock { get; } = new();
        public ScriptedFinixClient Client { get; } = new();
        public InMemoryFinixIntentRepository Intents { get; }
        public InMemoryFinixTenantStore Tenants { get; } = new();
        public FinixFakeAmbientTenant Ambient { get; } = new();
        public FinixOptions Options { get; }
        public FinixListLogger<FinixPaymentProvider> ProviderLog { get; } = new();
        public FinixListLogger<FinixConfirmService> ConfirmLog { get; } = new();
        public FinixConfirmService Confirm { get; }
        public FinixPaymentProvider Provider { get; }

        public FinixHarness(FinixOptions? options = null)
        {
            Options = options ?? FinixTestData.Options();
            Intents = new InMemoryFinixIntentRepository(Clock.Func);
            Confirm = new FinixConfirmService(Client, Intents, Options, ConfirmLog, Clock.Func);
            Provider = new FinixPaymentProvider(Client, Intents, Tenants, Confirm, Ambient, Options, ProviderLog, Clock.Func);
        }

        public FinixOnboardingService Onboarding(out FinixRecordingProxy notifications, out MemoryCache cache, string rootDomain = "ridepass.io")
        {
            var (n, rec) = FinixRecordingProxy.Create<INotificationService>();
            notifications = rec;
            cache = new MemoryCache(new MemoryCacheOptions());
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:RootDomain"] = rootDomain }).Build();
            return new FinixOnboardingService(Client, Tenants, Options, config, cache, n, new FinixListLogger<FinixOnboardingService>());
        }

        public FinixWebhookProcessor Webhook(out FinixRecordingProxy finalizer, out FinixRecordingProxy notifications, out FinixRecordingProxy disputes)
        {
            var onboarding = Onboarding(out notifications, out _);
            var (f, fRec) = FinixRecordingProxy.Create<IStripePurchaseFinalizer>();
            var (d, dRec) = FinixRecordingProxy.Create<IDisputeRepository>();
            finalizer = fRec;
            disputes = dRec;
            // The onboarding service and the processor share one notification recorder.
            var notificationProxy = (INotificationService)(object)notifications;
            return new FinixWebhookProcessor(Client, Intents, Confirm, f, onboarding, d, notificationProxy, new FinixListLogger<FinixWebhookProcessor>());
        }

        public RoutingPaymentProvider Router(IPaymentProvider stripe, IPaymentProvider finix) => new(stripe, finix, Ambient, Tenants);

        /// <summary>Creates a sale through the real provider (ambient Finix tenant) and returns the stored row.</summary>
        public async Task<FinixPaymentIntent> NewSaleAsync(long amount = 10_000, long? fee = null, string? metadataJson = null)
        {
            Ambient.Current ??= FinixTestData.FinixTenant();
            var md = new Dictionary<string, string> { ["purchase_kind"] = "pass" };
            var created = await Provider.CreatePaymentIntentAsync(amount, "usd", md, "rider@example.com", FinixTestData.MerchantId, fee);
            return Intents.Raw(created.IntentId);
        }

        public async Task<FinixPaymentIntent> NewHoldAsync(long amount = 5_000)
        {
            Ambient.Current ??= FinixTestData.FinixTenant();
            var created = await Provider.CreateHoldPaymentIntentAsync(amount, "usd", new Dictionary<string, string>(), null, FinixTestData.MerchantId);
            return Intents.Raw(created.IntentId);
        }

        /// <summary>Stores a succeeded sale directly (for refund tests).</summary>
        public FinixPaymentIntent PutSucceededSale(string? id = null, long amount = 10_000, long fee = 0)
        {
            var intent = FinixTestData.SucceededSale(id ?? FinixIds.NewIntentId(), amount, fee);
            Intents.Put(intent);
            return Intents.Raw(intent.Id);
        }
    }
}
