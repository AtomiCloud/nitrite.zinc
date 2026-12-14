using CSharp_Result;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

// CARD-V1 section 2.5: what happens to the money once a seat is secured (capture) or the
// attempt ends without a ticket (void). The BOOKING transaction only flips the charge state
// (so "ticket delivered" and "capture owed" commit together); the gateway calls happen AFTER
// the commit, and the worker finishes whatever a crash or an outage left open.
public enum CaptureKind
{
  // the gateway says the money is captured
  Captured,

  // timeout / 5xx / unclear: the gateway may have captured; the worker retries the SAME request id
  Unknown,

  // the gateway definitively refused the capture
  Refused,
}

public record CaptureOutcome
{
  public required CaptureKind Kind { get; init; }
  public decimal Amount { get; init; }
  public string? Code { get; init; }
}

public interface ICardSettlement
{
  // INSIDE the booking transaction (Complete): the booking's Authorized charge becomes Capturing,
  // under the per-user lock. null = there is no authorised charge to capture (the ticket is still delivered).
  Task<Result<CardCharge?>> BeginCapture(Guid bookingId);

  // AFTER the commit; never throws. Captured / CaptureFailed, or left Capturing for the worker.
  Task Capture(CardCharge charge);

  // AFTER the commit of a transition that ends a card booking's attempt WITHOUT a ticket (revert,
  // cancel, duplicate, refund, expiry): cancels the open authorisation. Never throws; whatever
  // cannot be confirmed now is finished by the reconciler.
  Task ReleaseHold(Guid bookingId);

  // admin: release one unresolved hold by hand. false = refused (not an open hold, or its booking is
  // still buying / bought) or the gateway could not confirm the cancel.
  Task<Result<bool>> AdminVoid(Guid chargeId);

  // the worker: retries Capturing charges older than `olderThan`; returns how many ended
  Task<int> RetryCaptures(DateTime olderThan, int limit = 50);
}

public class CardSettlement(
  ICardChargeRepository charges,
  Domain.Booking.IBookingRepository bookings,
  ICardPaymentGateway gateway,
  ILogger<CardSettlement> logger
) : ICardSettlement
{
  // how long a Capturing charge may stay unresolved before we shout (the worker keeps retrying)
  public static readonly TimeSpan AlertAfter = TimeSpan.FromMinutes(10);

  public Task<Result<CardCharge?>> BeginCapture(Guid bookingId) => charges.StartCapture(bookingId);

  public async Task Capture(CardCharge charge)
  {
    try
    {
      var o = await gateway.Capture(charge);
      switch (o.Kind)
      {
        case CaptureKind.Captured:
          await charges.MarkCaptured(charge.Id, o.Amount);
          break;
        case CaptureKind.Refused:
          // the ticket is already delivered: the admin chases payment from the CaptureFailed list (D4)
          await charges.MarkCaptureFailed(charge.Id, o.Code);
          logger.LogError("Capture of charge {ChargeId} (booking {BookingId}) was refused: {Code}", charge.Id, charge.BookingId, o.Code);
          break;
        default:
          logger.LogWarning("Capture of charge {ChargeId} is unclear; the worker retries", charge.Id);
          await charges.Backoff(charge.Id);
          break;
      }
    }
    catch (Exception e)
    {
      logger.LogError(e, "Capture of charge {ChargeId} failed unexpectedly; the worker retries", charge.Id);
    }
  }

  public async Task ReleaseHold(Guid bookingId)
  {
    try
    {
      var live = await charges.GetLiveForBooking(bookingId);
      if (live.IsFailure() || live.SuccessOrDefault() is not { State: CardChargeState.Authorized } c)
        return;
      if (c.IntentId == null)
        return;
      // true only when the gateway CONFIRMS the intent is cancelled
      if (await gateway.Void(c.Id, c.IntentId))
        await charges.Transition(c.Id, CardChargeState.Authorized, CardChargeState.Voided, c.IntentId);
      else
        logger.LogWarning("Could not confirm the void of charge {ChargeId}; the reconciler finishes it", c.Id);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Releasing the card hold of booking {BookingId} failed; the reconciler finishes it", bookingId);
    }
  }

  public async Task<Result<bool>> AdminVoid(Guid chargeId)
  {
    var got = await charges.Get(chargeId);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    if (got.SuccessOrDefault() is not { IntentId: not null } c || c.State is not (CardChargeState.Authorized or CardChargeState.Unknown))
      return false;
    var b = await bookings.Get(null, c.BookingId);
    if (b.IsFailure())
      return b.FailureOrDefault()!;
    // a hold that belongs to a booking that is buying / bought is the capture path's, never an admin's
    if (b.SuccessOrDefault()?.Principal.Status.Status is Domain.Booking.BookStatus.Buying or Domain.Booking.BookStatus.Completed or Domain.Booking.BookStatus.Recovering)
      return false;
    if (!await gateway.Void(c.Id, c.IntentId))
      return false;
    var t = await charges.Transition(c.Id, c.State, CardChargeState.Voided, c.IntentId);
    logger.LogWarning("Admin released card charge {ChargeId}", c.Id);
    return t.IsSuccess() && t.SuccessOrDefault();
  }

  public async Task<int> RetryCaptures(DateTime olderThan, int limit = 50)
  {
    var list = await charges.ListCapturing(olderThan, limit);
    if (list.IsFailure())
    {
      logger.LogError(list.FailureOrDefault(), "Could not list capturing charges");
      return 0;
    }
    var ended = 0;
    foreach (var c in list.SuccessOrDefault()!)
    {
      if (DateTime.UtcNow - c.UpdatedAt > AlertAfter)
        logger.LogError("Charge {ChargeId} (booking {BookingId}) has been Capturing for over {Minutes} minutes", c.Id, c.BookingId, AlertAfter.TotalMinutes);
      await this.Capture(c);
      var again = await charges.Get(c.Id);
      if (again.IsSuccess() && again.SuccessOrDefault() is { State: not CardChargeState.Capturing })
        ended++;
    }
    return ended;
  }
}
