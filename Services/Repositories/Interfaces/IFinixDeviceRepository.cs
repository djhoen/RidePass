using Services.Repositories.Data.PaymentData;

namespace Services.Repositories.Interfaces
{
    /// <summary>finix_device (Script0320): PAX terminals registered to a tenant's Finix merchant. Every call is tenant scoped.</summary>
    public interface IFinixDeviceRepository
    {
        // Inserts the row (TenantId must be set) and returns the stored row.
        Task<FinixDeviceRecord> Insert(FinixDeviceRecord device);
        Task<List<FinixDeviceRecord>> ListForTenant(Guid tenantId);
        Task<FinixDeviceRecord?> GetForTenant(Guid tenantId, Guid id);
        // Returns false when no device with that id belongs to the tenant.
        Task<bool> SetEnabled(Guid tenantId, Guid id, bool enabled);
    }
}
