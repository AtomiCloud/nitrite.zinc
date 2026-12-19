using System.Text.Json.Serialization;
using App.Error.V1;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;

namespace App.Modules.Payments;

// What the site may show, from Payment:Card / Payment:Wallet settings
// (GET Payment/features). Field names are the wire contract for argon.
public record PaymentFeaturesRes(
  bool CardEnabled,
  bool WalletTopUp,
  bool WalletWithdrawal,
  bool WalletPurchase,
  bool CardBookings = false,
  bool PayNowEnabled = false,
  bool PayNowBookings = false,
  // several trips in ONE card payment (POST Booking/{user}/quote-lines + submit-lines): zinc's own gate,
  // Booking:MultiTripSubmitEnabled AND card bookings. MaxLinesPerSubmit is the cart size limit (0 while off).
  bool MultiTripSubmit = false,
  int MaxLinesPerSubmit = 0,
  // multi-slot plan §4.6: present ONLY when on (absent = off), so the flags-off answer is byte-identical to today
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MultiSlot = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PartyTogether = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxSlotsPerLine = null
);

public static class PaymentFeatures
{
  public const string TopUp = "wallet.topUp";
  public const string Withdrawal = "wallet.withdrawal";
  public const string Purchase = "wallet.purchase";
  public const string Card = "card";
  public const string CardBookings = "card.bookings";
  public const string PayNow = "paynow";
  public const string PayNowBookings = "paynow.bookings";

  public static PaymentFeaturesRes ToRes(this PaymentOption o) =>
    new(
      o.Card.Enabled,
      o.Wallet.TopUpEnabled,
      o.Wallet.WithdrawalEnabled,
      o.Wallet.PurchaseEnabled,
      o.Card.Enabled && o.Card.BookingsEnabled,
      o.PayNow.Enabled,
      o.PayNow.Enabled && o.PayNow.BookingsEnabled
    );

  // the same rule as BookingController.MultiTripGate: the multi-trip flag AND card bookings
  public static PaymentFeaturesRes ToRes(this PaymentOption o, BookingOption? booking)
  {
    var res = o.ToRes();
    var multi = booking is { MultiTripSubmitEnabled: true } && res.CardBookings;
    return res with { MultiTripSubmit = multi, MaxLinesPerSubmit = multi ? Math.Min(10, booking!.MaxLinesPerSubmit) : 0 };
  }

  // the shared multi-slot gate's answer folded in: fields only when on
  public static PaymentFeaturesRes WithSlots(this PaymentFeaturesRes res, Domain.Booking.SlotAdmission slots) =>
    slots.MultiSlot
      ? res with
      {
        MultiSlot = true,
        PartyTogether = slots.PartyTogether ? true : null,
        MaxSlotsPerLine = slots.MaxSlotsPerLine,
      }
      : res;

  // A switched-off feature is a 404 "Feature disabled" (EntityNotFound maps to
  // 404), the same as a route that does not exist
  public static Result<Unit> Require(bool enabled, string feature) =>
    enabled
      ? new Unit().ToResult()
      : new EntityNotFound("Feature disabled", typeof(PaymentOption), feature).ToException();

  public static Task<Result<Unit>> RequireAsync(bool enabled, string feature) =>
    Task.FromResult(Require(enabled, feature));

  public static Result<Unit> RequireTopUp(PaymentOption o) => Require(o.Wallet.TopUpEnabled, TopUp);

  public static Result<Unit> RequireWithdrawal(PaymentOption o) =>
    Require(o.Wallet.WithdrawalEnabled, Withdrawal);

  // the PayNow payout profile (GET/PUT/DELETE User/{id}/paynow)
  public static Result<Unit> RequirePayNow(PaymentOption o) => Require(o.PayNow.Enabled, PayNow);

  // wallet purchase is for admins (assisted purchases) whatever the flag says
  public static Result<Unit> RequireWalletPurchase(PaymentOption o, bool isAdmin) =>
    Require(isAdmin || o.Wallet.PurchaseEnabled, Purchase);
}
