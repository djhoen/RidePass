using System.Collections.Concurrent;
using Services.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// Test-only decorator over the real FinixClient (sandbox tests). Every call is forwarded unchanged
    /// and counted. When ArmAmbiguousReversal is set, the next reversal POST is really sent to Finix,
    /// counted, and then answered with an ambiguous FinixApiException in place of Finix's answer. That
    /// reproduces "Finix created the reversal and we never heard back" without any production hook.
    /// </summary>
    public sealed class AmbiguousAfterSendFinixClient : IFinixClient
    {
        private readonly IFinixClient _inner;
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
        private int _armed;

        public AmbiguousAfterSendFinixClient(IFinixClient inner) => _inner = inner;

        /// <summary>Set to make the next reversal POST throw an ambiguous error after it was sent.</summary>
        public bool ArmAmbiguousReversal
        {
            get => Volatile.Read(ref _armed) == 1;
            set => Volatile.Write(ref _armed, value ? 1 : 0);
        }

        /// <summary>The reversal id Finix really answered for the POST that was hidden from the caller.</summary>
        public string? HiddenReversalId { get; private set; }

        public int Count(string method) => _counts.TryGetValue(method, out var n) ? n : 0;
        public int ReversalPosts => Count(nameof(CreateReversalAsync));
        public int TransferPosts => Count(nameof(CreateTransferAsync));
        public int AuthorizationPosts => Count(nameof(CreateAuthorizationAsync));
        public int Captures => Count(nameof(CaptureAuthorizationAsync));
        public int Voids => Count(nameof(VoidAuthorizationAsync));

        private void Hit(string method) => _counts.AddOrUpdate(method, 1, (_, n) => n + 1);

        public Task<FinixIdentity> CreateBuyerIdentityAsync(string? email, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default)
        { Hit(nameof(CreateBuyerIdentityAsync)); return _inner.CreateBuyerIdentityAsync(email, tags, ct); }

        public Task<FinixPaymentInstrument> CreateTokenInstrumentAsync(string token, string identityId, CancellationToken ct = default)
        { Hit(nameof(CreateTokenInstrumentAsync)); return _inner.CreateTokenInstrumentAsync(token, identityId, ct); }

        public Task<FinixTransfer> CreateTransferAsync(FinixTransferRequest request, int? timeoutSeconds = null, CancellationToken ct = default)
        { Hit(nameof(CreateTransferAsync)); return _inner.CreateTransferAsync(request, timeoutSeconds, ct); }

        public Task<FinixTransfer> GetTransferAsync(string transferId, CancellationToken ct = default)
        { Hit(nameof(GetTransferAsync)); return _inner.GetTransferAsync(transferId, ct); }

        public Task<FinixTransfer?> FindTransferByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default)
        { Hit(nameof(FindTransferByIdempotencyIdAsync)); return _inner.FindTransferByIdempotencyIdAsync(idempotencyId, ct); }

        public Task<FinixAuthorization> CreateAuthorizationAsync(FinixAuthorizationRequest request, CancellationToken ct = default)
        { Hit(nameof(CreateAuthorizationAsync)); return _inner.CreateAuthorizationAsync(request, ct); }

        public Task<FinixAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default)
        { Hit(nameof(GetAuthorizationAsync)); return _inner.GetAuthorizationAsync(authorizationId, ct); }

        public Task<FinixAuthorization?> FindAuthorizationByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default)
        { Hit(nameof(FindAuthorizationByIdempotencyIdAsync)); return _inner.FindAuthorizationByIdempotencyIdAsync(idempotencyId, ct); }

        public Task<FinixAuthorization> CaptureAuthorizationAsync(string authorizationId, long captureAmountCents, CancellationToken ct = default)
        { Hit(nameof(CaptureAuthorizationAsync)); return _inner.CaptureAuthorizationAsync(authorizationId, captureAmountCents, ct); }

        public Task<FinixAuthorization> VoidAuthorizationAsync(string authorizationId, CancellationToken ct = default)
        { Hit(nameof(VoidAuthorizationAsync)); return _inner.VoidAuthorizationAsync(authorizationId, ct); }

        public async Task<FinixTransfer> CreateReversalAsync(string transferId, long refundAmountCents, string idempotencyId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default)
        {
            Hit(nameof(CreateReversalAsync));
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                var real = await _inner.CreateReversalAsync(transferId, refundAmountCents, idempotencyId, tags, ct);
                HiddenReversalId = real.Id;
                throw FinixApiException.NoResponse("Finix did not answer in time (simulated by the sandbox test after a real send).");
            }
            return await _inner.CreateReversalAsync(transferId, refundAmountCents, idempotencyId, tags, ct);
        }

        public Task<IReadOnlyList<FinixTransfer>> ListReversalsAsync(string transferId, CancellationToken ct = default)
        { Hit(nameof(ListReversalsAsync)); return _inner.ListReversalsAsync(transferId, ct); }

        public Task<IReadOnlyList<FinixFee>> ListFeesForTransferAsync(string transferId, CancellationToken ct = default)
        { Hit(nameof(ListFeesForTransferAsync)); return _inner.ListFeesForTransferAsync(transferId, ct); }

        public Task<FinixMerchant> GetMerchantAsync(string merchantId, CancellationToken ct = default)
        { Hit(nameof(GetMerchantAsync)); return _inner.GetMerchantAsync(merchantId, ct); }

        public Task<IReadOnlyList<FinixMerchant>> ListMerchantsForIdentityAsync(string identityId, CancellationToken ct = default)
        { Hit(nameof(ListMerchantsForIdentityAsync)); return _inner.ListMerchantsForIdentityAsync(identityId, ct); }

        public Task<FinixOnboardingForm> CreateOnboardingFormAsync(FinixOnboardingFormRequest request, CancellationToken ct = default)
        { Hit(nameof(CreateOnboardingFormAsync)); return _inner.CreateOnboardingFormAsync(request, ct); }

        public Task<FinixOnboardingForm> GetOnboardingFormAsync(string formId, CancellationToken ct = default)
        { Hit(nameof(GetOnboardingFormAsync)); return _inner.GetOnboardingFormAsync(formId, ct); }

        public Task<FinixOnboardingLink> CreateOnboardingLinkAsync(string formId, FinixOnboardingFormRequest request, CancellationToken ct = default)
        { Hit(nameof(CreateOnboardingLinkAsync)); return _inner.CreateOnboardingLinkAsync(formId, request, ct); }

        public Task<FinixDevice> CreateDeviceAsync(string merchantId, FinixDeviceRequest request, CancellationToken ct = default)
        { Hit(nameof(CreateDeviceAsync)); return _inner.CreateDeviceAsync(merchantId, request, ct); }

        public Task<FinixDevice> GetDeviceAsync(string deviceId, bool includeConnection, CancellationToken ct = default)
        { Hit(nameof(GetDeviceAsync)); return _inner.GetDeviceAsync(deviceId, includeConnection, ct); }

        public Task<FinixDevice> SetDeviceActionAsync(string deviceId, string action, CancellationToken ct = default)
        { Hit(nameof(SetDeviceActionAsync)); return _inner.SetDeviceActionAsync(deviceId, action, ct); }

        public Task<FinixDispute> GetDisputeAsync(string disputeId, CancellationToken ct = default)
        { Hit(nameof(GetDisputeAsync)); return _inner.GetDisputeAsync(disputeId, ct); }

        public Task<bool> PingAsync(CancellationToken ct = default)
        { Hit(nameof(PingAsync)); return _inner.PingAsync(ct); }
    }
}
