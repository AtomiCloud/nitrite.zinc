using Domain.Booking;
using Domain.Payment;
using Domain.Withdrawal;

namespace Domain.Transaction;

public interface ITransactionGenerator
{
  public TransactionRecord CreateBooking(decimal cost, BookingRecord booking);

  // a card booking: records the price but moves no wallet money
  public TransactionRecord CreateCardBooking(decimal cost, BookingRecord booking);

  // a PayNow booking: records the price; the money was paid by PayNow, outside the wallet
  public TransactionRecord CreatePayNowBooking(decimal cost, BookingRecord booking);

  public TransactionRecord CompleteBooking(TransactionRecord create, BookingRecord booking);

  public TransactionRecord RefundBooking(TransactionRecord create, BookingRecord booking);

  public TransactionRecord CancelBooking(TransactionRecord create, BookingRecord booking);

  public TransactionRecord DuplicateBooking(TransactionRecord create, BookingRecord booking);

  // renders the ACTUAL settlement numbers: refund goes back to the wallet,
  // fee (amount - refund) is kept by SnatcherSeal
  public TransactionRecord TerminateBooking(BookingRecord booking, decimal refund, decimal fee);

  // Admin Flow
  public TransactionRecord AdminInflow(decimal amount, string description);

  public TransactionRecord AdminOutflow(decimal amount, string description);

  public TransactionRecord Promotional(decimal amount, string description);

  // Withdrawal
  public TransactionRecord CreateWithdrawalRequest(WithdrawalRecord record);

  public TransactionRecord CompleteWithdrawalRequest(WithdrawalRecord record, decimal fee);

  public TransactionRecord WithdrawalFeeCharge(WithdrawalRecord record, decimal fee);

  public TransactionRecord CancelWithdrawalRequest(WithdrawalRecord record);

  public TransactionRecord RejectWithdrawalRequest(WithdrawalRecord record);

  public TransactionRecord Deposit(PaymentPrincipal principal);

  public TransactionRecord DepositFeeCharge(PaymentPrincipal principal, decimal fee);

  // Priority queue: fee charged from Usable to jump the purchase queue, and
  // its refund when the prioritized booking is refunded or cancelled
  public TransactionRecord PriorityFeeCharge(decimal fee, BookingRecord booking);

  public TransactionRecord RefundPriorityFee(decimal fee, BookingRecord booking);
}

