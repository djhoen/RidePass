namespace webapi.Controllers.API.Data.Payment
{
    // Confirms a Finix intent from the browser. Exactly one of Token (a fresh Finix.js card token) or
    // ReuseFromClientSecret (the client secret of the payment that just succeeded, for a deposit hold
    // on the same card) is set.
    public class FinixConfirmRequest
    {
        public string ClientSecret { get; set; } = null!;
        public string? Token { get; set; }
        public string? ReuseFromClientSecret { get; set; }
        public string? FraudSessionId { get; set; }
    }
}
