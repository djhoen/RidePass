namespace Services.Repositories.Interfaces
{
    /// <summary>
    /// finix_webhook_event (Script0320): the platform-level Finix webhook delivery log, used only to
    /// deduplicate deliveries. It has no tenant_id by design and holds no tenant data.
    /// </summary>
    public interface IFinixWebhookEventRepository
    {
        // True when the event was recorded now, or was recorded before but never processed (a failed
        // delivery being retried). False when it was already processed.
        Task<bool> TryBegin(string id, string? entity, string? eventType);
        Task MarkProcessed(string id);
        Task MarkFailed(string id, string error);
    }
}
