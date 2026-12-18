using App.Modules.Users.Data;
using Domain.User;
using DataMapper = App.Modules.Users.Data.UserMapper;

namespace UnitTest.Users;

// Token sync (PUT /v1/users/{id}) vs the stored email. A sync WITHOUT an ID token (argon sends none
// when its ID token is stale) must not blank the address, or no booking/ticket email reaches the
// user (verified-only rule). A validated ID token WITHOUT email claims IS authoritative and clears
// the pair (the address was removed at the identity provider). An older still-valid token must not
// roll a newer snapshot back.
public class UserEmailSyncTests
{
  private static readonly DateTime T1 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime T2 = T1.AddMinutes(30);

  private static UserData Stored() =>
    new()
    {
      Id = "user-1",
      Username = "seal",
      Email = "seal@example.com",
      EmailVerified = true,
      EmailSnapshotAt = T1,
    };

  private static UserRecord Rec(string? email, bool? verified, DateTime? at) =>
    new()
    {
      Username = "seal",
      Email = email,
      EmailVerified = verified,
      EmailSnapshotAt = at,
    };

  [Fact]
  public void No_id_token_keeps_the_stored_address_and_verification()
  {
    var data = DataMapper.Update(Stored(), Rec(null, null, null));

    data.Email.Should().Be("seal@example.com");
    data.EmailVerified.Should().BeTrue();
    data.EmailSnapshotAt.Should().Be(T1);
  }

  [Fact]
  public void Id_token_without_email_claims_clears_both_as_an_authoritative_snapshot()
  {
    var data = DataMapper.Update(Stored(), Rec(null, null, T2));

    data.Email.Should().BeNull();
    data.EmailVerified.Should().BeNull();
    data.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public void Id_token_with_a_new_email_overwrites_it()
  {
    var data = DataMapper.Update(Stored(), Rec("new@example.com", true, T2));

    data.Email.Should().Be("new@example.com");
    data.EmailVerified.Should().BeTrue();
    data.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public void Id_token_with_an_unverified_email_records_it_as_unverified()
  {
    var data = DataMapper.Update(Stored(), Rec("other@example.com", false, T2));

    data.Email.Should().Be("other@example.com");
    data.EmailVerified.Should().BeFalse();
  }

  [Fact]
  public void An_older_token_after_a_newer_one_does_not_roll_the_snapshot_back()
  {
    var data = DataMapper.Update(Stored(), Rec(null, null, T2)); // newer: address removed
    data = DataMapper.Update(data, Rec("seal@example.com", true, T1)); // older, still-valid token

    data.Email.Should().BeNull();
    data.EmailVerified.Should().BeNull();
    data.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public void An_older_token_cannot_overwrite_a_newer_changed_address()
  {
    var data = DataMapper.Update(Stored(), Rec("new@example.com", true, T2));
    data = DataMapper.Update(data, Rec("seal@example.com", true, T1));

    data.Email.Should().Be("new@example.com");
  }

  [Fact]
  public void A_newer_token_after_an_older_one_applies()
  {
    var data = DataMapper.Update(Stored(), Rec("new@example.com", true, T2));

    data.Email.Should().Be("new@example.com");
    data.EmailSnapshotAt.Should().Be(T2);
  }

  [Fact]
  public void First_email_added_later_in_logto_reaches_a_user_who_had_none()
  {
    var none = new UserData { Id = "user-2", Username = "old" };
    var data = DataMapper.Update(none, Rec("old@example.com", true, T1));

    data.Email.Should().Be("old@example.com");
    data.EmailVerified.Should().BeTrue();
    data.EmailSnapshotAt.Should().Be(T1);
  }

  [Fact]
  public void A_legacy_row_with_no_stored_snapshot_accepts_any_snapshot()
  {
    var legacy = new UserData { Id = "user-3", Username = "old", Email = "x@example.com", EmailVerified = true };
    var data = DataMapper.Update(legacy, Rec(null, null, T1));

    data.Email.Should().BeNull();
    data.EmailSnapshotAt.Should().Be(T1);
  }
}
