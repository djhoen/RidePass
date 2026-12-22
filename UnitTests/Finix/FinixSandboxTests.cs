using System.Text.Json.Nodes;
using NUnit.Framework;
using Services.Payments;
using Services.Payments.Finix;
using webapi.Payments.Finix;

namespace UnitTests.Finix
{
    /// <summary>
    /// LIVE tests against the Finix SANDBOX (finix.sandbox-payments-api.com only). They run the real
    /// FinixPaymentProvider and FinixConfirmService over the real FinixClient and the in-memory
    /// repositories; no database is opened. Ignored when the credentials file is missing.
    /// Run only with: dotnet test UnitTests/UnitTests.csproj --filter "TestCategory=FinixSandbox".
    /// Output carries Finix ids, states and HTTP status codes only, never credentials.
    /// </summary>
    [TestFixture]
    [Category("FinixSandbox")]
    [NonParallelizable]
    public class FinixSandboxTests
    {
        private const string GoodCard = "5200828282828210";
        private const string DeclineCard = "4000000000009979";

        private FinixSandboxSession _s = null!;
        private string _card = "";

        [OneTimeSetUp]
        public async Task OneTimeSetUp()
        {
            var session = FinixSandboxSession.TryLoad(out var merchantFromFile);
            if (session == null) Assert.Ignore("Finix sandbox credentials file not found.");
            _s = session!;
            await _s.EnsureMerchantAsync(merchantFromFile);
            _card = await _s.CreateCardInstrumentAsync(GoodCard);
            _s.Print($"Setup done: merchant {_s.MerchantId}, card instrument {_card}");
        }

        [OneTimeTearDown]
        public void OneTimeTearDown() => _s?.Dispose();

