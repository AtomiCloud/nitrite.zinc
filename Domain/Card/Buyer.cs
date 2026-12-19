using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace Domain.Card;

// "buying/{id}" for a CARD booking (CARD-V1 section 2.5)
public interface ICardBuyer
{
  // The booking is Pending and the seat is held by tin. Authorise the saved card
  // for the booking's total; on success the booking becomes Buying. Failures are
  // CardOperationExceptions: PaymentRequired/card_declined (402), Conflict/
  // card_auth_unknown or stale (409).
  Task<Result<BookingPrincipal?>> Buy(Guid bookingId);

  Task<Result<BookingPrincipal?>> Buy(Guid bookingId, TimeOnly? time) => this.Buy(bookingId);
}

public class CardBuyer(
  IBookingRepository bookings,
  ITransactionManager transaction,
  ICardRepository cards,
  ICardChargeRepository charges,
  ICardPaymentGateway gateway,
  ICardNotificationService notifications,
  ICardService cardService,
  CardSettings settings,
  TimeProvider clock,
  ILogger<CardBuyer> logger
) : ICardBuyer
{
  private static Result<T> Fail<T>(CardFailureKind kind, string code, string message) =>
    new CardOperationException(kind, code, message);

  private sealed record Opened(Booking.Booking Booking, SavedCard Card, string CustomerId, CardCharge Charge,
    TimeOnly? Time);

  public Task<Result<BookingPrincipal?>> Buy(Guid bookingId) => this.Buy(bookingId, null);

  public async Task<Result<BookingPrincipal?>> Buy(Guid bookingId, TimeOnly? time)
  {
    // txn 1 (short): guard + open the charge. Nothing external happens in here.
    var opened = await transaction.StartReadCommitted(() => this.Open(bookingId, time));
    if (opened.IsFailure())
      return opened.FailureOrDefault()!;
    var o = opened.SuccessOrDefault()!;

    // outside any transaction: the gateway round trip, bounded by AuthTimeoutSeconds
    var outcome = await gateway.Authorize(
      new CardAuthRequest
      {
        ChargeOrderId = o.Charge.OrderId,
        CustomerId = o.CustomerId,
        ConsentId = o.Card.ConsentId!,
        Amount = o.Charge.Amount,
        BookingId = bookingId,
        ChargeId = o.Charge.Id,
        UserId = o.Charge.UserId,
        Timeout = TimeSpan.FromSeconds(settings.AuthTimeoutSeconds),
      }
    );

    return outcome.Kind switch
    {
      CardAuthKind.Authorized => await this.Authorized(o, outcome),
      CardAuthKind.Declined => await this.Declined(o, outcome),
      CardAuthKind.Unknown => await this.Unknown(o, outcome),
      _ => await this.NotSent(o, outcome),
    };
  }

  private async Task<Result<Opened>> Open(Guid id, TimeOnly? time)
  {
    var got = await bookings.GetForTransition(null, id);
    if (got.IsFailure())
      return got.FailureOrDefault()!;
    var b = got.SuccessOrDefault();
    if (b == null)
      return new NotFoundException(typeof(BookingPrincipal), id.ToString());
    var acceptable = await bookings.CheckBuying(id, time, clock.GetUtcNow());
    if (acceptable.IsFailure())
      return acceptable.FailureOrDefault()!;
    // the same guard as the wallet path
    if (b.Principal.Status.Status != BookStatus.Pending || b.Principal.Complete.BookingNumber != null)
      return new InvalidBookingOperationException(
        "Buying requires an uncaptured booking in 'Pending' Status",
        b.Principal.Status.Status,
        BookingOperations.Buy
      );

    var cur = await cards.GetCurrent(b.Principal.UserId);
    if (cur.IsFailure())
      return cur.FailureOrDefault()!;
    var card = cur.SuccessOrDefault();
    if (card is not { Status: SavedCardStatus.Active, ConsentId: not null })
      return Fail<Opened>(
        CardFailureKind.Conflict,
        CardCodes.Stale,
        "The booking's card is not usable any more"
      );
    var customer = await cards.GetCustomerId(b.Principal.UserId);
    if (customer.IsFailure())
      return customer.FailureOrDefault()!;
    if (customer.SuccessOrDefault() is not { } customerId)
      return Fail<Opened>(CardFailureKind.Conflict, CardCodes.Stale, "No payment customer");

    // D5: no card fee: the total is the price plus the priority fee, nothing else
    var amount = b.Transaction.Record.Amount + (b.Principal.PriorityFee ?? 0m);
    var charge = await charges.OpenAuthorizing(id, card.Id, b.Principal.UserId, amount);
    if (charge.IsFailure())
      return charge.FailureOrDefault()!;
    if (charge.SuccessOrDefault() is not { } c)
    {
      if (MultiSlotBooking.IsFeature(b.Principal))
        return MultiSlotBooking.Refuse("booking_not_pending", "This booking already has a card attempt in progress");
      // a live charge already exists: never authorise twice
      return Fail<Opened>(
        CardFailureKind.Conflict,
        CardCodes.CardAuthUnknown,
        "This booking already has a card charge in progress"
      );
    }
    return new Opened(b, card, customerId, c, time);
  }

  // the gateway holds the money: the booking becomes Buying, unless it changed meanwhile.
  // ONE guarded database transaction decides it (booking still Pending in the DATABASE and
  // the charge still Authorizing); a lost race voids the hold instead of overwriting.
  private async Task<Result<BookingPrincipal?>> Authorized(Opened o, CardAuthOutcome outcome)
  {
    var id = o.Booking.Principal.Id;
    var intent = outcome.IntentId;
    // a usable reference is required before the booking moves to Buying; without one the charge stays unresolved
    if (string.IsNullOrWhiteSpace(intent))
      return await this.Unknown(o, outcome);

    var moved = await charges.AuthorizeAndStartBuying(o.Charge.Id, id, intent, o.Time);
    if (moved.IsFailure() && moved.FailureOrDefault() is not BookingSubmitException)
    {
      // we cannot tell whether the commit happened: reconcile, never guess
      logger.LogError(moved.FailureOrDefault(), "Could not record the authorisation of charge {ChargeId}", o.Charge.Id);
      return Fail<BookingPrincipal?>(
        CardFailureKind.Conflict,
        CardCodes.CardAuthUnknown,
        "The card authorisation could not be recorded"
      );
    }
    if (moved.IsSuccess() && moved.SuccessOrDefault())
    {
      var now = await bookings.Get(null, id);
      return now.IsFailure()
        ? now.FailureOrDefault()!
        : (now.SuccessOrDefault()?.Principal is { } p ? p with { PaymentAttemptId = o.Charge.Id } : null).ToResult();
    }

    // the booking was cancelled (or similar) while we authorised: give the money back
    var voided = await gateway.Void(o.Charge.Id, intent);
    if (voided)
      await charges.Transition(o.Charge.Id, CardChargeState.Authorizing, CardChargeState.Voided, intent);
    else
    {
      logger.LogError(
        "Charge {ChargeId} authorised but the booking changed and the void failed: kept live (Authorized) for the safety net",
        o.Charge.Id
      );
      await charges.Transition(o.Charge.Id, CardChargeState.Authorizing, CardChargeState.Authorized, intent);
    }
    return moved.IsFailure()
      ? moved.FailureOrDefault()!
      : MultiSlotBooking.IsFeature(o.Booking.Principal)
        ? MultiSlotBooking.Refuse("booking_not_pending", "The booking changed during card authorisation")
        : Fail<BookingPrincipal?>(CardFailureKind.Conflict, CardCodes.Stale, "The booking changed");
  }

  private async Task<Result<BookingPrincipal?>> Declined(Opened o, CardAuthOutcome outcome)
  {
    var now = clock.GetUtcNow().UtcDateTime;
    // a soft decline / partial may still hold an authorisation: cancel it FIRST. Only a
    // VERIFIED cancellation lets the charge end as Declined; otherwise it stays live
    // (Unknown) so a second hold can never be placed on top of it.
    var terminal = CardChargeState.Declined;
    // A hold that must be cancelled but whose intent reference is blank cannot be cancelled here either: it stays
    // Unknown so the reconciler finds it by order id and cancels it (never a Declined that frees the guard).
    if (outcome.MustVoid && (string.IsNullOrWhiteSpace(outcome.IntentId) || !await gateway.Void(o.Charge.Id, outcome.IntentId)))
    {
      logger.LogError("Charge {ChargeId} declined but its hold could not be cancelled: kept live (Unknown)", o.Charge.Id);
      terminal = CardChargeState.Unknown;
    }
    // the charge and the card flip together: one commit
    var marked = await transaction.Start<(SavedCard?, bool)>(async () =>
    {
      var t = await charges.Transition(
        o.Charge.Id,
        CardChargeState.Authorizing,
        terminal,
        NoBlank(outcome.IntentId),
        outcome.Code,
        outcome.Message
      );
      if (t.IsFailure())
        return t.FailureOrDefault()!;
      // the card is invalid: every waiting card booking of this user is skipped until fixed
      var inv = await cards.MarkInvalid(o.Card.Id, outcome.Code ?? "declined", now);
      if (inv.IsFailure())
        return inv.FailureOrDefault()!;
      return (inv.SuccessOrDefault(), t.SuccessOrDefault()).ToResult();
    });
    if (marked.IsFailure())
      logger.LogError(
        marked.FailureOrDefault(),
        "Could not record the decline of charge {ChargeId}",
        o.Charge.Id
      );
    else
    {
      await this.EmailOnce(o, marked.SuccessOrDefault().Item1, now);
    }
    return Fail<BookingPrincipal?>(
      CardFailureKind.PaymentRequired,
      CardCodes.CardDeclined,
      "The card was declined"
    );
  }

  // at most one email per user per window; never lets an email failure change the answer
  private async Task EmailOnce(Opened o, SavedCard? invalidated, DateTime now)
  {
    try
    {
      var card = invalidated ?? o.Card;
      var claim = await charges.ClaimDeclineEmail(
        o.Charge.Id,
        o.Charge.UserId,
        now.AddHours(-settings.DeclineEmailWindowHours)
      );
      if (claim.IsFailure() || !claim.SuccessOrDefault())
        return;
      // D2: no "I have updated my card" button once this card used its one reactivation
      var token = cardService.CanReactivate(card) ? cardService.CreateReactivationToken(card) : null;
      var sent = await notifications.NotifyCardDeclined(
        new CardDeclinedNotice { Booking = o.Booking, Card = card, ReactivationToken = token }
      );
      if (sent.IsFailure())
        logger.LogWarning(sent.FailureOrDefault(), "Card-declined email failed for {UserId}", o.Charge.UserId);
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Card-declined email failed for {UserId}", o.Charge.UserId);
    }
  }

  // a blank gateway reference is no reference: it is never stored (it would bypass the lookup by order)
  private static string? NoBlank(string? id) => string.IsNullOrWhiteSpace(id) ? null : id;

  private async Task<Result<BookingPrincipal?>> Unknown(Opened o, CardAuthOutcome outcome)
  {
    // the booking stays Pending but is not pickable while a charge is Unknown;
    // the worker (WP6) reconciles it against the gateway
    var t = await charges.Transition(
      o.Charge.Id,
      CardChargeState.Authorizing,
      CardChargeState.Unknown,
      NoBlank(outcome.IntentId)
    );
    if (t.IsFailure())
      logger.LogError(t.FailureOrDefault(), "Could not mark charge {ChargeId} Unknown", o.Charge.Id);
    return Fail<BookingPrincipal?>(
      CardFailureKind.Conflict,
      CardCodes.CardAuthUnknown,
      "The card authorisation outcome is unknown"
    );
  }

  // never reached the gateway / request rejected outright: nothing was authorised, free the booking
  private async Task<Result<BookingPrincipal?>> NotSent(Opened o, CardAuthOutcome outcome)
  {
    // the provider's own message is never logged
    logger.LogWarning("Card authorisation for charge {ChargeId} did not run: {Code}", o.Charge.Id, outcome.Code);
    await charges.Transition(o.Charge.Id, CardChargeState.Authorizing, CardChargeState.Voided);
    return Fail<BookingPrincipal?>(
      CardFailureKind.Conflict,
      CardCodes.CardAuthUnknown,
      "The card could not be authorised right now"
    );
  }
}
