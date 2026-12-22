using Npgsql;
using Services.Helpers.Interfaces;
using Services.Payments;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace Services.Repositories
{
    /// <summary>
    /// Narrow access to tenant.payment_processor and the tenant's Finix merchant link (Script0320). The
    /// tenant table itself is the tenant boundary: every write is a single-row UPDATE keyed by the
    /// tenant's own id, which callers take from ITenantContext (tenant endpoints) or from a route that a
    /// super admin policy guards.
    /// </summary>
    public class FinixTenantStore : IFinixTenantStore
    {
        // Read through to_jsonb(tenant) so the select works before Script0320 has run: a missing key is
        // NULL, not an error, and the processor then resolves to 'stripe'. Replace with plain columns once
        // the migration is everywhere.
        private const string AccountColumns = @"
            id AS TenantId,
            subdomain AS Subdomain,
            display_name AS DisplayName,
            COALESCE(to_jsonb(tenant) ->> 'payment_processor', 'stripe') AS PaymentProcessor,
            stripe_charge_mode AS StripeChargeMode,
            stripe_connect_account_id AS StripeConnectAccountId,
            to_jsonb(tenant) ->> 'finix_identity_id'        AS FinixIdentityId,
            to_jsonb(tenant) ->> 'finix_merchant_id'        AS FinixMerchantId,
            to_jsonb(tenant) ->> 'finix_onboarding_state'   AS FinixOnboardingState,
            to_jsonb(tenant) ->> 'finix_onboarding_form_id' AS FinixOnboardingFormId,
            to_jsonb(tenant) ->> 'finix_environment'        AS FinixEnvironment";

        private readonly IDbHelper _db;

        public FinixTenantStore(IDbHelper db) => _db = db;

        public async Task<FinixTenantAccount?> Get(Guid tenantId)
        {
            var rows = await _db.Query<FinixTenantAccount>(
                $"SELECT {AccountColumns} FROM tenant WHERE id = @tenantId LIMIT 1", new { tenantId });
            return rows.FirstOrDefault();
        }

        // Platform lookup (webhook, super admin): a Finix merchant id is unique to one tenant
        // (uk_tenant_finix_merchant_id). Finix ids are opaque, case-significant tokens.
        public async Task<FinixTenantAccount?> GetByMerchantId(string merchantId)
        {
            if (string.IsNullOrEmpty(merchantId)) return null;
            var rows = await _db.Query<FinixTenantAccount>(
                $"SELECT {AccountColumns} FROM tenant WHERE finix_merchant_id = @merchantId LIMIT 1", new { merchantId });
            return rows.FirstOrDefault();
        }

        // Platform lookup (webhook): a Finix identity id belongs to one tenant's merchant. Ordered so a
        // duplicate (which should never exist) resolves deterministically.
        public async Task<FinixTenantAccount?> GetByIdentityId(string identityId)
        {
            if (string.IsNullOrEmpty(identityId)) return null;
            var rows = await _db.Query<FinixTenantAccount>(
                $"SELECT {AccountColumns} FROM tenant WHERE finix_identity_id = @identityId ORDER BY created_at LIMIT 1", new { identityId });
            return rows.FirstOrDefault();
        }

        // Platform lookup (webhook): an onboarding form is created for exactly one tenant.
        public async Task<FinixTenantAccount?> GetByOnboardingFormId(string formId)
        {
            if (string.IsNullOrEmpty(formId)) return null;
            var rows = await _db.Query<FinixTenantAccount>(
                $"SELECT {AccountColumns} FROM tenant WHERE finix_onboarding_form_id = @formId ORDER BY created_at LIMIT 1", new { formId });
            return rows.FirstOrDefault();
        }

        public async Task<int> SetPaymentProcessor(Guid tenantId, string processor)
        {
            if (!PaymentProcessors.IsValid(processor))
            {
                throw new ArgumentException("Unknown payment processor.", nameof(processor));
            }
            return await _db.Execute(
                "UPDATE tenant SET payment_processor = @processor WHERE id = @tenantId",
                new { tenantId, processor });
        }

        public async Task<bool> TrySetPaymentProcessorOnCreate(Guid tenantId, string processor)
        {
            if (!PaymentProcessors.IsValid(processor))
            {
                throw new ArgumentException("Unknown payment processor.", nameof(processor));
            }
            try
            {
                var rows = await _db.Execute(
                    "UPDATE tenant SET payment_processor = @processor WHERE id = @tenantId",
                    new { tenantId, processor });
                return rows == 1;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedColumn)
            {
                // Script0320 has not run here yet. The tenant resolves 'stripe' until it does, which is
                // the required behaviour for a database that predates Finix.
                return false;
            }
        }

        public async Task SetOnboardingForm(Guid tenantId, string formId, string environment)
        {
            if (string.IsNullOrEmpty(formId)) throw new ArgumentException("Form id is required.", nameof(formId));
            await _db.Execute(@"
                UPDATE tenant
                SET finix_onboarding_form_id = @formId,
                    finix_environment = @environment,
                    finix_merchant_updated_at = now()
                WHERE id = @tenantId",
                new { tenantId, formId, environment });
        }

        public async Task SetMerchant(Guid tenantId, string? identityId, string? merchantId, string? onboardingState, string environment)
        {
            await _db.Execute(@"
                UPDATE tenant
                SET finix_identity_id = @identityId,
                    finix_merchant_id = @merchantId,
                    finix_onboarding_state = @onboardingState,
                    finix_environment = @environment,
                    finix_merchant_updated_at = now()
                WHERE id = @tenantId",
                new { tenantId, identityId, merchantId, onboardingState, environment });
        }
    }
}
