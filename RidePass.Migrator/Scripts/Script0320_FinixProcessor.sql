-- Finix becomes the default card processor for NEW tenants, with Stripe kept as a per-tenant fallback.
--
-- tenant.payment_processor ('stripe' | 'finix') decides which processor a tenant's new card payments go
-- to. New tenants are created on Finix, so the column default is 'finix'. Tenants that already exist
-- when this script runs are backfilled to 'stripe' on purpose (all but Highland, see step 1): they may be taking cards through the
-- Stripe platform account today and have no Finix merchant yet, so flipping them would stop their card
-- sales. A super admin switches each one to Finix once its Finix merchant is approved. The column is
-- added nullable with no default first so the backfill can tell old rows from new ones; the backfill is
-- deliberately over every existing row and is rerunnable because it only touches rows WHERE
-- payment_processor IS NULL (after the first run there are none, since the column is then NOT NULL with
-- a default). Old deployed code never names the new columns, and its tenant INSERT picks up the default.
--
-- The finix_* tenant columns link a tenant to its Finix identity, merchant and hosted onboarding form,
-- and record which Finix environment (sandbox or live) those ids belong to, so sandbox ids can never be
-- used against the live API.
--
-- finix_payment_intent exists because Finix has no "create an intent, confirm it from the browser with a
-- client secret" object: a Finix sale is one synchronous server call made after the card is tokenized.
-- The local row (id 'fpi_' + 32 hex) gives the existing two-step checkout flow something to hang on, is
-- stored in the same columns that hold Stripe pi_ ids today, and maps to the Finix transfer (TR...) and
-- authorization (AU...) ids. Its status uses the Stripe words so the reconciler needs no change.
--
-- finix_refund records each reversal of a Finix payment. send_started_at is the send lease: while a
-- refund's outcome is unknown, only the request holding the lease may send it to Finix, and nothing is
-- resent until a quiet period after the last send. fee_credit_cents is the platform fee RidePass owes
-- back to the tenant, because Finix does not return a supplemental fee on a refund.
--
-- finix_webhook_event has NO tenant_id on purpose: it is a platform-level delivery log keyed by the
-- Finix event id and used only to deduplicate webhook deliveries. It holds no tenant data.
--
-- finix_device lists the PAX terminals registered to a tenant's Finix merchant.
--
-- Rerunnable: ADD COLUMN / CREATE TABLE / CREATE INDEX IF NOT EXISTS, constraints dropped and re-created,
-- triggers dropped and re-created, backfill guarded by IS NULL.

-- 1) Processor choice. Added nullable with no default so the backfill can tell old rows from new.
ALTER TABLE tenant ADD COLUMN IF NOT EXISTS payment_processor text NULL;
-- Highland Bike Park is the one existing tenant that moves to Finix with this script (owner decision).
-- Its subdomain is 'highland' on stage and 'highland-bike-park' on production. Until its Finix merchant
-- is approved its card checkouts show the "finish payment setup" message; a super admin can switch it
-- back to Stripe. Doing this inside the IS NULL backfill keeps the script rerunnable: a later run never
-- overrides a processor a super admin has chosen since.
UPDATE tenant
   SET payment_processor = CASE WHEN lower(subdomain) IN ('highland', 'highland-bike-park') THEN 'finix' ELSE 'stripe' END
 WHERE payment_processor IS NULL;
ALTER TABLE tenant ALTER COLUMN payment_processor SET DEFAULT 'finix';
ALTER TABLE tenant ALTER COLUMN payment_processor SET NOT NULL;
ALTER TABLE tenant DROP CONSTRAINT IF EXISTS chk_tenant_payment_processor;
ALTER TABLE tenant ADD CONSTRAINT chk_tenant_payment_processor
    CHECK (payment_processor IN ('stripe', 'finix'));

