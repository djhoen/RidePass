namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>One Finix fee linked to a payment's transfer, as Finix reports it.</summary>
    public class FinixPaymentFeeLine
    {
        public string? FeeType { get; set; }
        public string? FeeSubtype { get; set; }
        public long AmountCents { get; set; }
    }
}
