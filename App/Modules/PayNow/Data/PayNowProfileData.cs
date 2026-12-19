using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace App.Modules.PayNow.Data;

// one PayNow payout profile per user; removed with the user (FK cascade) and by the PDPA wipe
[Table("user_paynow_profiles")]
public class PayNowProfileData
{
  [Key]
  [Column("user_id")]
  [MaxLength(128)]
  public string UserId { get; set; } = string.Empty;

  [Column("legal_name")]
  public string LegalName { get; set; } = string.Empty;

  [Column("phone")]
  public string Phone { get; set; } = string.Empty;

  [Column("updated_at")]
  public DateTime UpdatedAt { get; set; }
}
