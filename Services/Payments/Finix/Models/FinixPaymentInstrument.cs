namespace Services.Payments.Finix
{
    /// <summary>A Finix Payment Instrument (a tokenized card).</summary>
    public sealed class FinixPaymentInstrument
    {
        public string Id { get; set; } = null!;
        public string? Type { get; set; }
        public string? Brand { get; set; }
        public string? LastFour { get; set; }
        public string? Identity { get; set; }
    }
}
