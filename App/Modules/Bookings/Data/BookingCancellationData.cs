namespace App.Modules.Bookings.Data;

// the durable cancellation request of a Terminated card booking (see IBookingCancellationOutbox)
public class BookingCancellationData
{
  // the booking id
  public Guid Id { get; set; }

  public DateTime CreatedAt { get; set; }

  public DateTime? ConfirmedAt { get; set; }

  public DateTime? LastPublishedAt { get; set; }

  public int Publishes { get; set; }

  public DateTime? NextPublishAt { get; set; }
}
