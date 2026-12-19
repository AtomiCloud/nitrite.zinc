using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class AppOption
{
  public const string Key = "App";

  [Required, MinLength(2)]
  public string Landscape { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Platform { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Service { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Module { get; set; } = string.Empty;

  [Required, RegularExpression(@"\d+\.\d+\.\d+")]
  public string Version { get; set; } = string.Empty;

  [Required]
  public bool GenerateConfig { get; set; } = true;

  [Required]
  public bool EnableSwagger { get; set; } = true;

  public bool EnablePaymentWorkers { get; set; } = true;

  // Landscapes allowed to attach a real mail relay (a non-loopback SMTP host, or Ses). Unset/empty = the
  // built-in default ("raichu" only: SmtpTransportPolicy.DefaultRelayLandscapes). Email transport ONLY:
  // it never widens the money / notification-recipient fences (those stay on LandscapePolicy.Serving).
  // Nullable on purpose: the configuration binder appends to a non-null array default instead of replacing it.
  // Like every .NET configuration array, indexed keys MERGE across layers (settings.yaml, overlay, env): set
  // the list in exactly ONE layer; a shorter override keeps the lower layers' higher indexes.
  public string[]? SmtpRelayLandscapes { get; set; }

  [Required, MinLength(1)]
  public string DefaultCors { get; set; } = string.Empty;

  [Required, AllowedValues("Server", "Migration")]
  public string Mode { get; set; } = string.Empty;
}
