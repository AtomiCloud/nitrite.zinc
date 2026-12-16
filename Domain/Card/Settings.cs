namespace Domain.Card;

// Card-on-file knobs the domain needs (filled from Payment:Card:* in App)
public record CardSettings
{
  // times the "I have updated my card" button may revive one card after a decline (D2)
  public int ReactivationsPerCard { get; init; } = 1;

  // card setups a user may start per rolling 24 hours
  public int MaxSetupsPerDay { get; init; } = 5;

  // HMAC key for the card-declined email token
  public string EmailTokenKey { get; init; } = string.Empty;

  // how long a card-declined email token stays valid
  public int TokenValidDays { get; init; } = 14;

  // verify 3DS + merchant/unscheduled on a consent (see ConsentVerification); false = status VERIFIED only
  public bool StrictConsentChecks { get; init; } = true;

  // strict mode also requires a successful 3DS outcome; false relaxes ONLY that (the merchant / unscheduled / setup_ref
  // checks stay), for issuers that go frictionless without running 3DS
  public bool Require3ds { get; init; } = true;

  // 3DS outcomes that count as success in strict mode (anything else = not verified)
  public IReadOnlyCollection<string> ThreeDsSuccessValues { get; init; } = ConsentVerification.DefaultThreeDsSuccess;
  // the whole create + confirm inside Booking buying/{id}
  public int AuthTimeoutSeconds { get; init; } = 10;

  // at most one card-declined email per user per this many hours
  public int DeclineEmailWindowHours { get; init; } = 6;
}
