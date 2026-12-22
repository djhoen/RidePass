namespace Services.Payments.Finix
{
    /// <summary>Body of POST /merchants/{id}/devices. Null members are not sent.</summary>
    public sealed class FinixDeviceRequest
    {
        public string Name { get; set; } = null!;
        public string Model { get; set; } = null!;
        public string SerialNumber { get; set; } = null!;
        public string? Description { get; set; }
    }
}
