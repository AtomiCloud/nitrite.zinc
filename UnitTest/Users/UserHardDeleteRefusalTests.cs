using System.IO;
using System.Text.Json;
using App.Error.V1;
using App.Modules.Users.Data;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Exceptions;
using Domain.User;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnitTest.Cards;
using UnitTest.Pii;

namespace UnitTest.Users;

// Admin DELETE /api/v1/User/{id} used to answer a raw 500 when another kept row
// still referenced the account: Postgres refuses that DELETE with a foreign
// key violation. It now refuses with a problem of its own: type user_has_records,
// title "Account has records", and a detail that names the PDPA erasure
// endpoint. Retained attempt evidence keeps the feature_protected problem.
public class UserHardDeleteRefusalTests
{
  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  [Fact]
  public void The_refusal_names_the_account_and_the_erasure_endpoint()
  {
    var refusal = UserRepository.UserHasRecords("account-1");

    refusal.Should().BeOfType<UserHasRecordsException>();
    refusal.UserId.Should().Be("account-1");
    refusal.Message.Should().Contain("POST /api/v1/User/{id}/wipe");
  }

  [Fact]
  public void The_problem_is_user_has_records_titled_Account_has_records()
  {
    var problem = new UserHasRecords("kept", "user-1");

    problem.Id.Should().Be("user_has_records");
    problem.Title.Should().Be("Account has records");
    problem.Version.Should().Be("v1");
    // ASP.NET Core serializes with JsonSerializerDefaults.Web (camelCase)
    JsonSerializer.Serialize(problem, Web).Should().Be(
      "{\"detail\":\"kept\",\"code\":\"user_has_records\",\"userId\":\"user-1\"}");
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

  [Fact]
  public async Task The_refusal_crosses_the_wire_as_its_own_409_problem()
  {
    var users = Stub<IUserService>.Make(out var stub);
    stub.Handlers[nameof(IUserService.Delete)] = _ => Task.FromResult((Result<Unit?>)UserRepository.UserHasRecords("account"));
    await using var host = await PiiHost.Start(users);
    var (status, body, raw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "operator", "admin");

    status.Should().Be(409, raw);
    body.GetProperty("status").GetInt32().Should().Be(409);
    body.GetProperty("type").GetString().Should().EndWith("/v1/user_has_records");
    body.GetProperty("title").GetString().Should().Be("Account has records");
    body.GetProperty("detail").GetString().Should().Contain("POST /api/v1/User/{id}/wipe");
    var data = body.GetProperty("data");
    data.GetProperty("code").GetString().Should().Be("user_has_records");
    data.GetProperty("userId").GetString().Should().Be("account");
    data.GetProperty("detail").GetString().Should().Be(body.GetProperty("detail").GetString());
  }

  [Fact]
  public async Task Retained_evidence_keeps_the_feature_protected_problem()
  {
    var users = Stub<IUserService>.Make(out var stub);
    stub.Handlers[nameof(IUserService.Delete)] = _ =>
      Task.FromResult((Result<Unit?>)new BookingSubmitException(409, "feature_protected", "retained evidence"));
    await using var host = await PiiHost.Start(users);
    var (status, body, raw, _) = await host.Send(HttpMethod.Delete, "/api/v1/User/account", "operator", "admin");

    status.Should().Be(409, raw);
    body.GetProperty("type").GetString().Should().EndWith("/v1/booking_submission_problem");
    body.GetProperty("data").GetProperty("code").GetString().Should().Be("feature_protected");
  }

  // the shared error portal reads this index to document every problem type
  [Fact]
  public async Task The_error_index_lists_the_new_problem_with_its_title()
  {
    await using var host = await PiiHost.Start();
    var (status, body, raw, _) = await host.Get("/api/v1/error-info", null, "");

    status.Should().Be(200, raw);
    body.EnumerateArray().Select(x => x.GetString()).Should().Contain("user_has_records");
    var (one, info, infoRaw, _) = await host.Get("/api/v1/error-info/user_has_records", null, "");
    one.Should().Be(200, infoRaw);
    info.GetProperty("id").GetString().Should().Be("user_has_records");
    info.GetProperty("title").GetString().Should().Be("Account has records");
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
