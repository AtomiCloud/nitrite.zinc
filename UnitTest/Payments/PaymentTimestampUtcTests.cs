using System.Text.Json;
using App.Modules.Payments.API.V1;
using App.Modules.Payments.Data;
using App.Utility;
using Domain.Payment;

namespace UnitTest.Payments;

// ZINC-18: Payment CreatedAt, LastUpdated and the status history, and the
// captured-payment CreatedAt, are DateTimeOffset instants in the domain. The
// database columns and the public JSON are unchanged, so the conversion
// happens only at the adapter edges.
public class PaymentTimestampUtcTests
{
  private static readonly DateTime CreatedUtc = new(2026, 7, 1, 3, 4, 5, 678, DateTimeKind.Utc);
  private static readonly DateTime UpdatedUtc = CreatedUtc.AddMinutes(7);

  public sealed class StoredKinds : TheoryData<DateTimeKind>
  {
    public StoredKinds()
    {
      this.Add(DateTimeKind.Utc);
      this.Add(DateTimeKind.Unspecified);
    }
  }

  [Theory]
  [ClassData(typeof(StoredKinds))]
  public void The_data_mapper_reads_every_stored_timestamp_as_the_same_utc_instant(
    DateTimeKind kind
  )
  {
    var data = Data(
      DateTime.SpecifyKind(CreatedUtc, kind),
      DateTime.SpecifyKind(UpdatedUtc, kind)
    );

    var principal = data.ToPrincipal();

    principal.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
    principal.CreatedAt.UtcDateTime.Should().Be(CreatedUtc);
    principal.Record.LastUpdated.Offset.Should().Be(TimeSpan.Zero);
    principal.Record.LastUpdated.UtcDateTime.Should().Be(UpdatedUtc);
    principal.Statuses["created"].Offset.Should().Be(TimeSpan.Zero);
    principal.Statuses["created"].UtcDateTime.Should().Be(CreatedUtc);
  }

  [Fact]
  public void A_local_timestamp_is_converted_not_relabelled()
  {
    var data = Data(CreatedUtc.ToLocalTime(), UpdatedUtc.ToLocalTime());

    var principal = data.ToPrincipal();

    principal.CreatedAt.UtcDateTime.Should().Be(CreatedUtc);
    principal.Record.LastUpdated.UtcDateTime.Should().Be(UpdatedUtc);
  }

  [Fact]
  public void The_repeated_status_keeps_its_latest_instant()
  {
    var data = Data(CreatedUtc, UpdatedUtc);
    data.Statuses.Statuses.Add(
      new PaymentStatusEntryData { Status = "created", Updated = UpdatedUtc }
    );

    var principal = data.ToPrincipal();

    principal.Statuses["created"].UtcDateTime.Should().Be(UpdatedUtc);
  }

  [Fact]
  public void Updating_a_row_persists_the_instant_as_the_identical_utc_datetime()
  {
    var data = Data(CreatedUtc, CreatedUtc);
    var record = data.ToPrincipal().Record with
    {
      LastUpdated = new DateTimeOffset(UpdatedUtc),
    };

    var actual = data.UpdateData(record);

    actual.LastUpdated.Should().Be(UpdatedUtc);
    actual.LastUpdated.Ticks.Should().Be(UpdatedUtc.Ticks);
    actual.LastUpdated.Kind.Should().Be(DateTimeKind.Utc);
  }

  [Fact]
  public void A_non_utc_offset_is_normalised_to_the_same_instant_when_persisted()
  {
    var data = Data(CreatedUtc, CreatedUtc);
    var sgt = new DateTimeOffset(UpdatedUtc).ToOffset(TimeSpan.FromHours(8));
    var record = data.ToPrincipal().Record with { LastUpdated = sgt };

    var actual = data.UpdateData(record);

    actual.LastUpdated.Should().Be(UpdatedUtc);
    actual.LastUpdated.Kind.Should().Be(DateTimeKind.Utc);
  }

  [Fact]
  public void The_public_json_is_byte_for_byte_what_a_utc_datetime_produced_before()
  {
    var data = Data(CreatedUtc, UpdatedUtc);
    var principal = data.ToPrincipal();

    var actual = JsonSerializer.Serialize(principal.ToRes());

    actual.Should().Be(JsonSerializer.Serialize(LegacyRes(data)));
    actual.Should().Contain("\"CreatedAt\":\"2026-07-01T03:04:05.678Z\"");
    actual.Should().Contain("\"LastUpdated\":\"2026-07-01T03:11:05.678Z\"");
    actual.Should().Contain("\"created\":\"2026-07-01T03:04:05.678Z\"");
  }

