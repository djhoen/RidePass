using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Services.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// FinixClient request building and response mapping, over a fake HttpMessageHandler. No network.
    /// </summary>
    [TestFixture]
    public class FinixClientTests
    {
        private FakeFinixHandler _handler = null!;
        private FinixListLogger<FinixClient> _log = null!;

        [SetUp]
        public void SetUp()
        {
            _handler = new FakeFinixHandler();
            _log = new FinixListLogger<FinixClient>();
        }

        private FinixClient Client(FinixOptions? options = null) =>
            new(() => new HttpClient(_handler, disposeHandler: false), options ?? FinixTestData.Options(), _log);

        private static JsonElement Json(string? body)
        {
            Assert.That(body, Is.Not.Null, "request had no body");
            return JsonDocument.Parse(body!).RootElement;
        }

        private static string Transfer(string id = "TRx0000000001", string state = "SUCCEEDED", long amount = 1000) =>
            $"{{\"id\":\"{id}\",\"type\":\"DEBIT\",\"state\":\"{state}\",\"amount\":{amount},\"merchant\":\"{FinixTestData.MerchantId}\"}}";

        private static FinixTransferRequest SaleRequest() => new()
        {
            Amount = 12_345,
            Currency = "usd",
            Merchant = FinixTestData.MerchantId,
            Source = "PIcard00000001",
            IdempotencyId = "fpi_abc-a1",
            SupplementalFee = 250,
            FraudSessionId = "fs_1",
            Tags = new Dictionary<string, string> { ["ridepass_intent"] = "fpi_abc", ["tenant_id"] = FinixTestData.TenantA.ToString() },
        };

        // ---- headers and host ------------------------------------------------------------------------

        [Test]
        public async Task EveryRequest_CarriesBasicAuth_VersionAndHalAccept_ToTheSandboxHost()
        {
            _handler.Respond(200, Transfer());
            await Client().GetTransferAsync("TRx0000000001");

            var r = _handler.Requests.Single();
            Assert.That(r.Uri.Host, Is.EqualTo("finix.sandbox-payments-api.com"));
            Assert.That(r.Uri.Scheme, Is.EqualTo("https"));
            Assert.That(r.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(r.Path, Is.EqualTo("/transfers/TRx0000000001"));
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(FinixTestData.FakeUser + ":" + FinixTestData.FakePassword));
            Assert.That(r.Headers["Authorization"], Is.EqualTo(expectedAuth));
            Assert.That(r.Headers["Finix-Version"], Is.EqualTo("2022-02-01"));
            Assert.That(r.Headers["Accept"], Is.EqualTo("application/hal+json"));
        }

        [Test]
        public void SandboxEnvironment_WithLiveHost_SendsNothing_AndThrows()
        {
            var options = FinixTestData.Options(baseUrl: "https://" + FinixOptions.LiveHost);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => Client(options).GetTransferAsync("TR1"));
            Assert.That(ex!.Message, Is.EqualTo(FinixClient.HostNotAllowedMessage));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [TestCase("https://evil.example.com")]
        [TestCase("http://finix.sandbox-payments-api.com")]
        [TestCase("https://finix.sandbox-payments-api.com:8443")]
        [TestCase("https://finix.sandbox-payments-api.com.evil.example.com")]
        public void DisallowedBaseUrl_SendsNothing(string baseUrl)
        {
            var options = FinixTestData.Options(baseUrl: baseUrl);
            Assert.ThrowsAsync<InvalidOperationException>(() => Client(options).CreateTransferAsync(SaleRequest()));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public void LiveEnvironment_WithoutAllowLive_SendsNothing()
        {
            var options = FinixTestData.Options(environment: "live", allowLive: false);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => Client(options).CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.Message, Is.EqualTo(FinixClient.HostNotAllowedMessage));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [TestCase(null, FinixTestData.FakePassword)]
        [TestCase(FinixTestData.FakeUser, null)]
        [TestCase("", "")]
        public void MissingCredentials_SendNothing(string? user, string? password)
        {
            var options = FinixTestData.Options(user: user, password: password);
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => Client(options).CreateReversalAsync("TR1", 100, "rfd_x_1", new Dictionary<string, string>()));
            Assert.That(ex!.Message, Is.EqualTo(FinixClient.NotConfiguredMessage));
            Assert.That(_handler.Requests, Is.Empty);
        }

        // ---- request bodies --------------------------------------------------------------------------

        [Test]
        public async Task CreateTransfer_SendsSnakeCaseBody_AmountsInCents_UppercaseCurrency()
        {
            _handler.Respond(201, Transfer(amount: 12_345));
            await Client().CreateTransferAsync(SaleRequest());

            var r = _handler.Requests.Single();
            Assert.That(r.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(r.Path, Is.EqualTo("/transfers"));
            Assert.That(r.ContentType, Is.EqualTo("application/json"));
            var body = Json(r.Body);
            Assert.That(body.GetProperty("amount").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(body.GetProperty("amount").GetInt64(), Is.EqualTo(12_345));
            Assert.That(body.GetProperty("currency").GetString(), Is.EqualTo("USD"));
            Assert.That(body.GetProperty("merchant").GetString(), Is.EqualTo(FinixTestData.MerchantId));
            Assert.That(body.GetProperty("source").GetString(), Is.EqualTo("PIcard00000001"));
            Assert.That(body.GetProperty("idempotency_id").GetString(), Is.EqualTo("fpi_abc-a1"));
            Assert.That(body.GetProperty("supplemental_fee").GetInt64(), Is.EqualTo(250));
            Assert.That(body.GetProperty("fraud_session_id").GetString(), Is.EqualTo("fs_1"));
            Assert.That(body.GetProperty("tags").GetProperty("ridepass_intent").GetString(), Is.EqualTo("fpi_abc"));
            Assert.That(body.GetProperty("tags").GetProperty("tenant_id").GetString(), Is.EqualTo(FinixTestData.TenantA.ToString()));
            Assert.That(body.TryGetProperty("device", out _), Is.False, "null device must be omitted");
            Assert.That(body.TryGetProperty("operation_key", out _), Is.False, "null operation_key must be omitted");
            Assert.That(body.TryGetProperty("fee", out _), Is.False, "fee is only a floor and is never sent");
        }

        [TestCase(0L)]
        [TestCase(-5L)]
        [TestCase(null)]
        public async Task CreateTransfer_OmitsSupplementalFee_WhenZeroNegativeOrNull(long? fee)
        {
            _handler.Respond(201, Transfer());
            var request = SaleRequest();
            request.SupplementalFee = fee;
            request.FraudSessionId = null;
            request.Tags = null;
            await Client().CreateTransferAsync(request);

            var body = Json(_handler.Requests.Single().Body);
            Assert.That(body.TryGetProperty("supplemental_fee", out _), Is.False);
            Assert.That(body.TryGetProperty("fraud_session_id", out _), Is.False);
            Assert.That(body.TryGetProperty("tags", out _), Is.False);
        }

        [Test]
        public async Task CreateTransfer_CardPresent_SendsDeviceAndOperationKey_NoSource()
        {
            _handler.Respond(201, Transfer());
            await Client().CreateTransferAsync(new FinixTransferRequest
            {
                Amount = 4_200,
                Merchant = FinixTestData.MerchantId,
                Device = "DVpax000000001",
                OperationKey = "CARD_PRESENT_DEBIT",
                IdempotencyId = "fpi_dev-a1",
            }, timeoutSeconds: 120);

            var body = Json(_handler.Requests.Single().Body);
            Assert.That(body.GetProperty("device").GetString(), Is.EqualTo("DVpax000000001"));
            Assert.That(body.GetProperty("operation_key").GetString(), Is.EqualTo("CARD_PRESENT_DEBIT"));
            Assert.That(body.TryGetProperty("source", out _), Is.False);
            Assert.That(body.GetProperty("amount").GetInt64(), Is.EqualTo(4_200));
        }

        [Test]
        public void CreateTransfer_NonPositiveAmount_SendsNothing()
        {
            var request = SaleRequest();
            request.Amount = 0;
            Assert.ThrowsAsync<ArgumentException>(() => Client().CreateTransferAsync(request));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task CreateBuyerIdentity_SendsBuyerRole_AndEmail_OrEmptyEntity()
        {
            _handler.Respond(201, "{\"id\":\"IDbuyer1\"}").Respond(201, "{\"id\":\"IDbuyer2\"}");
            var tags = new Dictionary<string, string> { ["ridepass_intent"] = "fpi_1" };
            var identity = await Client().CreateBuyerIdentityAsync("  rider@example.com ", tags);
            await Client().CreateBuyerIdentityAsync(null, tags);

            Assert.That(identity.Id, Is.EqualTo("IDbuyer1"));
            var first = Json(_handler.Requests[0].Body);
            Assert.That(_handler.Requests[0].Path, Is.EqualTo("/identities"));
            Assert.That(first.GetProperty("entity").GetProperty("email").GetString(), Is.EqualTo("rider@example.com"));
            Assert.That(first.GetProperty("identity_roles")[0].GetString(), Is.EqualTo("BUYER"));
            Assert.That(first.GetProperty("type").GetString(), Is.EqualTo("PERSONAL"));
            Assert.That(first.GetProperty("tags").GetProperty("ridepass_intent").GetString(), Is.EqualTo("fpi_1"));
            var second = Json(_handler.Requests[1].Body);
            Assert.That(second.GetProperty("entity").EnumerateObject().Count(), Is.EqualTo(0));
        }

        [Test]
        public async Task CreateTokenInstrument_SendsTokenTypeAndIdentity()
        {
            _handler.Respond(201, "{\"id\":\"PIcard1\",\"brand\":\"VISA\",\"last_four\":\"4242\"}");
            var pi = await Client().CreateTokenInstrumentAsync("TKtoken1", "IDbuyer1");

            var body = Json(_handler.Requests.Single().Body);
            Assert.That(_handler.Requests.Single().Path, Is.EqualTo("/payment_instruments"));
            Assert.That(body.GetProperty("token").GetString(), Is.EqualTo("TKtoken1"));
            Assert.That(body.GetProperty("type").GetString(), Is.EqualTo("TOKEN"));
            Assert.That(body.GetProperty("identity").GetString(), Is.EqualTo("IDbuyer1"));
            Assert.That(pi.Brand, Is.EqualTo("VISA"));
            Assert.That(pi.LastFour, Is.EqualTo("4242"));
        }

        [Test]
        public async Task Authorization_Create_Capture_Void_RequestShapes()
        {
            _handler
                .Respond(201, "{\"id\":\"AUhold1\",\"state\":\"SUCCEEDED\",\"amount\":5000}")
                .Respond(200, "{\"id\":\"AUhold1\",\"state\":\"SUCCEEDED\",\"amount\":5000,\"transfer\":\"TRcap1\"}")
                .Respond(200, "{\"id\":\"AUhold1\",\"state\":\"SUCCEEDED\",\"amount\":5000,\"is_void\":true}");
            var client = Client();
            await client.CreateAuthorizationAsync(new FinixAuthorizationRequest
            {
                Amount = 5_000,
                Merchant = FinixTestData.MerchantId,
                Source = "PIcard1",
                IdempotencyId = "fpi_h-a1",
            });
            var captured = await client.CaptureAuthorizationAsync("AUhold1", 3_000);
            var voided = await client.VoidAuthorizationAsync("AUhold1");

            var create = Json(_handler.Requests[0].Body);
            Assert.That(_handler.Requests[0].Path, Is.EqualTo("/authorizations"));
            Assert.That(create.GetProperty("amount").GetInt64(), Is.EqualTo(5_000));
            Assert.That(create.GetProperty("currency").GetString(), Is.EqualTo("USD"));
            Assert.That(create.GetProperty("idempotency_id").GetString(), Is.EqualTo("fpi_h-a1"));
            Assert.That(create.TryGetProperty("supplemental_fee", out _), Is.False, "a hold carries no fee");

            Assert.That(_handler.Requests[1].Method, Is.EqualTo(HttpMethod.Put));
            Assert.That(_handler.Requests[1].Path, Is.EqualTo("/authorizations/AUhold1"));
            Assert.That(Json(_handler.Requests[1].Body).GetProperty("capture_amount").GetInt64(), Is.EqualTo(3_000));
            Assert.That(captured.Transfer, Is.EqualTo("TRcap1"));

            Assert.That(_handler.Requests[2].Method, Is.EqualTo(HttpMethod.Put));
            Assert.That(Json(_handler.Requests[2].Body).GetProperty("void_me").GetBoolean(), Is.True);
            Assert.That(voided.IsVoid, Is.True);
        }

        [Test]
        public void Capture_ZeroAmount_SendsNothing()
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Client().CaptureAuthorizationAsync("AU1", 0));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task CreateReversal_SendsRefundAmount_IdempotencyId_AndRefundKeyTag()
        {
            _handler.Respond(201, "{\"id\":\"TRrev1\",\"type\":\"REVERSAL\",\"state\":\"PENDING\",\"amount\":2500," +
                                  "\"_links\":{\"parent\":{\"href\":\"https://finix.sandbox-payments-api.com/transfers/TRsale1\"}}}");
            var tags = new Dictionary<string, string> { ["ridepass_intent"] = "fpi_1", ["tenant_id"] = "t", ["refund_key"] = "refund-pass-9-2500" };
            var reversal = await Client().CreateReversalAsync("TRsale1", 2_500, "rfd_abc_1", tags);

            var r = _handler.Requests.Single();
            Assert.That(r.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(r.Path, Is.EqualTo("/transfers/TRsale1/reversals"));
            var body = Json(r.Body);
            Assert.That(body.GetProperty("refund_amount").GetInt64(), Is.EqualTo(2_500));
            Assert.That(body.GetProperty("idempotency_id").GetString(), Is.EqualTo("rfd_abc_1"));
            Assert.That(body.GetProperty("tags").GetProperty("refund_key").GetString(), Is.EqualTo("refund-pass-9-2500"));
            Assert.That(body.TryGetProperty("amount", out _), Is.False);
            Assert.That(reversal.ParentTransfer, Is.EqualTo("TRsale1"), "parent is read from _links.parent when absent");
        }

        [TestCase(0L)]
        [TestCase(-1L)]
        public void CreateReversal_NonPositive_SendsNothing(long amount)
        {
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Client().CreateReversalAsync("TR1", amount, "rfd_x_1", new Dictionary<string, string>()));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task ListFees_QueriesLinkedTo_AndReadsAmountsInCents()
        {
            _handler.Respond(200, "{\"_embedded\":{\"fees\":[{\"id\":\"FEa\",\"amount\":59,\"fee_type\":\"CARD_FIXED\"},{\"id\":\"FEb\",\"amount\":250,\"fee_type\":\"APPLICATION_FEE\"}]}}");
            var fees = await Client().ListFeesForTransferAsync("TRsale1");

            Assert.That(_handler.Requests.Single().PathAndQuery, Is.EqualTo("/fees?linked_to=TRsale1&limit=100"));
            Assert.That(fees.Select(f => f.Amount), Is.EqualTo(new[] { 59m, 250m }));
        }

        // The body shape the sandbox returns for a real sale: a supplemental fee, a fixed card fee and a
        // basis-point card fee to a tenth of a cent, split over two pages.
        [Test]
        public async Task ListFees_FinixFractionalAmounts_AndNextCursor_AreRead()
        {
            _handler
                .Respond(200, "{\"_embedded\":{\"fees\":[" +
                    "{\"id\":\"FEsupp\",\"amount\":246,\"fee_type\":\"APPLICATION_FEE\",\"linked_to\":\"TRsale1\"}," +
                    "{\"id\":\"FEfixed\",\"amount\":30,\"fee_type\":\"CARD_FIXED\",\"linked_to\":\"TRsale1\"}]}," +
                    "\"page\":{\"limit\":100,\"next_cursor\":\"FEfixed\"}}")
                .Respond(200, "{\"_embedded\":{\"fees\":[" +
                    "{\"id\":\"FEbps\",\"amount\":237.8,\"fee_type\":\"CARD_BASIS_POINTS\",\"linked_to\":\"TRsale1\"}," +
                    "{\"id\":\"FEfixed\",\"amount\":30,\"fee_type\":\"CARD_FIXED\",\"linked_to\":\"TRsale1\"}]}," +
                    "\"page\":{\"limit\":100}}");
            var fees = await Client().ListFeesForTransferAsync("TRsale1");

            Assert.That(fees.Select(f => f.Id), Is.EqualTo(new[] { "FEsupp", "FEfixed", "FEbps" }), "a fee repeated on a later page is listed once");
            Assert.That(fees.Select(f => f.Amount), Is.EqualTo(new[] { 246m, 30m, 237.8m }));
            Assert.That(fees.Single(f => f.Id == "FEbps").FeeType, Is.EqualTo("CARD_BASIS_POINTS"));
            Assert.That(_handler.Requests, Has.Count.EqualTo(2));
            Assert.That(_handler.Requests[1].PathAndQuery, Is.EqualTo("/fees?linked_to=TRsale1&limit=100&after_cursor=FEfixed"));
        }

        [Test]
        public void ListFees_FinixMoreThan20Pages_Throws_NeverAPartialList()
        {
            for (var i = 1; i <= 25; i++)
            {
                _handler.Respond(200, $"{{\"_embedded\":{{\"fees\":[{{\"id\":\"FE{i}\",\"amount\":1.5}}]}},\"page\":{{\"next_cursor\":\"c{i}\"}}}}");
            }
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => Client().ListFeesForTransferAsync("TRsale1"));
            Assert.That(ex!.Message, Is.EqualTo(FinixClient.TooManyFeesMessage));
            Assert.That(_handler.Requests, Has.Count.EqualTo(FinixClient.MaxFeePages));
        }

        [Test]
        public void TransferAmount_WithAFraction_IsStillRejected_FinixCentsStayIntegers()
        {
            _handler.Respond(200, "{\"id\":\"TR1\",\"state\":\"SUCCEEDED\",\"amount\":100.5}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().GetTransferAsync("TR1"));
            Assert.That(ex!.IsAmbiguous, Is.True);
        }

        [TestCase("237.8", 238L)]
        [TestCase("237.5", 238L)]
        [TestCase("237.4", 237L)]
        [TestCase("246", 246L)]
        [TestCase("0.5", 1L)]
        public void FinixFee_RoundedCents_RoundsHalfAwayFromZero(string raw, long expected)
        {
            var amount = decimal.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);
            Assert.That(FinixFee.RoundedCents(amount), Is.EqualTo(expected));
        }

        [Test]
        public async Task FindTransferByIdempotencyId_RequiresExactEcho()
        {
            _handler
                .Respond(200, "{\"_embedded\":{\"transfers\":[{\"id\":\"TRother\",\"idempotency_id\":\"someone-else\",\"amount\":1}]}}")
                .Respond(200, "{\"_embedded\":{\"transfers\":[{\"id\":\"TRmine\",\"idempotency_id\":\"fpi_1-a2\",\"amount\":1}]}}");
            var client = Client();
            var stranger = await client.FindTransferByIdempotencyIdAsync("fpi_1-a2");
            var mine = await client.FindTransferByIdempotencyIdAsync("fpi_1-a2");

            Assert.That(stranger, Is.Null, "a transfer with another idempotency id must never be applied");
            Assert.That(mine!.Id, Is.EqualTo("TRmine"));
            Assert.That(_handler.Requests[0].PathAndQuery, Is.EqualTo("/transfers?idempotency_id=fpi_1-a2&limit=1"));
        }

        [Test]
        public async Task FindAuthorizationByIdempotencyId_4xxMeansCannotSearch_ReturnsNull()
        {
            _handler.Respond(400, "{\"_embedded\":{\"errors\":[{\"code\":\"INVALID_FIELD\",\"message\":\"unknown filter\"}]}}");
            var found = await Client().FindAuthorizationByIdempotencyIdAsync("fpi_h-a1");
            Assert.That(found, Is.Null);
        }

        [Test]
        public async Task OnboardingForm_And_Device_RequestShapes()
        {
            _handler
                .Respond(201, "{\"id\":\"obf_1\",\"onboarding_link\":{\"link_url\":\"https://x/onb\"}}")
                .Respond(201, "{\"id\":\"DV1\",\"enabled\":false}")
                .Respond(200, "{\"id\":\"DV1\",\"enabled\":true}");
            var client = Client();
            await client.CreateOnboardingFormAsync(new FinixOnboardingFormRequest
            {
                BusinessName = "Track A",
                MaxTransactionAmountCents = 1_000_000,
                ReturnUrl = "https://tracka.ridepass.io/r",
                ExpiredSessionUrl = "https://tracka.ridepass.io/e",
                TermsOfServiceUrl = "https://t",
                FeeDetailsUrl = "https://f",
            });
            await client.CreateDeviceAsync(FinixTestData.MerchantId, new FinixDeviceRequest { Name = "Front", Model = "PAX_A920PRO", SerialNumber = "123" });
            await client.SetDeviceActionAsync("DV1", "activate");

            var form = Json(_handler.Requests[0].Body);
            Assert.That(_handler.Requests[0].Path, Is.EqualTo("/onboarding_forms"));
            Assert.That(form.GetProperty("merchant_processors")[0].GetProperty("processor").GetString(), Is.EqualTo("DUMMY_V1"));
            Assert.That(form.GetProperty("onboarding_data").GetProperty("max_transaction_amount").GetInt64(), Is.EqualTo(1_000_000));
            Assert.That(form.GetProperty("onboarding_link_details").GetProperty("return_url").GetString(), Is.EqualTo("https://tracka.ridepass.io/r"));
            Assert.That(_handler.Requests[1].Path, Is.EqualTo("/merchants/" + FinixTestData.MerchantId + "/devices"));
            Assert.That(Json(_handler.Requests[1].Body).GetProperty("serial_number").GetString(), Is.EqualTo("123"));
            Assert.That(Json(_handler.Requests[2].Body).GetProperty("action").GetString(), Is.EqualTo("ACTIVATE"));
        }

        [Test]
        public void SetDeviceAction_UnknownAction_SendsNothing()
        {
            Assert.ThrowsAsync<ArgumentException>(() => Client().SetDeviceActionAsync("DV1", "REBOOT"));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task Ids_AreEscapedIntoThePath()
        {
            _handler.Respond(200, Transfer());
            await Client().GetTransferAsync("TR/../merchants");
            Assert.That(_handler.Requests.Single().Uri.AbsoluteUri, Does.Contain("/transfers/TR%2F..%2Fmerchants"));
        }

        // ---- responses -------------------------------------------------------------------------------

        [Test]
        public async Task Response_NullAmountsAndFlags_ReadAsZeroAndFalse()
        {
            _handler.Respond(200, "{\"id\":\"AU1\",\"state\":\"PENDING\",\"amount\":null,\"is_void\":null}");
            var a = await Client().GetAuthorizationAsync("AU1");
            Assert.That(a.Amount, Is.EqualTo(0));
            Assert.That(a.IsVoid, Is.False);
        }

        [Test]
        public void Response_2xxWithUnreadableBody_IsAmbiguous()
        {
            _handler.Respond(201, "<html>not json</html>");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsAmbiguous, Is.True, "Finix may have charged the card");
            Assert.That(ex.StatusCode, Is.EqualTo(201));
        }

        [Test]
        public void ErrorBody_ParsesCodeLogrefAndMessage_AndIsDefinitive()
        {
            _handler.Respond(422, "{\"total\":1,\"_embedded\":{\"errors\":[{\"code\":\"INVALID_FIELD\",\"logref\":\"lr_123\",\"message\":\"refund_amount exceeds the remaining amount\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateReversalAsync("TR1", 99_999, "rfd_x_1", new Dictionary<string, string>()));
            Assert.That(ex!.StatusCode, Is.EqualTo(422));
            Assert.That(ex.Code, Is.EqualTo("INVALID_FIELD"));
            Assert.That(ex.LogRef, Is.EqualTo("lr_123"));
            Assert.That(ex.Message, Is.EqualTo("refund_amount exceeds the remaining amount"));
            Assert.That(ex.IsAmbiguous, Is.False, "an over-refund 422 is a definitive refusal");
            Assert.That(ex.IsDuplicate, Is.False);
        }

        [Test]
        public void ErrorBody_NotJson_GetsGenericMessage()
        {
            _handler.Respond(502, "<html>Bad gateway</html>");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().GetTransferAsync("TR1"));
            Assert.That(ex!.Message, Is.EqualTo("Finix returned HTTP 502"));
            Assert.That(ex.IsAmbiguous, Is.True);
        }

        [TestCase(500)]
        [TestCase(502)]
        [TestCase(503)]
        [TestCase(504)]
        public void ServerErrors_AreAmbiguous(int status)
        {
            _handler.Respond(status, "{}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsAmbiguous, Is.True);
            Assert.That(ex.StatusCode, Is.EqualTo(status));
        }

        [TestCase(400)]
        [TestCase(401)]
        [TestCase(403)]
        [TestCase(404)]
        [TestCase(409)]
        [TestCase(422)]
        public void ClientErrors_AreNotAmbiguous(int status)
        {
            _handler.Respond(status, "{\"_embedded\":{\"errors\":[{\"code\":\"X\",\"message\":\"m\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsAmbiguous, Is.False);
            Assert.That(ex.StatusCode, Is.EqualTo(status));
        }

        [Test]
        public void NetworkFailure_IsAmbiguous_StatusZero()
        {
            _handler.Throw(new HttpRequestException("connection reset"));
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsAmbiguous, Is.True);
            Assert.That(ex.StatusCode, Is.EqualTo(0));
        }

        [Test]
        public void Timeout_IsAmbiguous()
        {
            _handler.Hang();
            var options = FinixTestData.Options(timeoutSeconds: 1);
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client(options).CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsAmbiguous, Is.True);
            Assert.That(ex.StatusCode, Is.EqualTo(0));
            Assert.That(ex.Message, Is.EqualTo("Finix did not answer in time."));
        }

        [Test]
        public void CallerCancellation_IsAmbiguous_NotOperationCanceled()
        {
            _handler.Hang();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest(), null, cts.Token));
            Assert.That(ex!.IsAmbiguous, Is.True);
        }

        [Test]
        public void Decline402_CarriesFailureCode()
        {
            _handler.Respond(402, "{\"failure_code\":\"INSUFFICIENT_FUNDS\",\"_embedded\":{\"errors\":[{\"code\":\"DECLINED\",\"message\":\"Declined\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.StatusCode, Is.EqualTo(402));
            Assert.That(ex.FailureCode, Is.EqualTo("INSUFFICIENT_FUNDS"));
            Assert.That(ex.IsAmbiguous, Is.False);
        }

        [Test]
        public void Decline402_WithoutFailureCode_UsesErrorCode()
        {
            _handler.Respond(402, "{\"_embedded\":{\"errors\":[{\"code\":\"CARD_DECLINED\",\"message\":\"Declined\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.FailureCode, Is.EqualTo("CARD_DECLINED"));
        }

        // ---- idempotency duplicates ------------------------------------------------------------------

        [TestCase("{\"message\":\"Transfer already exists with idempotency_id fpi_1-a1\",\"transfer\":\"TRorig0000000001\"}", "TRorig0000000001")]
        [TestCase("{\"message\":\"Authorization already exists with idempotency_id fpi_1-a1\",\"authorization\":\"AUorig0000000001\"}", "AUorig0000000001")]
        [TestCase("{\"message\":\"already exists with idempotency id\",\"_links\":{\"transfer\":{\"href\":\"https://finix.sandbox-payments-api.com/transfers/TRlink000000001\"}}}", "TRlink000000001")]
        [TestCase("{\"message\":\"A transfer already exists with idempotency id fpi_1-a1: TRmsg0000000001\"}", "TRmsg0000000001")]
        public void Duplicate422_IsDetected_FromEachSource(string error, string expectedId)
        {
            _handler.Respond(422, "{\"_embedded\":{\"errors\":[" + error + "]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsDuplicate, Is.True);
            Assert.That(ex.DuplicateOfId, Is.EqualTo(expectedId));
            Assert.That(ex.IsAmbiguous, Is.False);
        }

        [Test]
        public void Duplicate422_WithNoRecoverableId_IsAmbiguous_NotDefinitive()
        {
            _handler.Respond(422, "{\"_embedded\":{\"errors\":[{\"message\":\"already exists with idempotency id\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsDuplicate, Is.False);
            Assert.That(ex.IsAmbiguous, Is.True, "the charge may exist, so it must not read as 'not charged'");
        }

        [Test]
        public void IdempotencyMessage_OnNon422_IsNotADuplicate()
        {
            _handler.Respond(400, "{\"_embedded\":{\"errors\":[{\"message\":\"already exists with idempotency\",\"transfer\":\"TRorig0000000001\"}]}}");
            var ex = Assert.ThrowsAsync<FinixApiException>(() => Client().CreateTransferAsync(SaleRequest()));
            Assert.That(ex!.IsDuplicate, Is.False);
        }

        // ---- reversal listing ------------------------------------------------------------------------

        private static string ReversalPage(string[] ids, string? nextCursor) =>
            "{\"_embedded\":{\"transfers\":[" + string.Join(",", ids.Select(i => $"{{\"id\":\"{i}\",\"type\":\"REVERSAL\",\"state\":\"SUCCEEDED\",\"amount\":100}}")) + "]}" +
            (nextCursor == null ? "" : $",\"page\":{{\"next_cursor\":\"{nextCursor}\"}}") + "}";

        [Test]
        public async Task ListReversals_SendsLimit100_AndFollowsCursor()
        {
            _handler
                .Respond(200, ReversalPage(new[] { "TRr1", "TRr2" }, "cur1"))
                .Respond(200, ReversalPage(new[] { "TRr3" }, null));
            var list = await Client().ListReversalsAsync("TRsale1");

            Assert.That(list.Select(r => r.Id), Is.EqualTo(new[] { "TRr1", "TRr2", "TRr3" }));
            Assert.That(_handler.Requests[0].PathAndQuery, Is.EqualTo("/transfers/TRsale1/reversals?limit=100"));
            Assert.That(_handler.Requests[1].PathAndQuery, Is.EqualTo("/transfers/TRsale1/reversals?limit=100&after_cursor=cur1"));
            Assert.That(list.All(r => r.ParentTransfer == null || r.ParentTransfer == "TRsale1"));
        }

        [Test]
        public async Task ListReversals_NoEmbedded_ReturnsEmpty()
        {
            _handler.Respond(200, "{\"page\":{\"limit\":100}}");
            var list = await Client().ListReversalsAsync("TRsale1");
            Assert.That(list, Is.Empty);
            Assert.That(_handler.Requests, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ListReversals_RepeatedCursor_Stops()
        {
            _handler
                .Respond(200, ReversalPage(new[] { "TRr1" }, "same"))
                .Respond(200, ReversalPage(new[] { "TRr2" }, "same"));
            var list = await Client().ListReversalsAsync("TRsale1");
            Assert.That(list.Select(r => r.Id), Is.EqualTo(new[] { "TRr1", "TRr2" }));
            Assert.That(_handler.Requests, Has.Count.EqualTo(2));
        }

        [Test]
        public void ListReversals_MoreThan20Pages_Throws_NeverAPartialList()
        {
            for (var i = 1; i <= 25; i++) _handler.Respond(200, ReversalPage(new[] { "TRr" + i }, "cur" + i));
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() => Client().ListReversalsAsync("TRsale1"));
            Assert.That(ex!.Message, Is.EqualTo(FinixClient.TooManyRefundsMessage));
            Assert.That(_handler.Requests, Has.Count.EqualTo(FinixClient.MaxReversalPages));
        }

        [Test]
        public void ListReversals_FailedPage_Throws()
        {
            _handler.Respond(200, ReversalPage(new[] { "TRr1" }, "cur1")).Respond(503, "{}");
            Assert.ThrowsAsync<FinixApiException>(() => Client().ListReversalsAsync("TRsale1"));
        }

        [Test]
        public async Task Ping_DefinitiveHttpError_IsFalse()
        {
            _handler.Respond(401, "{}");
            Assert.That(await Client().PingAsync(), Is.False);
            Assert.That(_handler.Requests.Single().PathAndQuery, Is.EqualTo("/merchants?limit=1"));
        }

        // ---- secrets ---------------------------------------------------------------------------------

        [Test]
        public async Task ExceptionsAndLogs_NeverContainCredentials_OrQueryStrings()
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(FinixTestData.FakeUser + ":" + FinixTestData.FakePassword));
            var client = Client();
            var failures = new List<Exception>();

            _handler.Respond(401, "{\"_embedded\":{\"errors\":[{\"code\":\"UNAUTHORIZED\",\"message\":\"Unauthorized\"}]}}");
            failures.Add(Assert.ThrowsAsync<FinixApiException>(() => client.CreateTransferAsync(SaleRequest()))!);
            _handler.Respond(500, "oops");
            failures.Add(Assert.ThrowsAsync<FinixApiException>(() => client.CreateReversalAsync("TR1", 100, "rfd_secretish_1", new Dictionary<string, string>()))!);
            _handler.Throw(new HttpRequestException("socket"));
            failures.Add(Assert.ThrowsAsync<FinixApiException>(() => client.GetTransferAsync("TR1"))!);
            _handler.Respond(201, "not json");
            failures.Add(Assert.ThrowsAsync<FinixApiException>(() => client.GetTransferAsync("TR1"))!);
            _handler.Respond(200, "{\"_embedded\":{\"transfers\":[]}}");
            await client.FindTransferByIdempotencyIdAsync("fpi_queryvalue-a1");
            failures.Add(Assert.ThrowsAsync<InvalidOperationException>(() =>
                Client(FinixTestData.Options(baseUrl: "https://evil.example.com")).GetTransferAsync("TR1"))!);

            var text = string.Join("\n", failures.Select(f => f.ToString())) + "\n" + _log.AllText();
            Assert.That(text, Does.Not.Contain(FinixTestData.FakePassword));
            Assert.That(text, Does.Not.Contain(FinixTestData.FakeUser));
            Assert.That(text, Does.Not.Contain(basic));
            Assert.That(_log.AllText(), Does.Not.Contain("fpi_queryvalue"), "query strings can carry idempotency ids and are not logged");
            Assert.That(_log.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("/transfers")), Is.True);
        }
    }
}