-- 2) Finix merchant link for the tenant.
ALTER TABLE tenant
    ADD COLUMN IF NOT EXISTS finix_identity_id          text NULL,
    ADD COLUMN IF NOT EXISTS finix_merchant_id          text NULL,
    ADD COLUMN IF NOT EXISTS finix_onboarding_state     text NULL,   -- PROVISIONING | APPROVED | REJECTED | UPDATE_REQUESTED
    ADD COLUMN IF NOT EXISTS finix_onboarding_form_id   text NULL,
    ADD COLUMN IF NOT EXISTS finix_environment          text NULL,   -- 'sandbox' | 'live': which Finix the ids belong to
    ADD COLUMN IF NOT EXISTS finix_merchant_updated_at  timestamptz NULL;
CREATE UNIQUE INDEX IF NOT EXISTS uk_tenant_finix_merchant_id
    ON tenant (finix_merchant_id) WHERE finix_merchant_id IS NOT NULL;

-- 3) Local payment intent.
CREATE TABLE IF NOT EXISTS finix_payment_intent (
    id                        text        PRIMARY KEY,                 -- 'fpi_' + 32 hex
    tenant_id                 uuid        NOT NULL REFERENCES tenant(id) ON DELETE CASCADE,
    mode                      text        NOT NULL,                    -- 'sale' | 'hold'
    amount_cents              bigint      NOT NULL,
    currency                  text        NOT NULL DEFAULT 'USD',
    supplemental_fee_cents    bigint      NOT NULL DEFAULT 0,
    merchant_id               text        NOT NULL,
    environment               text        NOT NULL,
    status                    text        NOT NULL DEFAULT 'requires_payment_method',
    client_secret             text        NOT NULL,
    receipt_email             text        NULL,
    metadata                  jsonb       NOT NULL DEFAULT '{}'::jsonb,
    buyer_identity_id         text        NULL,
    payment_instrument_id     text        NULL,
    finix_transfer_id         text        NULL,
    finix_authorization_id    text        NULL,
    attempt_count             int         NOT NULL DEFAULT 0,
    captured_cents            bigint      NOT NULL DEFAULT 0,
    refunded_cents            bigint      NOT NULL DEFAULT 0,
    card_brand                text        NULL,
    card_last4                text        NULL,
    failure_code              text        NULL,
    failure_message           text        NULL,
    device_id                 text        NULL,                        -- Finix DV... id when charged on a terminal
    processing_started_at     timestamptz NULL,
    authorization_expires_at  timestamptz NULL,
    confirmed_at              timestamptz NULL,
    created_at                timestamptz NOT NULL DEFAULT now(),
    updated_at                timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE finix_payment_intent DROP CONSTRAINT IF EXISTS chk_finix_payment_intent_mode;
ALTER TABLE finix_payment_intent ADD CONSTRAINT chk_finix_payment_intent_mode CHECK (mode IN ('sale', 'hold'));
ALTER TABLE finix_payment_intent DROP CONSTRAINT IF EXISTS chk_finix_payment_intent_status;
ALTER TABLE finix_payment_intent ADD CONSTRAINT chk_finix_payment_intent_status
    CHECK (status IN ('requires_payment_method', 'processing', 'requires_capture', 'succeeded', 'canceled'));
ALTER TABLE finix_payment_intent DROP CONSTRAINT IF EXISTS chk_finix_payment_intent_amounts;
ALTER TABLE finix_payment_intent ADD CONSTRAINT chk_finix_payment_intent_amounts
    CHECK (amount_cents > 0 AND supplemental_fee_cents >= 0 AND supplemental_fee_cents <= amount_cents
           AND captured_cents >= 0 AND refunded_cents >= 0);
CREATE INDEX IF NOT EXISTS idx_finix_payment_intent_tenant ON finix_payment_intent (tenant_id, created_at);
CREATE UNIQUE INDEX IF NOT EXISTS uk_finix_payment_intent_transfer
    ON finix_payment_intent (finix_transfer_id) WHERE finix_transfer_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS uk_finix_payment_intent_authorization
    ON finix_payment_intent (finix_authorization_id) WHERE finix_authorization_id IS NOT NULL;

-- 4) Refunds (reversals) of a Finix payment.
CREATE TABLE IF NOT EXISTS finix_refund (
    id                     uuid        PRIMARY KEY DEFAULT uuid_generate_v4(),
    tenant_id              uuid        NOT NULL REFERENCES tenant(id) ON DELETE CASCADE,
    intent_id              text        NOT NULL REFERENCES finix_payment_intent(id) ON DELETE CASCADE,
    idempotency_key        text        NOT NULL,
    amount_cents           bigint      NOT NULL,
    attempt_count          int         NOT NULL DEFAULT 1,
    finix_reversal_id      text        NULL,
    status                 text        NOT NULL DEFAULT 'pending',     -- pending | succeeded | failed
    failure_message        text        NULL,
    fee_credit_cents       bigint      NOT NULL DEFAULT 0,             -- platform fee owed back to the tenant
    fee_credit_settled_at  timestamptz NULL,
    send_started_at        timestamptz NULL,                           -- when the reversal request was last handed to Finix (the send lease)
    created_at             timestamptz NOT NULL DEFAULT now(),
    updated_at             timestamptz NOT NULL DEFAULT now()
);
-- A table created by an earlier draft of this script would lack the lease column.
ALTER TABLE finix_refund ADD COLUMN IF NOT EXISTS send_started_at timestamptz NULL;
ALTER TABLE finix_refund DROP CONSTRAINT IF EXISTS chk_finix_refund_status;
ALTER TABLE finix_refund ADD CONSTRAINT chk_finix_refund_status CHECK (status IN ('pending', 'succeeded', 'failed'));
ALTER TABLE finix_refund DROP CONSTRAINT IF EXISTS chk_finix_refund_amounts;
ALTER TABLE finix_refund ADD CONSTRAINT chk_finix_refund_amounts CHECK (amount_cents > 0 AND fee_credit_cents >= 0);
CREATE UNIQUE INDEX IF NOT EXISTS uk_finix_refund_intent_key ON finix_refund (intent_id, idempotency_key);
CREATE UNIQUE INDEX IF NOT EXISTS uk_finix_refund_reversal ON finix_refund (finix_reversal_id) WHERE finix_reversal_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_finix_refund_tenant ON finix_refund (tenant_id, created_at);