  [Fact]
  public void The_public_json_stays_utc_even_when_the_domain_instants_carry_another_offset()
  {
    var principal = Data(CreatedUtc, UpdatedUtc).ToPrincipal();
    var sgt = TimeSpan.FromHours(8);
    var shifted = principal with
    {
      CreatedAt = principal.CreatedAt.ToOffset(sgt),
      Statuses = principal.Statuses.ToDictionary(x => x.Key, x => x.Value.ToOffset(sgt)),
      Record = principal.Record with { LastUpdated = principal.Record.LastUpdated.ToOffset(sgt) },
    };

    var actual = JsonSerializer.Serialize(shifted.ToRes());

    actual.Should().Be(JsonSerializer.Serialize(principal.ToRes()));
    actual.Should().NotContain("+08:00");
  }

  [Fact]
  public void The_create_response_json_is_unchanged_too()
  {
    var data = Data(CreatedUtc, UpdatedUtc);
    var principal = data.ToPrincipal() with
    {
      CreatedAt = new DateTimeOffset(CreatedUtc).ToOffset(TimeSpan.FromHours(8)),
    };

    var actual = JsonSerializer.Serialize(principal.ToRes(new PaymentSecret { Secret = "s" }));

    actual.Should().Contain("\"CreatedAt\":\"2026-07-01T03:04:05.678Z\"");
    actual.Should().Contain("\"LastUpdated\":\"2026-07-01T03:11:05.678Z\"");
    actual.Should().NotContain("+08:00");
  }

  [Fact]
  public void The_captured_payment_json_stays_a_utc_datetime()
  {
    var captured = new CapturedPayment
    {
      PaymentIntentId = "int_1",
      CapturedAmount = 10m,
      Currency = "SGD",
      CreatedAt = new DateTimeOffset(CreatedUtc).ToOffset(TimeSpan.FromHours(8)),
      Status = "SUCCEEDED",
    };

    var actual = JsonSerializer.Serialize(captured.ToRes());

    actual
      .Should()
      .Be(
        JsonSerializer.Serialize(new CapturedPaymentRes("int_1", 10m, "SGD", CreatedUtc, "SUCCEEDED"))
      );
    actual.Should().Contain("\"CreatedAt\":\"2026-07-01T03:04:05.678Z\"");
  }

  [Fact]
  public void The_status_history_edge_keeps_the_keys_and_emits_utc_datetimes()
  {
    IReadOnlyDictionary<string, DateTimeOffset> history = new Dictionary<string, DateTimeOffset>
    {
      ["created"] = new DateTimeOffset(CreatedUtc).ToOffset(TimeSpan.FromHours(8)),
    };

    var actual = history.ToUtcStatuses();

    actual.Should().ContainKey("created").WhoseValue.Should().Be(CreatedUtc);
    actual["created"].Kind.Should().Be(DateTimeKind.Utc);
  }

  private static PaymentData Data(DateTime createdAt, DateTime lastUpdated) =>
    new()
    {
      Id = Guid.NewGuid(),
      ExternalReference = "int_test",
      Gateway = "airwallex",
      CreatedAt = createdAt,
      Amount = 50m,
      CapturedAmount = 50m,
      Currency = "SGD",
      LastUpdated = lastUpdated,
      Status = "SUCCEEDED",
      Statuses = new PaymentStatusData
      {
        Statuses = [new PaymentStatusEntryData { Status = "created", Updated = createdAt }],
      },
      AdditionalData = JsonDocument.Parse("{}"),
      WalletId = Guid.NewGuid(),
    };

  // the response as the DateTime-typed domain produced it: raw stored values, no conversion
  private static PaymentPrincipalRes LegacyRes(PaymentData data) =>
    new(
      data.Id,
      data.ExternalReference,
      data.Gateway,
      data.CreatedAt,
      data.Statuses.Statuses.ToDictionary(x => x.Status, x => x.Updated),
      data.Amount,
      data.CapturedAmount,
      data.Currency,
      data.Status,
      data.LastUpdated,
      data.AdditionalData
    );
}
