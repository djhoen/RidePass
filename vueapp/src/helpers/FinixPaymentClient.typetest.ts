// Compile-time tests for the Finix payment facade, checked by `npx vue-tsc --noEmit`.
// Nothing imports this file, so it never ships in the bundle.
//
// Six checkout views (Counter, BuyGiftCard, OrderFood, Membership, PassUpgrade,
// WaitlistConfirm) take the success branch whenever the confirm result has no `error`.
// These checks fail the type check if the Finix facade can ever hand them a result without
// an error whose status is not settled, which is how an exhausted status poll used to come
// back ('processing' with no error, shown as "Sale complete").

import {
    FinixPaymentClient,
    finixOutcomeUnknownResult,
    type FinixConfirmResult,
    type FinixSettledIntent,
} from './PaymentClient'

// 1. An intent whose outcome is unknown is not a valid Finix result.
export const finixProcessingIntentIsNotAResult: FinixConfirmResult = {
    // @ts-expect-error 'processing' is not a settled status, so it cannot ride on a no-error result
    paymentIntent: { id: 'fpi_x', status: 'processing', payment_method: 'fpi_x_secret_y', client_secret: 'fpi_x_secret_y' },
}

// 2. The exhausted poll answer always carries an error (not optional), so a truthiness check
//    on `error` always takes the failure branch.
export const finixExhaustedPollAlwaysHasAnError: { message: string; code?: string } = finixOutcomeUnknownResult().error

// 3. Checking only `error`, as the six views do, leaves nothing but a settled intent.
export function finixNoErrorMeansSettled(result: FinixConfirmResult): FinixSettledIntent {
    if (result.error) throw new Error(result.error.message)
    return result.paymentIntent
}

// 4. Both confirm calls on the facade return exactly that union, nothing wider.
type FinixConfirmPaymentReturn = Awaited<ReturnType<FinixPaymentClient['confirmPayment']>>
type FinixConfirmCardPaymentReturn = Awaited<ReturnType<FinixPaymentClient['confirmCardPayment']>>
export const finixConfirmPaymentIsNarrow: (r: FinixConfirmPaymentReturn) => FinixConfirmResult = r => r
export const finixConfirmCardPaymentIsNarrow: (r: FinixConfirmCardPaymentReturn) => FinixConfirmResult = r => r
