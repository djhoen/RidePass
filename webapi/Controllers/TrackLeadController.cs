using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services.Helpers;
using Services.Notifications;
using Services.Repositories.Data.LeadData;
using Services.Repositories.Interfaces;
using webapi.Controllers.API.Data.TrackLead;

namespace webapi.Controllers
{
    /// <summary>
    /// Track leads — public lead capture from the apex "For Tracks" marketing
    /// page. Platform-level: this endpoint runs on the apex domain (no tenant
    /// subdomain), so it does NOT touch ITenantContext. Each submission stores
    /// a row and fans a notification (in-app + email) out to every super admin.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class TrackLeadController : ControllerBase
    {
        private readonly ITrackLeadRepository _leads;
        private readonly INotificationService _notifications;

        public TrackLeadController(ITrackLeadRepository leads, INotificationService notifications)
        {
            _leads = leads;
            _notifications = notifications;
        }

        // Public submit: no auth, no tenant. Anyone on the apex marketing page can
        // submit, and each accepted lead emails every super admin, so abuse is limited
        // three ways: a per-address rate limit ("public-lead" in Program.cs), a honeypot
        // field, and field validation on the request DTO. IP + user agent are still
        // captured for follow-up.
        [AllowAnonymous]
        [HttpPost]
        [EnableRateLimiting("public-lead")]
        public async Task<IActionResult> Submit([FromBody] SubmitTrackLeadRequest req)
        {
            // Honeypot tripped: report success so the bot has nothing to adapt to, but
            // store nothing and notify nobody.
            if (!string.IsNullOrWhiteSpace(req.Website))
                return new ApiResponses().OkResult(new { id = Guid.NewGuid() });

            if (!string.IsNullOrWhiteSpace(req.Phone) && req.Phone.Count(char.IsDigit) < 7)
                return BadRequest(new { error = "Enter a phone number with at least 7 digits, or leave it blank." });

            var lead = new TrackLead
            {
                ContactName = req.ContactName.Trim(),
                TrackName = req.TrackName.Trim(),
                Email = req.Email.Trim(),
                Phone = string.IsNullOrWhiteSpace(req.Phone) ? null : req.Phone.Trim(),
                Message = string.IsNullOrWhiteSpace(req.Message) ? null : req.Message.Trim(),
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                UserAgent = TruncateUserAgent(Request.Headers.UserAgent.ToString()),
            };
            var id = await _leads.Create(lead);

            // Notify every super admin so sales can follow up. The body carries
            // the full lead so the email is actionable without opening anything.
            var body = $"New track lead from {lead.TrackName}. "
                     + $"Contact: {lead.ContactName} ({lead.Email}"
                     + (lead.Phone is null ? "" : $", {lead.Phone}") + "). "
                     + (lead.Message is null ? "No message." : $"Message: {lead.Message}");
            await _notifications.EmitToSuperAdmins(
                kind: "track_lead",
                title: $"New track lead: {lead.TrackName}",
                body: body);

            return new ApiResponses().OkResult(new { id });
        }

        private static string? TruncateUserAgent(string? ua)
        {
            if (string.IsNullOrWhiteSpace(ua)) return null;
            return ua.Length > 500 ? ua.Substring(0, 500) : ua;
        }
    }
}
