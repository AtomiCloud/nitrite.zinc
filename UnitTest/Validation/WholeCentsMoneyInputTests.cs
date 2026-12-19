using System.Globalization;
using App.Modules.Admin.API.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Costs.API.V1;
using App.Modules.Discounts.API.V1;
using App.Modules.Invoices.API.V1;
using App.Modules.Withdrawals.API.V1;
using App.Utility;
using FluentAssertions;
using FluentValidation;
using Xunit;

namespace UnitTest.Validation;

// Money a person types is whole cents: a sub-cent value is a 400, never rounded. Percentages stay free-form.
public class WholeCentsMoneyInputTests
{
  private static decimal D(string s) => decimal.Parse(s, CultureInfo.InvariantCulture);

  private static bool SubCentError<T>(IValidator<T> v, T req, string property) =>
    v.Validate(req).Errors.Any(e => e.PropertyName == property && e.ErrorMessage.Contains("whole cents"));

  public static TheoryData<string> SubCent => new() { "0.005", "10.005", "14.00500000", "1.001" };
  public static TheoryData<string> Whole => new() { "0.01", "10", "14.00000000", "9.6", "12176.89" };

  [Theory]
  [InlineData("14.00000000", true)]
  [InlineData("0.01", true)]
  [InlineData("-3.50", true)]
  [InlineData("0", true)]
  [InlineData("0.005", false)]
  [InlineData("14.0001", false)]
  public void IsWholeCents(string value, bool whole) => ValidationUtility.IsWholeCents(D(value)).Should().Be(whole);

  [Theory]
  [MemberData(nameof(SubCent))]
  public void SubCentMoneyInputsAreRejected(string value)
  {
    var a = D(value);
    SubCentError(new CreateWithdrawalReqValidator(), new CreateWithdrawalReq(a, "91234567", "PayNow"), "Amount").Should().BeTrue();
    SubCentError(new TransferReqValidator(), new TransferReq(a, "credit"), "Amount").Should().BeTrue();
    SubCentError(new PriorityPolicyReqValidator(), new PriorityPolicyReq("p", true, FeeKind: "Flat", FeeValue: a), "FeeValue").Should().BeTrue();
    SubCentError(new SetKtmbCostReqValidator(), new SetKtmbCostReq("JToW", a, null), "Cost").Should().BeTrue();
    SubCentError(new DiscountRecordReqValidator(), Discount(a, "Flat"), "Amount").Should().BeTrue();
    SubCentError(new CreateCostReqValidator(), new CreateCostReq(a), "Cost").Should().BeTrue();
    SubCentError(new CostPolicyReqValidator(), Policy(a, isPercentage: false), "Amount").Should().BeTrue();
    SubCentError(new CostPolicyReqValidator(), Policy(-a, isPercentage: false), "Amount").Should().BeTrue();
  }

  [Theory]
  [MemberData(nameof(Whole))]
  public void WholeCentMoneyInputsPass(string value)
  {
    var a = D(value);
    SubCentError(new CreateWithdrawalReqValidator(), new CreateWithdrawalReq(a, "91234567", "PayNow"), "Amount").Should().BeFalse();
    SubCentError(new TransferReqValidator(), new TransferReq(a, "credit"), "Amount").Should().BeFalse();
    SubCentError(new PriorityPolicyReqValidator(), new PriorityPolicyReq("p", true, FeeKind: "Flat", FeeValue: a), "FeeValue").Should().BeFalse();
    SubCentError(new SetKtmbCostReqValidator(), new SetKtmbCostReq("JToW", a, null), "Cost").Should().BeFalse();
    SubCentError(new DiscountRecordReqValidator(), Discount(a, "Flat"), "Amount").Should().BeFalse();
    SubCentError(new CreateCostReqValidator(), new CreateCostReq(a), "Cost").Should().BeFalse();
    SubCentError(new CostPolicyReqValidator(), Policy(a, isPercentage: false), "Amount").Should().BeFalse();
  }

  // a percentage is not money, so 12.345% is a valid rule. (A percentage priority fee and cost policy are rounded
  // to cents when applied; a percentage discount is not yet: computed prices keep 8 decimals, a tracked follow-up.)
  [Fact]
  public void PercentagesAreNotHeldToWholeCents()
  {
    SubCentError(new PriorityPolicyReqValidator(), new PriorityPolicyReq("p", true, FeeKind: "Percent", FeeValue: 12.345m), "FeeValue").Should().BeFalse();
    SubCentError(new DiscountRecordReqValidator(), Discount(12.345m, "Percentage"), "Amount").Should().BeFalse();
    SubCentError(new CostPolicyReqValidator(), Policy(12.345m, isPercentage: true), "Amount").Should().BeFalse();
  }

  [Fact]
  public void TheRejectionIsAValidationErrorNamingTheField()
  {
    var errors = new CreateWithdrawalReqValidator().Validate(new CreateWithdrawalReq(10.005m, "91234567", "PayNow")).Errors;
    errors.Should().ContainSingle(e => e.PropertyName == "Amount")
      .Which.ErrorMessage.Should().Be("Amount must be in whole cents (at most 2 decimal places)");
  }

  // agreed invoice terms in SGD are typed money; the marketing share is a percentage
  [Fact]
  public void InvoiceSettingsMoneyTermsAreWholeCents()
  {
    var v = new SetInvoiceSettingsReqValidator();
    SubCentError(v, new SetInvoiceSettingsReq(12.345m, 100.005m, 0m, 0m, null), "Infrastructure").Should().BeTrue();
    SubCentError(v, new SetInvoiceSettingsReq(12.345m, 0m, 0.105m, 0m, null), "RecoveryPerBoost").Should().BeTrue();
    SubCentError(v, new SetInvoiceSettingsReq(12.345m, 0m, 0m, 1.001m, null), "RecoveryPerTicket").Should().BeTrue();
    v.Validate(new SetInvoiceSettingsReq(12.345m, 100.00000000m, 0.10m, 1m, null)).IsValid.Should().BeTrue();
  }

  private static DiscountRecordReq Discount(decimal amount, string type) =>
    new("Promo", "A promo", amount, type, null, null, null, null, null, null, null, null);

  private static CostPolicyReq Policy(decimal amount, bool isPercentage) =>
    new("Rule", true, null, null, null, null, null, amount, isPercentage, null, null);
}
