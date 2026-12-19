using System.IO;
using App.Modules.Users.Data;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.User;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Users;

// Admin DELETE /api/v1/User/{id} used to answer a raw 500 when another kept row
// still referenced the account: Postgres refuses that DELETE with a foreign
// key violation. It now refuses with the same 409 problem shape as
// feature_protected: code user_has_records, and a detail that names the PDPA
// erasure endpoint.
public class UserHardDeleteRefusalTests
{
  [Fact]
  public void The_refusal_is_a_409_whose_detail_names_the_erasure_endpoint()
  {
    var refusal = UserRepository.UserHasRecords();

    refusal.Status.Should().Be(409);
    refusal.Code.Should().Be("user_has_records");
    refusal.Message.Should().Contain("POST /api/v1/User/{id}/wipe");
    refusal.Lines.Should().BeEmpty("a refusal about the account is not a line problem");
  }

  private static PostgresException Pg(string sqlState) => new($"database failure {sqlState}", "ERROR", "ERROR", sqlState);

  [Theory]
  [InlineData(PostgresErrorCodes.ForeignKeyViolation, true)]
  [InlineData(PostgresErrorCodes.UniqueViolation, false)]
  [InlineData(PostgresErrorCodes.ExclusionViolation, false)]
  [InlineData(PostgresErrorCodes.CheckViolation, false)]
  [InlineData(PostgresErrorCodes.NotNullViolation, false)]
  [InlineData(PostgresErrorCodes.SerializationFailure, false)]
  public void Only_a_foreign_key_violation_is_recognised_however_EF_wraps_it(string sqlState, bool refused)
  {
    var pg = Pg(sqlState);
    Exception[] shapes =
    [
      pg, // the single-statement DELETE, as production runs it
      new ReferenceConstraintException("Reference constraint violation", pg), // a save, with the exception processor
      new DbUpdateException("save failed", pg), // a save, without one
    ];

    foreach (var shape in shapes)
      UserRepository.ForeignKeyViolation(shape).Should().Be(refused ? pg : null, shape.GetType().Name);
  }

  [Fact]
  public void No_other_failure_counts_as_a_reference_violation()
  {
    Exception[] others =
    [
      new IOException("connection lost"),
      new DbUpdateException("connection lost", new IOException("connection lost")),
      new DbUpdateConcurrencyException("the row vanished"),
      new InvalidOperationException("not a database error"),
    ];

    foreach (var other in others)
      UserRepository.ForeignKeyViolation(other).Should().BeNull(other.GetType().Name);
  }

  [Theory]
  [InlineData("user_has_records")]
  [InlineData("feature_protected")]
  public async Task A_refusal_crosses_the_wire_as_a_409_problem_carrying_its_code(string code)
  {
    var users = Stub<IUserService>.Make(out var stub);
    stub.Handlers[nameof(IUserService.Delete)] = _ => Task.FromResult((Result<Unit?>)
      (code == "user_has_records" ? UserRepository.UserHasRecords() : new BookingSubmitException(409, code, "retained evidence")));
    await using var host = await PiiHost.Start(users);
    var (status, body, raw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "operator", "admin");

    status.Should().Be(409, raw);
    body.GetProperty("status").GetInt32().Should().Be(409);
    body.GetProperty("type").GetString().Should().EndWith("/v1/booking_submission_problem");
    body.GetProperty("data").GetProperty("code").GetString().Should().Be(code);
    body.GetProperty("detail").GetString().Should().Be(body.GetProperty("data").GetProperty("detail").GetString());
    if (code == "user_has_records")
      body.GetProperty("detail").GetString().Should().Contain("POST /api/v1/User/{id}/wipe");
  }

  [Theory]
  [InlineData(true, 204)]
  [InlineData(false, 404)]
  public async Task An_account_without_kept_records_is_still_deleted(bool exists, int expected)
  {
    var users = Stub<IUserService>.Make(out var stub);
    stub.Handlers[nameof(IUserService.Delete)] = _ => Task.FromResult(exists
      ? new Result<Unit?>(new Unit())
      : new Result<Unit?>((Unit?)null));
    await using var host = await PiiHost.Start(users);
    var (status, _, raw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "operator", "admin");

    status.Should().Be(expected, raw);
  }

  [Fact]
  public async Task Only_an_admin_may_hard_delete_an_account()
  {
    var users = Stub<IUserService>.Make(out var stub);
    await using var host = await PiiHost.Start(users);
    var (anonymous, _, anonymousRaw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", null, "");
    var (customer, _, customerRaw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "customer", "");

    anonymous.Should().Be(401, anonymousRaw);
    customer.Should().Be(403, customerRaw);
    stub.Calls.Should().BeEmpty("the refusal path is never reached without the admin role");
  }
}
