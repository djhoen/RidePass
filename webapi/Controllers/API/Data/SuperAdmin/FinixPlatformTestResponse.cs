namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>POST api/SuperAdmin/Finix/Test: whether this server can reach Finix with its credentials.</summary>
    public class FinixPlatformTestResponse
    {
        public bool Ok { get; set; }
        public string Environment { get; set; } = null!;
        public string Host { get; set; } = null!;
        public string Message { get; set; } = null!;
    }
}
