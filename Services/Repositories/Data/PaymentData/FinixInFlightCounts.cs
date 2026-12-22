namespace Services.Repositories.Data.PaymentData
{
    /// <summary>Finix payments of one tenant that are not settled yet, for the processor switch warnings.</summary>
    public class FinixInFlightCounts
    {
        /// <summary>Intents in 'processing' (a charge outcome is still being resolved).</summary>
        public int ProcessingIntents { get; set; }
        /// <summary>Holds in 'requires_capture' (an authorization that can still be captured or released).</summary>
        public int OpenHolds { get; set; }
        /// <summary>Intents in 'requires_payment_method' created in the last 2 hours (checkouts still open).</summary>
        public int UnconfirmedRecent { get; set; }
    }
}
