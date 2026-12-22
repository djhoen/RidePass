using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Services.Payments.Finix
{
    /// <summary>
    /// HttpClient implementation of <see cref="IFinixClient"/>. Rules every request shares: the host is
    /// checked against the configured environment before anything is sent; Basic auth plus Finix-Version
    /// and Accept: application/hal+json headers; a per-request timeout; no automatic retry; and only
    /// method, path, status, elapsed time and logref are logged (never headers or bodies).
    /// </summary>
    public sealed class FinixClient : IFinixClient
    {
        public const string HttpClientName = "finix";
        public const int ReversalPageLimit = 100;
        public const int MaxReversalPages = 20;
        public const string TooManyRefundsMessage = "This payment has too many refunds at Finix to verify.";
        public const int FeePageLimit = 100;
        public const int MaxFeePages = 20;
        public const string TooManyFeesMessage = "This payment has too many fees at Finix to list.";
        public const string NotConfiguredMessage = "Finix is not configured on this server.";
        public const string HostNotAllowedMessage = "Finix host is not allowed for the configured environment.";

        /// <summary>Options for reading Finix JSON (snake_case, case-insensitive, unknown members ignored). Public so webhook code reads payloads the same way.</summary>
        public static readonly JsonSerializerOptions ReadJsonOptions = CreateReadOptions();

        private static readonly JsonSerializerOptions WriteJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly Func<HttpClient> _httpClientFactory;
        private readonly FinixOptions _options;
        private readonly ILogger? _log;

        public FinixClient(Func<HttpClient> httpClientFactory, FinixOptions options, ILogger<FinixClient>? log = null)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _log = log;
        }

        // ---- Buyers and cards ------------------------------------------------------------------

        public Task<FinixIdentity> CreateBuyerIdentityAsync(string? email, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default)
        {
            var entity = new Dictionary<string, object?>();
            if (!string.IsNullOrWhiteSpace(email)) entity["email"] = email.Trim();
            var body = new
            {
                entity,
                identity_roles = new[] { "BUYER" },
                type = "PERSONAL",
                tags = CopyTags(tags),
            };
            return SendAsync<FinixIdentity>(HttpMethod.Post, "/identities", body, null, ct);
        }

        public Task<FinixPaymentInstrument> CreateTokenInstrumentAsync(string token, string identityId, CancellationToken ct = default)
        {
            RequireValue(token, nameof(token));
            RequireValue(identityId, nameof(identityId));
            var body = new { token, type = "TOKEN", identity = identityId };
            return SendAsync<FinixPaymentInstrument>(HttpMethod.Post, "/payment_instruments", body, null, ct);
        }

        // ---- Transfers -------------------------------------------------------------------------

        public async Task<FinixTransfer> CreateTransferAsync(FinixTransferRequest request, int? timeoutSeconds = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Amount <= 0) throw new ArgumentException("Transfer amount must be greater than zero.", nameof(request));
            RequireValue(request.Merchant, nameof(request.Merchant));
            var body = new
            {
                amount = request.Amount,
                currency = string.IsNullOrEmpty(request.Currency) ? "USD" : request.Currency.ToUpperInvariant(),
                merchant = request.Merchant,
                source = request.Source,
                device = request.Device,
                operation_key = request.OperationKey,
                idempotency_id = request.IdempotencyId,
                supplemental_fee = request.SupplementalFee is > 0 ? request.SupplementalFee : null,
                fraud_session_id = request.FraudSessionId,
                tags = request.Tags,
            };
            var transfer = await SendAsync<FinixTransfer>(HttpMethod.Post, "/transfers", body, timeoutSeconds, ct);
            return Normalize(transfer);
        }

        public async Task<FinixTransfer> GetTransferAsync(string transferId, CancellationToken ct = default)
        {
            var transfer = await SendAsync<FinixTransfer>(HttpMethod.Get, "/transfers/" + Segment(transferId), null, null, ct);
            return Normalize(transfer);
        }

        public async Task<FinixTransfer?> FindTransferByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default)
        {
            RequireValue(idempotencyId, nameof(idempotencyId));
            var path = "/transfers?idempotency_id=" + Uri.EscapeDataString(idempotencyId) + "&limit=1";
            var body = await SendRawAsync(HttpMethod.Get, path, null, null, ct);
            var (items, _) = ReadEmbeddedPage<FinixTransfer>(body.Body, "transfers", body.Status);
            // Only accept an exact echo: if Finix ever ignored the filter it would return some other
            // transfer, and applying that to an intent would be wrong.
            var found = items.FirstOrDefault(t => string.Equals(t.IdempotencyId, idempotencyId, StringComparison.Ordinal));
            return found == null ? null : Normalize(found);
        }

        // ---- Authorizations (holds) ------------------------------------------------------------

        public Task<FinixAuthorization> CreateAuthorizationAsync(FinixAuthorizationRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Amount <= 0) throw new ArgumentException("Authorization amount must be greater than zero.", nameof(request));
            RequireValue(request.Merchant, nameof(request.Merchant));
            RequireValue(request.Source, nameof(request.Source));
            var body = new
            {
                amount = request.Amount,
                currency = string.IsNullOrEmpty(request.Currency) ? "USD" : request.Currency.ToUpperInvariant(),
                merchant = request.Merchant,
                source = request.Source,
                idempotency_id = request.IdempotencyId,
                fraud_session_id = request.FraudSessionId,
                tags = request.Tags,
            };
            return SendAsync<FinixAuthorization>(HttpMethod.Post, "/authorizations", body, null, ct);
        }

        public Task<FinixAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken ct = default) =>
            SendAsync<FinixAuthorization>(HttpMethod.Get, "/authorizations/" + Segment(authorizationId), null, null, ct);

        public async Task<FinixAuthorization?> FindAuthorizationByIdempotencyIdAsync(string idempotencyId, CancellationToken ct = default)
        {
            RequireValue(idempotencyId, nameof(idempotencyId));
            var path = "/authorizations?idempotency_id=" + Uri.EscapeDataString(idempotencyId) + "&limit=1";
            RawResponse response;
            try
            {
                response = await SendRawAsync(HttpMethod.Get, path, null, null, ct);
            }
            catch (FinixApiException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
            {
                // The filter is not confirmed by the Finix docs; a 4xx means "cannot search this way".
                return null;
            }
            var (items, _) = ReadEmbeddedPage<FinixAuthorization>(response.Body, "authorizations", response.Status);
            return items.FirstOrDefault(a => string.Equals(a.IdempotencyId, idempotencyId, StringComparison.Ordinal));
        }

        public Task<FinixAuthorization> CaptureAuthorizationAsync(string authorizationId, long captureAmountCents, CancellationToken ct = default)
        {
            if (captureAmountCents <= 0) throw new ArgumentOutOfRangeException(nameof(captureAmountCents), "Capture amount must be greater than zero.");
            var body = new { capture_amount = captureAmountCents };
            return SendAsync<FinixAuthorization>(HttpMethod.Put, "/authorizations/" + Segment(authorizationId), body, null, ct);
        }

        public Task<FinixAuthorization> VoidAuthorizationAsync(string authorizationId, CancellationToken ct = default)
        {
            var body = new { void_me = true };
            return SendAsync<FinixAuthorization>(HttpMethod.Put, "/authorizations/" + Segment(authorizationId), body, null, ct);
        }

        // ---- Reversals (refunds) ---------------------------------------------------------------

        public async Task<FinixTransfer> CreateReversalAsync(string transferId, long refundAmountCents, string idempotencyId, IReadOnlyDictionary<string, string> tags, CancellationToken ct = default)
        {
            if (refundAmountCents <= 0) throw new ArgumentOutOfRangeException(nameof(refundAmountCents), "Refund amount must be greater than zero.");
            // idempotency_id and tags are sent but never relied on: see the IFinixClient remarks.
            var body = new
            {
                refund_amount = refundAmountCents,
                idempotency_id = string.IsNullOrEmpty(idempotencyId) ? null : idempotencyId,
                tags = CopyTags(tags),
            };
            var reversal = await SendAsync<FinixTransfer>(HttpMethod.Post, "/transfers/" + Segment(transferId) + "/reversals", body, null, ct);
            return Normalize(reversal);
        }

        public async Task<IReadOnlyList<FinixTransfer>> ListReversalsAsync(string transferId, CancellationToken ct = default)
        {
            var basePath = "/transfers/" + Segment(transferId) + "/reversals?limit=" + ReversalPageLimit.ToString(CultureInfo.InvariantCulture);
            var all = await ReadAllPagesAsync<FinixTransfer>(basePath, "transfers", t => t.Id, MaxReversalPages, TooManyRefundsMessage, ct);
            return all.Select(Normalize).ToList();
        }

        public async Task<IReadOnlyList<FinixFee>> ListFeesForTransferAsync(string transferId, CancellationToken ct = default)
        {
            RequireValue(transferId, nameof(transferId));
            var basePath = "/fees?linked_to=" + Uri.EscapeDataString(transferId) + "&limit=" + FeePageLimit.ToString(CultureInfo.InvariantCulture);
            return await ReadAllPagesAsync<FinixFee>(basePath, "fees", f => f.Id, MaxFeePages, TooManyFeesMessage, ct);
        }

        // ---- Merchants and onboarding ----------------------------------------------------------

        public Task<FinixMerchant> GetMerchantAsync(string merchantId, CancellationToken ct = default) =>
            SendAsync<FinixMerchant>(HttpMethod.Get, "/merchants/" + Segment(merchantId), null, null, ct);

        public async Task<IReadOnlyList<FinixMerchant>> ListMerchantsForIdentityAsync(string identityId, CancellationToken ct = default)
        {
            var response = await SendRawAsync(HttpMethod.Get, "/identities/" + Segment(identityId) + "/merchants", null, null, ct);
            var (items, _) = ReadEmbeddedPage<FinixMerchant>(response.Body, "merchants", response.Status);
            return items;
        }

        public Task<FinixOnboardingForm> CreateOnboardingFormAsync(FinixOnboardingFormRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            RequireValue(request.BusinessName, nameof(request.BusinessName));
            var body = new
            {
                merchant_processors = new[] { new { processor = request.Processor } },
                onboarding_data = new
                {
                    entity = new { business_name = request.BusinessName, doing_business_as = request.BusinessName },
                    max_transaction_amount = request.MaxTransactionAmountCents,
                },
                onboarding_link_details = LinkDetails(request),
            };
            return SendAsync<FinixOnboardingForm>(HttpMethod.Post, "/onboarding_forms", body, null, ct);
        }

        public Task<FinixOnboardingForm> GetOnboardingFormAsync(string formId, CancellationToken ct = default) =>
            SendAsync<FinixOnboardingForm>(HttpMethod.Get, "/onboarding_forms/" + Segment(formId), null, null, ct);

        public Task<FinixOnboardingLink> CreateOnboardingLinkAsync(string formId, FinixOnboardingFormRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return SendAsync<FinixOnboardingLink>(HttpMethod.Post, "/onboarding_forms/" + Segment(formId) + "/links", LinkDetails(request), null, ct);
        }

        // ---- Devices ---------------------------------------------------------------------------

        public Task<FinixDevice> CreateDeviceAsync(string merchantId, FinixDeviceRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            RequireValue(request.Name, nameof(request.Name));
            RequireValue(request.Model, nameof(request.Model));
            RequireValue(request.SerialNumber, nameof(request.SerialNumber));
            var body = new
            {
                name = request.Name,
                model = request.Model,
                serial_number = request.SerialNumber,
                description = request.Description,
            };
            return SendAsync<FinixDevice>(HttpMethod.Post, "/merchants/" + Segment(merchantId) + "/devices", body, null, ct);
        }

        public Task<FinixDevice> GetDeviceAsync(string deviceId, bool includeConnection, CancellationToken ct = default)
        {
            var path = "/devices/" + Segment(deviceId) + (includeConnection ? "?include_connection=true" : "");
            return SendAsync<FinixDevice>(HttpMethod.Get, path, null, null, ct);
        }

        public Task<FinixDevice> SetDeviceActionAsync(string deviceId, string action, CancellationToken ct = default)
        {
            var normalized = action?.Trim().ToUpperInvariant();
            if (normalized is not ("ACTIVATE" or "DEACTIVATE" or "CANCEL"))
            {
                throw new ArgumentException("Device action must be ACTIVATE, DEACTIVATE or CANCEL.", nameof(action));
            }
            var body = new { action = normalized };
            return SendAsync<FinixDevice>(HttpMethod.Put, "/devices/" + Segment(deviceId), body, null, ct);
        }

        // ---- Disputes and health ---------------------------------------------------------------

        public Task<FinixDispute> GetDisputeAsync(string disputeId, CancellationToken ct = default) =>
            SendAsync<FinixDispute>(HttpMethod.Get, "/disputes/" + Segment(disputeId), null, null, ct);

        public async Task<bool> PingAsync(CancellationToken ct = default)
        {
            try
            {
                var response = await SendRawAsync(HttpMethod.Get, "/merchants?limit=1", null, null, ct);
                return response.Status == 200;
            }
            catch (FinixApiException ex) when (!ex.IsAmbiguous)
            {
                // A definitive HTTP answer (401 bad credentials, 403, ...) is a failed ping, already logged.
                return false;
            }
        }

        // ---- Transport -------------------------------------------------------------------------

        private readonly record struct RawResponse(int Status, string Body);

        private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, int? timeoutSeconds, CancellationToken ct)
        {
            var response = await SendRawAsync(method, path, body, timeoutSeconds, ct);
            T? result;
            try
            {
                result = JsonSerializer.Deserialize<T>(response.Body, ReadJsonOptions);
            }
            catch (JsonException ex)
            {
                // The call succeeded at Finix but the answer cannot be read, so its effect is unknown.
                throw new FinixApiException("Finix returned a response RidePass could not read.", response.Status, isAmbiguous: true, innerException: ex);
            }
            if (result == null)
            {
                throw new FinixApiException("Finix returned an empty response.", response.Status, isAmbiguous: true);
            }
            return result;
        }

        private async Task<RawResponse> SendRawAsync(HttpMethod method, string path, object? body, int? timeoutSeconds, CancellationToken ct)
        {
            // Guards first: no request object is created unless both pass.
            if (string.IsNullOrEmpty(_options.Username) || string.IsNullOrEmpty(_options.Password))
            {
                throw new InvalidOperationException(NotConfiguredMessage);
            }
            if (!_options.HostAllowed)
            {
                throw new InvalidOperationException(HostNotAllowedMessage);
            }
            if (!_options.IsApiConfigured)
            {
                throw new InvalidOperationException(NotConfiguredMessage);
            }

            var uri = new Uri(_options.BaseUrl.TrimEnd('/') + path, UriKind.Absolute);
            var expectedHost = _options.Environment == FinixOptions.LiveEnvironment ? FinixOptions.LiveHost : FinixOptions.SandboxHost;
            if (!string.Equals(uri.Host, expectedHost, StringComparison.OrdinalIgnoreCase) || uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException(HostNotAllowedMessage);
            }

            var timeout = timeoutSeconds is > 0 ? timeoutSeconds.Value : _options.TimeoutSeconds;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeout));

            using var request = new HttpRequestMessage(method, uri);
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.Username + ":" + _options.Password));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Headers.TryAddWithoutValidation("Finix-Version", _options.ApiVersion);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/hal+json"));
            if (body != null)
            {
                var json = JsonSerializer.Serialize(body, WriteJsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            var logPath = LogPath(path);
            var stopwatch = Stopwatch.StartNew();
            int status;
            string text;
            try
            {
                var client = _httpClientFactory();
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token);
                status = (int)response.StatusCode;
                text = await response.Content.ReadAsStringAsync(cts.Token);
            }
            catch (HttpRequestException ex)
            {
                _log?.LogWarning("Finix {Method} {Path} got no response after {ElapsedMs} ms ({Error})",
                    method.Method, logPath, stopwatch.ElapsedMilliseconds, ex.GetType().Name);
                throw FinixApiException.NoResponse("Finix could not be reached.", ex);
            }
            catch (OperationCanceledException ex)
            {
                var reason = ct.IsCancellationRequested ? "canceled by the caller" : "timed out";
                _log?.LogWarning("Finix {Method} {Path} {Reason} after {ElapsedMs} ms",
                    method.Method, logPath, reason, stopwatch.ElapsedMilliseconds);
                // A canceled or timed out request may still have reached Finix: the outcome is unknown.
                throw FinixApiException.NoResponse(ct.IsCancellationRequested
                    ? "The Finix request was canceled before an answer arrived."
                    : "Finix did not answer in time.", ex);
            }

            if (status >= 200 && status < 300)
            {
                _log?.LogInformation("Finix {Method} {Path} -> {Status} in {ElapsedMs} ms",
                    method.Method, logPath, status, stopwatch.ElapsedMilliseconds);
                return new RawResponse(status, text);
            }

            var error = FinixApiException.FromResponse(status, text);
            _log?.LogInformation("Finix {Method} {Path} -> {Status} in {ElapsedMs} ms logref {LogRef}",
                method.Method, logPath, status, stopwatch.ElapsedMilliseconds, error.LogRef ?? "none");
            throw error;
        }

        // ---- Helpers ---------------------------------------------------------------------------

        // Reads every page of a cursor-paged list: basePath already carries its query string and limit.
        // Items without an id, or seen on an earlier page, are skipped. Past maxPages it throws rather
        // than return a list that may be incomplete.
        private async Task<List<T>> ReadAllPagesAsync<T>(string basePath, string collection, Func<T, string?> idOf,
            int maxPages, string tooManyMessage, CancellationToken ct)
        {
            var all = new List<T>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;

            for (var page = 1; ; page++)
            {
                if (page > maxPages)
                {
                    throw new InvalidOperationException(tooManyMessage);
                }
                var path = cursor == null ? basePath : basePath + "&after_cursor=" + Uri.EscapeDataString(cursor);
                var response = await SendRawAsync(HttpMethod.Get, path, null, null, ct);
                var (items, nextCursor) = ReadEmbeddedPage<T>(response.Body, collection, response.Status);
                foreach (var item in items)
                {
                    var id = idOf(item);
                    if (string.IsNullOrEmpty(id) || !ids.Add(id)) continue;
                    all.Add(item);
                }
                if (items.Count == 0 || string.IsNullOrEmpty(nextCursor)) break;
                // A repeated cursor would return a page already read: everything has been seen.
                if (!cursors.Add(nextCursor)) break;
                cursor = nextCursor;
            }
            return all;
        }

        private static (List<T> Items, string? NextCursor) ReadEmbeddedPage<T>(string body, string collection, int status)
        {
            var items = new List<T>();
            string? nextCursor = null;
            if (string.IsNullOrWhiteSpace(body)) return (items, null);
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return (items, null);
                if (root.TryGetProperty("_embedded", out var embedded) && embedded.ValueKind == JsonValueKind.Object
                    && embedded.TryGetProperty(collection, out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in array.EnumerateArray())
                    {
                        var item = element.Deserialize<T>(ReadJsonOptions);
                        if (item != null) items.Add(item);
                    }
                }
                if (root.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Object
                    && page.TryGetProperty("next_cursor", out var next) && next.ValueKind == JsonValueKind.String)
                {
                    nextCursor = next.GetString();
                }
            }
            catch (JsonException ex)
            {
                throw new FinixApiException("Finix returned a list RidePass could not read.", status, isAmbiguous: true, innerException: ex);
            }
            return (items, nextCursor);
        }

        private static FinixTransfer Normalize(FinixTransfer transfer)
        {
            if (string.IsNullOrEmpty(transfer.ParentTransfer) && transfer.Links != null
                && transfer.Links.TryGetValue("parent", out var parent))
            {
                transfer.ParentTransfer = FinixIds.LastPathSegment(parent?.Href);
            }
            return transfer;
        }

        private object LinkDetails(FinixOnboardingFormRequest request) => new
        {
            return_url = request.ReturnUrl,
            expired_session_url = request.ExpiredSessionUrl,
            fee_details_url = request.FeeDetailsUrl,
            terms_of_service_url = request.TermsOfServiceUrl,
            expiration_in_minutes = request.ExpirationInMinutes > 0 ? request.ExpirationInMinutes : 60,
        };

        private static Dictionary<string, string> CopyTags(IReadOnlyDictionary<string, string>? tags)
        {
            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            if (tags == null) return copy;
            foreach (var pair in tags) copy[pair.Key] = pair.Value;
            return copy;
        }

        private static string Segment(string id)
        {
            RequireValue(id, "id");
            return Uri.EscapeDataString(id);
        }

        private static void RequireValue(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{name} is required.", name);
        }

        // Path without its query string, which can carry idempotency ids and cursors.
        private static string LogPath(string path)
        {
            var q = path.IndexOf('?');
            return q < 0 ? path : path.Substring(0, q);
        }

        private static JsonSerializerOptions CreateReadOptions()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                PropertyNameCaseInsensitive = true,
            };
            options.Converters.Add(new NullAsFalseBooleanConverter());
            options.Converters.Add(new NullAsZeroInt64Converter());
            options.Converters.Add(new NullAsZeroDecimalConverter());
            return options;
        }

        // Fee amounts are cents with a possible fraction (237.8). Only fee models use decimal;
        // transfer, authorization and refund amounts stay long and still reject a fraction.
        private sealed class NullAsZeroDecimalConverter : JsonConverter<decimal>
        {
            public override bool HandleNull => true;

            public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
            {
                JsonTokenType.Number => reader.GetDecimal(),
                JsonTokenType.Null => 0m,
                JsonTokenType.String => decimal.TryParse(reader.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : throw new JsonException("Expected a numeric amount."),
                _ => throw new JsonException("Expected a numeric amount."),
            };

            public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
        }

        // Finix sends null for some flags and amounts on objects that are not fully populated yet.
        private sealed class NullAsFalseBooleanConverter : JsonConverter<bool>
        {
            public override bool HandleNull => true;

            public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
            {
                JsonTokenType.True => true,
                JsonTokenType.False => false,
                JsonTokenType.Null => false,
                JsonTokenType.String => bool.TryParse(reader.GetString(), out var b) && b,
                _ => throw new JsonException("Expected a boolean."),
            };

            public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteBooleanValue(value);
        }

        private sealed class NullAsZeroInt64Converter : JsonConverter<long>
        {
            public override bool HandleNull => true;

            public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
            {
                JsonTokenType.Number => reader.GetInt64(),
                JsonTokenType.Null => 0,
                JsonTokenType.String => long.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n
                    : throw new JsonException("Expected an integer amount."),
                _ => throw new JsonException("Expected an integer amount."),
            };

            public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
        }
    }
}
