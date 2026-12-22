namespace Services.Payments.Finix
{
    /// <summary>
    /// A Finix Fee linked to a transfer. Amount is in cents and can carry a fraction: Finix reports
    /// basis-point fees to a tenth of a cent (for example 237.8). Round once, where a whole-cent value is
    /// shown or summed, with <see cref="RoundedCents"/>.
    /// </summary>
    public sealed class FinixFee
    {
        public string Id { get; set; } = null!;
        public decimal Amount { get; set; }
        public string? FeeType { get; set; }
        public string? FeeSubtype { get; set; }
        public string? LinkedId { get; set; }
        public string? LinkedType { get; set; }
        public string? Merchant { get; set; }

        /// <summary>Whole cents, rounded half away from zero.</summary>
        public static long RoundedCents(decimal amount) => (long)Math.Round(amount, 0, MidpointRounding.AwayFromZero);
    }
}