public class TransactionGenerator : ITransactionGenerator
{
  public TransactionRecord CreateBooking(decimal cost, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Purchased Booking Service",
      Description =
        $"Purchased ticket booking service for SGD {cost:0.00}. The"
        + $"KTMB ticket is in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at {booking.Time.ToHuman()}. The "
        + $"amount, SGD {cost:0.00} will be placed in reserve until the booking is completed or cancelled.",
      Type = TransactionType.BookingRequest,
      Amount = cost,
      From = Accounts.Usable.DisplayName,
      To = Accounts.BookingReserve.DisplayName,
    };
  }

  public TransactionRecord CreateCardBooking(decimal cost, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Booked with saved card",
      Description =
        // no passenger name: the ledger outlives an erasure, personal data must not
        $"Booked a ticket for SGD {cost:0.00} in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at {booking.Time.ToHuman()}. "
        + "Your card is charged only when we secure the seat; nothing was charged yet.",
      Type = TransactionType.CardBookingRequest,
      Amount = cost,
      From = Accounts.Usable.DisplayName,
      To = Accounts.BookingReserve.DisplayName,
    };
  }

  public TransactionRecord CreatePayNowBooking(decimal cost, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Booked with PayNow",
      Description =
        // no passenger name: the ledger outlives an erasure, personal data must not
        $"Booked a ticket for SGD {cost:0.00} in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at {booking.Time.ToHuman()}. "
        + "Paid by PayNow; if we cannot get the ticket, the money is sent back to your PayNow number.",
      Type = TransactionType.PayNowBookingRequest,
      Amount = cost,
      From = Accounts.Usable.DisplayName,
      To = Accounts.BookingReserve.DisplayName,
    };
  }

  public TransactionRecord CompleteBooking(TransactionRecord create, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Ticket Booking Successful",
      Description =
        $"Successfully purchased"
        + $"KTMB ticket in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at "
        + $"{booking.Time.ToHuman()}. "
        + $"SGD {create.Amount:0.00} that was placed in the wallet reserve has been deducted.",
      Type = TransactionType.BookingComplete,
      Amount = create.Amount,
      From = Accounts.BookingReserve.DisplayName,
      To = Accounts.Platform.DisplayName,
    };
  }

  public TransactionRecord RefundBooking(TransactionRecord create, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Ticket Booking Refunded",
      Description =
        $"The Booking for KTMB ticket in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} "
        + $"at {booking.Time.ToHuman()} has failed. "
        + $"SGD {create.Amount:0.00} that was placed in reserve has been fully refunded to your wallet.",
      Type = TransactionType.BookingRefund,
      Amount = create.Amount,
      From = Accounts.BookingReserve.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord CancelBooking(TransactionRecord create, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Ticket Booking Cancelled",
      Description =
        $"KTMB ticket in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at {booking.Time.ToHuman()} been "
        + $"has been cancelled by you."
        + $"SGD {create.Amount:0.00} that was placed in reserve, SGD {create.Amount:0.00} has been refunded to your wallet.",
      Type = TransactionType.BookingCancel,
      Amount = create.Amount,
      From = Accounts.BookingReserve.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord DuplicateBooking(TransactionRecord create, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Ticket Booking Refunded (Duplicate Passport)",
      Description =
        $"The Booking for KTMB ticket in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} "
        + $"at {booking.Time.ToHuman()} could not be fulfilled because a ticket with the same passport "
        + $"already exists on KITS. "
        + $"SGD {create.Amount:0.00} that was placed in reserve has been fully refunded to your wallet.",
      Type = TransactionType.BookingDuplicate,
      Amount = create.Amount,
      From = Accounts.BookingReserve.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord TerminateBooking(BookingRecord booking, decimal refund, decimal fee)
  {
    return new TransactionRecord
    {
      Name = "Ticket Booking Terminated",
      Description =
        $"KTMB ticket in the direction '{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} "
        + $"at {booking.Time.ToHuman()} been has been terminated by you after {Brand.Name} has "
        + $"secured your KTMB ticket on KITS. SGD {refund:0.00} has been refunded to your wallet from"
        + $" {Brand.Name} while the remaining SGD {fee:0.00} will be kept by {Brand.Name}.",
      Type = TransactionType.BookingTerminated,
      Amount = refund,
      From = Accounts.Platform.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord AdminInflow(decimal amount, string description)
  {
    return new TransactionRecord
    {
      Name = $"{Brand.Name} Admin Inflow",
      Description =
        $"The {Brand.Name} Admin has transferred SGD {amount:0.00} credits to your Usable account. "
        + description,
      Type = TransactionType.Transfer,
      Amount = amount,
      From = Accounts.Platform.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord AdminOutflow(decimal amount, string description)
  {
    return new TransactionRecord
    {
      Name = $"{Brand.Name} Admin Outflow",
      Description =
        $"The {Brand.Name} Admin has transferred SGD ${amount:0.00} credits out of your Usable account. "
        + description,
      Type = TransactionType.Transfer,
      Amount = amount,
      From = Accounts.Usable.DisplayName,
      To = Accounts.Platform.DisplayName,
    };
  }

  public TransactionRecord Promotional(decimal amount, string description)
  {
    return new TransactionRecord
    {
      Name = "Promotional Credits",
      Description = description,
      Amount = amount,
      Type = TransactionType.Promotional,
      From = Accounts.Platform.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  // Human-readable payout destination: the PayNow account, or (card refunds)
  // the cards that funded the wallet
  private static string Destination(WithdrawalRecord record) =>
    record.Method == WithdrawalMethod.CardRefund
      ? "card(s) used to fund your wallet"
      : $"PayNow account {record.PayNowNumber}";

  public TransactionRecord CreateWithdrawalRequest(WithdrawalRecord record)
  {
    var amount = record.Amount;
    return new TransactionRecord
    {
      Name = "Withdrawal Request",
      Description =
        $"A withdrawal request of SGD {amount:0.00} has been made to the "
        + $"{Destination(record)}. SGD {amount:0.00} has been moved from your Usable account "
        + $" to your Withdrawal Reserve account.",
      Amount = amount,
      Type = TransactionType.WithdrawRequest,
      From = Accounts.Usable.DisplayName,
      To = Accounts.WithdrawReserve.DisplayName,
    };
  }

  public TransactionRecord CompleteWithdrawalRequest(WithdrawalRecord record, decimal fee)
  {
    var amount = record.Amount;
    var net = amount - fee;
    return new TransactionRecord
    {
      Name = "Withdrawal Completed",
      Description =
        $"{Brand.Name} has completed your withdrawal request of SGD {amount:0.00} to the "
        + $"{Destination(record)}. SGD {net:0.00} has been paid out to you and, together "
        + $"with the SGD {fee:0.00} withdrawal fee, SGD {amount:0.00} has been collected from your "
        + $"Withdrawal Reserve Account.",
      Amount = net,
      Type = TransactionType.WithdrawComplete,
      From = Accounts.WithdrawReserve.DisplayName,
      To = Accounts.Platform.DisplayName,
    };
  }

  public TransactionRecord WithdrawalFeeCharge(WithdrawalRecord record, decimal fee)
  {
    var amount = record.Amount;
    return new TransactionRecord
    {
      Name = "Withdrawal Fee",
      Description =
        $"A withdrawal fee of SGD {fee:0.00} has been charged on your withdrawal request of "
        + $"SGD {amount:0.00} to the {Destination(record)}. The fee has been "
        + $"collected from your Withdrawal Reserve Account.",
      Amount = fee,
      Type = TransactionType.WithdrawFee,
      From = Accounts.WithdrawReserve.DisplayName,
      To = Accounts.WithdrawalFee.DisplayName,
    };
  }

  public TransactionRecord CancelWithdrawalRequest(WithdrawalRecord record)
  {
    var amount = record.Amount;
    return new TransactionRecord
    {
      Name = "Withdrawal Cancelled",
      Description =
        $"The Withdrawal Request of SGD {amount:0.00} to the "
        + $"{Destination(record)} has been cancelled. SGD {amount:0.00} has been moved to your "
        + $"Usable Account from your Withdraw Reserve Account.",
      Amount = amount,
      Type = TransactionType.WithdrawCancelled,
      From = Accounts.WithdrawReserve.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord RejectWithdrawalRequest(WithdrawalRecord record)
  {
    var amount = record.Amount;
    return new TransactionRecord
    {
      Name = "Withdrawal Rejected",
      Description =
        $"The Withdrawal Request of SGD {amount:0.00} to the "
        + $"{Destination(record)} has been rejected. "
        + $"SGD {amount:0.00} has been moved to your "
        + $"Usable Account from your Withdraw Reserve Account.",
      Amount = amount,
      Type = TransactionType.WithdrawRejected,
      From = Accounts.WithdrawReserve.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord Deposit(PaymentPrincipal principal)
  {
    var amount = principal.Record.CapturedAmount;
    return new TransactionRecord
    {
      Name = $"Deposit via {principal.Reference.Gateway}",
      Description = $"The deposit of SGD {amount:0.00} to your Usable Account",
      Amount = amount,
      Type = TransactionType.Deposit,
      From = Accounts.Platform.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }

  public TransactionRecord DepositFeeCharge(PaymentPrincipal principal, decimal fee)
  {
    var amount = principal.Record.CapturedAmount;
    return new TransactionRecord
    {
      Name = "Deposit Fee",
      Description =
        $"A deposit fee of SGD {fee:0.00} has been charged on your deposit of "
        + $"SGD {amount:0.00}. The fee has been collected from your Usable Account.",
      Amount = fee,
      Type = TransactionType.DepositFee,
      From = Accounts.Usable.DisplayName,
      To = Accounts.DepositFee.DisplayName,
    };
  }

  public TransactionRecord PriorityFeeCharge(decimal fee, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Priority Queue Fee",
      Description =
        $"A priority fee of SGD {fee:0.00} has been charged to move the booking in the direction '{booking.Direction.ToHuman()}' on "
        + $"{booking.Date.ToHuman()} at {booking.Time.ToHuman()} to the front of its purchase "
        + $"queue. The fee has been collected from your Usable Account.",
      Type = TransactionType.PriorityFee,
      Amount = fee,
      From = Accounts.Usable.DisplayName,
      To = Accounts.PriorityFee.DisplayName,
    };
  }

  public TransactionRecord RefundPriorityFee(decimal fee, BookingRecord booking)
  {
    return new TransactionRecord
    {
      Name = "Priority Queue Fee Refunded",
      Description =
        $"The prioritized booking in the direction "
        + $"'{booking.Direction.ToHuman()}' on {booking.Date.ToHuman()} at "
        + $"{booking.Time.ToHuman()} was not fulfilled. The priority fee of SGD {fee:0.00} "
        + $"has been fully refunded to your Usable Account.",
      Type = TransactionType.PriorityFee,
      Amount = fee,
      From = Accounts.PriorityFee.DisplayName,
      To = Accounts.Usable.DisplayName,
    };
  }
}
