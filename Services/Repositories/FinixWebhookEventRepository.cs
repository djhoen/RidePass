using Services.Helpers.Interfaces;
using Services.Repositories.Interfaces;

namespace Services.Repositories
{
    /// <summary>
    /// finix_webhook_event (Script0320). Tenant audit: this is a platform-level delivery log keyed by the
    /// Finix event id. It has no tenant_id by design and stores no tenant data; it exists only so a
    /// redelivered event is not processed twice.
    /// </summary>
    public class FinixWebhookEventRepository : IFinixWebhookEventRepository
    {
        private const int MaxErrorLength = 2000;

        private readonly IDbHelper _db;

        public FinixWebhookEventRepository(IDbHelper db) => _db = db;

        public async Task<bool> TryBegin(string id, string? entity, string? eventType)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("Event id is required.", nameof(id));
            // Inserted now, or recorded earlier without being processed (a failed delivery Finix is
            // retrying): either way this delivery should be processed. Already processed: skip it.
            var rows = await _db.Query<bool>(@"
                WITH ins AS (
                    INSERT INTO finix_webhook_event (id, entity, event_type)
                    VALUES (@id, @entity, @eventType)
                    ON CONFLICT (id) DO NOTHING
                    RETURNING true AS inserted
                )
                SELECT EXISTS (SELECT 1 FROM ins)
                    OR EXISTS (SELECT 1 FROM finix_webhook_event WHERE id = @id AND processed_at IS NULL)",
                new { id, entity, eventType });
            return rows.FirstOrDefault();
        }

        public Task MarkProcessed(string id) =>
            _db.Execute(
                "UPDATE finix_webhook_event SET processed_at = now(), error = NULL WHERE id = @id",
                new { id });

        public Task MarkFailed(string id, string error)
        {
            var trimmed = error == null ? null : (error.Length > MaxErrorLength ? error.Substring(0, MaxErrorLength) : error);
            return _db.Execute(
                "UPDATE finix_webhook_event SET error = @error WHERE id = @id AND processed_at IS NULL",
                new { id, error = trimmed });
        }
    }
}
