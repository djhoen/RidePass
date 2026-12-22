using Services.Repositories.Data.PaymentData;

namespace Services.Repositories.Interfaces
{
    /// <summary>
    /// Narrow, singleton-safe access to a tenant's processor choice and Finix merchant link. Every write
    /// is one UPDATE tenant ... WHERE id = @tenantId. The GetBy... lookups are platform-level lookups keyed
    /// by a Finix id unique to one tenant, used only by the webhook and the super admin controller.
    /// </summary>
    public interface IFinixTenantStore
    {
        // Tolerant (to_jsonb) read: works before Script0320 and then resolves 'stripe'.
        Task<FinixTenantAccount?> Get(Guid tenantId);
        Task<FinixTenantAccount?> GetByMerchantId(string merchantId);
        Task<FinixTenantAccount?> GetByIdentityId(string identityId);
        Task<FinixTenantAccount?> GetByOnboardingFormId(string formId);
        // Returns rows affected, which must be 1. Throws ArgumentException for an unknown processor.
        Task<int> SetPaymentProcessor(Guid tenantId, string processor);
        // For tenant creation: returns false (and changes nothing) when the column does not exist yet
        // (SqlState 42703, Script0320 not run), so the new tenant resolves 'stripe' until it does.
        Task<bool> TrySetPaymentProcessorOnCreate(Guid tenantId, string processor);
        Task SetOnboardingForm(Guid tenantId, string formId, string environment);
        Task SetMerchant(Guid tenantId, string? identityId, string? merchantId, string? onboardingState, string environment);
    }
}
