using Services.Repositories.Data.PaymentData;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// The real FinixPaymentProvider and FinixConfirmService over the real sandbox FinixClient (behind
    /// the counting decorator) and the in-memory repositories. One rig per test, one tenant per rig.
    /// </summary>
    public sealed class FinixSandboxRig
    {
        public FinixSandboxRig(Guid tenantId, AmbiguousAfterSendFinixClient client, InMemoryFinixIntentRepository intents,
            FinixFakeAmbientTenant ambient, FinixConfirmService confirm, FinixPaymentProvider provider,
            FinixListLogger<FinixPaymentProvider> providerLog, FinixListLogger<FinixConfirmService> confirmLog)
        {
            TenantId = tenantId;
            Client = client;
            Intents = intents;
            Ambient = ambient;
            Confirm = confirm;
            Provider = provider;
            ProviderLog = providerLog;
            ConfirmLog = confirmLog;
        }

        public Guid TenantId { get; }
        public AmbiguousAfterSendFinixClient Client { get; }
        public InMemoryFinixIntentRepository Intents { get; }
        public FinixFakeAmbientTenant Ambient { get; }
        public FinixConfirmService Confirm { get; }
        public FinixPaymentProvider Provider { get; }
        public FinixListLogger<FinixPaymentProvider> ProviderLog { get; }
        public FinixListLogger<FinixConfirmService> ConfirmLog { get; }

        /// <summary>Creates a sale through the provider and confirms it with a card instrument. Returns the stored row and the confirm result.</summary>
        public async Task<(FinixPaymentIntent Intent, FinixConfirmResult Result, string ClientSecret)> SaleAsync(string instrumentId, long amountCents, long? feeCents = null)
        {
            var md = new Dictionary<string, string> { ["purchase_kind"] = "sandbox_test" };
            var created = await Provider.CreatePaymentIntentAsync(amountCents, "usd", md, "rider@example.com", null, feeCents);
            var result = await Confirm.ConfirmWithInstrumentAsync(TenantId, created.ClientSecret, instrumentId, null);
            return (Intents.Raw(created.IntentId), result, created.ClientSecret);
        }

        public async Task<(FinixPaymentIntent Intent, FinixConfirmResult Result)> HoldAsync(string instrumentId, long amountCents)
        {
            var created = await Provider.CreateHoldPaymentIntentAsync(amountCents, "usd", new Dictionary<string, string> { ["purchase_kind"] = "sandbox_hold" }, null, null);
            var result = await Confirm.ConfirmWithInstrumentAsync(TenantId, created.ClientSecret, instrumentId, null);
            return (Intents.Raw(created.IntentId), result);
        }
    }
}
