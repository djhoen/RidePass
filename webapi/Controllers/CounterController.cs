using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Services.Helpers;
using Services.Helpers.Interfaces;
using Services.Payments;
using Services.Repositories.Data.ExtrasData;
using Services.Repositories.Data.MembershipData;
using Services.Repositories.Data.PaymentData;
using Services.Repositories.Data.UserData;
using Services.Repositories.Interfaces;
using webapi.AuthPolicies;
using webapi.Controllers.API.Data.Counter;
using webapi.Helpers;
using webapi.Multitenancy;
using webapi.Payments.Finix;

namespace webapi.Controllers
{
    /// <summary>
    /// In-person POS for tenant staff: look up or create a rider, build a cart of any
    /// sellable item, sign the waiver on the rider's behalf, charge a single PaymentIntent.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Policy = TenantPermissions.Policy.SalesCounter)]
    public class CounterController : ControllerBase
    {
        private readonly IUserRepository _users;
        private readonly IWaiverRepository _waivers;
        private readonly IEventRepository _events;
        private readonly IEventTicketTierRepository _tiers;
        private readonly IEventTicketPurchaseRepository _ticketPurchases;
        private readonly IPaymentProvider _payments;
        private readonly IChargeRouter _chargeRouter;
        private readonly IPasswordHasher<User> _passwordHasher;
        private readonly Services.Email.IEventOrderConfirmationEmailer _orderConfirmations;
        private readonly ITenantLedgerRepository _ledger;
        private readonly IEventExtraRepository _extras;
        private readonly IBikeShopRepository _shop;
        private readonly IInstructorRepository _instructors;
        private readonly IMembershipRepository _memberships;
        private readonly IFeeCalculator _feeCalculator;
        private readonly ITenantRepository _tenants;
        private readonly IDbHelper _db;
        private readonly ITenantCreditRepository _credit;
        private readonly webapi.Payments.IStripePurchaseFinalizer _finalizer;
        private readonly ITenantContext _tenantContext;
        private readonly ITenantTaxRepository _tax;
        private readonly IConfiguration _config;
        private readonly IDiscountPresetRepository _discounts;
        private readonly webapi.Security.IManagerPinService _managerPin;
        private readonly Services.Audit.IAuditLogger _audit;
        private readonly ISeasonPassRepository _passes;
        private readonly Services.Email.IPurchaseConfirmationEmailer _purchaseEmails;
        private readonly Services.Waivers.IWaiverCheckInGate _waiverGate;
        private readonly ICounterRiderProfiles _riderProfiles;
        private readonly IKioskRepository _kiosks;
        private readonly ICouponRepository _coupons;
        private readonly Services.Coupons.ICouponValidator _couponValidator;
        private readonly ITierDayPricer _dayPricer;
        private readonly IRiderMeasurementRepository _measurements;

        public CounterController(
            IUserRepository users,
            IWaiverRepository waivers,
            IEventRepository events,
            IEventTicketTierRepository tiers,
            IEventTicketPurchaseRepository ticketPurchases,
            IPaymentProvider payments,
            IChargeRouter chargeRouter,
            IPasswordHasher<User> passwordHasher,
            Services.Email.IEventOrderConfirmationEmailer orderConfirmations,
            ITenantLedgerRepository ledger,
            IEventExtraRepository extras,
            IBikeShopRepository shop,
            IInstructorRepository instructors,
            IMembershipRepository memberships,
            IFeeCalculator feeCalculator,
            ITenantRepository tenants,
            IDbHelper db,
            ITenantContext tenantContext,
            ITenantTaxRepository tax,
            IConfiguration config,
            ITenantCreditRepository credit,
            webapi.Payments.IStripePurchaseFinalizer finalizer,
            IDiscountPresetRepository discounts,
            webapi.Security.IManagerPinService managerPin,
            Services.Audit.IAuditLogger audit,
            ISeasonPassRepository passes,
            Services.Email.IPurchaseConfirmationEmailer purchaseEmails,
            Services.Waivers.IWaiverCheckInGate waiverGate,
            ICounterRiderProfiles riderProfiles,
            IKioskRepository kiosks,
            ICouponRepository coupons,
            Services.Coupons.ICouponValidator couponValidator,
            ITierDayPricer dayPricer,
            IRiderMeasurementRepository measurements)
        {
            _measurements = measurements;
            _dayPricer = dayPricer;
            _coupons = coupons;
            _couponValidator = couponValidator;
            _waiverGate = waiverGate;
            _riderProfiles = riderProfiles;
            _kiosks = kiosks;
            _discounts = discounts;
            _managerPin = managerPin;
            _audit = audit;
            _passes = passes;
            _purchaseEmails = purchaseEmails;
            _credit = credit;
            _finalizer = finalizer;
            _users = users;
            _waivers = waivers;
            _events = events;
            _tiers = tiers;
            _ticketPurchases = ticketPurchases;
            _payments = payments;
            _chargeRouter = chargeRouter;
            _passwordHasher = passwordHasher;
            _orderConfirmations = orderConfirmations;
            _ledger = ledger;
            _extras = extras;
            _shop = shop;
            _instructors = instructors;
            _memberships = memberships;
            _feeCalculator = feeCalculator;
            _tenants = tenants;
            _db = db;
            _tenantContext = tenantContext;
            _tax = tax;
            _config = config;
        }


        // Loads the tenant's admission tax config (once per sale). None when no active, non-zero rate.
        private async Task<AdmissionTaxConfig> LoadAdmissionTaxConfig(Guid tenantId)
        {
            var row = await _tax.GetByKind(tenantId, "admission");
            return row is { IsActive: true, RateBps: > 0 }
                ? new AdmissionTaxConfig(row.RateBps, row.PricesIncludeTax, row.ServiceChargeTaxable)
                : AdmissionTaxConfig.None;
        }

        /// <summary>
        /// Customer lookup for the counter by email, name, or phone.
        ///
        /// The gate scanner already searches by "rider or buyer name, or email"; the counter served
        /// the same walk-up queue with an email-only field. Full addresses are slow to type on a
        /// tablet with a line waiting, frequently mistyped, and often not what the customer offers,
        /// so the operator's fallback was to create a duplicate account, which quietly corrupts the
        /// customer list and the spend totals that read from it.
        /// </summary>
        [HttpPost("Riders/Search")]
        public async Task<IActionResult> SearchRiders([FromBody] RiderSearchRequest request)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            var q = (request.Query ?? string.Empty).Trim();
            if (q.Length < 2)
                return new ApiResponses().BadRequestResult("Type at least two characters to search.");

            var matches = await _users.SearchForCounter(q, _tenantContext.TenantId);
            return new ApiResponses().OkResult(matches.Select(u => new RiderSearchResult
            {
                Id = u.Id,
                Email = u.Email,
                FirstName = u.FirstName,
                LastName = u.LastName,
                Phone = u.Phone,
            }).ToList());
        }

        [HttpPost("Riders/Find")]
        public async Task<IActionResult> FindRider([FromBody] RiderLookupRequest request)
        {
            if (!_tenantContext.IsResolved)
            {
                return new ApiResponses().BadRequestResult("No tenant resolved.");
            }

            // Counter sale can sell to any user — global riders, this tenant's staff
            // (tenant_admin buying for themselves), or super_admins testing. Look up
            // global accounts first, then fall back to this tenant's scoped users.
            var rider = await _users.GetGlobalByEmail(request.Email.Trim())
                     ?? await _users.GetByEmail(_tenantContext.TenantId, request.Email.Trim());
            if (rider is null)
            {
                return new ApiResponses().NotFoundResult("No customer with that email.");
            }

            var activeWaiver = await _waivers.GetActive(_tenantContext.TenantId);
            bool signedCurrent = true;
            DateTime? signedAt = null;
            string? signatureDataUrl = null;
            bool signedByParent = false;
            string? parentName = null;
            string? parentPhone = null;
            if (activeWaiver is not null)
            {
                var sig = await _waivers.GetSignature(rider.Id, activeWaiver.Id);
                signedCurrent = sig is not null;
                if (sig is not null)
                {
                    signedAt = DateTime.SpecifyKind(sig.SignedAt, DateTimeKind.Utc);
                    signatureDataUrl = sig.SignatureDataUrl;
                    signedByParent = sig.SignedByParent;
                    parentName = sig.ParentName;
                    parentPhone = sig.ParentPhone;
                }
            }

            // Height and weight on file (Script0317), for the customer card and to size a lesson bike.
            var measured = await _measurements.GetForUser(rider.Id, _tenantContext.TenantId);
            return new ApiResponses().OkResult(new RiderLookupResponse
            {
                Id = rider.Id,
                Email = rider.Email,
                FirstName = rider.FirstName,
                LastName = rider.LastName,
                HasSignedCurrentWaiver = signedCurrent,
                WaiverSignedAtUtc = signedAt,
                WaiverSignatureDataUrl = signatureDataUrl,
                IsMinor = AccountWaiverStatus.IsMinorToday(rider, _tenantContext.Tenant.Timezone, DateTime.UtcNow),
                WaiverSignedByParent = signedByParent,
                WaiverParentName = parentName,
                WaiverParentPhone = parentPhone,
                EmergencyContactName = rider.EmergencyContactName,
                EmergencyContactPhone = rider.EmergencyContactPhone,
                HeightIn = measured?.HeightIn,
                WeightLb = measured?.WeightLb,
            });
        }

        [HttpPost("Riders")]
        public async Task<IActionResult> CreateRider([FromBody] CreateCounterRiderRequest request)
        {
            if (!_tenantContext.IsResolved)
            {
                return new ApiResponses().BadRequestResult("No tenant resolved.");
            }

            var email = request.Email.Trim();
            // Mirror the lookup probe so we don't try to create a duplicate when an existing
            // tenant-scoped account would have shown up in Find.
            var existing = await _users.GetGlobalByEmail(email)
                        ?? await _users.GetByEmail(_tenantContext.TenantId, email);
            if (existing is not null)
            {
                return new ApiResponses().BadRequestResult("A customer with that email already exists — use Find instead.");
            }
            if (!UserController.IsValidBirthdate(request.Birthdate))
            {
                return new ApiResponses().BadRequestResult("Please enter a valid birthdate.");
            }
            // The shared rider-account rules (also used for Gate Sale "another rider" profiles).
            var contactError = RiderAccounts.EmergencyContactError(request.EmergencyContactName, request.EmergencyContactPhone);
            if (contactError is not null)
            {
                return new ApiResponses().BadRequestResult(contactError);
            }

            var rider = RiderAccounts.NewRider(_passwordHasher, email, request.FirstName, request.LastName,
                request.Birthdate.Date, null, request.EmergencyContactName, request.EmergencyContactPhone);
            rider.Id = await _users.Create(rider);

            return new ApiResponses().OkResult(new CreateCounterRiderResponse
            {
                Id = rider.Id,
                Email = rider.Email,
                FirstName = rider.FirstName,
                LastName = rider.LastName,
            });
        }

