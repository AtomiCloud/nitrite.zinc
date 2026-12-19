using CSharp_Result;

namespace App.Modules.Common;

// EmailSnapshotAt: the iat of the validated ID token the email claims came from. NULL means NO ID token
// was supplied (nothing is known about the email: keep the stored one). Non-null means a validated ID
// token WAS supplied, so Email/EmailVerified (even when null = claims absent) are the authoritative
// identity snapshot as of that instant.
public record UserToken(string? Email, bool? EmailVerified, string[]? Roles, DateTime? EmailSnapshotAt = null);

public interface ITokenDataExtractor
{
  Task<Result<UserToken>> ExtractFromToken(string? idToken, string? accessToken);
}
