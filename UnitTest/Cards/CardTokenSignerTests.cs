using Domain.Card;
using FluentAssertions;

namespace UnitTest.Cards;

// CARD-V1 section 2.7 / D3: signed email token over (userId, cardId, invalidAt), 14 days
public class CardTokenSignerTests
{
  private static readonly DateTime At = new(2026, 12, 14, 3, 0, 0, 123, DateTimeKind.Utc);

  private static CardTokenSigner Make(FakeClock clock, string key = "unit-test-email-token-key-123456") =>
    new(new CardSettings { EmailTokenKey = key }, clock);

  [Fact]
  public void RoundTripsUserCardAndInvalidAt()
  {
    // Arrange
    var clock = new FakeClock(DateTimeOffset.UtcNow);
    var s = Make(clock);
    var card = Guid.NewGuid();
    // Act
    var (t, e) = s.Verify(s.Create("user_1", card, At));
    // Assert
    e.Should().Be(CardTokenError.None);
    t!.UserId.Should().Be("user_1");
    t.CardId.Should().Be(card);
    t.InvalidAt.Should().Be(At);
  }

  [Fact]
  public void IsValidForFourteenDaysThenExpires()
  {
    // Arrange
    var clock = new FakeClock(DateTimeOffset.UtcNow);
    var s = Make(clock);
    // Act
    var token = s.Create("u", Guid.NewGuid(), At);
    clock.Advance(TimeSpan.FromDays(13.9));
    // Assert
    s.Verify(token).Error.Should().Be(CardTokenError.None);
    clock.Advance(TimeSpan.FromDays(0.2));
    s.Verify(token).Error.Should().Be(CardTokenError.Expired);
  }

  [Fact]
  public void RejectsATamperedPayload()
  {
    // Arrange
    var clock = new FakeClock(DateTimeOffset.UtcNow);
    var s = Make(clock);
    var a = s.Create("user_a", Guid.NewGuid(), At);
    var b = s.Create("user_b", Guid.NewGuid(), At);
    // user_b's payload with user_a's signature
    var forged = b.Split('.')[0] + "." + a.Split('.')[1];
    // Act & Assert
    s.Verify(forged).Error.Should().Be(CardTokenError.Invalid);
  }

  [Fact]
  public void RejectsATokenSignedWithAnotherKey()
  {
    // Arrange
    var clock = new FakeClock(DateTimeOffset.UtcNow);
    var token = Make(clock, "another-key-another-key-another").Create("u", Guid.NewGuid(), At);
    // Act & Assert
    Make(clock).Verify(token).Error.Should().Be(CardTokenError.Invalid);
  }

  public static TheoryData<string?> RejectsMalformedTokensWithoutThrowingData =>
    new()
    {
      { null },
      { "" },
      { "   " },
      { "garbage" },
      { "a.b.c" },
      { "!!!.???" },
      { "e30.e30" },
    };

  [Theory]
  [MemberData(nameof(RejectsMalformedTokensWithoutThrowingData))]
  public void RejectsMalformedTokensWithoutThrowing(string? token)
  {
    // Arrange
    var s = Make(new FakeClock(DateTimeOffset.UtcNow));
    // Act & Assert
    s.Verify(token).Error.Should().Be(CardTokenError.Invalid);
  }

  [Fact]
  public void RefusesToSignOrVerifyWithoutAKey()
  {
    // Arrange
    var s = Make(new FakeClock(DateTimeOffset.UtcNow), "");
    // Act
    var act = () => s.Create("u", Guid.NewGuid(), At);
    // Assert
    act.Should().Throw<InvalidOperationException>();
    s.Verify("anything.anything").Error.Should().Be(CardTokenError.Invalid);
  }
}
