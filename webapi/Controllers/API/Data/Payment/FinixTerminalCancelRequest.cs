namespace webapi.Controllers.API.Data.Payment
{
    // Cancels whatever the terminal is waiting on. DeviceId is the RidePass finix_device row id.
    public class FinixTerminalCancelRequest
    {
        public Guid DeviceId { get; set; }
    }
}
