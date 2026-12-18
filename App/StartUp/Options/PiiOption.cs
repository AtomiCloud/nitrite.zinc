namespace App.StartUp.Options;

// Optional. Nothing here is required to run; the defaults are the safe ones.
public class PiiOption
{
  public const string Key = "Pii";

  // keys the one-way reference stored for unknown / malformed ids in the PII
  // audit table; set it from a secret in every real landscape
  public string? ReferenceKey { get; set; }

  // The audit table stores the connection address. X-Forwarded-For is honoured
  // ONLY when the direct peer is one of these (our ingress): addresses and/or
  // CIDR networks such as "10.42.0.0/16". Empty = trust nobody (loopback only).
  public string[] KnownProxies { get; set; } = [];

  public string[] KnownNetworks { get; set; } = [];
}
