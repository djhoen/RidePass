// Processor-neutral payment client for the checkout views.
//
// Every checkout view mounts one client secret and uses the same Stripe.js calls on it:
// elements({ clientSecret }), elements.create('payment').mount(target), confirmPayment(...)
// and, for a bike deposit hold, confirmCardPayment(holdSecret, { payment_method }).
// getPaymentClient returns the real Stripe.js object for a Stripe secret (exactly what the
// views did before), and for a Finix secret (fpi_...) a small object with the same calls
// backed by Finix.js tokenization plus POST /Payment/Finix/Confirm on our server.
//
// Both confirm calls on the Finix object always resolve, never reject, with the Stripe
// result shape: { paymentIntent } or { error: { message, code? } }. A Finix result without
// an error always carries a settled status ('succeeded' or 'requires_capture'): six views
// treat "no error" as paid, so a charge whose outcome is still unknown comes back as an
// error with code 'processing', never as a 'processing' paymentIntent.

import axios from 'axios'
import { getStripe } from '@/helpers/StripeHelper'
import { loadFinix } from '@/helpers/FinixHelper'
import { branding } from '@/stores/branding'

const FINIX_SECRET_PREFIX = 'fpi_'
const POLL_INTERVAL_MS = 2000
const POLL_MAX_ATTEMPTS = 5
// Finix.js calls the submit callback itself; this only bounds a callback that never arrives.
const TOKENIZE_TIMEOUT_MS = 60000

const MSG_NOT_READY = 'The card form is not ready yet. Please wait a moment and try again.'
const MSG_CHECK_CARD = 'Check the card details and try again.'
const MSG_DECLINED = 'The card was declined. Try a different card.'
const MSG_NOT_CHARGED = 'The card was not charged. Check the details and try again.'
const MSG_UNREACHABLE = 'We could not reach the payment service. Your card was not charged. Please try again.'
const MSG_TOO_MANY = 'Too many payment attempts from this device or network. Your card was not charged. Wait 10 minutes and try again.'
const MSG_NO_ANSWER = 'We did not get an answer from the payment service, so we cannot tell whether the card was charged. Check your email for a receipt before trying again.'
const MSG_LOAD_FAILED = 'The card form could not be loaded. Check your connection and try again.'
const MSG_HOLD_MISMATCH = 'The deposit hold could not be placed with this card. The track can collect the deposit in person.'
const MSG_OUTCOME_UNKNOWN = 'We could not confirm this payment yet. Do not pay again. We are checking it and will update your order shortly.'

/** error.code on a Finix result whose charge outcome is not known yet. */
export const FINIX_OUTCOME_UNKNOWN_CODE = 'processing'

function apiUrl(): string {
    return import.meta.env.VITE_API_ENDPOINT ?? ''
}

export function isFinixClientSecret(secret: string | null | undefined): boolean {
    return typeof secret === 'string' && secret.startsWith(FINIX_SECRET_PREFIX)
}

/**
 * Whether a card form can be shown for this secret (or, before a secret exists, for the
 * tenant's processor). For a Stripe secret or a Stripe tenant this is exactly the old
 * "publishable key is set" check.
 */
export function cardFormAvailable(clientSecret?: string | null): boolean {
    const finix = clientSecret ? isFinixClientSecret(clientSecret) : branding.paymentProcessor === 'finix'
    return finix ? !!branding.finixApplicationId : !!branding.stripePublishableKey
}

/**
 * The payment object for the secret a view is about to mount. Stripe secrets get Stripe.js
 * (initialized with the connected account for direct-charge tenants, as every view did);
 * Finix secrets get a FinixPaymentClient. Null means card payments are unavailable, which
 * every view already reports.
 */
export async function getPaymentClient(clientSecret: string | null | undefined): Promise<any | null> {
    if (!isFinixClientSecret(clientSecret)) {
        return getStripe(
            branding.stripePublishableKey,
            branding.stripeChargeMode === 'direct' ? branding.stripeConnectAccountId : null,
        )
    }
    if (!branding.finixApplicationId) return null
    return new FinixPaymentClient(branding.finixApplicationId, branding.finixEnvironment)
}

interface StripeShapedError { message: string; code?: string }
/** The only statuses a Finix result may carry without an error. */
export type FinixSettledStatus = 'succeeded' | 'requires_capture'
export interface FinixSettledIntent {
    id: string
    status: FinixSettledStatus
    payment_method: string
    client_secret: string
}
/**
 * What the Finix confirm calls resolve to: a settled intent, or an error. There is no third
 * shape, so a view that only checks `error` can never show success for an unknown outcome.
 */
export type FinixErrorResult = { error: StripeShapedError; paymentIntent?: undefined }
export type FinixConfirmResult =
    | { paymentIntent: FinixSettledIntent; error?: undefined }
    | FinixErrorResult

