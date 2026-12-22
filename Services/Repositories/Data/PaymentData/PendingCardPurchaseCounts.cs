namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// One tenant's pending card checkouts, counted by distinct intent id and split by the processor
    /// that owns the intent (fpi_ ids are Finix, everything else is Stripe).
    /// </summary>
    public class PendingCardPurchaseCounts
    {
        public int Stripe { get; set; }
        public int Finix { get; set; }
    }
}