        private static async Task<T> Eventually<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 30)
        {
            var started = DateTime.UtcNow;
            var value = await read();
            while (!done(value) && DateTime.UtcNow - started < TimeSpan.FromSeconds(seconds))
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                value = await read();
            }
            return value;
        }

        // ---- 1. Sale with platform fee ------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Sale_WithSupplementalFee_Succeeds()
        {
            var rig = _s.NewRig();
            var (intent, result, secret) = await rig.SaleAsync(_card, 8200, 246);
            _s.Print($"Sale {intent.Id}: confirm status={result.Status} error={result.Error} transfer={intent.FinixTransferId} fee={intent.SupplementalFeeCents}");
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded), result.Error);
            Assert.That(intent.FinixTransferId, Does.StartWith("TR"));

            var transfer = await _s.Client.GetTransferAsync(intent.FinixTransferId!);
            _s.Print($"Transfer {transfer.Id}: state={transfer.State} amount={transfer.Amount} supplemental_fee={transfer.SupplementalFee} fee={transfer.Fee} idempotency_id={transfer.IdempotencyId}");
            Assert.That(transfer.Amount, Is.EqualTo(8200));
            Assert.That(transfer.SupplementalFee, Is.EqualTo(246));
            Assert.That(transfer.Merchant, Is.EqualTo(_s.MerchantId));

            // Status read back through the provider.
            var status = await rig.Provider.GetPaymentIntentStatusAsync(intent.Id);
            var snapshot = await rig.Provider.GetPaymentIntentSnapshotAsync(intent.Id);
            _s.Print($"Provider status read: {status}; snapshot status={snapshot?.Status} amount={snapshot?.AmountCents}");
            Assert.That(status, Is.EqualTo("succeeded"));
            Assert.That(snapshot?.AmountCents, Is.EqualTo(8200));

            // Idempotent retry: confirming the same intent again must not create a second transfer.
            var again = await rig.Confirm.ConfirmWithInstrumentAsync(rig.TenantId, secret, _card, null);
            _s.Print($"Second confirm: status={again.Status}; transfer POSTs counted={rig.Client.TransferPosts}");
            Assert.That(again.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded));
            Assert.That(rig.Client.TransferPosts, Is.EqualTo(1), "A repeated confirm sent a second transfer.");

            // Fees: GET /fees?linked_to through the provider. Fees can lag the transfer by a few seconds.
            // The raw body is printed first so a parse failure in the product shows the real shape.
            var rawFees = await Eventually(() => _s.RawAsync(HttpMethod.Get, "/fees?linked_to=" + intent.FinixTransferId),
                r => (r.Json?["_embedded"]?["fees"] as JsonArray)?.Count > 0, 45);
            _s.Print($"RAW_FEES_HTTP={rawFees.Status} body={_s.Shape(rawFees.Body, 2500)}");
            var fees = await Eventually(() => rig.Provider.GetFeesAsync(rig.TenantId, intent.Id),
                list => list.Any(f => f.Amount == 246), 15);
            foreach (var f in fees)
            {
                _s.Print($"Fee {f.Id}: type={f.FeeType} subtype={f.FeeSubtype} amount={f.Amount} linked_type={f.LinkedType} linked_id={f.LinkedId}");
            }
            Assert.That(fees.Any(f => f.Amount == 246), Is.True, "GET /fees?linked_to did not show the 246 cent supplemental fee.");
        }

        // ---- 2. Decline ---------------------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Decline_IsReportedAsFailed()
        {
            var declineCard = await _s.CreateCardInstrumentAsync(DeclineCard);

            // Raw first, to pin the shape Finix uses for a decline (201 FAILED or 402).
            var raw = await _s.RawAsync(HttpMethod.Post, "/transfers", new
            {
                merchant = _s.MerchantId, source = declineCard, amount = 102, currency = "USD",
                tags = new Dictionary<string, string> { ["test"] = "raw decline" },
            });
            _s.Print($"DECLINE_RAW_HTTP={raw.Status} state={FinixSandboxSession.Str(raw.Json, "state")} failure_code={FinixSandboxSession.Str(raw.Json, "failure_code")}");
            _s.Print("DECLINE_RAW_BODY=" + _s.Shape(raw.Body, 800));

            var rig = _s.NewRig();
            var (intent, result, _) = await rig.SaleAsync(declineCard, 102);
            _s.Print($"Provider decline: status={result.Status} canRetry={result.CanRetry} failure_code={result.FailureCode} error={result.Error} row={intent.Status}");
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusFailed));
            Assert.That(result.CanRetry, Is.True);
            Assert.That(intent.Status, Is.EqualTo("requires_payment_method"));
        }

        // ---- 3. Duplicate idempotency id -----------------------------------------------------------

        [Test]
        public async Task FinixSandbox_DuplicateIdempotencyId_ReturnsOriginal()
        {
            var idem = "rp-sbx-dup-" + Guid.NewGuid().ToString("N");
            var request = new FinixTransferRequest { Amount = 1500, Currency = "USD", Merchant = _s.MerchantId, Source = _card, IdempotencyId = idem };
            var first = await _s.Client.CreateTransferAsync(request);
            _s.Print($"First transfer {first.Id}: state={first.State} idempotency_id={first.IdempotencyId}");

            // Raw duplicate to record the shape.
            var raw = await _s.RawAsync(HttpMethod.Post, "/transfers", new { amount = 1500, currency = "USD", merchant = _s.MerchantId, source = _card, idempotency_id = idem });
            _s.Print($"DUPLICATE_RAW_HTTP={raw.Status}");
            _s.Print("DUPLICATE_RAW_BODY=" + _s.Shape(raw.Body, 1200));

            // Through the product client.
            try
            {
                var second = await _s.Client.CreateTransferAsync(request);
                _s.Print($"Product client: second POST answered 2xx with {second.Id}");
                Assert.That(second.Id, Is.EqualTo(first.Id), "A duplicate idempotency id created a second transfer.");
            }
            catch (FinixApiException ex)
            {
                _s.Print($"Product client: HTTP {ex.StatusCode} duplicate={ex.IsDuplicate} duplicateOf={ex.DuplicateOfId} ambiguous={ex.IsAmbiguous} message={_s.Scrub(ex.Message)}");
                Assert.That(ex.IsDuplicate, Is.True, "Finix's duplicate answer was not recognised as a duplicate.");
                Assert.That(ex.DuplicateOfId, Is.EqualTo(first.Id));
            }
        }

        // ---- 4. Find by idempotency id ------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_FindTransferByIdempotencyId_Works()
        {
            var idem = "rp-sbx-find-" + Guid.NewGuid().ToString("N");
            var created = await _s.Client.CreateTransferAsync(new FinixTransferRequest { Amount = 1200, Currency = "USD", Merchant = _s.MerchantId, Source = _card, IdempotencyId = idem });
            var found = await Eventually(() => _s.Client.FindTransferByIdempotencyIdAsync(idem), f => f != null, 20);
            _s.Print($"TRANSFER_IDEMPOTENCY_FILTER_FOUND={(found != null)} created={created.Id} found={found?.Id}");
            Assert.That(found?.Id, Is.EqualTo(created.Id));

            var none = await _s.Client.FindTransferByIdempotencyIdAsync("rp-sbx-none-" + Guid.NewGuid().ToString("N"));
            Assert.That(none, Is.Null, "An unknown idempotency id returned a transfer.");
        }

        [Test]
        public async Task FinixSandbox_FindAuthorizationByIdempotencyId_IsRecorded()
        {
            var idem = "rp-sbx-findau-" + Guid.NewGuid().ToString("N");
            var created = await _s.Client.CreateAuthorizationAsync(new FinixAuthorizationRequest { Amount = 1100, Currency = "USD", Merchant = _s.MerchantId, Source = _card, IdempotencyId = idem });
            var raw = await _s.RawAsync(HttpMethod.Get, "/authorizations?idempotency_id=" + Uri.EscapeDataString(idem) + "&limit=1");
            var rawCount = (raw.Json?["_embedded"]?["authorizations"] as JsonArray)?.Count ?? 0;
            _s.Print($"Raw GET /authorizations?idempotency_id: HTTP {raw.Status}, {rawCount} item(s), first id={(raw.Json?["_embedded"]?["authorizations"] as JsonArray)?.FirstOrDefault()?["id"]}");
            var found = await Eventually(() => _s.Client.FindAuthorizationByIdempotencyIdAsync(idem), f => f != null, 20);
            _s.Print($"AUTHORIZATION_IDEMPOTENCY_FILTER_SUPPORTED={(found != null && found.Id == created.Id)} created={created.Id} found={found?.Id}");
            await _s.Client.VoidAuthorizationAsync(created.Id);
            if (found == null)
            {
                Assert.Warn("GET /authorizations?idempotency_id did not find the authorization. A PENDING hold is then canceled after the resolve window (safe direction).");
                return;
            }
            Assert.That(found.Id, Is.EqualTo(created.Id));
        }

        // ---- 5. Refunds through the provider -------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Refund_Partial_Then_Remainder_Then_OverRefundRefused()
        {
            var rig = _s.NewRig();
            var (intent, result, _) = await rig.SaleAsync(_card, 8200, 246);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded), result.Error);

            var partial = await rig.Provider.RefundAsync(intent.Id, 2000, "k-partial");
            _s.Print($"Partial refund: {partial.RefundId} {partial.Status}");
            Assert.That(partial.RefundId, Does.StartWith("TR"));

            var postsAfterPartial = rig.Client.ReversalPosts;
            var repeat = await rig.Provider.RefundAsync(intent.Id, 2000, "k-partial");
            _s.Print($"Repeated key: {repeat.RefundId} {repeat.Status}; reversal POSTs {rig.Client.ReversalPosts}");
            Assert.That(repeat.RefundId, Is.EqualTo(partial.RefundId));
            Assert.That(rig.Client.ReversalPosts, Is.EqualTo(postsAfterPartial), "A repeated refund key sent a new reversal.");

            var rest = await rig.Provider.RefundAsync(intent.Id, null, "k-rest");
            _s.Print($"Remainder refund: {rest.RefundId} {rest.Status}");
            Assert.That(rest.RefundId, Does.StartWith("TR"));
            Assert.That(rest.RefundId, Is.Not.EqualTo(partial.RefundId));

            var postsBeforeOver = rig.Client.ReversalPosts;
            var over = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Provider.RefundAsync(intent.Id, 100, "k-over"));
            _s.Print($"Over-refund through provider refused: {over!.Message}; reversal POSTs {rig.Client.ReversalPosts}");
            Assert.That(rig.Client.ReversalPosts, Is.EqualTo(postsBeforeOver), "An over-refund reached Finix.");

            // Finix itself must refuse an over-refund too.
            var raw = await _s.RawAsync(HttpMethod.Post, "/transfers/" + intent.FinixTransferId + "/reversals", new { refund_amount = 100 });
            _s.Print($"OVER_REFUND_AT_FINIX_HTTP={raw.Status} body={_s.Shape(raw.Body, 600)}");
            Assert.That(raw.Ok, Is.False, "Finix accepted a refund beyond the sale amount.");

            var reversals = await _s.Client.ListReversalsAsync(intent.FinixTransferId!);
            var live = reversals.Where(FinixRefundMatcher.IsLive).ToList();
            _s.Print($"Reversals at Finix: {string.Join(", ", reversals.Select(r => $"{r.Id} {r.State} {r.Amount}"))}");
            Assert.That(live.Sum(r => r.Amount), Is.EqualTo(8200));
            Assert.That(live.Count, Is.EqualTo(2));
        }

        // ---- 6. Reversal labels and idempotency (records Finix behaviour) -------------------------

        [Test]
        public async Task FinixSandbox_Reversal_Labels_And_Idempotency_AreRecorded()
        {
            var rig = _s.NewRig();
            var (intent, result, _) = await rig.SaleAsync(_card, 5000);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded), result.Error);
            var transferId = intent.FinixTransferId!;

            var idem = "rfd_sbx" + Guid.NewGuid().ToString("N") + "_1";
            var refundKey = "rk-" + Guid.NewGuid().ToString("N");
            var tags = new Dictionary<string, string> { [FinixRefundMatcher.RefundKeyTag] = refundKey };

            FinixTransfer first;
            try
            {
                first = await _s.Client.CreateReversalAsync(transferId, 1000, idem, tags);
            }
            catch (FinixApiException ex) when (!ex.IsAmbiguous)
            {
                Assert.Fail($"Finix rejected idempotency_id or tags on a reversal (HTTP {ex.StatusCode}: {_s.Scrub(ex.Message)}). Stop sending them; the list-and-adopt guard does not need them.");
                return;
            }
            var echoesIdem = first.IdempotencyId == idem;
            var echoesTags = first.Tags != null && first.Tags.TryGetValue(FinixRefundMatcher.RefundKeyTag, out var t) && t == refundKey;
            _s.Print($"First reversal {first.Id}: state={first.State} amount={first.Amount}");
            _s.Print($"REVERSAL_ECHOES_IDEMPOTENCY_ID={echoesIdem.ToString().ToLowerInvariant()} (got {first.IdempotencyId ?? "null"})");
            _s.Print($"REVERSAL_ECHOES_TAGS={echoesTags.ToString().ToLowerInvariant()}");

            var list = await _s.Client.ListReversalsAsync(transferId);
            var listed = list.FirstOrDefault(r => r.Id == first.Id);
            var listIdem = listed?.IdempotencyId == idem;
            var listTags = listed?.Tags != null && listed.Tags.TryGetValue(FinixRefundMatcher.RefundKeyTag, out var lt) && lt == refundKey;
            _s.Print($"LIST_ECHOES_IDEMPOTENCY_ID={listIdem.ToString().ToLowerInvariant()}");
            _s.Print($"LIST_ECHOES_TAGS={listTags.ToString().ToLowerInvariant()}");
            Assert.That(listed, Is.Not.Null, "The reversal just created is not in GET /transfers/{id}/reversals.");

            // Same body again.
            var raw = await _s.RawAsync(HttpMethod.Post, "/transfers/" + transferId + "/reversals",
                new { refund_amount = 1000, idempotency_id = idem, tags });
            _s.Print($"Second identical reversal POST: HTTP {raw.Status} body={_s.Shape(raw.Body, 900)}");
            if (raw.Ok)
            {
                var secondId = FinixSandboxSession.Str(raw.Json, "id");
                if (secondId == first.Id)
                {
                    _s.Print("REVERSAL_IDEMPOTENCY_HONOURED=true (2xx echo of the original)");
                    return;
                }
                _s.Print($"REVERSAL_IDEMPOTENCY_HONOURED=false (second reversal {secondId})");
                Assert.Warn("Finix does not honour idempotency_id on reversals: a second $10.00 reversal was created. The list-and-adopt guard (test 6b) is what prevents a double refund.");
                return;
            }
            var parsed = FinixApiException.FromResponse(raw.Status, raw.Body);
            _s.Print($"Parsed: duplicate={parsed.IsDuplicate} duplicateOf={parsed.DuplicateOfId} ambiguous={parsed.IsAmbiguous} code={parsed.Code}");
            Assert.That(raw.Status, Is.EqualTo(422), "The second identical reversal POST was refused with an unexpected status.");
            _s.Print("REVERSAL_IDEMPOTENCY_HONOURED=true");
            Assert.That(parsed.IsDuplicate, Is.True, "Finix answered 422 but FinixApiException did not recognise it as a duplicate.");
            Assert.That(parsed.DuplicateOfId, Is.EqualTo(first.Id));
        }

        // ---- 6b. Ambiguous first attempt, retry adopts and sends nothing ---------------------------

        [Test]
        public async Task FinixSandbox_Refund_AmbiguousFirstAttempt_RetryAdoptsAndSendsNothing()
        {
            var rig = _s.NewRig();
            var (intent, result, _) = await rig.SaleAsync(_card, 5000);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded), result.Error);

            rig.Client.ArmAmbiguousReversal = true;
            var firstError = Assert.ThrowsAsync<InvalidOperationException>(() => rig.Provider.RefundAsync(intent.Id, 2000, "k-ambiguous"));
            _s.Print($"First refund attempt: {firstError!.Message}; really created at Finix: {rig.Client.HiddenReversalId}");
            Assert.That(firstError.Message, Is.EqualTo(FinixPaymentProvider.RefundUnknownMessage));
            Assert.That(rig.Client.HiddenReversalId, Is.Not.Null);
            var rows = rig.Intents.AllRefunds();
            Assert.That(rows.Count, Is.EqualTo(1));
            Assert.That(rows[0].IsOpen, Is.True, "The refund row should be open after an ambiguous answer.");

            var second = await rig.Provider.RefundAsync(intent.Id, 2000, "k-ambiguous");
            var rule = rig.ProviderLog.Entries.Select(e => e.Message).FirstOrDefault(m => m.Contains("by rule", StringComparison.Ordinal));
            _s.Print($"Retry returned {second.RefundId} {second.Status}; reversal POSTs over both calls={rig.Client.ReversalPosts}");
            _s.Print("ADOPTED_BY: " + (rule ?? "(no adoption log line)"));
            Assert.That(second.RefundId, Is.EqualTo(rig.Client.HiddenReversalId));
            Assert.That(rig.Client.ReversalPosts, Is.EqualTo(1), "The retry sent a second reversal POST.");

            var reversals = await _s.Client.ListReversalsAsync(intent.FinixTransferId!);
            var live = reversals.Where(FinixRefundMatcher.IsLive).ToList();
            _s.Print($"Reversals at Finix: {string.Join(", ", reversals.Select(r => $"{r.Id} {r.State} {r.Amount}"))}");
            Assert.That(live.Count, Is.EqualTo(1));
            Assert.That(live[0].Amount, Is.EqualTo(2000));
        }

        // ---- 6c. Reversal listing: empty and paged -------------------------------------------------

        [Test]
        public async Task FinixSandbox_ListReversals_EmptyAndPaged()
        {
            var rig = _s.NewRig();
            var (intent, result, _) = await rig.SaleAsync(_card, 3000);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusSucceeded), result.Error);
            var transferId = intent.FinixTransferId!;

            var rawEmpty = await _s.RawAsync(HttpMethod.Get, "/transfers/" + transferId + "/reversals?limit=100");
            var embeddedAbsent = rawEmpty.Json?["_embedded"] == null;
            _s.Print($"EMPTY_LIST_HTTP={rawEmpty.Status} EMPTY_LIST_EMBEDDED_ABSENT={embeddedAbsent.ToString().ToLowerInvariant()} page={rawEmpty.Json?["page"]?.ToJsonString()}");
            var empty = await _s.Client.ListReversalsAsync(transferId);
            Assert.That(empty, Is.Empty);

            var made = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var r = await _s.Client.CreateReversalAsync(transferId, 100, "rfd_sbxlist" + Guid.NewGuid().ToString("N") + "_1", new Dictionary<string, string>());
                made.Add(r.Id);
            }
            var all = await _s.Client.ListReversalsAsync(transferId);
            _s.Print($"limit=100 list: {all.Count} reversal(s)");
            Assert.That(all.Select(r => r.Id), Is.EquivalentTo(made));

            // Test-only limit=1 walk to pin the cursor contract.
            var seen = new List<string>();
            string? cursor = null;
            for (var page = 0; page < 10; page++)
            {
                var path = "/transfers/" + transferId + "/reversals?limit=1" + (cursor == null ? "" : "&after_cursor=" + Uri.EscapeDataString(cursor));
                var res = await _s.RawAsync(HttpMethod.Get, path);
                var items = res.Json?["_embedded"]?["transfers"] as JsonArray;
                var pageObj = res.Json?["page"];
                _s.Print($"limit=1 page {page + 1}: HTTP {res.Status} items={items?.Count ?? 0} page={pageObj?.ToJsonString()}");
                if (items == null || items.Count == 0) break;
                foreach (var it in items) seen.Add(it?["id"]?.ToString() ?? "");
                var next = pageObj?["next_cursor"]?.ToString();
                if (string.IsNullOrEmpty(next) || next == cursor) break;
                cursor = next;
            }
            _s.Print($"PAGED_WALK_REACHED={seen.Distinct().Count()} of 3");
            Assert.That(seen.Distinct(), Is.EquivalentTo(made), "A limit=1 walk with next_cursor/after_cursor did not reach every reversal.");
        }

        // ---- 7. Hold then partial capture ---------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Hold_Capture_Partial()
        {
            var rig = _s.NewRig();
            var (hold, result) = await rig.HoldAsync(_card, 5000);
            _s.Print($"Hold {hold.Id}: status={result.Status} error={result.Error} authorization={hold.FinixAuthorizationId}");
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusRequiresCapture), result.Error);

            var captured = await rig.Provider.CapturePaymentIntentAsync(hold.Id, 3000);
            var row = rig.Intents.Raw(hold.Id);
            _s.Print($"Capture 3000: provider={captured} row status={row.Status} captured={row.CapturedCents} transfer={row.FinixTransferId}");
            Assert.That(captured, Is.EqualTo("succeeded"));
            Assert.That(row.CapturedCents, Is.EqualTo(3000));
            Assert.That(row.FinixTransferId, Does.StartWith("TR"), "A captured hold must record its transfer id (refunds need it).");

            var raw = await _s.RawAsync(HttpMethod.Get, "/authorizations/" + hold.FinixAuthorizationId);
            var j = raw.Json;
            _s.Print($"AUTH_AFTER_PARTIAL_CAPTURE: state={FinixSandboxSession.Str(j, "state")} amount={FinixSandboxSession.Str(j, "amount")} amount_requested={FinixSandboxSession.Str(j, "amount_requested")} captured_amount={FinixSandboxSession.Str(j, "captured_amount")} is_void={FinixSandboxSession.Str(j, "is_void")} void_state={FinixSandboxSession.Str(j, "void_state")} transfer={FinixSandboxSession.Str(j, "transfer")}");

            var transfer = await _s.Client.GetTransferAsync(row.FinixTransferId!);
            _s.Print($"CAPTURE_TRANSFER: {transfer.Id} state={transfer.State} amount={transfer.Amount} (remainder released = transfer is 3000, not 5000)");
            Assert.That(transfer.Amount, Is.EqualTo(3000));

            var status = await rig.Provider.GetPaymentIntentStatusAsync(hold.Id);
            Assert.That(status, Is.EqualTo("succeeded"));

            // A captured hold refunds like a sale, right after the capture (a rental deposit refunded the same minute).
            RefundResult refund;
            try
            {
                refund = await rig.Provider.RefundAsync(hold.Id, 1000, "k-hold-refund");
            }
            catch (InvalidOperationException ex)
            {
                foreach (var e in rig.ProviderLog.Entries.Where(e => e.Message.Contains("refus", StringComparison.OrdinalIgnoreCase)))
                {
                    _s.Print("Provider log: " + e.Message);
                }
                var probe = await _s.RawAsync(HttpMethod.Post, "/transfers/" + row.FinixTransferId + "/reversals", new { refund_amount = 1000 });
                var now = await _s.Client.GetTransferAsync(row.FinixTransferId!);
                _s.Print($"CAPTURE_REFUND_RAW_HTTP={probe.Status} capture transfer state now={now.State} body={_s.Shape(probe.Body, 900)}");

                // Record how long the capture stays PENDING, then retry the SAME key (the failed row is re-armed as attempt 2).
                var waitStart = DateTime.UtcNow;
                var settled = await Eventually(() => _s.Client.GetTransferAsync(row.FinixTransferId!), t => t.State != "PENDING", 120);
                _s.Print($"CAPTURE_TRANSFER_STATE_AFTER_WAIT={settled.State} after {(int)(DateTime.UtcNow - waitStart).TotalSeconds}s");
                string retryOutcome;
                try
                {
                    var retry = await rig.Provider.RefundAsync(hold.Id, 1000, "k-hold-refund");
                    retryOutcome = $"{retry.RefundId} {retry.Status}";
                }
                catch (InvalidOperationException retryEx)
                {
                    retryOutcome = "refused: " + retryEx.Message;
                }
                var rows = rig.Intents.AllRefunds();
                _s.Print($"Retry with the same key after the wait: {retryOutcome}; refund rows: {string.Join(", ", rows.Select(r => $"attempt {r.AttemptCount} {r.Status} {r.FinixReversalId}"))}");
                Assert.Fail($"Refund of a just-captured hold failed through the provider with: {ex.Message}");
                return;
            }
            _s.Print($"Refund on captured hold: {refund.RefundId} {refund.Status}");
            Assert.That(refund.RefundId, Does.StartWith("TR"));
        }

        // ---- 8. Hold void, capture twice ----------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Hold_Void()
        {
            var rig = _s.NewRig();
            var (hold, result) = await rig.HoldAsync(_card, 4500);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusRequiresCapture), result.Error);

            var canceled = await rig.Provider.CancelPaymentIntentAsync(hold.Id);
            var auth = await _s.Client.GetAuthorizationAsync(hold.FinixAuthorizationId!);
            _s.Print($"Void: provider={canceled} is_void={auth.IsVoid} void_state={auth.VoidState} state={auth.State}");
            Assert.That(canceled, Is.EqualTo("canceled"));
            Assert.That(auth.IsVoid, Is.True);
            Assert.That(await rig.Provider.GetPaymentIntentStatusAsync(hold.Id), Is.EqualTo("canceled"));

            // Capture after void is refused locally with no Finix call.
            var capturesBefore = rig.Client.Captures;
            var after = await rig.Provider.CapturePaymentIntentAsync(hold.Id, 1000);
            Assert.That(after, Is.EqualTo("canceled"));
            Assert.That(rig.Client.Captures, Is.EqualTo(capturesBefore));
        }

        [Test]
        public async Task FinixSandbox_Capture_Twice_IsIdempotent()
        {
            var rig = _s.NewRig();
            var (hold, result) = await rig.HoldAsync(_card, 4000);
            Assert.That(result.Status, Is.EqualTo(FinixConfirmResult.StatusRequiresCapture), result.Error);

            var one = await rig.Provider.CapturePaymentIntentAsync(hold.Id, 4000);
            var two = await rig.Provider.CapturePaymentIntentAsync(hold.Id, 4000);
            _s.Print($"Capture twice through provider: {one}, {two}; capture calls to Finix={rig.Client.Captures}");
            Assert.That(one, Is.EqualTo("succeeded"));
            Assert.That(two, Is.EqualTo("succeeded"));
            Assert.That(rig.Client.Captures, Is.EqualTo(1));

            // Record what Finix does with a second capture of the same authorization.
            var raw = await _s.RawAsync(HttpMethod.Put, "/authorizations/" + hold.FinixAuthorizationId, new { capture_amount = 4000 });
            _s.Print($"SECOND_CAPTURE_AT_FINIX_HTTP={raw.Status} transfer={FinixSandboxSession.Str(raw.Json, "transfer")} body={(raw.Ok ? "" : _s.Shape(raw.Body, 600))}");
        }

        // ---- 9. Onboarding form -------------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_OnboardingForm_Create()
        {
            try
            {
                var form = await _s.Client.CreateOnboardingFormAsync(new FinixOnboardingFormRequest
                {
                    Processor = "DUMMY_V1",
                    BusinessName = "RidePass Sandbox Form Test",
                    MaxTransactionAmountCents = 1_000_000,
                    ReturnUrl = "https://example.com/return",
                    ExpiredSessionUrl = "https://example.com/expired",
                    FeeDetailsUrl = "https://example.com/fees",
                    TermsOfServiceUrl = "https://example.com/terms",
                    ExpirationInMinutes = 60,
                });
                _s.Print($"Onboarding form {form.Id}: status={form.Status} link present={!string.IsNullOrEmpty(form.OnboardingLink?.LinkUrl)} expires={form.OnboardingLink?.ExpiresAt}");
                Assert.That(form.Id, Is.Not.Empty);

                var link = await _s.Client.CreateOnboardingLinkAsync(form.Id, new FinixOnboardingFormRequest
                {
                    ReturnUrl = "https://example.com/return",
                    ExpiredSessionUrl = "https://example.com/expired",
                    FeeDetailsUrl = "https://example.com/fees",
                    TermsOfServiceUrl = "https://example.com/terms",
                    ExpirationInMinutes = 30,
                });
                _s.Print($"Fresh onboarding link present={!string.IsNullOrEmpty(link.LinkUrl)} expires={link.ExpiresAt}");
                Assert.That(link.LinkUrl, Is.Not.Null.And.Not.Empty);
            }
            catch (FinixApiException ex) when (ex.StatusCode == 403)
            {
                Assert.Inconclusive($"POST /onboarding_forms answered HTTP 403 ({_s.Scrub(ex.Message)}). These credentials lack ROLE_PARTNER; onboarding forms need partner credentials.");
            }
        }

        // ---- 10. Device ---------------------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Device_Create()
        {
            try
            {
                var device = await _s.Client.CreateDeviceAsync(_s.MerchantId, new FinixDeviceRequest
                {
                    Name = "Sandbox test terminal",
                    Model = "PAX_A920PRO",
                    // Finix requires exactly 10 characters.
                    SerialNumber = "SBX" + Guid.NewGuid().ToString("N").Substring(0, 7).ToUpperInvariant(),
                    Description = "RidePass sandbox test, no hardware",
                });
                _s.Print($"Device {device.Id}: enabled={device.Enabled} model={device.Model} merchant={device.Merchant}");
                Assert.That(device.Id, Does.StartWith("DV"));
                var read = await _s.Client.GetDeviceAsync(device.Id, includeConnection: false);
                Assert.That(read.Id, Is.EqualTo(device.Id));
            }
            catch (FinixApiException ex) when (ex.StatusCode >= 400 && ex.StatusCode < 500)
            {
                Assert.Inconclusive($"Device create refused: HTTP {ex.StatusCode} code={ex.Code} ({_s.Scrub(ex.Message)}). The terminal charge path is unit tested only (no PAX hardware).");
            }
        }

        // ---- 11. Merchant read --------------------------------------------------------------------

        [Test]
        public async Task FinixSandbox_Merchant_Read_ReturnsApplicationId()
        {
            var merchant = await _s.Client.GetMerchantAsync(_s.MerchantId);
            _s.Print($"FINIX_APPLICATION_ID={merchant.Application} (public; set Finix:ApplicationId to this for the sandbox)");
            _s.Print($"Merchant {merchant.Id}: state={merchant.OnboardingState} processor={merchant.Processor} processing_enabled={merchant.ProcessingEnabled} settlement_enabled={merchant.SettlementEnabled}");
            Assert.That(merchant.Application, Does.StartWith("AP"));
            Assert.That(merchant.OnboardingState, Is.EqualTo("APPROVED"));
            Assert.That(await _s.Client.PingAsync(), Is.True);
        }

        // ---- 12. A Finix tenant without an approved merchant fails with the setup message ---------

        [Test]
        public void FinixSandbox_TenantWithoutApprovedMerchant_FailsWithSetupMessage()
        {
            var rig = _s.NewRig();
            rig.Ambient.Current!.FinixOnboardingState = "PROVISIONING";
            var ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                rig.Provider.CreatePaymentIntentAsync(1000, "usd", new Dictionary<string, string>(), null, null, null));
            Assert.That(ex!.Message, Is.EqualTo(PaymentProcessors.FinixSetupIncompleteMessage));

            rig.Ambient.Current.FinixOnboardingState = "APPROVED";
            rig.Ambient.Current.FinixMerchantId = null;
            ex = Assert.ThrowsAsync<InvalidOperationException>(() =>
                rig.Provider.CreatePaymentIntentAsync(1000, "usd", new Dictionary<string, string>(), null, null, null));
            Assert.That(ex!.Message, Is.EqualTo(PaymentProcessors.FinixSetupIncompleteMessage));
            Assert.That(rig.Client.TransferPosts + rig.Client.AuthorizationPosts, Is.EqualTo(0));
        }
    }
}
