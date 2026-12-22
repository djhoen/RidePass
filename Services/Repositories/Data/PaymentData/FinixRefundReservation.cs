namespace Services.Repositories.Data.PaymentData
{
    /// <summary>
    /// Result of IFinixIntentRepository.ReserveRefund. IsExisting: the refund is already settled locally,
    /// return it and call nothing. MaySend: this caller holds the send lease and is the only one allowed
    /// to POST the reversal. IsResend: MaySend on a row that was sent before with an unknown outcome.
    /// Neither IsExisting nor MaySend means in flight: another request sent it less than the quiet period ago.
    /// </summary>
    public class FinixRefundReservation
    {
        public FinixRefund Refund { get; set; } = null!;
        public bool IsExisting { get; set; }
        public bool MaySend { get; set; }
        public bool IsResend { get; set; }
    }
}
