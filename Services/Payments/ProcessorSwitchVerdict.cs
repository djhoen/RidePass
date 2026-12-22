namespace Services.Payments
{
    /// <summary>
    /// Result of <see cref="PaymentProcessorSwitchRules.Evaluate"/>. Blockers refuse the switch;
    /// warnings must be acknowledged by the super admin but do not refuse it.
    /// </summary>
    public sealed class ProcessorSwitchVerdict
    {
        public List<string> Blockers { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool Allowed => Blockers.Count == 0;
    }
}
