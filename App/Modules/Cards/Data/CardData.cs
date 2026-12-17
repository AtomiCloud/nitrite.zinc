using System.ComponentModel.DataAnnotations;
using App.Modules.Users.Data;

namespace App.Modules.Cards.Data;

// one Airwallex customer per user (merchant_customer_id = the user id)
public class PaymentCustomerData
{
  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  [MaxLength(128)]
  public string AirwallexCustomerId { get; set; } = string.Empty;

  public DateTime CreatedAt { get; set; }

  public UserData? User { get; set; }
}

// Every gateway consent id ever seen for a user (append only) with the latest verdict. An erasure revokes
// all of them; a terminal verdict (disabled / rejected) is sticky and blocks any later activation.
public class CardConsentData
{
  [MaxLength(128)]
  public string ConsentId { get; set; } = string.Empty;

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  public Guid? CardId { get; set; }

  // ConsentVerdict of the newest snapshot
  public byte Verdict { get; set; }

  // when that snapshot was read from the gateway
  public DateTime ReadAt { get; set; }

  public bool Terminal { get; set; }

  public DateTime SeenAt { get; set; }
}

// CARD-V1 section 2.3. Status: 0 Pending, 1 Active, 2 Invalid, 3 Removed, 4 Failed.
// A unique partial index allows ONE current (Active or Invalid) card per user.
public class SavedCardData
{
  public Guid Id { get; set; }

  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  public byte Status { get; set; }

  // unique; null until the consent is verified
  [MaxLength(128)]
  public string? ConsentId { get; set; }

  [MaxLength(128)]
  public string? PaymentMethodId { get; set; }

  [MaxLength(32)]
  public string? Brand { get; set; }

  [MaxLength(4)]
  public string? Last4 { get; set; }

  public int? ExpMonth { get; set; }

  public int? ExpYear { get; set; }

  [MaxLength(64)]
  public string? ThreeDsResult { get; set; }

  [MaxLength(256)]
  public string? InvalidReason { get; set; }

  public DateTime? InvalidAt { get; set; }

  public int Reactivations { get; set; }

  // minted at setup start; the consent must carry it (metadata.setup_ref)
  [MaxLength(64)]
  public string? SetupRef { get; set; }

  // the amount-0 gateway intent the hosted page confirms; Complete reads the consent from it
  [MaxLength(128)]
  public string? IntentId { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime UpdatedAt { get; set; }

  public UserData? User { get; set; }
}

// A consent revocation that must reach the gateway. Written in the SAME transaction
// as the local state change (card removed / replaced), so a crash or a gateway outage
// never loses one; a worker (and every card call) retries until the gateway confirms.
public class ConsentDisableJobData
{
  public Guid Id { get; set; }

  [MaxLength(128)]
  public string ConsentId { get; set; } = string.Empty;

  // null for a consent that never became a card (stray / pending at wipe)
  public Guid? CardId { get; set; }

  public int Attempts { get; set; }

  // exponential back-off: a revocation the gateway keeps refusing must not block newer ones
  public DateTime? NextAttemptAt { get; set; }

  [MaxLength(512)]
  public string? LastError { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime? DoneAt { get; set; }
}