        [HttpPost("Sale")]
        public async Task<IActionResult> CreateSale([FromBody] CounterSaleRequest request, CancellationToken ct)
        {
            if (!_tenantContext.IsResolved)
            {
                return new ApiResponses().BadRequestResult("No tenant resolved.");
            }

            var requestedMethod = string.IsNullOrWhiteSpace(request.PaymentMethod) ? "stripe" : request.PaymentMethod;
            if (requestedMethod is not ("stripe" or "cash" or "card_present"))
            {
                return new ApiResponses().BadRequestResult("paymentMethod must be 'stripe', 'cash', or 'card_present'.");
            }
            // Card-present (Tap to Pay) is a Stripe charge for storage and refund purposes; only
            // the PaymentIntent shape differs. So treat it as 'stripe' everywhere downstream
            // (purchase rows, refund routing) and branch on cardPresent only at PI creation.
            var cardPresent = requestedMethod == "card_present";
            var paymentMethod = cardPresent ? "stripe" : requestedMethod;
            // Tap to Pay is a Stripe Terminal flow. Refuse it for a Finix tenant before anything is
            // written, so no credit tender or purchase row is left behind.
            if (cardPresent && _tenantContext.Tenant.IsFinix)
                return new ApiResponses().BadRequestResult(FinixPaymentProvider.StripeOnlyMessage);

            // Cashier id from the JWT — stamped on every purchase row so admins
            // can audit who rang up the sale at the counter.
            Guid? cashierId = Guid.TryParse(User.FindFirst("UserId")?.Value, out var cid) ? cid : (Guid?)null;

            // Walk-ups must have a profile: the sale belongs to an existing account (a platform rider or
            // one of this tenant's own), never to another tenant's staff account.
            var rider = Services.Riders.BuyerAccounts.ForTenant(await _users.GetById(request.RiderId), _tenantContext.TenantId);
            if (rider is null)
            {
                return new ApiResponses().BadRequestResult("Customer not found. Find or create the customer's profile first.");
            }
            if (_tenantContext.Tenant.RequireEmergencyContact && string.IsNullOrWhiteSpace(rider.EmergencyContactPhone))
            {
                return new ApiResponses().BadRequestResult("This tenant requires an emergency contact on file. Please update the rider's profile before completing the sale.");
            }

            // Kiosk sign-ups this sale serves (Script0310): this tenant's only.
            var kioskSignups = new List<Services.Repositories.Data.KioskData.KioskSignup>();
            foreach (var kid in (request.KioskSignupIds ?? new List<Guid>())
                         .Concat(request.Items.Select(i => i.OtherRider?.KioskSignupId).OfType<Guid>()).Distinct())
            {
                // A sign-up still waiting for an ID check (it matched an existing account) can't be sold against.
                if (await _kiosks.GetSignup(kid, _tenantContext.TenantId) is { } ks)
                {
                    if (ks.DismissedAt is not null)
                        return new ApiResponses().BadRequestResult(
                            $"{ks.FirstName} {ks.LastName}'s kiosk sign-up was dismissed. Refresh the kiosk sign-ups list.");
                    if (ks.MatchPending)
                        return new ApiResponses().BadRequestResult(
                            $"{ks.FirstName} {ks.LastName}'s kiosk sign-up matches an existing account: check their ID and confirm it first.");
                    kioskSignups.Add(ks);
                }
            }
            // Validate every cart item up front and compute total before writing anything.
            // We also collect whether any item requires the waiver — purely tenant-active-waiver
            // alone is no longer enough; per-item flags govern.
            var ticketItems = new List<(CounterCartItem Item, EventTicketTier Tier, int UnitAmountCents, int UnitServiceChargeCents, int UnitTaxCents)>();
            var extrasItems = new List<(CounterCartItem Item, EventExtraProduct Product, EventExtraVariant? Variant,
                                        int UnitAmountCents, int UnitServiceChargeCents, int UnitPriceFrozen)>();
            // Lesson bike rentals booked at the counter, on the shop catalog (shop_rental). The
            // fee is all-in and is the sale gross; the deposit is recorded on the rental but NOT
            // charged here (same as a cash booking at the bike shop counter: staff handle any
            // deposit physically, and card deposits are only held on the online flow).
            var rentalItems = new List<(Services.Repositories.Data.BikeShopData.LessonRentableInfo Bike, Guid EventId,
                                        DateTime StartsAtUtc, DateTime EndsAtUtc,
                                        int Quantity, int FrozenRate, int FeeCents, int CashCutCents,
                                        int DepositCents, List<Guid> PickedUnits)>();
            // The customer's height and weight each bike is sized for (Script0317), by rentalItems index;
            // Typed = entered at the counter (saved back to the customer's profile).
            var rentalMeasurements = new List<(int HeightIn, int WeightLb, bool Typed)>();
            Services.Repositories.Data.RiderData.RiderMeasurement? customerMeasured = null;
            // Memberships: at most one per cart (every rider has exactly one active membership at a time).
            (CounterCartItem Item, int PriceCents, int ServiceChargeCents)? membershipItem = null;
            // Season passes: one purchase row per unit, exactly as the online flow does, so a parent
            // buying three passes gets three rows each with its own QR and its own holder to register.
            var seasonPassItems = new List<(CounterCartItem Item, SeasonPassProduct Product,
                                            int UnitAmountCents, int UnitServiceChargeCents)>();
            int totalCents = 0;
            int ticketTaxCents = 0;   // admission tax contained in totalCents (for the response)
            bool waiverRequiredByCart = false;
            // "Another rider" lines (Script0309): the checked profile plan each one is for, by cart line.
            // Nothing is written for them until the sale's rows are (under the capacity locks below).
            var otherRiderPlans = new Dictionary<CounterCartItem, (OtherRiderPlan Plan, Services.Repositories.Data.EventData.Event Ev, EventTicketTier Tier)>(
                ReferenceEqualityComparer.Instance);
            var tenant = _tenantContext.Tenant;
            var admissionTax = await LoadAdmissionTaxConfig(_tenantContext.TenantId);
            foreach (var item in request.Items)
            {
                if (item.Kind != "event_ticket" && item.OtherRider is not null)
                {
                    return new ApiResponses().BadRequestResult("Only day passes and gate tickets can be bought for another rider.");
                }
                if (item.Kind == "event_ticket")
                {
                    var tier = await _tiers.GetById(item.ItemId, _tenantContext.TenantId);
                    if (tier is null || !tier.IsActive)
                    {
                        return new ApiResponses().BadRequestResult($"Ticket tier {item.ItemId} is not available.");
                    }
                    var ev = await _events.GetById(tier.EventId, _tenantContext.TenantId);
                    if (ev is null || ev.Status != "scheduled" || ev.EndsAt < DateTime.UtcNow)
                    {
                        return new ApiResponses().BadRequestResult($"Tier '{tier.Name}' is for an event that has already ended.");
                    }
                    if (item.OtherRider is not null)
                    {
                        // One ticket per rider, on a gate fee (day pass / lift ticket): a race entry has its
                        // own per-rider registration and duplicate rules, which stay online.
                        if (item.Quantity != 1)
                            return new ApiResponses().BadRequestResult("A ticket for another rider is one ticket per rider.");
                        if (tier.Kind != "gate_fee")
                            return new ApiResponses().BadRequestResult($"'{tier.Name}' can't be bought for another rider at the counter. Day passes and gate tickets can.");
                        // Checked again here (the cart is never trusted): the same rules as the add-to-cart check.
                        var (plan, planError) = await _riderProfiles.Plan(item.OtherRider, rider);
                        if (planError is not null) return new ApiResponses().BadRequestResult(planError);
                        otherRiderPlans[item] = (plan!, ev, tier);
                    }
                    // Price ladder: a step carries no per-step inventory. The live price is the
                    // active (highest-priced fired) step and the whole class sells against
                    // event.capacity. Resolve so the counter charges the same price an online
                    // buyer would and can't oversell the class; standalone tiers use their own
                    // inventory as before.
                    List<EventTicketTier>? ladderSteps = null;
                    if (tier.LadderGroup is not null)
                    {
                        ladderSteps = (await _tiers.GetForEvent(tier.EventId, _tenantContext.TenantId, activeOnly: true))
                            .Where(t => t.LadderGroup == tier.LadderGroup).ToList();
                        var groupSold = await _tiers.GroupSoldCount(tier.EventId, tier.LadderGroup, _tenantContext.TenantId);
                        var state = Services.Pricing.PriceStepResolver.Resolve(
                            ladderSteps, groupSold, ev.StartsAt, DateTime.UtcNow);
                        if (state is null)
                        {
                            return new ApiResponses().BadRequestResult($"Tier '{tier.Name}' isn't available right now.");
                        }
                        tier = state.Active;
                        // Capacity is not checked per ladder group: event.capacity is enforced
                        // event-wide (rider admissions across every tier) under the lock below.
                    }
                    else if (await EffectiveTierCap(tier) is int cartCap)
                    {
                        var sold = await _tiers.SoldCount(tier.Id);
                        if (sold + item.Quantity > cartCap)
                        {
                            return new ApiResponses().BadRequestResult($"Tier '{tier.Name}' has only {Math.Max(0, cartCap - sold)} left.");
                        }
                    }
                    // Walk-up price and peak days (Script0316): what this day pass costs at the gate
                    // today, set before any price below is worked out from it.
                    await _dayPricer.Apply(tier, ev, Services.Pricing.DayPricing.WalkUp);
                    // Race classes are one-per-rider: block duplicates within the cart and any
                    // earlier active entry for the same rider in this class. For a ladder the
                    // class spans every step, so check them all (in-cart lines collapse because
                    // each one normalized to the active step above).
                    if (tier.Kind == "race_entry")
                    {
                        if (item.Quantity > 1)
                        {
                            return new ApiResponses().BadRequestResult(
                                $"Riders can only enter '{tier.Name}' once.");
                        }
                        if (ticketItems.Any(t => t.Tier.Id == tier.Id))
                        {
                            return new ApiResponses().BadRequestResult(
                                $"Riders can only enter '{tier.Name}' once.");
                        }
                        var classStepIds = ladderSteps?.Select(s => s.Id).ToList() ?? new List<Guid> { tier.Id };
                        foreach (var stepId in classStepIds)
                        {
                            var already = await _ticketPurchases.HasActiveRaceEntry(
                                _tenantContext.TenantId, stepId, rider.Id, rider.Email);
                            if (already)
                            {
                                return new ApiResponses().BadRequestResult(
                                    $"{rider.FirstName} is already entered in '{tier.Name}'.");
                            }
                        }
                    }
                    if (tier.PartySizeMax is int cPartyMax && item.Quantity > cPartyMax)
                    {
                        return new ApiResponses().BadRequestResult(
                            $"'{tier.Name}' covers up to {cPartyMax} rider(s) per booking.");
                    }
                    // Party pricing makes riders in one booking cost different amounts, so a
                    // single unit price times quantity no longer works. Split the line into one
                    // entry per rider, each carrying its own price; the creation loop below
                    // already emits one ticket row per entry, so nothing downstream changes.
                    // An ordinary tier keeps its single entry and behaves exactly as before.
                    if (Services.Pricing.PartyPricing.IsPartyPriced(tier) && item.Quantity > 1)
                    {
                        for (var pi = 0; pi < item.Quantity; pi++)
                        {
                            var partyUnitPrice = Services.Pricing.PartyPricing.UnitPriceCents(tier, pi);
                            var (pPreTax, pServiceCharge) = ComputeWithServiceCharge(
                                partyUnitPrice, quantity: 1, tenant.ServiceChargeBps, tier.RiderPaidServiceChargeBps);
                            var pTax = AdmissionTax.Compute(partyUnitPrice, pPreTax - partyUnitPrice, admissionTax);
                            var oneRider = new CounterCartItem
                            {
                                Kind = item.Kind, ItemId = item.ItemId, Quantity = 1,
                                EventId = item.EventId, VariantId = item.VariantId,
                            };
                            ticketItems.Add((oneRider, tier, pTax.AmountToChargeCents, pServiceCharge, pTax.TaxCents));
                            totalCents += pTax.AmountToChargeCents;
                            ticketTaxCents += pTax.TaxCents;
                        }
                        if (ev.RequiresRiderWaiver) waiverRequiredByCart = true;
                        continue;
                    }
                    var (unitPreTax, unitServiceCharge) = ComputeWithServiceCharge(
                        tier.PriceCents, quantity: 1, tenant.ServiceChargeBps, tier.RiderPaidServiceChargeBps);
                    var tktTax = AdmissionTax.Compute(tier.PriceCents, unitPreTax - tier.PriceCents, admissionTax);
                    ticketItems.Add((item, tier, tktTax.AmountToChargeCents, unitServiceCharge, tktTax.TaxCents));
                    totalCents += tktTax.AmountToChargeCents * item.Quantity;
                    ticketTaxCents += tktTax.TaxCents * item.Quantity;
                    // Counter sales of race-entry tiers are rider-audience. Another rider's ticket needs
                    // THEIR waiver (collected per rider after the sale), never the payer's signature.
                    if (ev.RequiresRiderWaiver && !otherRiderPlans.ContainsKey(item)) waiverRequiredByCart = true;
                }
                else if (item.Kind == "extras")
                {
                    if (!tenant.ExtrasEnabled)
                    {
                        return new ApiResponses().BadRequestResult("Add-ons are not enabled at this track.");
                    }
                    // Counter sells add-ons as merchandise — no event attachment, no
                    // per-event eligibility check. Variant inventory still enforced
                    // because variants are tenant-wide (not per-event).
                    var product = await _extras.GetProduct(item.ItemId, _tenantContext.TenantId);
                    if (product is null || !product.IsActive)
                    {
                        return new ApiResponses().BadRequestResult("Add-on isn't available.");
                    }
                    if (product.ExpiresAt.HasValue && product.ExpiresAt.Value <= DateTime.UtcNow)
                    {
                        return new ApiResponses().BadRequestResult($"\"{product.Name}\" is no longer being sold.");
                    }
                    if (product.Inventory.HasValue)
                    {
                        var soldProduct = await _extras.SumSoldProduct(product.Id);
                        var remainingProduct = product.Inventory.Value - soldProduct;
                        if (item.Quantity > remainingProduct)
                        {
                            return new ApiResponses().BadRequestResult(remainingProduct <= 0
                                ? $"\"{product.Name}\" is sold out."
                                : $"Only {remainingProduct} of \"{product.Name}\" left.");
                        }
                    }
                    EventExtraVariant? variant = null;
                    int unitPriceFrozen = product.PriceCents;
                    var variants = await _extras.ListVariants(product.Id);
                    var activeVariants = variants.Where(v => v.IsActive).ToList();
                    if (activeVariants.Count > 0)
                    {
                        if (!item.VariantId.HasValue)
                        {
                            return new ApiResponses().BadRequestResult($"Pick a variant for \"{product.Name}\".");
                        }
                        variant = activeVariants.FirstOrDefault(v => v.Id == item.VariantId.Value);
                        if (variant is null)
                        {
                            return new ApiResponses().BadRequestResult($"That option isn't available for \"{product.Name}\".");
                        }
                        if (variant.Inventory.HasValue)
                        {
                            var sold = await _extras.SumSoldVariant(variant.Id);
                            if (sold + item.Quantity > variant.Inventory.Value)
                            {
                                return new ApiResponses().BadRequestResult(
                                    $"Only {variant.Inventory.Value - sold} of that variant left.");
                            }
                        }
                        unitPriceFrozen = variant.PriceCents ?? product.PriceCents;
                    }
                    var (unitAmount, unitServiceCharge) = ComputeWithServiceCharge(
                        unitPriceFrozen, quantity: 1, tenant.ServiceChargeBps, product.RiderPaidServiceChargeBps);
                    extrasItems.Add((item, product, variant, unitAmount, unitServiceCharge, unitPriceFrozen));
                    totalCents += unitAmount * item.Quantity;
                    if (product.RequiresWaiver) waiverRequiredByCart = true;
                }
                else if (item.Kind == "rental")
                {
                    // A bike booked for a lesson at the counter. EventId is the lesson; ItemId the
                    // shop variant.
                    if (!tenant.BikeShopEnabled)
                        return new ApiResponses().BadRequestResult("Bike rentals aren't enabled at this track.");
                    if (item.EventId is not Guid lessonId)
                        return new ApiResponses().BadRequestResult("A bike rental needs a lesson to attach to.");

                    var lesson = await _events.GetById(lessonId, _tenantContext.TenantId);
                    if (lesson is null || lesson.Status != "scheduled" || lesson.EndsAt < DateTime.UtcNow)
                        return new ApiResponses().BadRequestResult("That lesson has already ended or isn't available.");
                    var bike = await _shop.GetLessonRentable(lessonId, item.ItemId, _tenantContext.TenantId);
                    if (bike is null)
                        return new ApiResponses().BadRequestResult("That bike isn't offered with this lesson.");
                    if (!bike.IsActive || (bike.PriceCentsOverride ?? bike.DailyRateCents) is null)
                        return new ApiResponses().BadRequestResult("That bike isn't available.");

                    var rStartsAt = DateTime.SpecifyKind(lesson.StartsAt, DateTimeKind.Utc);
                    var rEndsAt = DateTime.SpecifyKind(lesson.EndsAt, DateTimeKind.Utc);
                    var rQty = Math.Max(1, item.Quantity);

                    // Availability for the lesson window; pick the specific units for serialized bikes.
                    var pickedUnits = new List<Guid>();
                    if (bike.TrackingKind == "pool")
                    {
                        var rem = await _shop.GetPoolAvailability(bike.VariantId, _tenantContext.TenantId, rStartsAt, rEndsAt);
                        if (rQty > rem)
                            return new ApiResponses().BadRequestResult(
                                rem <= 0 ? "That bike is fully booked for this lesson."
                                         : $"Only {rem} of that bike available for this lesson.");
                    }
                    else
                    {
                        var free = await _shop.GetFreeSerializedUnits(bike.VariantId, _tenantContext.TenantId, rStartsAt, rEndsAt);
                        if (free.Count < rQty)
                            return new ApiResponses().BadRequestResult($"Only {free.Count} of that bike available for this lesson.");
                        pickedUnits = free.Take(rQty).Select(u => u.Id).ToList();
                    }

                    // All-in pricing (no rider service charge). Cash sales owe the platform its
                    // percentage cut, mirroring a cash booking at the bike shop counter.
                    var blockPrice = (bike.PriceCentsOverride ?? bike.DailyRateCents)!.Value;
                    var feeCents = blockPrice * rQty;
                    var cashCut = feeCents == 0 ? 0
                        : (await _feeCalculator.Calculate(_tenantContext.TenantId, feeCents, 0, 0, DateTime.UtcNow)).RidepassCutCents;
                    // Sized from the customer's height and weight: typed now, else what is on their profile.
                    var typed = item.RiderHeightIn is not null || item.RiderWeightLb is not null;
                    int? hIn = item.RiderHeightIn, wLb = item.RiderWeightLb;
                    if (!typed)
                    {
                        customerMeasured ??= await _measurements.GetForUser(rider.Id, _tenantContext.TenantId);
                        hIn = customerMeasured?.HeightIn;
                        wLb = customerMeasured?.WeightLb;
                    }
                    if (Services.Riders.RiderMeasurementRules.Validate(hIn, wLb, required: true, who: rider.FirstName) is { } hwError)
                        return new ApiResponses().BadRequestResult(hwError);
                    rentalItems.Add((bike, lessonId, rStartsAt, rEndsAt, rQty, blockPrice,
                        feeCents, cashCut, bike.DepositCents * rQty, pickedUnits));
                    rentalMeasurements.Add((hIn!.Value, wLb!.Value, typed));
                    totalCents += feeCents;
                }
                else if (item.Kind == "membership")
                {
                    if (!tenant.MembershipEnabled || tenant.MembershipPriceCents <= 0)
                    {
                        return new ApiResponses().BadRequestResult("Memberships aren't sold at this track.");
                    }
                    if (item.Quantity != 1)
                    {
                        return new ApiResponses().BadRequestResult("Memberships are sold one at a time.");
                    }
                    if (membershipItem.HasValue)
                    {
                        return new ApiResponses().BadRequestResult("Only one membership per sale.");
                    }
                    var serviceCharge = (int)((long)tenant.MembershipPriceCents * tenant.ServiceChargeBps / 10_000L);
                    membershipItem = (item, tenant.MembershipPriceCents, serviceCharge);
                    totalCents += tenant.MembershipPriceCents;
                }
                else if (item.Kind == "season_pass")
                {
                    if (!tenant.SeasonPassesEnabled)
                    {
                        return new ApiResponses().BadRequestResult("Season passes aren't sold at this track.");
                    }
                    var passProduct = await _passes.GetProduct(item.ItemId, _tenantContext.TenantId);
                    if (passProduct is null || !passProduct.IsActive)
                    {
                        return new ApiResponses().BadRequestResult("That season pass isn't available.");
                    }
                    // Employee passes are granted by an admin, never sold. Refused here as well as
                    // hidden from the counter's list, because this takes a product id straight from
                    // the request and hiding a thing is not the same as refusing it.
                    if (passProduct.IsEmployee)
                    {
                        return new ApiResponses().BadRequestResult("That pass is issued to staff, not sold.");
                    }
                    // Same pricing as the online flow: the rider's share of the service charge rides
                    // on top of the list price, and the full charge is recorded on the row.
                    var (passAmount, passServiceCharge) = ComputeWithServiceCharge(
                        passProduct.PriceCents, quantity: 1, tenant.ServiceChargeBps,
                        passProduct.RiderPaidServiceChargeBps);
                    seasonPassItems.Add((item, passProduct, passAmount, passServiceCharge));
                    totalCents += passAmount * item.Quantity;
                    // Deliberately does NOT set waiverRequiredByCart. The pass's waiver belongs to
                    // its HOLDER, who is often not the buyer (a parent buying for a child), and is
                    // collected with the photo in CompleteRegistration via SignRegistrant. The
                    // counter only signs the purchaser's own account waiver, which would be the
                    // wrong person's signature on the pass.
                }
                else
                {
                    return new ApiResponses().BadRequestResult($"Unsupported cart item kind: {item.Kind}");
                }
            }
            if (totalCents <= 0)
            {
                return new ApiResponses().BadRequestResult("Cart total must be positive.");
            }

            // The staff-applied discount from the tenant's list (Script0251) is validated and PRICED
            // here before it is applied, so totalCents is final before anything is charged.
            // The staff discount the cashier chose. Only the cart lines whose kind the preset is
            // scoped to are eligible, because a counter cart is mixed: "10% off event tickets" has to
            // come off the race entry and leave a membership in the same sale alone.
            // Voucher (Script0315): one free rider admission, the dearest in the cart, used once.
            // Serialized on the code until its redemption row is written (a unique index is the
            // backstop); a null resource makes the `await using` a no-op.
            Services.Repositories.Data.CouponData.Coupon? voucher = null;
            (int Entry, int Unit)? voucherUnit = null;
            var voucherCents = 0;
            var voucherFound = string.IsNullOrWhiteSpace(request.VoucherCode)
                ? null : await _coupons.GetByCode(_tenantContext.TenantId, request.VoucherCode!.Trim());
            // Same key as online checkout's, so a code can't be redeemed at the gate and online at once.
            await using var voucherLock = voucherFound?.IsVoucher == true
                ? await _db.AcquireAdvisoryLock($"voucher:{voucherFound.Id}")
                : null;
            if (!string.IsNullOrWhiteSpace(request.VoucherCode))
            {
                var code = request.VoucherCode!.Trim();
                var found = voucherFound;
                if (found is null || !found.IsVoucher)
                    return new ApiResponses().BadRequestResult("That isn't a voucher code here.");
                var units = new List<(int Index, int PriceCents, bool RiderAudience)>();
                var flat = new List<(int Entry, int Unit)>();
                for (var e = 0; e < ticketItems.Count; e++)
                {
                    for (var u = 0; u < ticketItems[e].Item.Quantity; u++)
                    {
                        // Ranked by what the line would actually charge; another rider's line counts too.
                        units.Add((flat.Count, ticketItems[e].UnitAmountCents,
                            Services.Vouchers.VoucherRules.IsRiderAdmission(ticketItems[e].Tier.Kind, ticketItems[e].Tier.Audience)
                            // A voucher narrowed to one event pays only for a ticket to that event.
                            && (found.ApplicableEventId is null || found.ApplicableEventId == ticketItems[e].Tier.EventId)));
                        flat.Add((e, u));
                    }
                }
                var pick = Services.Vouchers.VoucherRules.PickUnit(units);
                if (pick is null)
                    return new ApiResponses().BadRequestResult("A voucher pays for one rider's admission, and this cart has none.");
                var picked = flat[pick.Value];
                var pickedTier = ticketItems[picked.Entry].Tier;
                // The shared checks (active, dates, the one-event narrowing, already used), priced at
                // the picked ticket so the discount is that whole ticket.
                var (application, voucherError) = await _couponValidator.ValidateAsync(
                    _tenantContext.TenantId, code, scope: "event_ticket", eventId: pickedTier.EventId,
                    subtotalCents: pickedTier.PriceCents > 0 ? pickedTier.PriceCents : 1, userId: rider.Id);
                if (voucherError is not null || application is null)
                    return new ApiResponses().BadRequestResult(voucherError ?? "That voucher can't be used.");
                voucher = found;
                voucherUnit = picked;
                voucherCents = pickedTier.PriceCents;
                totalCents -= ticketItems[picked.Entry].UnitAmountCents;
                ticketTaxCents -= ticketItems[picked.Entry].UnitTaxCents;
            }

            Services.Repositories.Data.DiscountData.DiscountPreset? staffDiscount = null;
            var staffCandidateCents = 0;
            Guid? discountAuthorizedBy = null;
            if (request.DiscountPresetId is Guid staffPresetId)
            {
                staffDiscount = await _discounts.Get(staffPresetId, _tenantContext.TenantId);
                if (staffDiscount is null || !staffDiscount.IsActive)
                {
                    return new ApiResponses().BadRequestResult("That discount isn't available.");
                }
                // Priced against list prices here purely so the candidate can be compared. The
                // amount that actually comes off is worked out again below, against whatever the
                // lines are really worth by then.
                var eligibleBase = 0;
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.EventTicket))
                {
                    foreach (var e in ticketItems) eligibleBase += e.Tier.PriceCents * e.Item.Quantity;
                    // The voucher's ticket is already free, so it is not a base for the discount.
                    if (voucherUnit is { } vu) eligibleBase -= ticketItems[vu.Entry].Tier.PriceCents;
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.Extras))
                {
                    foreach (var e in extrasItems) eligibleBase += e.UnitPriceFrozen * e.Item.Quantity;
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.ShopRental))
                {
                    foreach (var r in rentalItems) eligibleBase += r.FeeCents;
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.Membership)
                    && membershipItem is not null)
                {
                    eligibleBase += membershipItem.Value.PriceCents;
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.SeasonPass))
                {
                    foreach (var e in seasonPassItems) eligibleBase += e.Product.PriceCents * e.Item.Quantity;
                }
                if (eligibleBase <= 0)
                {
                    return new ApiResponses().BadRequestResult(
                        $"\"{staffDiscount.Name}\" doesn't apply to anything in this cart.");
                }
                if (staffDiscount.RequiresManager)
                {
                    if (cashierId is not Guid pinUserId)
                    {
                        return new ApiResponses().BadRequestResult("Not signed in.");
                    }
                    var pin = await _managerPin.VerifyAsync(_tenantContext.TenantId, pinUserId, request.ManagerPin);
                    if (!pin.Authorized)
                    {
                        return new ApiResponses().BadRequestResult(
                            pin.Error ?? $"A manager PIN is required to apply \"{staffDiscount.Name}\".");
                    }
                    discountAuthorizedBy = pin.AuthorizedUserId;
                }
                staffCandidateCents = staffDiscount.DiscountFor(eligibleBase);
            }

            var resolvedDiscounts = Services.Discounts.DiscountStacking.Resolve(
                0, staffCandidateCents, 0, tenant.AllowDiscountStacking);

            // Apply the staff discount. It is spread across the eligible lines in proportion to what
            // each is worth, then every touched line has its service charge and tax recomputed on the
            // NET. Recomputing matters: leaving tax on the pre-discount price would overcharge the
            // customer on every discounted sale, which is the sort of error nobody notices until an
            // audit. Adjustments are worked out here rather than during the write-out below so that
            // totalCents is final before anything is charged or written.
            var staffDiscountCents = 0;
            var unitAdjust = new Dictionary<(string Kind, int Entry, int Unit), (int Amount, int ServiceCharge, int Tax, int Discount)>();
            var rentalDiscounts = new int[rentalItems.Count];
            var membershipDiscountCents = 0;
            var membershipAmountCents = membershipItem?.PriceCents ?? 0;
            var membershipServiceChargeCents = membershipItem?.ServiceChargeCents ?? 0;
            if (staffDiscount is not null && resolvedDiscounts.StaffCents > 0)
            {
                // One target per row that will actually be written, because tickets and extras write
                // one purchase row per unit. Spreading at row granularity is what lets the per-row
                // discount_cents values sum exactly to what the customer was told came off.
                var targets = new List<(string Kind, int Entry, int Unit, int Base)>();
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.EventTicket))
                {
                    for (var e = 0; e < ticketItems.Count; e++)
                    {
                        var unitBase = ticketItems[e].Tier.PriceCents;
                        for (var u = 0; u < ticketItems[e].Item.Quantity; u++)
                        {
                            if (voucherUnit is { } vu && vu.Entry == e && vu.Unit == u) continue;
                            targets.Add(("event_ticket", e, u, unitBase));
                        }
                    }
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.Extras))
                {
                    for (var e = 0; e < extrasItems.Count; e++)
                    {
                        for (var u = 0; u < extrasItems[e].Item.Quantity; u++)
                        {
                            targets.Add(("extras", e, u, extrasItems[e].UnitPriceFrozen));
                        }
                    }
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.ShopRental))
                {
                    for (var e = 0; e < rentalItems.Count; e++)
                    {
                        targets.Add(("rental", e, 0, rentalItems[e].FeeCents));
                    }
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.Membership)
                    && membershipItem is not null)
                {
                    targets.Add(("membership", 0, 0, membershipItem.Value.PriceCents));
                }
                if (staffDiscount.AppliesTo(Services.Repositories.Data.DiscountData.DiscountSurfaces.SeasonPass))
                {
                    for (var e = 0; e < seasonPassItems.Count; e++)
                    {
                        for (var u = 0; u < seasonPassItems[e].Item.Quantity; u++)
                        {
                            targets.Add(("season_pass", e, u, seasonPassItems[e].Product.PriceCents));
                        }
                    }
                }

                // Re-priced against what the lines are worth NOW rather than against list prices.
                var actualBase = targets.Sum(t => t.Base);
                staffDiscountCents = Math.Min(staffDiscount.DiscountFor(actualBase), actualBase);
                var spread = Services.Discounts.DiscountSpread.Across(
                    targets.Select(t => t.Base).ToList(), staffDiscountCents);
                staffDiscountCents = spread.Sum();   // the clamped truth, after the split

                for (var i = 0; i < targets.Count; i++)
                {
                    var (kind, e, u, unitBase) = targets[i];
                    var off = spread[i];
                    if (off <= 0) continue;
                    var net = Math.Max(0, unitBase - off);

                    if (kind == "event_ticket")
                    {
                        var entry = ticketItems[e];
                        var (preTax, sc) = ComputeWithServiceCharge(
                            net, 1, tenant.ServiceChargeBps, entry.Tier.RiderPaidServiceChargeBps);
                        var tx = AdmissionTax.Compute(net, preTax - net, admissionTax);
                        totalCents += tx.AmountToChargeCents - entry.UnitAmountCents;
                        ticketTaxCents += tx.TaxCents - entry.UnitTaxCents;
                        unitAdjust[(kind, e, u)] = (tx.AmountToChargeCents, sc, tx.TaxCents, off);
                    }
                    else if (kind == "extras")
                    {
                        var entry = extrasItems[e];
                        var (amount, sc) = ComputeWithServiceCharge(
                            net, 1, tenant.ServiceChargeBps, entry.Product.RiderPaidServiceChargeBps);
                        totalCents += amount - entry.UnitAmountCents;
                        unitAdjust[(kind, e, u)] = (amount, sc, 0, off);
                    }
                    else if (kind == "rental")
                    {
                        // The platform's cut is a share of the fee, so it has to be recomputed too —
                        // otherwise a discounted rental would owe the platform more than it collected.
                        var r = rentalItems[e];
                        var newCut = net == 0 ? 0
                            : (await _feeCalculator.Calculate(_tenantContext.TenantId, net, 0, 0, DateTime.UtcNow)).RidepassCutCents;
                        totalCents += net - r.FeeCents;
                        rentalDiscounts[e] = off;
                        rentalItems[e] = (r.Bike, r.EventId, r.StartsAtUtc, r.EndsAtUtc, r.Quantity,
                            r.FrozenRate, net, newCut, r.DepositCents, r.PickedUnits);
                    }
                    else if (kind == "season_pass")
                    {
                        var entry = seasonPassItems[e];
                        var (amount, sc) = ComputeWithServiceCharge(
                            net, 1, tenant.ServiceChargeBps, entry.Product.RiderPaidServiceChargeBps);
                        totalCents += amount - entry.UnitAmountCents;
                        unitAdjust[(kind, e, u)] = (amount, sc, 0, off);
                    }
                    else if (kind == "membership" && membershipItem is not null)
                    {
                        membershipDiscountCents = off;
                        membershipAmountCents = net;
                        membershipServiceChargeCents = (int)((long)net * tenant.ServiceChargeBps / 10_000L);
                        totalCents += net - membershipItem.Value.PriceCents;
                    }
                }
            }

            if (totalCents < 0)
            {
                // Belt and braces: every discount above is clamped to the line it comes off, so this
                // should be unreachable. It is here because a negative total would otherwise become a
                // negative charge, and refusing the sale is far better than paying the customer.
                return new ApiResponses().BadRequestResult("Discounts exceed the cart total.");
            }

            // Sign waiver on rider's behalf if any cart item requires it and they haven't already signed.
            Guid? waiverSignatureId = null;
            var activeWaiver = waiverRequiredByCart ? await _waivers.GetActive(_tenantContext.TenantId) : null;
            if (activeWaiver is not null)
            {
                var existing = await _waivers.GetSignature(rider.Id, activeWaiver.Id);
                // A guardian / pre-18 signature stops counting once the rider is 18: they sign again
                // as an adult (Sign keeps the old row as the record).
                var supersede = existing is not null
                    && AccountWaiverStatus.IsMinorEraForAdult(rider, existing, _tenantContext.Tenant.Timezone, DateTime.UtcNow);
                if (supersede) existing = null;
                if (existing is null)
                {
                    if (!request.SignWaiver)
                    {
                        return new ApiResponses().BadRequestResult("Rider has not signed the active waiver.");
                    }
                    if (!SignatureImages.IsValidPngDataUrl(request.SignatureDataUrl))
                    {
                        return new ApiResponses().BadRequestResult("A handwritten signature is required to sign the waiver.");
                    }
                    // The shared venue signing rules (also the kiosk's): a minor's waiver is their parent or
                    // guardian's, by the gate's birthdate source on the tenant's date; an adult over a
                    // minor-era signature signs again and their credentials are relinked.
                    var (signedId, signError) = await AccountWaiverSigning.SignForAccount(_waivers, _waiverGate,
                        _tenantContext.TenantId, _tenantContext.Tenant.Timezone, rider, activeWaiver.Id,
                        HttpContext.Connection.RemoteIpAddress?.ToString(), request.SignatureDataUrl!,
                        request.ParentName, request.ParentPhone);
                    if (signError is not null) return new ApiResponses().BadRequestResult(signError);
                    waiverSignatureId = signedId;
                }
                else
                {
                    waiverSignatureId = existing.Id;
                }
            }

            var purchaserName = $"{rider.FirstName} {rider.LastName}".Trim();
            var lineItems = new List<CounterSaleLineItem>();
            // Parallel list with the per-row service charge so cash + zero-charge ledger
            // writes can use the right ridepass_cut for each row.
            var ledgerLines = new List<(string Kind, Guid PurchaseId, int Gross, int ServiceCharge)>();

            // Serialize the capacity recheck + ticket inserts per event so a counter sale
            // can't oversell a tier or double-enter a race class against a concurrent online
            // or counter sale (review item #4). A counter cart may span multiple events, so
            // lock them all in a stable (sorted) order to avoid deadlocking with another
            // multi-event cart. Same key space as the online checkout, so they contend too.
            // Released right after the inserts, before the Stripe call.
            var ticketEventIds = ticketItems.Select(t => t.Tier.EventId).Distinct().OrderBy(id => id).ToList();
            var capacityLocks = new List<IAsyncDisposable>();
            try
            {
                foreach (var evId in ticketEventIds)
                    capacityLocks.Add(await _db.AcquireAdvisoryLock($"event-capacity:{evId}"));

                // Authoritative re-check under the locks (the cart-build loop was a fast-fail).
                // Cache event capacity/title to avoid reloading per ticket row.
                var rcEventCache = new Dictionary<Guid, (int? Capacity, string Title)>();
                // Event-wide rider capacity, per event in the cart. This owns event.capacity for
                // every tier shape; it replaced a per-ladder-group check that never ran for a
                // plain tier, leaving counter sales against an at-capacity event unbounded. Rider
                // admissions only, since spectators don't consume rider capacity.
                foreach (var evGrp in ticketItems
                             .Where(t => t.Tier.Audience == "rider")
                             .GroupBy(t => t.Tier.EventId))
                {
                    if (!rcEventCache.TryGetValue(evGrp.Key, out var rcEv))
                    {
                        var loaded = await _events.GetById(evGrp.Key, _tenantContext.TenantId);
                        rcEv = (loaded?.Capacity, loaded?.Title ?? string.Empty);
                        rcEventCache[evGrp.Key] = rcEv;
                    }
                    if (!rcEv.Capacity.HasValue) continue;
                    var eventSoldNow = await _tiers.EventSoldCount(evGrp.Key, _tenantContext.TenantId);
                    var riderCartUnits = evGrp.Sum(t => t.Item.Quantity);
                    if (eventSoldNow + riderCartUnits > rcEv.Capacity.Value)
                        return new ApiResponses().BadRequestResult(
                            $"Only {Math.Max(0, rcEv.Capacity.Value - eventSoldNow)} spot(s) left for \"{rcEv.Title}\".");
                }
                foreach (var (rcItem, rcTier, _, _, _) in ticketItems)
                {
                    if (rcTier.LadderGroup is null && await EffectiveTierCap(rcTier) is int rcCap)
                    {
                        var soldNow = await _tiers.SoldCount(rcTier.Id);
                        if (soldNow + rcItem.Quantity > rcCap)
                            return new ApiResponses().BadRequestResult(
                                $"Tier '{rcTier.Name}' has only {Math.Max(0, rcTier.Inventory.Value - soldNow)} left.");
                    }
                    if (rcTier.Kind == "race_entry")
                    {
                        var alreadyNow = await _ticketPurchases.HasActiveRaceEntry(
                            _tenantContext.TenantId, rcTier.Id, rider.Id, rider.Email);
                        if (alreadyNow)
                            return new ApiResponses().BadRequestResult(
                                $"{rider.FirstName} is already entered in '{rcTier.Name}'.");
                    }
                }

            // The other riders' profiles: created / filled now, in one transaction, after every check has
            // passed and before any ticket row; a failure stops the sale here with nothing sold.
            var otherRiders = new Dictionary<CounterCartItem, OtherRiderLine>(ReferenceEqualityComparer.Instance);
            if (otherRiderPlans.Count > 0)
            {
                var planned = otherRiderPlans.ToList();
                List<OtherRiderSaved> saved;
                try
                {
                    saved = await _riderProfiles.Save(planned.Select(p => p.Value.Plan).ToList(), cashierId);
                }
                catch (InvalidOperationException ex)
                {
                    return new ApiResponses().BadRequestResult(ex.Message);
                }
                for (var pi = 0; pi < planned.Count; pi++)
                {
                    var (plan, pev, ptier) = planned[pi].Value;
                    // A rider from a kiosk sign-up brings the waiver they (or their guardian) signed there,
                    // when it is this same profile; their own account's signature, if any, comes first.
                    var fromKiosk = planned[pi].Key.OtherRider?.KioskSignupId is Guid ksId
                        ? kioskSignups.FirstOrDefault(k => k.Id == ksId
                            && ((k.DependentId is not null && k.DependentId == saved[pi].DependentId)
                                || (k.DependentId is null && k.UserId is not null && k.UserId == saved[pi].RiderUserId)))
                        : null;
                    otherRiders[planned[pi].Key] = new OtherRiderLine(plan,
                        new TicketRiderAtSale(plan.FirstName, plan.LastName, plan.Birthdate, saved[pi].RiderUserId, saved[pi].DependentId),
                        await OwnSignatureFor(saved[pi].RiderUserId, pev, ptier) ?? await KioskSignatureFor(fromKiosk, pev, ptier));
                }
            }

            for (var tkiIdx = 0; tkiIdx < ticketItems.Count; tkiIdx++)
            {
                var (item, tier, unitAmount, unitServiceCharge, unitTax) = ticketItems[tkiIdx];
                for (int i = 0; i < item.Quantity; i++)
                {
                    // A staff discount is spread per ROW, so each unit of this line reads its own
                    // recomputed amount, service charge and tax rather than the line's shared figures.
                    var adj = unitAdjust.TryGetValue(("event_ticket", tkiIdx, i), out var tAdj)
                        ? tAdj
                        : (Amount: unitAmount, ServiceCharge: unitServiceCharge, Tax: unitTax, Discount: 0);
                    var isVoucherUnit = voucherUnit is { } vUnit && vUnit.Entry == tkiIdx && vUnit.Unit == i;
                    if (isVoucherUnit) adj = (Amount: 0, ServiceCharge: 0, Tax: 0, Discount: voucherCents);
                    var t = new EventTicketPurchase
                    {
                        TenantId = _tenantContext.TenantId,
                        TierId = tier.Id,
                        PurchaserUserId = rider.Id,
                        AmountCents = adj.Amount,
                        ServiceChargeCents = adj.ServiceCharge,
                        TaxCents = adj.Tax,
                        DiscountCents = adj.Discount,
                        DiscountPresetId = adj.Discount > 0 && !isVoucherUnit ? staffDiscount?.Id : null,
                        DiscountLabel = isVoucherUnit ? $"Voucher {voucher!.Code}" : adj.Discount > 0 ? staffDiscount?.Name : null,
                        DiscountAuthorizedByUserId = adj.Discount > 0 && !isVoucherUnit ? discountAuthorizedBy : null,
                        TaxRateBps = admissionTax.RateBps,
                        TaxInclusive = admissionTax.PricesIncludeTax,
                        PaymentMethod = paymentMethod,
                        Status = "pending",
                        PurchaserEmail = rider.Email,
                        PurchaserName = purchaserName,
                        SoldByUserId = cashierId,
                        // Link the rider's waiver signature (when they signed one) so the check-in gate
                        // and the "who has signed" report read the same signature store as online sales.
                        // Another rider's ticket only ever carries THEIR OWN signature (or none yet).
                        WaiverSignatureId = otherRiders.TryGetValue(item, out var orp) ? orp.OwnSignatureId : waiverSignatureId,
                    };
                    // The purchaser stays the payer; another rider's ticket names them and their profile in
                    // its INSERT (the gate decides who the rider is from that identity).
                    var created = await _ticketPurchases.Create(t, orp?.Rider);
                    if (isVoucherUnit)
                    {
                        // Redeemed onto the rider it admits: another rider's own account when they
                        // have one, else the payer (a child's guardian). A failed card payment
                        // releases it again (StripePurchaseFinalizer deletes the row by source).
                        await _coupons.RecordRedemption(new Services.Repositories.Data.CouponData.CouponRedemption
                        {
                            CouponId = voucher!.Id,
                            TenantId = _tenantContext.TenantId,
                            UserId = orp?.Rider.RiderUserId ?? rider.Id,
                            SourceKind = "event_ticket",
                            SourceId = created.Id,
                            DiscountCents = voucherCents,
                            IsVoucher = true,
                        });
                    }
                    lineItems.Add(new CounterSaleLineItem
                    {
                        Kind = "event_ticket",
                        PurchaseId = created.Id,
                        RedemptionToken = created.RedemptionToken,
                        DisplayName = orp is not null ? $"{tier.Name} ({orp.Plan.FirstName} {orp.Plan.LastName})" : tier.Name,
                        Quantity = 1,
                        UnitPriceCents = tier.PriceCents,
                        LineAmountCents = adj.Amount,
                        OtherRider = orp is not null,
                        RiderName = orp is not null ? $"{orp.Plan.FirstName} {orp.Plan.LastName}" : null,
                        RiderIsMinor = orp?.Plan.IsMinor ?? false,
                    });
                    ledgerLines.Add(("event_ticket", created.Id, adj.Amount, adj.ServiceCharge));
                }
            }
            }
            finally
            {
                // Pending rows now hold the capacity; release before the (network) Stripe call.
                foreach (var capacityLock in capacityLocks) await capacityLock.DisposeAsync();
            }
            // Extras: one event_extra_purchase row per unit so each gets its own QR. Variant
            // attrs frozen on the row. 'extras' is a valid ledger source_kind (Script0099), so
            // cash extras flow through ledgerLines below and get a sale ledger row like everything
            // else; the Stripe path's ledger rows are written by the webhook finalizer instead.
            for (var exIdx = 0; exIdx < extrasItems.Count; exIdx++)
            {
                var (item, product, variant, unitAmount, unitServiceCharge, unitPriceFrozen) = extrasItems[exIdx];
                for (int i = 0; i < item.Quantity; i++)
                {
                    // As with tickets, a staff discount is spread per row, so each unit carries its own.
                    var adj = unitAdjust.TryGetValue(("extras", exIdx, i), out var xAdj)
                        ? xAdj
                        : (Amount: unitAmount, ServiceCharge: unitServiceCharge, Tax: 0, Discount: 0);
                    var ep = new EventExtraPurchase
                    {
                        TenantId = _tenantContext.TenantId,
                        EventId = item.EventId,
                        ProductId = product.Id,
                        PurchaserUserId = rider.Id,
                        PurchaserEmail = rider.Email,
                        PurchaserName = purchaserName,
                        WaiverSignatureId = product.RequiresWaiver ? waiverSignatureId : null,
                        Quantity = 1,
                        UnitPriceCentsFrozen = unitPriceFrozen,
                        AmountCents = adj.Amount,
                        ServiceChargeCents = adj.ServiceCharge,
                        DiscountCents = adj.Discount,
                        DiscountPresetId = adj.Discount > 0 ? staffDiscount?.Id : null,
                        DiscountLabel = adj.Discount > 0 ? staffDiscount?.Name : null,
                        DiscountAuthorizedByUserId = adj.Discount > 0 ? discountAuthorizedBy : null,
                        Status = "pending",
                        PaymentMethod = paymentMethod,
                        VariantId = variant?.Id,
                        SizeAtPurchase = variant?.Size,
                        ColorAtPurchase = variant?.Color,
                        GenderAtPurchase = variant?.Gender,
                        SoldByUserId = cashierId,
                    };
                    var created = await _extras.CreatePurchase(ep);
                    var attrs = variant != null
                        ? new[] { variant.Size, variant.Color, variant.Gender }
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .ToArray()
                        : Array.Empty<string?>();
                    var displayName = attrs.Length > 0
                        ? $"{product.Name} ({string.Join(" / ", attrs)})"
                        : product.Name;
                    lineItems.Add(new CounterSaleLineItem
                    {
                        Kind = "extras",
                        PurchaseId = created.Id,
                        RedemptionToken = created.RedemptionToken,
                        DisplayName = displayName,
                        Quantity = 1,
                        UnitPriceCents = unitPriceFrozen,
                        LineAmountCents = adj.Amount,
                    });
                    ledgerLines.Add(("extras", created.Id, adj.Amount, adj.ServiceCharge));
                }
            }
            // Lesson bike rentals: one shop_rental per cart line, reserved for the lesson window
            // (window overlap holds the capacity), with serialized units assigned on the lines.
            // Ledger gross = fee only; the deposit is recorded on the rental, not charged.
            for (var rIdx = 0; rIdx < rentalItems.Count; rIdx++)
            {
                var r = rentalItems[rIdx];
                var bikeLabel = string.Join(" / ", new[] { r.Bike.Size, r.Bike.Color, r.Bike.Gender }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                var rentalLines = new List<Services.Repositories.Data.BikeShopData.ShopRentalLine>();
                if (r.Bike.TrackingKind == "serialized")
                {
                    rentalLines.AddRange(r.PickedUnits.Select(uid => new Services.Repositories.Data.BikeShopData.ShopRentalLine
                    {
                        VariantId = r.Bike.VariantId, ItemId = uid, Quantity = 1,
                        NameSnapshot = r.Bike.ProductName,
                        VariantLabel = string.IsNullOrEmpty(bikeLabel) ? null : bikeLabel,
                        DailyRateCentsFrozen = r.FrozenRate, DepositCentsFrozen = r.Bike.DepositCents,
                        LineAmountCents = r.FrozenRate,
                    }));
                }
                else
                {
                    rentalLines.Add(new Services.Repositories.Data.BikeShopData.ShopRentalLine
                    {
                        VariantId = r.Bike.VariantId, Quantity = r.Quantity,
                        NameSnapshot = r.Bike.ProductName,
                        VariantLabel = string.IsNullOrEmpty(bikeLabel) ? null : bikeLabel,
                        DailyRateCentsFrozen = r.FrozenRate, DepositCentsFrozen = r.Bike.DepositCents,
                        LineAmountCents = r.FeeCents,
                    });
                }
                // r.FeeCents is already net of any staff discount, so the rental's own lines have to
                // come down with it — otherwise the header would disagree with the sum of its lines.
                if (rentalDiscounts[rIdx] > 0 && rentalLines.Count > 0)
                {
                    var lineSpread = Services.Discounts.DiscountSpread.Across(
                        rentalLines.Select(l => l.LineAmountCents).ToList(), rentalDiscounts[rIdx]);
                    for (var li = 0; li < rentalLines.Count; li++)
                    {
                        rentalLines[li].LineAmountCents =
                            Math.Max(0, rentalLines[li].LineAmountCents - lineSpread[li]);
                    }
                }
                var (rid, rToken) = await _shop.CreateRental(new Services.Repositories.Data.BikeShopData.ShopRental
                {
                    TenantId = _tenantContext.TenantId,
                    RenterUserId = rider.Id,
                    RenterName = purchaserName,
                    RenterEmail = rider.Email,
                    WaiverSignatureId = waiverSignatureId,
                    StartsAt = r.StartsAtUtc,
                    EndsAt = r.EndsAtUtc,
                    Status = "pending",
                    AmountCents = r.FeeCents,
                    TaxCents = 0,
                    TotalCents = r.FeeCents,
                    DepositCents = r.DepositCents,
                    PaymentMethod = paymentMethod == "cash" ? "cash" : "stripe",
                    SoldByUserId = cashierId,
                    EventId = r.EventId,
                    DiscountCents = rentalDiscounts[rIdx],
                    DiscountPresetId = rentalDiscounts[rIdx] > 0 ? staffDiscount?.Id : null,
                    DiscountLabel = rentalDiscounts[rIdx] > 0 ? staffDiscount?.Name : null,
                    DiscountAuthorizedByUserId = rentalDiscounts[rIdx] > 0 ? discountAuthorizedBy : null,
                }, rentalLines);
                lineItems.Add(new CounterSaleLineItem
                {
                    Kind = "shop_rental",
                    PurchaseId = rid,
                    RedemptionToken = rToken,
                    DisplayName = $"{r.Bike.ProductName} (bike)",
                    Quantity = r.Quantity,
                    UnitPriceCents = r.FrozenRate,
                    LineAmountCents = r.FeeCents,
                });
                ledgerLines.Add(("shop_rental", rid, r.FeeCents, r.CashCutCents));

                // The size the bike is set up for, frozen on the rental; typed numbers also go on the profile.
                var (sizedH, sizedW, sizedTyped) = rentalMeasurements[rIdx];
                await _measurements.SnapshotOnShopRental(rid, _tenantContext.TenantId, sizedH, sizedW);
                if (sizedTyped) await _measurements.SaveForUser(rider.Id, _tenantContext.TenantId, sizedH, sizedW);
            }

            // Membership: one row per sale, frozen pricing + duration.
            if (membershipItem.HasValue)
            {
                var (item, priceCents, serviceCharge) = membershipItem.Value;
                var now = DateTime.UtcNow;
                DateTime? validTo = tenant.MembershipDurationKind == "yearly" ? now.AddDays(365) : (DateTime?)null;
                var purchase = new MembershipPurchase
                {
                    TenantId = tenant.Id,
                    UserId = rider.Id,
                    NameAtPurchase = tenant.MembershipName,
                    // PriceCents stays the list price; AmountCents is what was actually charged, so a
                    // discounted membership still records what it would have cost.
                    PriceCents = priceCents,
                    DurationKind = tenant.MembershipDurationKind,
                    ValidFromUtc = now,
                    ValidToUtc = validTo,
                    AmountCents = membershipAmountCents,
                    ServiceChargeCents = membershipServiceChargeCents,
                    DiscountCents = membershipDiscountCents,
                    DiscountPresetId = membershipDiscountCents > 0 ? staffDiscount?.Id : null,
                    DiscountLabel = membershipDiscountCents > 0 ? staffDiscount?.Name : null,
                    DiscountAuthorizedByUserId = membershipDiscountCents > 0 ? discountAuthorizedBy : null,
                    Status = "pending",
                    PaymentMethod = paymentMethod,
                    SoldByUserId = cashierId,
                };
                purchase.Id = await _memberships.Create(purchase);
                lineItems.Add(new CounterSaleLineItem
                {
                    Kind = "membership",
                    PurchaseId = purchase.Id,
                    RedemptionToken = Guid.Empty,        // no QR for memberships
                    DisplayName = tenant.MembershipName,
                    Quantity = 1,
                    UnitPriceCents = priceCents,
                    LineAmountCents = membershipAmountCents,
                });
                ledgerLines.Add(("membership", purchase.Id, membershipAmountCents, membershipServiceChargeCents));
            }

            // Season passes: one row per unit so each carries its own QR and its own holder. Created
            // deliberately INCOMPLETE — no holder, no photo, no waiver — exactly as the online flow
            // does, because the absence of a photo is what stops the gate admitting an unregistered
            // pass. The rider finishes registration from their account; the counter UI says so.
            for (var spIdx = 0; spIdx < seasonPassItems.Count; spIdx++)
            {
                var (item, product, unitAmount, unitServiceCharge) = seasonPassItems[spIdx];
                for (var i = 0; i < item.Quantity; i++)
                {
                    var adj = unitAdjust.TryGetValue(("season_pass", spIdx, i), out var spAdj)
                        ? spAdj
                        : (Amount: unitAmount, ServiceCharge: unitServiceCharge, Tax: 0, Discount: 0);
                    var passPurchase = new SeasonPassPurchase
                    {
                        TenantId = _tenantContext.TenantId,
                        PurchaserUserId = rider.Id,
                        ProductId = product.Id,
                        AmountCents = adj.Amount,
                        ServiceChargeCents = adj.ServiceCharge,
                        PaymentMethod = paymentMethod,
                        Status = "pending",
                        PurchaserEmail = rider.Email,
                        PurchaserName = purchaserName,
                        ValidFromDate = product.ValidFromDate,
                        ValidToDate = product.ValidToDate,
                        // Only a credits pass carries a balance; an unlimited or day-of-week pass
                        // must stay NULL or the gate would decrement a counter it doesn't use.
                        CreditsRemaining = product.Kind == "credits" ? product.TotalCredits : null,
                        SoldByUserId = cashierId,
                        DiscountCents = adj.Discount,
                        DiscountPresetId = adj.Discount > 0 ? staffDiscount?.Id : null,
                        DiscountLabel = adj.Discount > 0 ? staffDiscount?.Name : null,
                        DiscountAuthorizedByUserId = adj.Discount > 0 ? discountAuthorizedBy : null,
                    };
                    var (spId, spToken) = await _passes.CreatePurchase(passPurchase);
                    lineItems.Add(new CounterSaleLineItem
                    {
                        Kind = "season_pass",
                        PurchaseId = spId,
                        RedemptionToken = spToken,
                        DisplayName = product.Name,
                        Quantity = 1,
                        UnitPriceCents = product.PriceCents,
                        LineAmountCents = adj.Amount,
                    });
                    ledgerLines.Add(("season_pass", spId, adj.Amount, adj.ServiceCharge));
                }
            }

            // The kiosk sign-ups this sale serves count as handled only once it is paid: a cash or free sale
            // right below; a card sale when the record it sold is paid (its ticket, else its season pass, else its
            // membership: the payment webhook flips it, and the gate list reads it). A declined card leaves them waiting.
            var kioskIds = kioskSignups.Select(k => k.Id).ToList();
            var kioskSaleRef = lineItems.Count > 0 ? $"counter:{lineItems[0].PurchaseId:D}" : "counter";
            var kioskTicket = lineItems.FirstOrDefault(l => l.Kind == "event_ticket");
            var kioskPass = kioskTicket is null ? lineItems.FirstOrDefault(l => l.Kind == "season_pass") : null;
            var kioskMembership = kioskTicket is null && kioskPass is null ? lineItems.FirstOrDefault(l => l.Kind == "membership") : null;
            if (kioskIds.Count > 0 && (kioskTicket ?? kioskPass ?? kioskMembership) is not null)
                await _kiosks.SetPendingSale(_tenantContext.TenantId, kioskIds, kioskTicket?.PurchaseId, kioskPass?.PurchaseId,
                    kioskMembership?.PurchaseId, cashierId, kioskSaleRef);

            // Record the giveaway now the rows exist, and deliberately before payment: an override
            // that a manager authorised is worth logging whether or not the card went through, and a
            // declined card is not a reason to lose the record of who approved what.
            if (staffDiscount is not null && staffDiscountCents > 0)
            {
                await _audit.Log(
                    "counter.discount_applied",
                    $"Applied \"{staffDiscount.Name}\" at the counter, taking off ${staffDiscountCents / 100m:0.00}",
                    targetKind: "user",
                    targetId: rider.Id,
                    tenantId: _tenantContext.TenantId,
                    metadata: new
                    {
                        discountName = staffDiscount.Name,
                        discountPresetId = staffDiscount.Id,
                        discountCents = staffDiscountCents,
                        cartTotalCents = totalCents,
                        requiredManager = staffDiscount.RequiresManager,
                        authorizedByUserId = discountAuthorizedBy,
                        purchaseIds = lineItems.Select(l => l.PurchaseId).ToArray(),
                    });
            }

            // ── Store credit tender (Script0195): the cashier looked the account up; verify it,
            // cap at balance + total, and debit through a tender row the whole checkout anchors
            // on. Per-line ledger entries stay untouched; one balancing entry nets the books.
            var creditApplied = 0;
            Guid? creditTenderId = null;
            if (request.CreditAccountId is not null && request.CreditCents > 0 && totalCents > 0)
            {
                var creditAccount = await _credit.GetAccount(request.CreditAccountId.Value, _tenantContext.TenantId);
                if (creditAccount is null)
                    return new ApiResponses().BadRequestResult("That store credit account no longer exists. Look it up again.");
                var toApply = Math.Min(Math.Min(request.CreditCents, creditAccount.BalanceCents), totalCents);
                var wouldBeDue = totalCents - toApply;
                if (paymentMethod != "cash" && toApply > 0 && wouldBeDue > 0 && wouldBeDue < 50)
                    return new ApiResponses().BadRequestResult(
                        "Less than 50 cents would be left for the card after credit. Take the remainder as cash.");
                if (toApply > 0)
                {
                    creditTenderId = await _credit.TryCreateCheckoutTender(
                        _tenantContext.TenantId, creditAccount.Id, toApply, "counter");
                    if (creditTenderId is null)
                        return new ApiResponses().BadRequestResult(
                            "The store credit balance changed while ringing up. Look the customer up again.");
                    creditApplied = toApply;
                }
            }
            var dueCents = totalCents - creditApplied;

            // Books the tender's balancing entry for paths that settle right now (cash, or credit
            // covering everything); card checkouts book it from the payment webhook instead.
            async Task BookTenderNow()
            {
                if (creditTenderId is null) return;
                await _finalizer.BookCreditTenderEntry(new Services.Repositories.Data.CreditData.CheckoutCreditTender
                {
                    Id = creditTenderId.Value,
                    TenantId = _tenantContext.TenantId,
                    CreditAppliedCents = creditApplied,
                }, reduceNet: false);
            }

            // Cash sale: tenant collected the rider's payment directly. We mark every row paid,
            // write a ledger entry per line with negative net_to_tenant equal to the service
            // charge (tenant owes the platform that amount), and short-circuit Stripe. A sale
            // fully covered by store credit settles the same way (nothing left to charge).
            if (paymentMethod == "cash" || (creditApplied > 0 && dueCents == 0))
            {
                var occurredAt = DateTime.UtcNow;
                foreach (var (kind, purchaseId, gross, serviceCharge) in ledgerLines)
                {
                    if (kind == "event_ticket") await _ticketPurchases.UpdateStatus(purchaseId, "paid");
                    else if (kind == "membership") await _memberships.UpdateStatus(purchaseId, "paid");
                    else if (kind == "extras") await _extras.UpdateStatus(purchaseId, "paid");
                    else if (kind == "season_pass") await _passes.UpdatePurchaseStatus(purchaseId, "paid");
                    else if (kind == "shop_rental")
                    {
                        if (await _shop.TryMarkRentalPaid(purchaseId, _tenantContext.TenantId))
                            await _shop.SetRentalOrderNumber(purchaseId, await _shop.NextOrderNumber(_tenantContext.TenantId));
                    }
                    try
                    {
                        await _ledger.Insert(new TenantLedgerEntry
                        {
                            TenantId = _tenantContext.TenantId,
                            EntryKind = "sale",
                            SourceKind = kind,
                            SourceId = purchaseId,
                            OccurredAtUtc = occurredAt,
                            GrossCents = gross,
                            StripeFeeCents = 0,
                            RidepassCutCents = serviceCharge,
                            NetToTenantCents = -serviceCharge,
                            PaymentMethod = "cash",
                            SoldByUserId = cashierId,
                            Memo = "Cash sale, tenant owes service charge",
                        });
                    }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505") { /* idempotent */ }
                }
                await BookTenderNow();
                if (kioskIds.Count > 0) await _kiosks.MarkHandled(_tenantContext.TenantId, kioskIds, cashierId, kioskSaleRef);

                // A cash sale at the counter never touches Stripe, so nothing else would email the
                // rider. They still want the entry in their inbox and on their account.
                await SendCounterConfirmations(lineItems, rider.Email, purchaserName);

                return new ApiResponses().OkResult(new CounterSaleResponse
                {
                    ClientSecret = string.Empty,
                    TotalAmountCents = totalCents,
                    TaxCents = ticketTaxCents,
                    CreditAppliedCents = creditApplied,
                    DueCents = dueCents,
                    LineItems = lineItems,
                });
            }

            // Free-cart fast path: a staff discount
            // (Script0251) large enough to take the whole cart to nothing.
            if (totalCents == 0)
            {
                foreach (var li in lineItems)
                {
                    if (li.Kind == "event_ticket") await _ticketPurchases.UpdateStatus(li.PurchaseId, "paid");
                    else if (li.Kind == "extras") await _extras.UpdateStatus(li.PurchaseId, "paid");
                    else if (li.Kind == "membership") await _memberships.UpdateStatus(li.PurchaseId, "paid");
                    else if (li.Kind == "season_pass") await _passes.UpdatePurchaseStatus(li.PurchaseId, "paid");
                    else if (li.Kind == "shop_rental")
                    {
                        if (await _shop.TryMarkRentalPaid(li.PurchaseId, _tenantContext.TenantId))
                            await _shop.SetRentalOrderNumber(li.PurchaseId, await _shop.NextOrderNumber(_tenantContext.TenantId));
                    }
                    // 'extras' is a valid ledger source_kind (Script0099), so the free path records a
                    // $0 sale row for every line, just like the cash and Stripe paths.
                    try
                    {
                        await _ledger.Insert(new TenantLedgerEntry
                        {
                            TenantId = _tenantContext.TenantId,
                            EntryKind = "sale",
                            SourceKind = li.Kind,
                            SourceId = li.PurchaseId,
                            OccurredAtUtc = DateTime.UtcNow,
                            GrossCents = 0,
                            StripeFeeCents = 0,
                            RidepassCutCents = 0,
                            NetToTenantCents = 0,
                            PaymentMethod = "voucher",
                            // 'voucher' stays as the ledger's long-standing vocabulary for a
                            // zero-charge sale; only the memo, which named a removed feature, changes.
                            Memo = "Free purchase (no charge)",
                        });
                    }
                    catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505") { /* idempotent */ }
                }

                if (kioskIds.Count > 0) await _kiosks.MarkHandled(_tenantContext.TenantId, kioskIds, cashierId, kioskSaleRef);

                // Free at the counter is still an admission: same email, same QR.
                await SendCounterConfirmations(lineItems, rider.Email, purchaserName);

                return new ApiResponses().OkResult(new CounterSaleResponse
                {
                    ClientSecret = string.Empty,
                    TotalAmountCents = 0,
                    LineItems = lineItems,
                });
            }

            var metadata = new Dictionary<string, string>
            {
                ["tenant_id"] = _tenantContext.TenantId.ToString(),
                ["rider_id"] = rider.Id.ToString(),
                ["sale_kind"] = "counter",
                ["item_count"] = lineItems.Count.ToString(),
            };
            if (cashierId.HasValue) metadata["sold_by_user_id"] = cashierId.Value.ToString();

            // Direct-charge tenants run the sale on their own connected account (card-present or
            // online); our service fee (summed across line items) rides as the application fee.
            ChargePlan chargePlan;
            try
            {
                chargePlan = _chargeRouter.Plan(_tenantContext.Tenant, ledgerLines.Sum(l => (long)l.ServiceCharge), dueCents);
            }
            catch (InvalidOperationException ex)
            {
                if (creditTenderId is not null)
                    await _credit.ReverseRedeem(_tenantContext.TenantId, "credit_tender", creditTenderId.Value, "payment could not start");
                return new ApiResponses().BadRequestResult(ex.Message);
            }

            // Tap to Pay: identical cart and identical PI-id-keyed webhook fulfillment, but a
            // card_present PaymentIntent scoped to the tenant's Terminal Location so the mobile
            // SDK can collect it. In direct mode the Location lives on the connected account.
            string? terminalLocationId = null;
            if (cardPresent)
            {
                terminalLocationId = await EnsureTerminalLocation(chargePlan.ConnectedAccountId, ct);
                if (terminalLocationId is null)
                {
                    return new ApiResponses().BadRequestResult(
                        "Cannot provision a Stripe Terminal Location for this tenant — fill in the tenant's address (line, city, country, postal code) under Settings first.");
                }
            }

            PaymentIntentCreated intent;
            try
            {
                intent = cardPresent
                    ? await _payments.CreateCardPresentPaymentIntentAsync(
                        amountCents: dueCents,
                        currency: "usd",
                        locationId: terminalLocationId!,
                        metadata: metadata,
                        receiptEmail: rider.Email,
                        connectedAccountId: chargePlan.ConnectedAccountId,
                        applicationFeeCents: chargePlan.ApplicationFeeCents,
                        ct: ct)
                    : await _payments.CreatePaymentIntentAsync(
                        amountCents: dueCents,
                        currency: "usd",
                        metadata: metadata,
                        receiptEmail: rider.Email,
                        connectedAccountId: chargePlan.ConnectedAccountId,
                        applicationFeeCents: chargePlan.ApplicationFeeCents,
                        ct: ct);
            }
            catch (InvalidOperationException ex)
            {
                if (creditTenderId is not null)
                    await _credit.ReverseRedeem(_tenantContext.TenantId, "credit_tender", creditTenderId.Value, "payment could not start");
                return new ApiResponses().BadRequestResult(ex.Message);
            }
            if (creditTenderId is not null)
                await _credit.SetCheckoutTenderPaymentIntent(creditTenderId.Value, _tenantContext.TenantId, intent.IntentId);

            // Stamp the same PaymentIntent id onto every line item so the webhook can finalize them
            // all, and (for a direct charge) snapshot the connected account on each so refunds route
            // to the right account.
            foreach (var li in lineItems)
            {
                switch (li.Kind)
                {
                    case "event_ticket":
                        await _ticketPurchases.SetStripePaymentIntentId(li.PurchaseId, intent.IntentId);
                        if (chargePlan.IsDirect)
                            await _ticketPurchases.MarkDirectCharge(li.PurchaseId, _tenantContext.TenantId, chargePlan.ConnectedAccountId!);
                        break;
                    case "extras":
                        await _extras.SetPaymentIntentId(li.PurchaseId, intent.IntentId);
                        if (chargePlan.IsDirect)
                            await _extras.MarkDirectCharge(li.PurchaseId, _tenantContext.TenantId, chargePlan.ConnectedAccountId!);
                        break;
                    case "membership":
                        await _memberships.SetStripePaymentIntentId(li.PurchaseId, intent.IntentId);
                        if (chargePlan.IsDirect)
                            await _memberships.MarkDirectCharge(li.PurchaseId, _tenantContext.TenantId, chargePlan.ConnectedAccountId!);
                        break;
                    case "shop_rental":
                        await _shop.SetRentalPaymentIntent(li.PurchaseId, intent.IntentId);
                        if (chargePlan.IsDirect)
                            await _shop.MarkRentalDirectCharge(li.PurchaseId, _tenantContext.TenantId, chargePlan.ConnectedAccountId!);
                        break;
                    case "season_pass":
                        // Stamping the PI id is all the card path needs: the webhook finalizer sweeps
                        // every row pointing at this PaymentIntent regardless of kind, and handles the
                        // status flip, the ledger entry and the per-pass email itself.
                        await _passes.SetPurchaseStripePaymentIntentId(li.PurchaseId, intent.IntentId);
                        if (chargePlan.IsDirect)
                            await _passes.MarkPurchaseDirectCharge(li.PurchaseId, _tenantContext.TenantId, chargePlan.ConnectedAccountId!);
                        break;
                }
            }

            return new ApiResponses().OkResult(new CounterSaleResponse
            {
                ClientSecret = intent.ClientSecret,
                TotalAmountCents = totalCents,
                TaxCents = ticketTaxCents,
                CreditAppliedCents = creditApplied,
                DueCents = dueCents,
                LineItems = lineItems,
                TerminalLocationId = terminalLocationId,
            });
        }

        /// <summary>An "another rider" line once its profiles are saved: the plan, the ticket's rider columns,
        /// and the rider's own still-valid signature for the ticket's document, if they have one.</summary>
        private sealed record OtherRiderLine(OtherRiderPlan Plan, TicketRiderAtSale Rider, Guid? OwnSignatureId);

        /// <summary>
        /// The rider's own account signature for the document the gate will require on this ticket (the
        /// event's pinned version for the audience, else the active waiver), when it is theirs and still
        /// valid for them (not a minor-era one now they are 18). The gate judges the rest. Never the payer's.
        /// </summary>
        private async Task<Guid?> OwnSignatureFor(Guid? riderUserId,
            Services.Repositories.Data.EventData.Event ev, EventTicketTier tier)
        {
            if (riderUserId is not Guid uid) return null;
            var tenantId = _tenantContext.TenantId;
            var account = Services.Riders.BuyerAccounts.ForTenant(await _users.GetById(uid), tenantId);
            if (account is null) return null;
            var spectator = tier.Audience == "spectator";
            var required = spectator ? ev.RequiresSpectatorWaiver : ev.RequiresRiderWaiver;
            if (!required) return null;
            var doc = (spectator ? ev.SpectatorWaiverId : ev.RacerWaiverId) ?? (await _waivers.GetActive(tenantId))?.Id;
            if (doc is not Guid docId) return null;
            var sig = await _waivers.GetSignature(account.Id, docId);
            return sig is not null && sig.TenantId == tenantId
                && !AccountWaiverStatus.IsMinorEraForAdult(account, sig, _tenantContext.Tenant.Timezone, DateTime.UtcNow)
                ? sig.Id : null;
        }

        /// <summary>
        /// The waiver a kiosk sign-up carried, for this ticket only when it is exactly what the gate will
        /// require: a rider ticket, at an event that requires the rider waiver, whose required document (the
        /// event's pinned version, else the active waiver, still in force) is the one signed at the kiosk.
        /// Otherwise null: the ticket stays unsigned so the counter or the gate asks for the right waiver.
        /// </summary>
        private async Task<Guid?> KioskSignatureFor(Services.Repositories.Data.KioskData.KioskSignup? signup,
            Services.Repositories.Data.EventData.Event ev, EventTicketTier tier)
        {
            if (signup?.SignatureId is not Guid sigId) return null;
            if (tier.Audience != "rider" || !ev.RequiresRiderWaiver) return null;
            var tenantId = _tenantContext.TenantId;
            var docId = ev.RacerWaiverId ?? (await _waivers.GetActive(tenantId))?.Id;
            if (docId is not Guid required) return null;
            var doc = await _waivers.GetById(required, tenantId);
            if (doc is null || (doc.ExpiresAt is { } exp && exp <= DateTime.UtcNow)) return null;
            var sig = await _waivers.GetSignatureById(sigId, tenantId);
            return sig is not null && sig.TenantId == tenantId && sig.WaiverId == required ? sig.Id : null;
        }

        private static (int amountCents, int serviceChargeCents) ComputeWithServiceCharge(
            int unitPriceCents, int quantity, int tenantServiceChargeBps, int riderPaidBps)
        {
            var serviceChargePerUnit = (int)((long)unitPriceCents * tenantServiceChargeBps / 10_000L);
            var riderPortionPerUnit = (int)((long)serviceChargePerUnit * riderPaidBps / 10_000L);
            var amount = (unitPriceCents + riderPortionPerUnit) * quantity;
            var serviceCharge = serviceChargePerUnit * quantity;
            return (amount, serviceCharge);
        }

        // ── Stripe Terminal (tap-to-pay) for the RidePassCashier mobile app ─────
        // The mobile SDK needs (1) a connection token to authenticate and (2) a
        // Location id to scope reader discovery. We lazily provision the Location
        // the first time a cashier opens the app at this tenant, using the
        // tenant's address fields as the Stripe Location address.

        [HttpPost("Terminal/ConnectionToken")]
        public async Task<IActionResult> CreateTerminalConnectionToken(CancellationToken ct)
        {
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (_tenantContext.Tenant.IsFinix)
                return new ApiResponses().BadRequestResult(FinixPaymentProvider.StripeOnlyMessage);
            // Direct mode: the token + Location must live on the tenant's connected account so the
            // SDK collects card-present payments there.
            if (_tenantContext.Tenant.IsStripeDirectWithoutAccount)
            {
                return new ApiResponses().BadRequestResult(
                    "This track is set to charge on its own Stripe account but hasn't connected one yet. Connect it in Settings before taking card-present payments.");
            }
            var connectedAccountId = DirectConnectedAccountId();
            var locationId = await EnsureTerminalLocation(connectedAccountId, ct);
            if (locationId is null)
            {
                return new ApiResponses().BadRequestResult(
                    "Cannot provision a Stripe Terminal Location for this tenant — fill in the tenant's address (line, city, country, postal code) under Settings first.");
            }
            string secret;
            try
            {
                secret = await _payments.CreateTerminalConnectionTokenAsync(locationId, connectedAccountId, ct: ct);
            }
            catch (InvalidOperationException ex)
            {
                return new ApiResponses().BadRequestResult(ex.Message);
            }
            return new ApiResponses().OkResult(new TerminalConnectionTokenResponse
            {
                Secret = secret,
                LocationId = locationId,
            });
        }

        // Minimal card-present PI for the validation milestone — takes an amount
        // and an optional receipt email, creates a PI the mobile SDK can collect
        // and confirm. The full cart-validating endpoint (mirroring CreateSale's
        // gates) lands in v1.5 alongside the mobile cashier UX.
        //
        // This charges an arbitrary amount and writes NO purchase or ledger row, so any money it
        // collects is invisible to sales/refunds/reconciliation. It must never be reachable in
        // production: gate it behind Features:CardPresentTestCharge (default off). Remove the gate
        // when the v1.5 cart-validating endpoint that records a sale replaces it.
        [HttpPost("Terminal/PaymentIntent")]
        public async Task<IActionResult> CreateCardPresentPaymentIntent(
            [FromBody] CardPresentTestChargeRequest req, CancellationToken ct)
        {
            if (!_config.GetValue<bool>("Features:CardPresentTestCharge"))
                return new ApiResponses().BadRequestResult("Card-present test charges are not enabled.");
            if (!_tenantContext.IsResolved) return new ApiResponses().BadRequestResult("No tenant resolved.");
            if (_tenantContext.Tenant.IsFinix)
                return new ApiResponses().BadRequestResult(FinixPaymentProvider.StripeOnlyMessage);
            if (req.AmountCents < 50) return new ApiResponses().BadRequestResult("Amount must be at least 50 cents.");

            if (_tenantContext.Tenant.IsStripeDirectWithoutAccount)
            {
                return new ApiResponses().BadRequestResult(
                    "This track is set to charge on its own Stripe account but hasn't connected one yet.");
            }
            var connectedAccountId = DirectConnectedAccountId();
            var locationId = await EnsureTerminalLocation(connectedAccountId, ct);
            if (locationId is null)
            {
                return new ApiResponses().BadRequestResult(
                    "Cannot provision a Stripe Terminal Location for this tenant — fill in the tenant's address first.");
            }

            var metadata = new Dictionary<string, string>
            {
                ["tenant_id"] = _tenantContext.TenantId.ToString(),
                ["sale_kind"] = "card_present_test",
            };
            if (Guid.TryParse(User.FindFirst("UserId")?.Value, out var staffId))
            {
                metadata["sold_by_user_id"] = staffId.ToString();
            }

            PaymentIntentCreated intent;
            try
            {
                // A standalone validation charge has no cart/service charge, so no application fee.
                intent = await _payments.CreateCardPresentPaymentIntentAsync(
                    amountCents: req.AmountCents,
                    currency: "usd",
                    locationId: locationId,
                    metadata: metadata,
                    receiptEmail: string.IsNullOrWhiteSpace(req.ReceiptEmail) ? null : req.ReceiptEmail.Trim(),
                    connectedAccountId: connectedAccountId,
                    ct: ct);
            }
            catch (InvalidOperationException ex)
            {
                return new ApiResponses().BadRequestResult(ex.Message);
            }
            return new ApiResponses().OkResult(new
            {
                paymentIntentId = intent.IntentId,
                clientSecret = intent.ClientSecret,
                amountCents = req.AmountCents,
            });
        }

        // Returns the existing Terminal Location id, or provisions one from the
        // tenant's address fields and persists it. Idempotent — repeated calls
        // for an already-provisioned tenant just return the stored id.
        // The connected account a 'direct' tenant's card-present sales run on (null = platform mode).
        // Card-present direct charges require the Terminal Location, connection token, and PI to all
        // live on this account. For a Finix tenant this is the approved Finix merchant (Stripe reader
        // endpoints refuse a Finix tenant before they get here).
        private string? DirectConnectedAccountId()
            => _tenantContext.Tenant.MerchantOfRecordAccountId;

        // Returns the Terminal Location id for the given account (the tenant's connected account in
        // 'direct' mode, else the platform account), provisioning + persisting it from the tenant's
        // address on first use. Returns null when the address is incomplete. Idempotent.
        private async Task<string?> EnsureTerminalLocation(string? connectedAccountId, CancellationToken ct)
        {
            var tenant = _tenantContext.Tenant;
            var direct = !string.IsNullOrEmpty(connectedAccountId);
            var existing = direct ? tenant.StripeConnectedTerminalLocationId : tenant.StripeTerminalLocationId;
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }
            // Need enough address to satisfy Stripe's Location requirements.
            if (string.IsNullOrWhiteSpace(tenant.AddressLine)
                || string.IsNullOrWhiteSpace(tenant.City)
                || string.IsNullOrWhiteSpace(tenant.Country)
                || string.IsNullOrWhiteSpace(tenant.PostalCode))
            {
                return null;
            }
            string locationId;
            try
            {
                locationId = await _payments.CreateTerminalLocationAsync(
                    tenant.DisplayName,
                    new TerminalLocationAddress(
                        Line1: tenant.AddressLine,
                        City: tenant.City,
                        Country: tenant.Country,
                        PostalCode: tenant.PostalCode,
                        State: tenant.Region),
                    connectedAccountId,
                    ct);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            if (direct) await _tenants.SetStripeConnectedTerminalLocationId(_tenantContext.TenantId, locationId);
            else await _tenants.SetStripeTerminalLocationId(_tenantContext.TenantId, locationId);
            return locationId;
        }

        // Confirmation for the counter paths that settle without Stripe (cash, and a discount that
        // zeroes the cart). Card sales are confirmed off the webhook instead, so they don't come
        // through here and can't double-send. Event tickets carry the order; a cart of only add-ons
        // still confirms, so a walk-up spectator gate fee reaches the buyer's inbox.
        private async Task SendCounterConfirmations(List<CounterSaleLineItem> lineItems,
            string riderEmail, string riderName)
        {
            // Season passes first and unconditionally. They are not part of an event order, so the
            // ticket/add-on early-return below (deliberate: a ticket email already lists its add-ons)
            // must not swallow them. One email per pass, because each carries its own QR.
            foreach (var pass in lineItems.Where(l => l.Kind == "season_pass"))
            {
                await _purchaseEmails.SendAsync(_tenantContext.TenantId, riderEmail, riderName,
                    pass.RedemptionToken, "season_pass", pass.LineAmountCents, validOnDate: null,
                    isGuest: false);
            }

            var ticketIds = lineItems.Where(l => l.Kind == "event_ticket").Select(l => l.PurchaseId).ToList();
            if (ticketIds.Count > 0)
            {
                await _orderConfirmations.SendForTickets(_tenantContext.TenantId, ticketIds);
                return;
            }
            var extraIds = lineItems.Where(l => l.Kind == "extras").Select(l => l.PurchaseId).ToList();
            if (extraIds.Count > 0)
            {
                await _orderConfirmations.SendForExtras(_tenantContext.TenantId, extraIds);
            }
        }

        // Effective cap on a training group: the group's own inventory and its coach's
        // per-session limit both apply, so the real ceiling is whichever is lower. Either may be
        // absent (a coach is optional, and so is inventory); null means genuinely uncapped.
        private async Task<int?> EffectiveTierCap(Services.Repositories.Data.PaymentData.EventTicketTier tier)
        {
            int? coachCap = null;
            if (tier.InstructorId is Guid coachId)
            {
                var coach = await _instructors.Get(coachId, _tenantContext.TenantId);
                coachCap = coach?.MaxStudentsPerSession;
            }
            if (tier.Inventory is null) return coachCap;
            if (coachCap is null) return tier.Inventory;
            return Math.Min(tier.Inventory.Value, coachCap.Value);
        }

    }

    public class CardPresentTestChargeRequest
    {
        public int AmountCents { get; set; } = 100;
        public string? ReceiptEmail { get; set; }

    }
}
