using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Pii;

// The tax-evidence CSV runs through the real controller + the real exporter
// writer; only the database page source is faked.
public class PiiExportMaskingTests
{
  private sealed class OneRowExporter(string rowUser) : IWithdrawalExporter
  {
    public Task<Result<PreparedWithdrawalExport>> Prepare(WithdrawalSearch search, CancellationToken ct = default) =>
      Done.Of(new PreparedWithdrawalExport(search, [], []));

    public async Task<Result<Unit>> Write(PreparedWithdrawalExport export, TextWriter writer, CancellationToken ct = default)
    {
      var row = new WithdrawalExportRow
      {
        WithdrawalId = "w1", CreatedAt = "", CompletedAt = "", Status = "Pending", Method = "PayNow", UserId = rowUser,
        UserEmail = PiiKit.VictimEmail, GrossAmount = "10.00", Fee = "", NetAmount = "", PayNowNumber = "91234567",
        AirwallexConfirmation = "", PayoutAttempt = "", ReconcileAttempts = "", CompleterId = "", CompletionNote = "",
        ReceiptUrl = "", RefundPaymentIntentIds = "", RefundAirwallexIds = "", RefundAmounts = "", RefundStatuses = "",
        RefundSettledAts = "", ReceiptKey = "", RefundArns = "",
      };
      var filtered = export.RowFilter is null ? row : export.RowFilter(row);
      await writer.WriteAsync(WithdrawalCsv.Line(filtered));
      return new Unit();
    }
  }

  private static async Task<string> Export(string rowUser, string viewer)
  {
    await using var host = await PiiHost.Start(new OneRowExporter(rowUser));
    var (status, _, raw, _) = await host.Get("/api/v1.0/Withdrawal/export", viewer, "admin,owner");
    status.Should().Be(200);
    return raw;
  }

  [Fact]
  public async Task Another_users_email_and_paynow_number_are_masked_in_the_export()
  {
    var csv = await Export(PiiKit.Victim, PiiKit.Staff);

    csv.Should().Contain("m***@e***.com").And.Contain("******67");
    csv.Should().NotContain(PiiKit.VictimEmail).And.NotContain("91234567");
    csv.Should().Contain(PiiKit.Victim, "user_id stays: it is the reference");
  }

  [Fact]
  public async Task The_exporters_own_rows_are_left_alone()
  {
    var csv = await Export(PiiKit.Staff, PiiKit.Staff);

    csv.Should().Contain(PiiKit.VictimEmail).And.Contain("91234567");
  }
}
