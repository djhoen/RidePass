namespace webapi.Controllers.API.Data.Tenant
{
    /// <summary>A PAX terminal registered to the tenant's Finix merchant.</summary>
    public class FinixDeviceResponse
    {
        public Guid Id { get; set; }
        public string FinixDeviceId { get; set; } = null!;
        public string Name { get; set; } = null!;
        public string Model { get; set; } = null!;
        public string SerialNumber { get; set; } = null!;
        public bool Enabled { get; set; }
        // 'Open' | 'Closed' from Finix, filled only by the Connection endpoint; otherwise null.
        public string? Connection { get; set; }
    }
}
