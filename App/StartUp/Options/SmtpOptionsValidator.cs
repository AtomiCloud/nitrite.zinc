using Microsoft.Extensions.Options;

namespace App.StartUp.Options;

// Startup validation for the whole Smtp dictionary (DataAnnotations do not reach dictionary values):
// per mailbox, the shape required by its Transport (see SmtpTransportPolicy.Shape). Messages name the
// mailbox and the field, never a value.
public class SmtpOptionsValidator : IValidateOptions<Dictionary<string, SmtpOption>>
{
  public ValidateOptionsResult Validate(string? name, Dictionary<string, SmtpOption> options)
  {
    var problems = options
      .Select(kv => SmtpTransportPolicy.Shape(kv.Key, kv.Value))
      .Where(p => p is not null)
      .Select(p => p!)
      .ToArray();
    return problems.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
  }
}