interface FinixConfirmData {
    paymentIntentId: string
    status: 'succeeded' | 'requires_capture' | 'processing' | 'failed'
    error?: string | null
    failureCode?: string | null
    canRetry: boolean
}

// One Finix form per host element: a view that remounts into the same host (a second
// secret, a retried checkout) tears the previous form down first.
const mountedByHost = new WeakMap<HTMLElement, FinixPaymentElement>()
let childSeq = 0

class FinixPaymentElement {
    form: any = null
    private child: HTMLElement | null = null
    private host: HTMLElement | null = null
    private loading: Promise<void> | null = null
    private readyHandlers: Array<() => void> = []
    private loaded = false
    private destroyed = false

    constructor(private readonly applicationId: string, private readonly environment: string | null) {}

    mount(target: string | HTMLElement): void {
        const host = typeof target === 'string' ? document.querySelector<HTMLElement>(target) : target
        if (!host) {
            // Same outcome as a Stripe mount into a missing node: no form, so confirm reports "not ready".
            console.error('Finix card form host element was not found', target)
            return
        }
        this.teardown()
        this.destroyed = false
        const previous = mountedByHost.get(host)
        if (previous && previous !== this) previous.destroy()
        mountedByHost.set(host, this)

        const child = document.createElement('div')
        child.id = `finix-form-${Date.now().toString(36)}-${++childSeq}`
        host.appendChild(child)
        this.host = host
        this.child = child

        this.loading = loadFinix()
            .then(Finix => {
                if (this.destroyed || this.child !== child) return
                const env = this.environment === 'sandbox' ? 'sandbox' : 'prod'
                // No onSubmit: Finix renders its own submit button only when one is given,
                // and the view's Pay button drives submit() below.
                this.form = Finix.PaymentForm(child.id, env, this.applicationId, {
                    paymentMethods: ['card'],
                    // Billing postal code only, for address verification: the token carries it
                    // onto the card, so the server sends nothing extra.
                    showAddress: true,
                    hideFields: ['address_line1', 'address_line2', 'address_city', 'address_region', 'address_country'],
                    requiredFields: ['address_postal_code'],
                    onLoad: () => this.fireReady(),
                })
            })
            .catch((err: any) => {
                if (this.destroyed || this.child !== child) return
                console.error('Finix card form failed to load', err)
                const note = document.createElement('div')
                note.className = 'text-error text-body-2'
                note.textContent = err?.message || MSG_LOAD_FAILED
                child.appendChild(note)
            })
    }

    on(event: string, handler: () => void): FinixPaymentElement {
        if (event === 'ready' && typeof handler === 'function') {
            if (this.loaded) handler()
            else this.readyHandlers.push(handler)
        }
        return this
    }

    unmount(): void {
        this.teardown()
    }

    destroy(): void {
        this.destroyed = true
        this.readyHandlers = []
        this.teardown()
    }

    /** Waits for an in-progress mount so a fast click does not race the form load. */
    async whenMounted(): Promise<any> {
        if (this.loading) await this.loading
        return this.form
    }

    private fireReady(): void {
        if (this.loaded) return
        this.loaded = true
        const handlers = this.readyHandlers
        this.readyHandlers = []
        for (const h of handlers) {
            try { h() } catch (err) { console.error('Card form ready handler failed', err) }
        }
    }

    private teardown(): void {
        if (this.form && typeof this.form.destroy === 'function') {
            try { this.form.destroy() } catch (err) { console.error('Finix card form teardown failed', err) }
        }
        this.form = null
        this.loaded = false
        this.loading = null
        if (this.child && this.child.parentNode) this.child.parentNode.removeChild(this.child)
        if (this.host && mountedByHost.get(this.host) === this) mountedByHost.delete(this.host)
        this.child = null
        this.host = null
    }
}

class FinixElements {
    element: FinixPaymentElement | null = null

    constructor(
        readonly clientSecret: string,
        private readonly applicationId: string,
        private readonly environment: string | null,
    ) {}

    create(_type: string, _options?: unknown): FinixPaymentElement {
        if (this.element) this.element.destroy()
        this.element = new FinixPaymentElement(this.applicationId, this.environment)
        return this.element
    }
}

export class FinixPaymentClient {
    constructor(private readonly applicationId: string, private readonly environment: string | null) {}

    elements(options: { clientSecret: string; [key: string]: unknown }): FinixElements {
        return new FinixElements(options.clientSecret, this.applicationId, this.environment)
    }

    async confirmPayment(params: { elements: FinixElements; confirmParams?: unknown; redirect?: string }): Promise<FinixConfirmResult> {
        const elements = params?.elements
        const element = elements?.element
        if (!elements || !element) return { error: { message: MSG_NOT_READY } }
        let form: any
        try {
            form = await element.whenMounted()
        } catch {
            form = null
        }
        if (!form) return { error: { message: MSG_NOT_READY } }

        // A Finix token lasts 30 minutes and is single use, so tokenize on every attempt.
        let token: string
        try {
            token = await tokenize(form)
        } catch {
            return { error: { message: MSG_CHECK_CARD } }
        }
        return postConfirm(elements.clientSecret, { clientSecret: elements.clientSecret, token })
    }

