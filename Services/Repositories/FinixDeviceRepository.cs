using Services.Helpers.Interfaces;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Interfaces;

namespace Services.Repositories
{
    /// <summary>finix_device (Script0320). Every read and write is scoped by tenant_id.</summary>
    public class FinixDeviceRepository : IFinixDeviceRepository
    {
        private const string DeviceColumns = @"
            id AS Id, tenant_id AS TenantId, finix_device_id AS FinixDeviceId, name AS Name, model AS Model,
            serial_number AS SerialNumber, enabled AS Enabled, environment AS Environment,
            created_at AS CreatedAt, updated_at AS UpdatedAt";

        private readonly IDbHelper _db;

        public FinixDeviceRepository(IDbHelper db) => _db = db;

        public async Task<FinixDeviceRecord> Insert(FinixDeviceRecord device)
        {
            ArgumentNullException.ThrowIfNull(device);
            if (device.TenantId == Guid.Empty) throw new ArgumentException("Device tenant is required.", nameof(device));
            if (string.IsNullOrEmpty(device.FinixDeviceId)) throw new ArgumentException("Finix device id is required.", nameof(device));
            var rows = await _db.Query<FinixDeviceRecord>($@"
                INSERT INTO finix_device (tenant_id, finix_device_id, name, model, serial_number, enabled, environment)
                VALUES (@TenantId, @FinixDeviceId, @Name, @Model, @SerialNumber, @Enabled, @Environment)
                RETURNING {DeviceColumns}",
                new
                {
                    device.TenantId,
                    device.FinixDeviceId,
                    device.Name,
                    device.Model,
                    device.SerialNumber,
                    device.Enabled,
                    device.Environment,
                });
            return rows.Single();
        }

        public async Task<List<FinixDeviceRecord>> ListForTenant(Guid tenantId)
        {
            var rows = await _db.Query<FinixDeviceRecord>(
                $"SELECT {DeviceColumns} FROM finix_device WHERE tenant_id = @tenantId ORDER BY name, created_at",
                new { tenantId });
            return rows.ToList();
        }

        public async Task<FinixDeviceRecord?> GetForTenant(Guid tenantId, Guid id)
        {
            var rows = await _db.Query<FinixDeviceRecord>(
                $"SELECT {DeviceColumns} FROM finix_device WHERE id = @id AND tenant_id = @tenantId",
                new { id, tenantId });
            return rows.FirstOrDefault();
        }

        public async Task<bool> SetEnabled(Guid tenantId, Guid id, bool enabled)
        {
            var changed = await _db.Execute(
                "UPDATE finix_device SET enabled = @enabled WHERE id = @id AND tenant_id = @tenantId",
                new { id, tenantId, enabled });
            return changed == 1;
        }
    }
}
