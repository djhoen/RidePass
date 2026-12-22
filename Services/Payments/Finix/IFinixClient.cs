namespace Services.Payments.Finix
{
    /// <summary>
    /// Thin typed client over the Finix REST API. No automatic retries: callers decide. Every method
    /// throws <see cref="FinixApiException"/> for a non-2xx answer, a timeout, or a network error, and
    /// InvalidOperationException before any request when Finix is not configured or the host is not
    /// allowed for the configured environment.
    /// </summary>
    public interface IFinixClient
    {
        Task<FinixIdentity> CreateBuyerIdentityAsync(string? email, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default);
        Task<FinixPaymentInstrument> CreateTokenInstrumentAsync(string token, string identityId, CancellationToken ct = default);
        Task<FinixTransfer> CreateTransferAsync(FinixTransferRequest request, int? timeoutSeconds = null, CancellationToken ct = default);
        Task<FinixTransfer> GetTransferAsync(string transferId, CancellationToken ct = default);
        Task<FinixTransfer?> FindTransferByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default);
        Task<FinixAuthorization> CreateAuthorizationAsync(FinixAuthorizationRequest request, CancellationToken ct = default);
        Task<FinixAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default);
        /// <summary>The idempotency_id filter is not confirmed by the Finix docs, so a 4xx answer returns null.</summary>
        Task<FinixAuthorization?> FindAuthorizationByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default);
        Task<FinixAuthorization> CaptureAuthorizationAsync(string authorizationId, long captureAmountCents, CancellationToken ct = default);
        Task<FinixAuthorization> VoidAuthorizationAsync(string authorizationId, CancellationToken ct = default);
        /// <summary>
        /// Sends refund_amount, idempotency_id and tags. The Finix docs disagree on whether reversals
        /// honour idempotency_id or keep top-level tags, so nothing may rely on either being honoured or echoed.
        /// </summary>
        Task<FinixTransfer> CreateReversalAsync(string transferId, long refundAmountCents, string idempotencyId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default);
        /// <summary>Every reversal of the transfer across all pages, or an exception. Never a partial list.</summary>
        Task<IReadOnlyList<FinixTransfer>> ListReversalsAsync(string transferId, CancellationToken ct = default);
        Task<IReadOnlyList<FinixFee>> ListFeesForTransferAsync(string transferId, CancellationToken ct = default);
        Task<FinixMerchant> GetMerchantAsync(string merchantId, CancellationToken ct = default);
        Task<IReadOnlyList<FinixMerchant>> ListMerchantsForIdentityAsync(string identityId, CancellationToken ct = default);
        Task<FinixOnboardingForm> CreateOnboardingFormAsync(FinixOnboardingFormRequest request, CancellationToken ct = default);
        Task<FinixOnboardingForm> GetOnboardingFormAsync(string formId, CancellationToken ct = default);
        Task<FinixOnboardingLink> CreateOnboardingLinkAsync(string formId, FinixOnboardingFormRequest request, CancellationToken ct = default);
        Task<FinixDevice> CreateDeviceAsync(string merchantId, FinixDeviceRequest request, CancellationToken ct = default);
        Task<FinixDevice> GetDeviceAsync(string deviceId, bool includeConnection, CancellationToken ct = default);
        /// <summary>action is ACTIVATE, DEACTIVATE or CANCEL.</summary>
        Task<FinixDevice> SetDeviceActionAsync(string deviceId, string action, CancellationToken ct = default);
        Task<FinixDispute> GetDisputeAsync(string disputeId, CancellationToken ct = default);
        /// <summary>GET /merchants?limit=1. True on 200.</summary>
        Task<bool> PingAsync(CancellationToken ct = default);
    }
}