-- 5) Webhook delivery log (platform level, used for dedupe). No tenant_id by design, see the header.
CREATE TABLE IF NOT EXISTS finix_webhook_event (
    id            text        PRIMARY KEY,          -- Finix event id, or 'sha256:' + hex of the body when the event has none
    entity        text        NULL,
    event_type    text        NULL,
    received_at   timestamptz NOT NULL DEFAULT now(),
    processed_at  timestamptz NULL,
    error         text        NULL
);

-- 6) PAX terminals registered to a tenant's merchant.
CREATE TABLE IF NOT EXISTS finix_device (
    id               uuid        PRIMARY KEY DEFAULT uuid_generate_v4(),
    tenant_id        uuid        NOT NULL REFERENCES tenant(id) ON DELETE CASCADE,
    finix_device_id  text        NOT NULL,
    name             text        NOT NULL,
    model            text        NOT NULL,
    serial_number    text        NOT NULL,
    enabled          boolean     NOT NULL DEFAULT false,
    environment      text        NOT NULL,
    created_at       timestamptz NOT NULL DEFAULT now(),
    updated_at       timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS uk_finix_device_finix_id ON finix_device (finix_device_id);
CREATE INDEX IF NOT EXISTS idx_finix_device_tenant ON finix_device (tenant_id);

-- 7) updated_at maintenance.
DROP TRIGGER IF EXISTS trg_finix_payment_intent_updated_at ON finix_payment_intent;
CREATE TRIGGER trg_finix_payment_intent_updated_at
    BEFORE UPDATE ON finix_payment_intent
    FOR EACH ROW EXECUTE FUNCTION set_updated_at();

DROP TRIGGER IF EXISTS trg_finix_refund_updated_at ON finix_refund;
CREATE TRIGGER trg_finix_refund_updated_at
    BEFORE UPDATE ON finix_refund
    FOR EACH ROW EXECUTE FUNCTION set_updated_at();

DROP TRIGGER IF EXISTS trg_finix_device_updated_at ON finix_device;
CREATE TRIGGER trg_finix_device_updated_at
    BEFORE UPDATE ON finix_device
    FOR EACH ROW EXECUTE FUNCTION set_updated_at();
