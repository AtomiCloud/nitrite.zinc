using App.Modules.Users.Data;
using Domain.User;
using DataMapper = App.Modules.Users.Data.UserMapper;

namespace UnitTest.Users;

// Token sync (PUT /v1/users/{id}) vs the stored email: a sync without an ID
// token (argon sends none when its ID token is stale) must not blank the
// address, or no booking/ticket email reaches the user (verified-only rule).
public class UserEmailSyncTests
{
  private static UserData Stored() =>
    new() { Id = "user-1", Username = "seal", Email = "seal@example.com", EmailVerified = true };

  [Fact]
  public void Sync_without_email_information_keeps_the_stored_address()
  {
    var data = DataMapper.Update(Stored(), new UserRecord { Username = "seal", Email = null, EmailVerified = null });

    data.Email.Should().Be("seal@example.com");
    data.EmailVerified.Should().BeTrue();
  }

  [Fact]
  public void Sync_with_a_new_email_from_the_id_token_overwrites_it()
  {
    var data = DataMapper.Update(Stored(), new UserRecord { Username = "seal", Email = "new@example.com", EmailVerified = true });

    data.Email.Should().Be("new@example.com");
    data.EmailVerified.Should().BeTrue();
  }

  [Fact]
  public void Sync_with_an_unverified_email_records_it_as_unverified()
  {
    var data = DataMapper.Update(Stored(), new UserRecord { Username = "seal", Email = "other@example.com", EmailVerified = false });

    data.Email.Should().Be("other@example.com");
    data.EmailVerified.Should().BeFalse();
  }

  [Fact]
  public void First_email_added_later_in_logto_reaches_a_user_who_had_none()
  {
    var none = new UserData { Id = "user-2", Username = "old" };
    var data = DataMapper.Update(none, new UserRecord { Username = "old", Email = "old@example.com", EmailVerified = true });

    data.Email.Should().Be("old@example.com");
    data.EmailVerified.Should().BeTrue();
  }
}
