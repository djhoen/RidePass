namespace Services.Payments
{
    /// <summary>
    /// Pure rules for a super admin moving a tenant between Stripe and Finix. The switch is refused
    /// (blockers) only when the target processor could not take a card. Work in flight on the processor
    /// being left produces warnings, not blockers: every id-keyed operation (capture, cancel, refund,
    /// status) is routed by the id's own prefix, so it still completes on the processor that owns it.
    /// </summary>
    public static class PaymentProcessorSwitchRules
    {
        public static ProcessorSwitchVerdict Evaluate(ProcessorSwitchInput input)
        {
            ArgumentNullException.ThrowIfNull(input);
            var verdict = new ProcessorSwitchVerdict();

            if (!PaymentProcessors.IsValid(input.Target))
            {
                verdict.Blockers.Add("Unknown payment processor.");
                return verdict;
            }

            var current = PaymentProcessors.Normalize(input.Current);
            var target = input.Target;
            var currentName = DisplayName(current);

            if (current == target)
            {
                verdict.Blockers.Add($"This track already uses {DisplayName(target)}.");
                return verdict;
            }

            if (target == PaymentProcessors.Finix)
            {
                if (!input.FinixConfigured)
                {
                    verdict.Blockers.Add("Finix is not configured on this server.");
                }
                if (string.IsNullOrEmpty(input.FinixMerchantId))
                {
                    verdict.Blockers.Add("This track has no Finix merchant yet. Finish Finix onboarding first.");
                }
                else
                {
                    if (input.FinixOnboardingState != "APPROVED")
                    {
                        var state = string.IsNullOrEmpty(input.FinixOnboardingState) ? "in an unknown state" : input.FinixOnboardingState;
                        verdict.Blockers.Add($"The Finix merchant is {state}, not APPROVED. Card payments would fail.");
                    }
                    if (input.FinixMerchantEnvironment != input.FinixServerEnvironment)
                    {
                        var merchantEnv = string.IsNullOrEmpty(input.FinixMerchantEnvironment) ? "an unknown" : input.FinixMerchantEnvironment;
                        verdict.Blockers.Add($"The Finix merchant belongs to the {merchantEnv} environment but this server uses {input.FinixServerEnvironment}.");
                    }
                }
            }
            else
            {
                if (!input.StripeConfigured)
                {
                    verdict.Blockers.Add("Stripe is not configured on this server.");
                }
                if (input.StripeChargeMode == "direct" && string.IsNullOrEmpty(input.StripeConnectAccountId))
                {
                    verdict.Blockers.Add("This track is in Stripe direct mode but has no connected Stripe account.");
                }
            }

            if (input.PendingPurchasesOnCurrent > 0)
            {
                verdict.Warnings.Add($"{input.PendingPurchasesOnCurrent} checkout(s) started on {currentName} are still pending. They will finish or expire on {currentName}.");
            }
            if (input.ProcessingFinixIntents > 0)
            {
                verdict.Warnings.Add($"{input.ProcessingFinixIntents} Finix payment(s) are still being confirmed.");
            }
            if (input.OpenHoldsOnCurrent > 0)
            {
                verdict.Warnings.Add($"{input.OpenHoldsOnCurrent} card hold(s) on {currentName} are still open. They can still be captured or released, on {currentName}.");
            }
            verdict.Warnings.Add($"Refunds of sales already taken stay on {currentName}. Keep {currentName} configured on this server.");

            if (current == PaymentProcessors.Finix && input.OutstandingFeeCreditCents > 0)
            {
                verdict.Warnings.Add($"RidePass owes this track {FormatDollars(input.OutstandingFeeCreditCents)} in service fees on refunded Finix sales.");
            }
            if (target == PaymentProcessors.Finix)
            {
                verdict.Warnings.Add("Stripe card readers stop working for this track. Finix terminals are not wired into the POS screens yet, so in-person card sales will not be available.");
            }

            // Stripe platform mode holds card money on the RidePass platform account; Finix (like Stripe
            // direct mode) settles it to the track. Only a move across that line changes who holds gift
            // card money. Current and target differ here, so one side is always Stripe and its mode is
            // StripeChargeMode.
            if (input.StripeChargeMode != "direct")
            {
                var before = current == PaymentProcessors.Finix ? "the track, through its Finix merchant" : "RidePass, through the Stripe platform account";
                verdict.Warnings.Add($"Gift cards sold before the switch were collected by {before}. Redemptions after the switch are booked as if the new holder has that money. Settle outstanding gift card balances by hand.");
            }

            return verdict;
        }

        private static string DisplayName(string processor) => processor == PaymentProcessors.Finix ? "Finix" : "Stripe";

        // Integer math only: money is cents end to end.
        private static string FormatDollars(long cents)
        {
            var sign = cents < 0 ? "-" : "";
            var abs = Math.Abs(cents);
            return $"{sign}${abs / 100:N0}.{abs % 100:D2}";
        }
    }
}
