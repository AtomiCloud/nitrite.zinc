using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;

namespace UnitTest.Payments;

// ZINC-16: the deposit-fee rule is its own contract (IDepositFeeCharger),
// exercised here without the payment-completion workflow around it.
public class DepositFeeChargerTests
{
  private const decimal Captured = 100m;

  private static (
    DepositFeeCharger Subject,
    PaymentServiceDepositFeeTests.RecordingWalletRepository Wallet,
    PaymentServiceDepositFeeTests.RecordingTransactionRepository Txn
  ) Make(decimal percentage, decimal flat)
  {
    var wallet = new PaymentServiceDepositFeeTests.RecordingWalletRepository();
    var txn = new PaymentServiceDepositFeeTests.RecordingTransactionRepository();
    var subject = new DepositFeeCharger(
      wallet,
      txn,
      new TransactionGenerator(),
      new App.Modules.Withdrawals.FeeCalculator(
        new PaymentServiceDepositFeeTests.FixedFeeRepository(percentage, flat)
      )
    );
    return (subject, wallet, txn);
  }

  [Fact]
  public async Task A_zero_fee_returns_the_payment_untouched_and_books_nothing()
  {
    var (subject, wallet, txn) = Make(percentage: 0m, flat: 0m);
    var input = Payment();

    var actual = await subject.Charge(input);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Should().BeSameAs(input);
    wallet.Collected.Should().BeNull();
    txn.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task A_configured_fee_is_collected_and_booked_without_the_payment_id()
  {
    // 2% of 100 + 0.50 flat = 2.50
    var (subject, wallet, txn) = Make(percentage: 2m, flat: 0.50m);
    var input = Payment();

    var actual = await subject.Charge(input);

    actual.IsSuccess().Should().BeTrue();
    actual.SuccessOrDefault().Should().BeSameAs(input);
    wallet.Collected.Should().Be(2.50m);
    var row = txn.Created.Should().ContainSingle().Subject;
    row.Type.Should().Be(TransactionType.DepositFee);
    row.Amount.Should().Be(2.50m);
    txn.PaymentIds.Should().ContainSingle().Which.Should().BeNull();
  }

  private static Domain.Payment.Payment Payment() =>
    new()
    {
      Transaction = null,
      Principal = new PaymentPrincipal
      {
        Reference = new PaymentReference
        {
          Id = Guid.NewGuid(),
          ExternalReference = "ext-ref",
          Gateway = "Airwallex",
        },
        Record = new PaymentRecord
        {
          Amount = Captured,
          CapturedAmount = Captured,
          Currency = "SGD",
          LastUpdated = DateTime.UtcNow,
          Status = "succeeded",
          AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
        },
        CreatedAt = DateTime.UtcNow,
        Statuses = [],
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 0m,
          WithdrawReserve = 0m,
          BookingReserve = 0m,
        },
      },
    };
}
