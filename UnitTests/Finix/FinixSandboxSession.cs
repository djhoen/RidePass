using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Services.Payments.Finix;
using Services.Repositories.Data.TenantData;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// Shared state for the live Finix SANDBOX tests: credentials (memory only), the sandbox-only
    /// options, a test-only raw HTTP helper for the calls production never makes (seller onboarding,
    /// raw test cards, raw duplicate POSTs), and the merchant the tests charge against.
    /// Credentials are never written to output, logs, assertion messages or files. Everything this
    /// class prints passes through Scrub first, as a second line of defence.
    /// </summary>
    public sealed class FinixSandboxSession : IDisposable
    {
        public const string EnvFileName = ".finix-sandbox.env";
        public const string ExpectedHost = "finix.sandbox-payments-api.com";

        private readonly string _username;
        private readonly string _password;
        private readonly HttpClient _http;

        public FinixOptions Options { get; private set; }
        public FinixClient Client { get; private set; }
        public string MerchantId { get; private set; } = "";
        public string? ApplicationId { get; private set; }
        public string? SellerIdentityId { get; private set; }

        private FinixSandboxSession(string username, string password)
        {
            _username = username;
            _password = password;
            _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            Options = BuildOptions(null);
            AssertSandboxOnly(Options);
            Client = new FinixClient(() => _http, Options);
        }

        /// <summary>Null when the credentials file is missing (the caller ignores the fixture).</summary>
        public static FinixSandboxSession? TryLoad(out string? merchantFromFile)
        {
            merchantFromFile = null;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), EnvFileName);
            if (!File.Exists(path)) return null;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim().TrimStart('﻿');
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq).Trim();
                var value = line.Substring(eq + 1).Trim().Trim('"').Trim('\'');
                values[key] = value;
            }
            values.TryGetValue("FINIX_USERNAME", out var user);
            values.TryGetValue("FINIX_PASSWORD", out var pass);
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                Assert.Fail("FINIX_USERNAME or FINIX_PASSWORD is missing or empty in the sandbox credentials file.");
            }
            if (values.TryGetValue("FINIX_MERCHANT_ID", out var merchant) && !string.IsNullOrWhiteSpace(merchant))
            {
                merchantFromFile = merchant;
            }
            return new FinixSandboxSession(user!, pass!);
        }

        private FinixOptions BuildOptions(string? applicationId) => new()
        {
            Environment = FinixOptions.SandboxEnvironment,
            AllowLive = false,
            BaseUrl = "https://" + FinixOptions.SandboxHost,
            Username = _username,
            Password = _password,
            ApplicationId = applicationId,
            Processor = "DUMMY_V1",
            TimeoutSeconds = 60,
            OnboardingTermsUrl = "https://example.com/terms",
            OnboardingFeeDetailsUrl = "https://example.com/fees",
        };

        private static void AssertSandboxOnly(FinixOptions options)
        {
            Assert.That(new Uri(options.BaseUrl).Host, Is.EqualTo(ExpectedHost), "Sandbox tests refuse any host but the Finix sandbox.");
            Assert.That(options.Environment, Is.EqualTo(FinixOptions.SandboxEnvironment));
            Assert.That(options.HostAllowed, Is.True, "FinixOptions.HostAllowed must be true for the sandbox host.");
        }

        /// <summary>Rebuilds options and the client once the application id is known (create needs IsConfigured).</summary>
        public void UseApplicationId(string applicationId)
        {
            ApplicationId = applicationId;
            Options = BuildOptions(applicationId);
            AssertSandboxOnly(Options);
            Client = new FinixClient(() => _http, Options);
        }

        // ---- Output ---------------------------------------------------------------------------------

        public string Scrub(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            var result = text.Replace(_password, "[redacted]", StringComparison.Ordinal).Replace(_username, "[redacted]", StringComparison.Ordinal);
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(_username + ":" + _password));
            return result.Replace(basic, "[redacted]", StringComparison.Ordinal);
        }

        public void Print(string line) => TestContext.Out.WriteLine(Scrub(line));

        // ---- Raw HTTP (test only) -------------------------------------------------------------------

        public sealed record RawResult(int Status, string Body)
        {
            public JsonNode? Json => string.IsNullOrWhiteSpace(Body) ? null : JsonNode.Parse(Body);
            public bool Ok => Status >= 200 && Status < 300;
        }

        public async Task<RawResult> RawAsync(HttpMethod method, string path, object? body = null)
        {
            var uri = new Uri(Options.BaseUrl.TrimEnd('/') + path, UriKind.Absolute);
            if (!string.Equals(uri.Host, ExpectedHost, StringComparison.Ordinal) || uri.Scheme != Uri.UriSchemeHttps)
            {
                Assert.Fail("Refusing a raw call to a host other than the Finix sandbox.");
            }
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(_username + ":" + _password)));
            request.Headers.TryAddWithoutValidation("Finix-Version", "2022-02-01");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/hal+json"));
            if (body != null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var response = await _http.SendAsync(request, cts.Token);
            var text = await response.Content.ReadAsStringAsync(cts.Token);
            return new RawResult((int)response.StatusCode, text);
        }

        /// <summary>A body with _links removed and cut to a printable length, scrubbed.</summary>
        public string Shape(string body, int max = 1500)
        {
            try
            {
                var node = JsonNode.Parse(body);
                StripLinks(node);
                var text = node?.ToJsonString() ?? "";
                return Scrub(text.Length > max ? text.Substring(0, max) + "...(cut)" : text);
            }
            catch (JsonException)
            {
                return Scrub(body.Length > max ? body.Substring(0, max) : body);
            }
        }

        private static void StripLinks(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove("_links");
                foreach (var child in obj.Select(p => p.Value).ToList()) StripLinks(child);
            }
            else if (node is JsonArray arr)
            {
                foreach (var child in arr) StripLinks(child);
            }
        }

        public static string? Str(JsonNode? node, string name) =>
            node is JsonObject o && o.TryGetPropertyValue(name, out var v) && v != null ? v.ToString() : null;

        public async Task<RawResult> RequireOkAsync(string label, HttpMethod method, string path, object? body = null)
        {
            var result = await RawAsync(method, path, body);
            Print($"{label}: HTTP {result.Status} id={Str(result.Json, "id")}");
            if (!result.Ok) Assert.Fail($"{label} failed: HTTP {result.Status} {Shape(result.Body)}");
            return result;
        }

        // ---- Merchant -------------------------------------------------------------------------------

        /// <summary>Uses FINIX_MERCHANT_ID when given, else onboards a seller on DUMMY_V1 as the reference run.py does.</summary>
        public async Task EnsureMerchantAsync(string? merchantFromFile)
        {
            if (!string.IsNullOrEmpty(merchantFromFile))
            {
                MerchantId = merchantFromFile;
                Print($"Using merchant from the env file: {MerchantId}");
            }
            else
            {
                var address = new { line1 = "75 Ski Hill Dr", city = "Northfield", region = "NH", postal_code = "03276", country = "USA" };
                var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                var identity = await RequireOkAsync("Seller identity", HttpMethod.Post, "/identities", new
                {
                    type = "BUSINESS",
                    identity_roles = new[] { "SELLER" },
                    entity = new
                    {
                        business_name = "RidePass Sandbox Test Park LLC",
                        doing_business_as = "RidePass Sandbox Test Park",
                        business_type = "LIMITED_LIABILITY_COMPANY",
                        business_tax_id = "123456789",
                        business_phone = "+1 (603) 555-0100",
                        business_address = address,
                        default_statement_descriptor = "RP Sandbox Park",
                        incorporation_date = new { day = 1, month = 5, year = 2006 },
                        mcc = "7999",
                        ownership_type = "PRIVATE",
                        url = "https://example.com",
                        annual_card_volume = 400000000,
                        max_transaction_amount = 500000,
                        ach_max_transaction_amount = 500000,
                        has_accepted_credit_cards_previously = true,
                        first_name = "Pat",
                        last_name = "Tester",
                        title = "Owner",
                        email = "owner@example.com",
                        phone = "6035550100",
                        dob = new { day = 27, month = 6, year = 1978 },
                        tax_id = "123456789",
                        principal_percentage_ownership = 100,
                        personal_address = address,
                    },
                    additional_underwriting_data = new
                    {
                        business_description = "Lift-served mountain bike park: tickets, passes, rentals, food",
                        average_card_transfer_amount = 7000,
                        annual_ach_volume = 0,
                        average_ach_transfer_amount = 0,
                        refund_policy = "NO_REFUNDS",
                        card_volume_distribution = new { card_present_percentage = 50, ecommerce_percentage = 50, mail_order_telephone_order_percentage = 0 },
                        volume_distribution_by_business_type = new
                        {
                            business_to_business_volume_percentage = 0,
                            business_to_consumer_volume_percentage = 100,
                            consumer_to_consumer_volume_percentage = 0,
                            other_volume_percentage = 0,
                            person_to_person_volume_percentage = 0,
                        },
                        merchant_agreement_accepted = true,
                        merchant_agreement_ip_address = "203.0.113.10",
                        merchant_agreement_timestamp = stamp,
                        merchant_agreement_user_agent = "RidePass sandbox test",
                        credit_check_allowed = true,
                        credit_check_ip_address = "203.0.113.10",
                        credit_check_timestamp = stamp,
                        credit_check_user_agent = "RidePass sandbox test",
                    },
                    tags = new Dictionary<string, string> { ["ridepass_test"] = "sandbox" },
                });
                SellerIdentityId = Str(identity.Json, "id");

                await RequireOkAsync("Seller bank account", HttpMethod.Post, "/payment_instruments", new
                {
                    type = "BANK_ACCOUNT",
                    identity = SellerIdentityId,
                    name = "RidePass Sandbox Test Park LLC",
                    account_number = "0000000016",
                    bank_code = "122105278",
                    account_type = "BUSINESS_CHECKING",
                });

                var merchant = await RequireOkAsync("Merchant on DUMMY_V1", HttpMethod.Post, "/identities/" + SellerIdentityId + "/merchants",
                    new { processor = "DUMMY_V1" });
                MerchantId = Str(merchant.Json, "id")!;
            }

            var started = DateTime.UtcNow;
            string? state = null;
            while (DateTime.UtcNow - started < TimeSpan.FromSeconds(90))
            {
                var m = await Client.GetMerchantAsync(MerchantId);
                if (m.OnboardingState != state)
                {
                    state = m.OnboardingState;
                    Print($"Merchant {MerchantId}: onboarding_state={state} processing_enabled={m.ProcessingEnabled} after {(int)(DateTime.UtcNow - started).TotalSeconds}s");
                }
                if (state == "APPROVED")
                {
                    if (string.IsNullOrEmpty(m.Application)) Assert.Fail("Merchant read did not return an application id.");
                    UseApplicationId(m.Application!);
                    return;
                }
                if (state is "REJECTED" or "UPDATE_REQUESTED") Assert.Fail($"Sandbox merchant onboarding ended in {state}.");
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            Assert.Fail($"Sandbox merchant {MerchantId} was still {state} after 90 seconds.");
        }

        // ---- Raw test cards (test only, never in production code) ------------------------------------

        public async Task<string> CreateCardInstrumentAsync(string number, string cvv = "022", int month = 12, int year = 2029)
        {
            var buyer = await RequireOkAsync("Buyer identity", HttpMethod.Post, "/identities", new
            {
                type = "PERSONAL",
                identity_roles = new[] { "BUYER" },
                entity = new { first_name = "Riley", last_name = "Rider", email = "rider@example.com" },
            });
            var card = await RequireOkAsync("Buyer card instrument (raw test card)", HttpMethod.Post, "/payment_instruments", new
            {
                type = "PAYMENT_CARD",
                identity = Str(buyer.Json, "id"),
                name = "Riley Rider",
                number,
                security_code = cvv,
                expiration_month = month,
                expiration_year = year,
                address = new { line1 = "1 Main St", city = "Concord", region = "NH", postal_code = "03301", country = "USA" },
            });
            return Str(card.Json, "id")!;
        }

        // ---- Product wiring -------------------------------------------------------------------------

        /// <summary>A fresh provider and confirm service on the in-memory repositories (no database), for one Finix tenant.</summary>
        public FinixSandboxRig NewRig()
        {
            var tenantId = Guid.NewGuid();
            var counting = new AmbiguousAfterSendFinixClient(Client);
            var intents = new InMemoryFinixIntentRepository(() => DateTime.UtcNow, randomIdPrefix: true);
            var tenants = new InMemoryFinixTenantStore();
            tenants.Add(new Services.Repositories.Data.PaymentData.FinixTenantAccount
            {
                TenantId = tenantId,
                Subdomain = "sandboxtest",
                DisplayName = "Sandbox Test Park",
                PaymentProcessor = "finix",
                FinixIdentityId = SellerIdentityId,
                FinixMerchantId = MerchantId,
                FinixOnboardingState = "APPROVED",
                FinixEnvironment = FinixOptions.SandboxEnvironment,
            });
            var ambient = new FinixFakeAmbientTenant
            {
                Current = new Tenant
                {
                    Id = tenantId,
                    Subdomain = "sandboxtest",
                    DisplayName = "Sandbox Test Park",
                    Status = "active",
                    PaymentProcessor = "finix",
                    FinixIdentityId = SellerIdentityId,
                    FinixMerchantId = MerchantId,
                    FinixOnboardingState = "APPROVED",
                    FinixEnvironment = FinixOptions.SandboxEnvironment,
                },
            };
            var confirmLog = new FinixListLogger<FinixConfirmService>();
            var providerLog = new FinixListLogger<FinixPaymentProvider>();
            var confirm = new FinixConfirmService(counting, intents, Options, confirmLog);
            var provider = new FinixPaymentProvider(counting, intents, tenants, confirm, ambient, Options, providerLog);
            return new FinixSandboxRig(tenantId, counting, intents, ambient, confirm, provider, providerLog, confirmLog);
        }

        public void Dispose() => _http.Dispose();
    }
}
