using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class BookingOption
{
  public const string Key = "Booking";
  public bool MultiTripSubmitEnabled { get; set; } = false;
  [Range(1, 10)] public int MaxLinesPerSubmit { get; set; } = 10;

  // ---- multi-slot booking (multi-slot plan §4.6). Every flag defaults off. ----

  // lines may list alternative departure times (needs SlotAwareBuyerConfirmed and the database passport guard)
  public bool MultiSlotEnabled { get; set; } = false;

  // total times per line (first choice + alternatives)
  [Range(1, 3)] public int MaxSlotsPerLine { get; set; } = 3;

  // together lines form a party that travels on one train (needs MultiSlotEnabled's whole gate)
  public bool PartyTogetherEnabled { get; set; } = false;

  // ops confirms the slot-aware tin buyer runs AND the passport-key backfill reported zero un-keyed protected rows;
  // startup refuses either flag above without it
  public bool SlotAwareBuyerConfirmed { get; set; } = false;

  // the HMAC secret behind Bookings.PassportKey (at least 32 characters). A secret value: set it through the secret
  // store, never in a checked-in config file. Unset = new bookings are not keyed and the guard cannot be turned on.
  public string? PassportKeySecret { get; set; }

  // minutes before departure after which a time stops being bought (tin buffers.closing); shared by reads and the
  // buying guard through BookingSlotRules.ClosingBuffer, set once at startup
  [Range(0, 1440)] public int SlotClosingBufferMinutes { get; set; } = 120;

  // how often the multi-slot safety sweep runs (fence resolution, unreconciled markers, passport-key retention)
  [Range(1, 1440)] public int SafetySweepMinutes { get; set; } = 5;

  // POST Booking/machine/ktmb-not-paid: tin's KTMB-proof-backed resolution that reopens a fenced, unclear (Recovering)
  // feature row as Pending. Off = 409 feature_disabled and nothing changes. Staging first; production stays off until
  // the owner enables it.
  public bool KtmbNotPaidEnabled { get; set; } = false;

  // the not-paid resolution is refused (409 past_cutoff) when the attempt's train departs within this many minutes
  [Range(0, 1440)] public int KtmbNotPaidDepartureBufferMinutes { get; set; } = 15;

  // ... and (409 past_cutoff) when more than this many hours passed since the attempt's pay fence started
  [Range(1, 720)] public int KtmbNotPaidMaxHours { get; set; } = 24;

  public const int MinPassportKeySecretLength = 32;

  public bool PassportKeyConfigured() =>
    this.PassportKeySecret is { } s && s.Trim().Length >= MinPassportKeySecretLength;

  // startup rule (§4.6): a config mistake stops the deploy instead of running half on. Returns null when valid.
  public string? MultiSlotConfigProblem()
  {
    if ((this.MultiSlotEnabled || this.PartyTogetherEnabled) && !this.SlotAwareBuyerConfirmed)
      return "Booking:MultiSlotEnabled / Booking:PartyTogetherEnabled require Booking:SlotAwareBuyerConfirmed";
    if (this.SlotAwareBuyerConfirmed && !this.PassportKeyConfigured())
      return $"Booking:SlotAwareBuyerConfirmed requires Booking:PassportKeySecret (at least {MinPassportKeySecretLength} characters)";
    if (!string.IsNullOrEmpty(this.PassportKeySecret) && !this.PassportKeyConfigured())
      return $"Booking:PassportKeySecret must be at least {MinPassportKeySecretLength} characters";
    return null;
  }
}
