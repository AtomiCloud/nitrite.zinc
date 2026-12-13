using System.ComponentModel.DataAnnotations;
using App.Modules.Invoices.API.V1;
using App.StartUp.Options;
using Domain.Invoice;
using Domain.Transaction;
using FluentAssertions;
using FluentAssertions.Execution;
using UnitTest.Invoices;

namespace UnitTest.Brand;

// The product name, domain and legal details live in ONE settings block
// (`Brand`). These pin that changing it changes what users read, and that a
// half-filled block is rejected at startup rather than shipping a blank email.
public class BrandTests
{
  private static BrandOptions Valid() =>
    new()
    {
      Name = "Acme Seal",
      Tagline = "tag",
      Domain = "acme.example",
      SiteUrl = "https://acme.example",
      SupportEmail = "support@acme.example",
      SenderEmail = "noreply@acme.example",
      SenderName = "Acme Notifications",
      LogoUrl = "https://acme.example/logo.png",
      TelegramUrl = "https://t.me/acme",
      WhatsAppUrl = "https://wa.me/1",
      InvoicePrefix = "AC",
      LegalEntity = new LegalEntityOption
      {
        Name = "Acme Pte. Ltd.",
        RegistrationNumber = "UEN 1",
        AddressLines = ["1 Road", "Town 1"],
      },
    };

  private static IList<ValidationResult> Validate(object o)
  {
    var results = new List<ValidationResult>();
    Validator.TryValidateObject(o, new ValidationContext(o), results, validateAllProperties: true);
    return results;
  }

  [Fact]
  public void A_fully_filled_brand_block_is_valid()
  {
    Validate(Valid()).Should().BeEmpty();
  }

  [Fact]
  public void An_empty_brand_block_is_rejected()
  {
    Validate(new BrandOptions()).Should().NotBeEmpty();
  }

  // Reads (never writes) the process-wide name: other tests assert on these
  // display names concurrently, so mutating it here would make them flaky.
  [Fact]
  public void The_brand_name_flows_into_ledger_account_names()
  {
    var name = Domain.Brand.Name;
    using var _ = new AssertionScope();
    name.Should().Be("SnatcherSeal");
    Accounts.Platform.DisplayName.Should().Be(name);
    Accounts.DepositFee.DisplayName.Should().Be($"{name} Deposit Fee");
    Accounts.WithdrawalFee.DisplayName.Should().Be($"{name} Withdrawal Fee");
    Accounts.PriorityFee.DisplayName.Should().Be($"{name} Priority Fee");
  }

  [Fact]
  public void The_invoice_carries_the_configured_brand_not_a_hardcoded_one()
  {
    var computed = InvoiceCalculator.Compute(InvoiceFixture.Input("2026-08"));
    var partner = computed.Result.Shares[0];
    var brand = InvoiceBrand.From(Valid());

    var html = InvoiceHtml.Render(computed, partner, brand);

    using var _ = new AssertionScope();
    html.Should().Contain("Acme Seal").And.Contain("AC-2026-0801-").And.Contain("ACME PTE. LTD.");
    html.Should().Contain("UEN 1").And.Contain("1 Road").And.Contain("acme.example");
    html.Should().NotContain("SnatcherSeal").And.NotContain("Bunny");
    InvoiceHtml.FileName(computed, partner, brand).Should().StartWith("AC-2026-0801-");
  }
}
