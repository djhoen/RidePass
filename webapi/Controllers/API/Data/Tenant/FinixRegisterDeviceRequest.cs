namespace webapi.Controllers.API.Data.Tenant
{
    /// <summary>POST api/Tenant/Finix/Devices: register a PAX terminal to the tenant's Finix merchant.</summary>
    public class FinixRegisterDeviceRequest
    {
        public string Name { get; set; } = string.Empty;
        // Finix device model, for example PAX_A920PRO.
        public string Model { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
    }
}
