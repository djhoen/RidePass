namespace webapi.Controllers.API.Data.Payment
{
    // Charges an existing Finix sale intent on one of the tenant's PAX terminals. DeviceId is the
    // RidePass finix_device row id, not the Finix DV id.
    public class FinixTerminalChargeRequest
    {
        public string PaymentIntentId { get; set; } = null!;
        public Guid DeviceId { get; set; }
    }
}
