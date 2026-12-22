namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// A row of finix_device (Script0320): a PAX terminal registered to a tenant's Finix merchant. Named
    /// Record so it does not clash with the FinixDevice API model.
    /// </summary>
    public class FinixDeviceRecord
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string FinixDeviceId { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string Model { get; set; } = null!;
        public string SerialNumber { get; set; } = null!;
        public bool Enabled { get; set; }
        public string Environment { get; set; } = null!;
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