    async confirmCardPayment(holdClientSecret: string, data?: { payment_method?: unknown }): Promise<FinixConfirmResult> {
        const source = typeof data?.payment_method === 'string' ? data.payment_method : ''
        if (!isFinixClientSecret(holdClientSecret) || !isFinixClientSecret(source)) {
            return { error: { message: MSG_HOLD_MISMATCH } }
        }
        return postConfirm(holdClientSecret, { clientSecret: holdClientSecret, reuseFromClientSecret: source })
    }
}

function tokenize(form: any): Promise<string> {
    return new Promise<string>((resolve, reject) => {
        let settled = false
        const timer = window.setTimeout(() => {
            if (settled) return
            settled = true
            reject(new Error('Card tokenization timed out'))
        }, TOKENIZE_TIMEOUT_MS)
        try {
            form.submit((err: any, res: any) => {
                if (settled) return
                settled = true
                window.clearTimeout(timer)
                const id = res?.data?.id
                if (err || typeof id !== 'string' || !id) reject(err ?? new Error('No card token returned'))
                else resolve(id)
            })
        } catch (err) {
            if (settled) return
            settled = true
            window.clearTimeout(timer)
            reject(err)
        }
    })
}

function intentResult(id: string, status: FinixSettledStatus, clientSecret: string): FinixConfirmResult {
    // payment_method is an opaque handle: the view hands it back to confirmCardPayment so the
    // server can reuse this payment's card for a deposit hold.
    return { paymentIntent: { id, status, payment_method: clientSecret, client_secret: clientSecret } }
}

/** The answer when the charge outcome is still unknown: an error, so no view can read it as paid. */
export function finixOutcomeUnknownResult(serverMessage?: string | null): FinixErrorResult {
    return { error: { message: serverMessage || MSG_OUTCOME_UNKNOWN, code: FINIX_OUTCOME_UNKNOWN_CODE } }
}

async function postConfirm(
    clientSecret: string,
    body: { clientSecret: string; token?: string; reuseFromClientSecret?: string },
): Promise<FinixConfirmResult> {
    let data: FinixConfirmData | undefined
    try {
        const res = await axios.post(`${apiUrl()}/Payment/Finix/Confirm`, body)
        data = res?.data?.data
    } catch (err: any) {
        // 429 comes from the rate limiter, before our server sends anything to Finix.
        if (err?.response?.status === 429) return { error: { message: MSG_TOO_MANY } }
        // No response at all: the request may still have reached the server, so do not
        // claim the card was not charged.
        if (!err?.response) return { error: { message: MSG_NO_ANSWER } }
        return { error: { message: err.response.data?.error || MSG_UNREACHABLE } }
    }
    if (!data || !data.paymentIntentId || !data.status) {
        return { error: { message: MSG_UNREACHABLE } }
    }
    switch (data.status) {
        case 'succeeded':
        case 'requires_capture':
            return intentResult(data.paymentIntentId, data.status, clientSecret)
        case 'failed':
            return { error: { message: data.error || MSG_DECLINED, code: data.failureCode ?? undefined } }
        case 'processing':
            return pollIntent(data.paymentIntentId, clientSecret, data.error)
        default:
            return { error: { message: data.error || MSG_UNREACHABLE } }
    }
}

function delay(ms: number): Promise<void> {
    return new Promise(resolve => window.setTimeout(resolve, ms))
}

// The charge reached Finix but its outcome is not known yet. Ask our server (which asks
// Finix) a few times. If it is still open when the checks run out, answer with an error
// (code 'processing') that says not to pay again: never with a paymentIntent, because six
// views treat any result without an error as paid. The server settles or cancels the
// intent on its own; a repeated confirm on the same intent never sends a second charge.
async function pollIntent(paymentIntentId: string, clientSecret: string, serverMessage?: string | null): Promise<FinixConfirmResult> {
    for (let i = 0; i < POLL_MAX_ATTEMPTS; i++) {
        await delay(POLL_INTERVAL_MS)
        let status: string | undefined
        try {
            const res = await axios.post(`${apiUrl()}/Payment/ConfirmIntent`, { paymentIntentId })
            status = res?.data?.status
        } catch (err) {
            // A failed status check is not a failed payment. Keep checking; if every check
            // fails the answer below is still "outcome unknown", never "paid" or "not charged".
            console.error('Payment status check failed', err)
            continue
        }
        if (status === 'succeeded' || status === 'requires_capture') {
            return intentResult(paymentIntentId, status, clientSecret)
        }
        if (status === 'requires_payment_method' || status === 'canceled') {
            return { error: { message: MSG_NOT_CHARGED } }
        }
    }
    return finixOutcomeUnknownResult(serverMessage)
}
