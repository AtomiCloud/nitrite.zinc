using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class BookingOption
{
  public const string Key = "Booking";
  public bool MultiTripSubmitEnabled { get; set; } = false;
  [Range(1, 10)] public int MaxLinesPerSubmit { get; set; } = 10;
}
