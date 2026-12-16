using System.ComponentModel;
using System.Text.Json.Serialization;
using Domain.Booking;

namespace App.Error.V1;

[Description("Separate bookings were refused; line problems contain zero-based indices and stable reason codes")]
public class BookingSubmissionProblem(BookingSubmitException error) : IDomainProblem
{
  // The shared error portal discovers problem types with Activator.CreateInstance.
  public BookingSubmissionProblem() : this(new BookingSubmitException(422, "line_problems", "Separate bookings could not be submitted")) { }

  [JsonIgnore] public string Id => "booking_submission_problem";
  [JsonIgnore] public string Title => "Separate bookings could not be submitted";
  [JsonIgnore] public string Version => "v1";
  public string Detail => error.Message;
  public string Code => error.Code;
  public IReadOnlyList<BookingLineQuote> Lines => error.Lines;
}
