namespace webapi.Controllers.API.Data.SuperAdmin
{
    /// <summary>POST api/SuperAdmin/Tenants/{tenantId}/Finix/LinkMerchant: link an existing Finix merchant (MU...).</summary>
    public class FinixLinkMerchantRequest
    {
        public string MerchantId { get; set; } = string.Empty;
    }
}
