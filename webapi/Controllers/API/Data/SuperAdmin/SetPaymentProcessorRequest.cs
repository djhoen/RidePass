namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>PUT api/SuperAdmin/Tenants/{tenantId}/PaymentProcessor.</summary>
    public class SetPaymentProcessorRequest
    {
        // 'stripe' | 'finix'.
        public string PaymentProcessor { get; set; } = string.Empty;
        // Must be true to switch while the rules report warnings.
        public bool AcknowledgeWarnings { get; set; }
    }
}
