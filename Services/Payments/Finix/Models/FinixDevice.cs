namespace Services.Payments.Finix
{
    /// <summary>A Finix Device (a PAX terminal). Connection is Open, Closed, or null when not requested.</summary>
    public sealed class FinixDevice
    {
        public string Id { get; set; } = null!;
        public string? Name { get; set; }
        public string? Model { get; set; }
        public string? SerialNumber { get; set; }
        public bool Enabled { get; set; }
        public string? Merchant { get; set; }
        public string? Connection { get; set; }
    }
}
