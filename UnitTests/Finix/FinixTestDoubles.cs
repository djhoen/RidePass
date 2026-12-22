using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Services.Payments;
using Services.Payments.Finix;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Data.TenantData;
using Services.Repositories.Interfaces;

namespace UnitTests.Finix
{
    /// <summary>A clock a test can step. Every Finix class under test takes () => clock.Now.</summary>
    public sealed class FinixFakeClock
    {
        public DateTime Now { get; set; } = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        public Func<DateTime> Func => () => Now;
        public void Advance(TimeSpan by) => Now = Now + by;
    }

    public sealed class FinixFakeAmbientTenant : IAmbientTenantAccessor
    {
        public Tenant? Current { get; set; }
    }

    /// <summary>Captures every log entry so a test can assert an Error was written and no secret leaked.</summary>
    public sealed class FinixListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
        }

        public bool Has(LogLevel level, string contains) =>
            Entries.Any(e => e.Level == level && e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase));

        public string AllText() => string.Join("\n", Entries.Select(e => e.Level + " " + e.Message + " " + e.Exception));
    }

    public sealed class InMemoryFinixTenantStore : IFinixTenantStore
    {
        private readonly object _gate = new();
        public Dictionary<Guid, FinixTenantAccount> Accounts { get; } = new();
        public List<string> Writes { get; } = new();

        public InMemoryFinixTenantStore Add(FinixTenantAccount account)
        {
            lock (_gate) Accounts[account.TenantId] = account;
            return this;
        }

        public Task<FinixTenantAccount?> Get(Guid tenantId)
        {
            lock (_gate) return Task.FromResult(Accounts.TryGetValue(tenantId, out var a) ? Copy(a) : null);
        }

        public Task<FinixTenantAccount?> GetByMerchantId(string merchantId)
        {
            lock (_gate) return Task.FromResult(Accounts.Values.Where(a => a.FinixMerchantId == merchantId).Select(Copy).FirstOrDefault());
        }

        public Task<FinixTenantAccount?> GetByIdentityId(string identityId)
        {
            lock (_gate) return Task.FromResult(Accounts.Values.Where(a => a.FinixIdentityId == identityId).Select(Copy).FirstOrDefault());
        }

        public Task<FinixTenantAccount?> GetByOnboardingFormId(string formId)
        {
            lock (_gate) return Task.FromResult(Accounts.Values.Where(a => a.FinixOnboardingFormId == formId).Select(Copy).FirstOrDefault());
        }

        public Task<int> SetPaymentProcessor(Guid tenantId, string processor)
        {
            if (!PaymentProcessors.IsValid(processor)) throw new ArgumentException("Unknown processor.", nameof(processor));
            lock (_gate)
            {
                Writes.Add($"SetPaymentProcessor {tenantId} {processor}");
                if (!Accounts.TryGetValue(tenantId, out var a)) return Task.FromResult(0);
                a.PaymentProcessor = processor;
                return Task.FromResult(1);
            }
        }

        public Task<bool> TrySetPaymentProcessorOnCreate(Guid tenantId, string processor) =>
            SetPaymentProcessor(tenantId, processor).ContinueWith(t => t.Result == 1);

        public Task SetOnboardingForm(Guid tenantId, string formId, string environment)
        {
            lock (_gate)
            {
                Writes.Add($"SetOnboardingForm {tenantId} {formId} {environment}");
                var a = Accounts[tenantId];
                a.FinixOnboardingFormId = formId;
                a.FinixEnvironment = environment;
            }
            return Task.CompletedTask;
        }

        public Task SetMerchant(Guid tenantId, string? identityId, string? merchantId, string? onboardingState, string environment)
        {
            lock (_gate)
            {
                Writes.Add($"SetMerchant {tenantId} {identityId} {merchantId} {onboardingState} {environment}");
                var a = Accounts[tenantId];
                a.FinixIdentityId = identityId;
                a.FinixMerchantId = merchantId;
                a.FinixOnboardingState = onboardingState;
                a.FinixEnvironment = environment;
            }
            return Task.CompletedTask;
        }

        private static FinixTenantAccount Copy(FinixTenantAccount a) => new()
        {
            TenantId = a.TenantId,
            Subdomain = a.Subdomain,
            DisplayName = a.DisplayName,
            PaymentProcessor = a.PaymentProcessor,
            StripeChargeMode = a.StripeChargeMode,
            StripeConnectAccountId = a.StripeConnectAccountId,
            FinixIdentityId = a.FinixIdentityId,
            FinixMerchantId = a.FinixMerchantId,
            FinixOnboardingState = a.FinixOnboardingState,
            FinixOnboardingFormId = a.FinixOnboardingFormId,
            FinixEnvironment = a.FinixEnvironment,
        };
    }

    /// <summary>One call a test double received: the method name and its arguments, unchanged.</summary>
    public sealed record FinixRecordedCall(string Method, object?[] Args);

    /// <summary>
    /// A DispatchProxy that records every call to an interface and answers with a default value (or a
    /// scripted one from Results). Used for the Stripe provider stand-in, the notification service, the
    /// purchase finalizer and the dispute repository, so no real implementation is ever constructed.
    /// </summary>
    public class FinixRecordingProxy : DispatchProxy
    {
        public ConcurrentQueue<FinixRecordedCall> Calls { get; } = new();
        public Dictionary<string, Func<object?[], object?>> Results { get; } = new();

        public static (T Proxy, FinixRecordingProxy Recorder) Create<T>() where T : class
        {
            var proxy = Create<T, FinixRecordingProxy>();
            return (proxy, (FinixRecordingProxy)(object)proxy);
        }

        public IEnumerable<FinixRecordedCall> Named(string method) => Calls.Where(c => c.Method == method);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            var a = args ?? Array.Empty<object?>();
            Calls.Enqueue(new FinixRecordedCall(name, a));
            Results.TryGetValue(name, out var scripted);
            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(void)) return null;
            if (returnType == typeof(Task)) return Task.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returnType.GetGenericArguments()[0];
                var value = scripted != null ? scripted(a) : (inner.IsValueType ? Activator.CreateInstance(inner) : null);
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { value });
            }
            return scripted?.Invoke(a) ?? (returnType.IsValueType ? Activator.CreateInstance(returnType) : null);
        }
    }

    /// <summary>
    /// Scripted IFinixClient. Every method records its call; an unscripted method throws so an
    /// unexpected Finix call fails the test loudly.
    /// </summary>
    public sealed class ScriptedFinixClient : IFinixClient
    {
        public ConcurrentQueue<FinixRecordedCall> Calls { get; } = new();

        public Func<string?, IReadOnlyDictionary<string, string>, FinixIdentity>? OnCreateBuyerIdentity { get; set; }
        public Func<string, string, FinixPaymentInstrument>? OnCreateTokenInstrument { get; set; }
        public Func<FinixTransferRequest, int?, Task<FinixTransfer>>? OnCreateTransfer { get; set; }
        public Func<string, FinixTransfer>? OnGetTransfer { get; set; }
        public Func<string, FinixTransfer?>? OnFindTransferByIdempotencyId { get; set; }
        public Func<FinixAuthorizationRequest, FinixAuthorization>? OnCreateAuthorization { get; set; }
        public Func<string, FinixAuthorization>? OnGetAuthorization { get; set; }
        public Func<string, FinixAuthorization?>? OnFindAuthorizationByIdempotencyId { get; set; }
        public Func<string, long, FinixAuthorization>? OnCaptureAuthorization { get; set; }
        public Func<string, FinixAuthorization>? OnVoidAuthorization { get; set; }
        public Func<string, long, string, IReadOnlyDictionary<string, string>, Task<FinixTransfer>>? OnCreateReversal { get; set; }
        public Func<string, IReadOnlyList<FinixTransfer>>? OnListReversals { get; set; }
        public Func<string, IReadOnlyList<FinixFee>>? OnListFees { get; set; }
        public Func<string, FinixMerchant>? OnGetMerchant { get; set; }
        public Func<string, IReadOnlyList<FinixMerchant>>? OnListMerchantsForIdentity { get; set; }
        public Func<FinixOnboardingFormRequest, FinixOnboardingForm>? OnCreateOnboardingForm { get; set; }
        public Func<string, FinixOnboardingForm>? OnGetOnboardingForm { get; set; }
        public Func<string, FinixOnboardingFormRequest, FinixOnboardingLink>? OnCreateOnboardingLink { get; set; }
        public Func<string, FinixDispute>? OnGetDispute { get; set; }

        public int Count(string method) => Calls.Count(c => c.Method == method);
        public IEnumerable<FinixRecordedCall> Named(string method) => Calls.Where(c => c.Method == method);
        public int ReversalPosts => Count(nameof(CreateReversalAsync));

        private T Run<T>(string method, bool missing, Func<T> body, params object?[] args)
        {
            Calls.Enqueue(new FinixRecordedCall(method, args));
            if (missing) throw new AssertionUnexpectedFinixCall(method);
            return body();
        }

        public Task<FinixIdentity> CreateBuyerIdentityAsync(string? email, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CreateBuyerIdentityAsync), OnCreateBuyerIdentity == null, () => OnCreateBuyerIdentity!(email, tags), email, tags));

        public Task<FinixPaymentInstrument> CreateTokenInstrumentAsync(string token, string identityId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CreateTokenInstrumentAsync), OnCreateTokenInstrument == null, () => OnCreateTokenInstrument!(token, identityId), token, identityId));

        public Task<FinixTransfer> CreateTransferAsync(FinixTransferRequest request, int? timeoutSeconds = null, CancellationToken ct = default) =>
            Run(nameof(CreateTransferAsync), OnCreateTransfer == null, () => OnCreateTransfer!(request, timeoutSeconds), request, timeoutSeconds, ct);

        public Task<FinixTransfer> GetTransferAsync(string transferId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(GetTransferAsync), OnGetTransfer == null, () => OnGetTransfer!(transferId), transferId));

        public Task<FinixTransfer?> FindTransferByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(FindTransferByIdempotencyIdAsync), OnFindTransferByIdempotencyId == null, () => OnFindTransferByIdempotencyId!(idempotencyId), idempotencyId));

        public Task<FinixAuthorization> CreateAuthorizationAsync(FinixAuthorizationRequest request, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CreateAuthorizationAsync), OnCreateAuthorization == null, () => OnCreateAuthorization!(request), request, ct));

        public Task<FinixAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(GetAuthorizationAsync), OnGetAuthorization == null, () => OnGetAuthorization!(authorizationId), authorizationId));

        public Task<FinixAuthorization?> FindAuthorizationByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(FindAuthorizationByIdempotencyIdAsync), OnFindAuthorizationByIdempotencyId == null, () => OnFindAuthorizationByIdempotencyId!(idempotencyId), idempotencyId));

        public Task<FinixAuthorization> CaptureAuthorizationAsync(string authorizationId, long captureAmountCents, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CaptureAuthorizationAsync), OnCaptureAuthorization == null, () => OnCaptureAuthorization!(authorizationId, captureAmountCents), authorizationId, captureAmountCents, ct));

        public Task<FinixAuthorization> VoidAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(VoidAuthorizationAsync), OnVoidAuthorization == null, () => OnVoidAuthorization!(authorizationId), authorizationId, ct));

        public Task<FinixTransfer> CreateReversalAsync(string transferId, long refundAmountCents, string idempotencyId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default) =>
            Run(nameof(CreateReversalAsync), OnCreateReversal == null, () => OnCreateReversal!(transferId, refundAmountCents, idempotencyId, tags), transferId, refundAmountCents, idempotencyId, tags, ct);

        public Task<IReadOnlyList<FinixTransfer>> ListReversalsAsync(string transferId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(ListReversalsAsync), OnListReversals == null, () => OnListReversals!(transferId), transferId));

        public Task<IReadOnlyList<FinixFee>> ListFeesForTransferAsync(string transferId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(ListFeesForTransferAsync), OnListFees == null, () => OnListFees!(transferId), transferId));

        public Task<FinixMerchant> GetMerchantAsync(string merchantId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(GetMerchantAsync), OnGetMerchant == null, () => OnGetMerchant!(merchantId), merchantId));

        public Task<IReadOnlyList<FinixMerchant>> ListMerchantsForIdentityAsync(string identityId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(ListMerchantsForIdentityAsync), OnListMerchantsForIdentity == null, () => OnListMerchantsForIdentity!(identityId), identityId));

        public Task<FinixOnboardingForm> CreateOnboardingFormAsync(FinixOnboardingFormRequest request, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CreateOnboardingFormAsync), OnCreateOnboardingForm == null, () => OnCreateOnboardingForm!(request), request));

        public Task<FinixOnboardingForm> GetOnboardingFormAsync(string formId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(GetOnboardingFormAsync), OnGetOnboardingForm == null, () => OnGetOnboardingForm!(formId), formId));

        public Task<FinixOnboardingLink> CreateOnboardingLinkAsync(string formId, FinixOnboardingFormRequest request, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(CreateOnboardingLinkAsync), OnCreateOnboardingLink == null, () => OnCreateOnboardingLink!(formId, request), formId, request));

        public Task<FinixDevice> CreateDeviceAsync(string merchantId, FinixDeviceRequest request, CancellationToken ct = default) =>
            Task.FromResult(Run<FinixDevice>(nameof(CreateDeviceAsync), true, () => null!, merchantId, request));

        public Task<FinixDevice> GetDeviceAsync(string deviceId, bool includeConnection, CancellationToken ct = default) =>
            Task.FromResult(Run<FinixDevice>(nameof(GetDeviceAsync), true, () => null!, deviceId, includeConnection));

        public Task<FinixDevice> SetDeviceActionAsync(string deviceId, string action, CancellationToken ct = default) =>
            Task.FromResult(Run<FinixDevice>(nameof(SetDeviceActionAsync), true, () => null!, deviceId, action));

        public Task<FinixDispute> GetDisputeAsync(string disputeId, CancellationToken ct = default) =>
            Task.FromResult(Run(nameof(GetDisputeAsync), OnGetDispute == null, () => OnGetDispute!(disputeId), disputeId));

        public Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(Run<bool>(nameof(PingAsync), true, () => false));
    }

    /// <summary>Thrown by ScriptedFinixClient for a call the test did not script.</summary>
    public sealed class AssertionUnexpectedFinixCall : Exception
    {
        public AssertionUnexpectedFinixCall(string method) : base("Unexpected Finix call: " + method) { }
    }
}
