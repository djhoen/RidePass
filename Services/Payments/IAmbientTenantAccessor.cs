using Services.Repositories.Data.TenantData;

namespace Services.Payments
{
    /// <summary>
    /// The tenant resolved for the current request, for singletons (the payment providers) that cannot
    /// take the scoped ITenantContext. Null outside a request or when no tenant was resolved.
    /// </summary>
    public interface IAmbientTenantAccessor
    {
        Tenant? Current { get; }
    }
}
