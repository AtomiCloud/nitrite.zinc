namespace Domain.Transaction;

public record Account(string Id, string DisplayName);

public static class Accounts
{
  public static Account User = new("USER_DEPOSITORY", "User Deposit");
  public static Account Usable = new("USER_WALLET", "Usable Wallet");
  public static Account WithdrawReserve = new("WITHDRAW_RESERVE", "Withdraw Reserve");
  public static Account BookingReserve = new("USER_BOOKING_RESERVE", "Booking Reserve");

  // The platform's own accounts carry the brand name in their DisplayName, so
  // they are read through the Brand setting each time rather than frozen into
  // a static field. The Ids are internal ledger keys and are NOT user-facing.
  public static Account Platform => new("SNATCHERSEAL", Brand.Name);
  public static Account WithdrawalFee =>
    new("SNATCHERSEAL_WITHDRAWAL_FEE", $"{Brand.Name} Withdrawal Fee");
  public static Account DepositFee => new("SNATCHERSEAL_DEPOSIT_FEE", $"{Brand.Name} Deposit Fee");
  public static Account PriorityFee =>
    new("SNATCHERSEAL_PRIORITY_FEE", $"{Brand.Name} Priority Fee");
}
