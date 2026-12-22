namespace Services.Payments.Finix
{
    /// <summary>card_present_details on a terminal (device) transfer.</summary>
    public sealed class FinixCardPresentDetails
    {
        public string? Brand { get; set; }
        public string? MaskedAccountNumber { get; set; }
        public string? EntryMode { get; set; }
        public string? ApprovalCode { get; set; }
    }
}
