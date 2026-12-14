using System.Text.Json.Serialization;
using Domain.Booking;

namespace App.Error.V1;

public class BookingSubmissionProblem(BookingSubmitException error) : IDomainProblem
{
  [JsonIgnore] public string Id => "booking_submission_problem";
  [JsonIgnore] public string Title => "Separate bookings could not be submitted";
  [JsonIgnore] public string Version => "v1";
  public string Detail => error.Message;
  public string Code => error.Code;
  public IReadOnlyList<BookingLineQuote> Lines => error.Lines;
}
