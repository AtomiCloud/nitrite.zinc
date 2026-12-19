using App.Modules.Bookings;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using App.Modules.Cards;
using App.Modules.Cards.Data;
using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.Modules.Invoices.Data;
using App.Modules.Milestones.Data;
using App.Modules.Passengers.Data;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Pii;
using App.Modules.Pii.Data;
using App.Modules.Schedules.Data;
using App.Modules.System;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Options;
using App.StartUp.Services;
using Domain;
using Domain.Admin;
using Domain.Booking;
using Domain.Card;
using Domain.Cost;
using Domain.Discount;
using Domain.Invoice;
using Domain.Milestone;
using Domain.Passenger;
using Domain.Payment;
using Domain.Pii;
using Domain.Schedule;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Options;

namespace App.Modules;

public static class DomainServices
{
  public static IServiceCollection AddDomainServices(this IServiceCollection s, bool enablePaymentWorkers = true)
  {
    // USER
    s.AddScoped<IUserService, UserService>().AutoTrace<IUserService>();

    s.AddScoped<IUserWipeService, UserWipeService>().AutoTrace<IUserWipeService>();

    s.AddScoped<IUserRepository, UserRepository>().AutoTrace<IUserRepository>();

    s.AddScoped<Domain.PayNow.IPayNowProfileRepository, App.Modules.PayNow.Data.PayNowProfileRepository>()
      .AutoTrace<Domain.PayNow.IPayNowProfileRepository>();

    s.AddScoped<IPartnerEconomicsRepository, PartnerEconomicsRepository>()
      .AutoTrace<IPartnerEconomicsRepository>();

    // Passenger
    s.AddScoped<IPassengerService, PassengerService>().AutoTrace<IPassengerService>();

    s.AddScoped<IPassengerRepository, PassengerRepository>().AutoTrace<IPassengerRepository>();

    // Schedules
    s.AddScoped<IScheduleService, ScheduleService>().AutoTrace<IScheduleService>();

    s.AddScoped<IScheduleRepository, ScheduleRepository>().AutoTrace<IScheduleRepository>();

    // Timings
    s.AddScoped<ITimingService, TimingService>().AutoTrace<ITimingService>();

    s.AddScoped<ITimingRepository, TimingRepository>().AutoTrace<ITimingRepository>();

    // Bookings
    s.AddScoped<IBookingService, BookingService>().AutoTrace<IBookingService>();
    s.AddScoped<IBookingCreateCore, BookingService>();
    s.AddScoped<IBookingSubmitService, SubmitService>();
    s.AddScoped<IBookingSubmissionRepository, BookingSubmissionRepository>();

    s.AddScoped<IBookingRepository, BookingRepository>().AutoTrace<IBookingRepository>();

    s.AddScoped<IBookingCdcRepository, BookingCdcRepository>().AutoTrace<IBookingCdcRepository>();
    s.AddScoped<App.Modules.Bookings.BookingCdcOutboxPublisher>();
    s.AddHostedService<App.Modules.Bookings.BookingCdcOutboxWorker>();

    // multi-slot safety foundation (multi-slot plan §4.3 / §4.6): passport keys, the shared gate, the admin
    // lifecycle and the sweep (always on: fences must resolve whatever the payment-worker switch says)
    s.AddSingleton<App.Modules.Bookings.Data.IPassportKeyer, App.Modules.Bookings.Data.PassportKeyer>();
    s.AddScoped<App.Modules.Bookings.IMultiSlotGate, App.Modules.Bookings.MultiSlotGate>();
    s.AddScoped<App.Modules.Bookings.MultiSlotSafetyService>();
    s.AddHostedService<App.Modules.Bookings.MultiSlotSafetyWorker>();

    s.AddScoped<IBookingStorage, BookingStorage>().AutoTrace<IBookingStorage>();

    s.AddScoped<IBookingImageEnricher, BookingImageEnricher>().AutoTrace<IBookingImageEnricher>();
    s.AddScoped<IBookingPaymentEnricher, BookingPaymentEnricher>().AutoTrace<IBookingPaymentEnricher>();
    s.AddScoped<IBookingPaymentReader, BookingPaymentReader>().AutoTrace<IBookingPaymentReader>();

    s.AddScoped<IBookingTerminatorRepository, BookingTerminatorRepository>()
      .AutoTrace<IBookingTerminatorRepository>();

    // admin "check our KTMB account" (answered by tin's recoverer)
    s.AddScoped<IBookingKtmbCheckService, BookingKtmbCheckService>()
      .AutoTrace<IBookingKtmbCheckService>();

    s.AddScoped<IBookingKtmbCheckRepository, BookingKtmbCheckRepository>()
      .AutoTrace<IBookingKtmbCheckRepository>();

    s.AddScoped<IBookingKtmbCheckQueue, BookingKtmbCheckQueue>()
      .AutoTrace<IBookingKtmbCheckQueue>();

    // Sales/revenue analysis (admin Analysis page)
    s.AddScoped<IBookingAnalysisRepository, BookingAnalysisRepository>()
      .AutoTrace<IBookingAnalysisRepository>();

    // Partner-invoice input gathering (month x direction, owner-only)
    s.AddScoped<IInvoiceInputRepository, InvoiceInputRepository>()
      .AutoTrace<IInvoiceInputRepository>();

    // the invoice's agreed terms (effective-dated, insert-only)
    s.AddScoped<IInvoiceSettingsRepository, InvoiceSettingsRepository>()
      .AutoTrace<IInvoiceSettingsRepository>();

    // issued invoices, frozen at issue (inputs + outputs, never recomputed)
    s.AddScoped<IInvoiceDocumentRepository, InvoiceDocumentRepository>()
      .AutoTrace<IInvoiceDocumentRepository>();

    // KTMB ticket cost queue (effective-dated per direction, analysis costing)
    s.AddScoped<IKtmbCostRepository, KtmbCostRepository>().AutoTrace<IKtmbCostRepository>();

    // KTMB MYR -> SGD FX rate queue (actual-cost conversion in the analysis)
    s.AddScoped<IKtmbFxRateRepository, KtmbFxRateRepository>()
      .AutoTrace<IKtmbFxRateRepository>();

    // Priority queue
    s.AddScoped<IPrioritySettingsRepository, PrioritySettingsRepository>()
      .AutoTrace<IPrioritySettingsRepository>();

    s.AddScoped<IPriorityAccessRepository, PriorityAccessRepository>()
      .AutoTrace<IPriorityAccessRepository>();

    // Milestones (snatching-algo change markers for the stats page)
    s.AddScoped<IMilestoneRepository, MilestoneRepository>().AutoTrace<IMilestoneRepository>();

    // PII reveal + audit (staff see masked personal data; reveal is audited)
    s.AddScoped<IPiiViewer, PiiViewer>();
    s.AddScoped<IPiiTicketLinks, PiiTicketLinks>();
    s.AddScoped<IPiiSubjectLookup, PiiSubjectLookup>();
    s.AddScoped<IPiiAuditRepository, PiiAuditRepository>().AutoTrace<IPiiAuditRepository>();
    s.AddScoped<IPiiRevealService, PiiRevealService>().AutoTrace<IPiiRevealService>();
    s.AddScoped<IPiiScopedAccessService, PiiScopedAccessService>()
      .AutoTrace<IPiiScopedAccessService>();

    // Transaction
    s.AddScoped<ITransactionService, TransactionService>().AutoTrace<ITimingService>();

    s.AddScoped<ITransactionRepository, TransactionRepository>()
      .AutoTrace<ITransactionRepository>();
    s.AddScoped<ITransactionGenerator, TransactionGenerator>().AutoTrace<ITransactionGenerator>();

    // Wallet
    s.AddScoped<IWalletService, WalletService>().AutoTrace<IWalletService>();

    s.AddScoped<IWalletRepository, WalletRepository>().AutoTrace<IWalletRepository>();

    // Transaction Manager
    s.AddScoped<ITransactionManager, TransactionManager>().AutoTrace<ITransactionManager>();

    // Admin
    s.AddScoped<IAdminService, AdminService>().AutoTrace<IAdminService>();

    // Withdrawal
    s.AddScoped<IWithdrawalService, WithdrawalService>().AutoTrace<IWithdrawalService>();

    // extracted behaviours (ZINC-16/20)
    s.AddDomainBehaviours();

    s.AddScoped<WithdrawalRepository>();
    s.AddScoped<IWithdrawalRepository>(sp => sp.GetRequiredService<WithdrawalRepository>())
      .AutoTrace<IWithdrawalRepository>();

    s.AddScoped<IWithdrawalExportRepository>(sp => sp.GetRequiredService<WithdrawalRepository>())
      .AutoTrace<IWithdrawalExportRepository>();

    s.AddScoped<IWithdrawalStorage, WithdrawalStorage>().AutoTrace<IWithdrawalStorage>();

    s.AddScoped<IWithdrawalImageEnricher, WithdrawalImageEnricher>()
      .AutoTrace<IWithdrawalImageEnricher>();

    s.AddScoped<IWithdrawalExporter, WithdrawalExporter>().AutoTrace<IWithdrawalExporter>();

    s.AddScoped<IFeeCalculator, FeeCalculator>().AutoTrace<IFeeCalculator>();

    s.AddScoped<IFeeRepository, FeeRepository>().AutoTrace<IFeeRepository>();

    s.AddScoped<IPayoutGateway, AirwallexPayoutGateway>().AutoTrace<IPayoutGateway>();

    s.AddScoped<IWithdrawalRefundRepository, WithdrawalRefundRepository>()
      .AutoTrace<IWithdrawalRefundRepository>();

    s.AddScoped<IRefundGateway, AirwallexRefundGateway>().AutoTrace<IRefundGateway>();

    // ARN backfill for card refunds settled before ARN capture existed
    s.AddScoped<RefundArnBackfillRunner>();

    if (enablePaymentWorkers)
      s.AddHostedService<RefundArnBackfillWorker>();

    // Admin-triggered historic-refund reconciliation. Deliberately NOT a
    // hosted service: the matching is inferential, so a human reads the
    // ambiguous bucket before the apply phase writes anything.
    s.AddScoped<RefundReconciliationRunner>();

    s.AddScoped<IWithdrawalSettingsRepository, WithdrawalSettingsRepository>()
      .AutoTrace<IWithdrawalSettingsRepository>();

    // Cost
    s.AddScoped<ICostCalculator, CostCalculator>().AutoTrace<ICostCalculator>();

    s.AddScoped<ICostService, CostService>().AutoTrace<ICostService>();

    s.AddScoped<IDiscountService, DiscountService>().AutoTrace<IDiscountService>();

    s.AddScoped<IDiscountMatcher, DiscountMatcher>().AutoTrace<IDiscountMatcher>();

    s.AddScoped<IDiscountCalculator, DiscountCalculator>().AutoTrace<IDiscountCalculator>();

    s.AddScoped<ICostRepository, CostRepository>().AutoTrace<ICostRepository>();

    s.AddScoped<ICostPolicyRepository, CostPolicyRepository>().AutoTrace<ICostPolicyRepository>();

    s.AddScoped<IDiscountRepository, DiscountRepository>().AutoTrace<IDiscountRepository>();

    // payment
    s.AddScoped<IPaymentService, PaymentService>().AutoTrace<IPaymentService>();

    s.AddScoped<IPaymentRepository, PaymentRepository>().AutoTrace<IPaymentRepository>();

    s.AddScoped<IEncryptor, Encryptor>().AutoTrace<IEncryptor>();

    // airwallex: provider-absent unless Payment:Airwallex:Enabled (ZINC-03)
    s.AddScoped<IGatewayAuthenticator>(sp =>
        sp.GetRequiredService<IOptions<PaymentOption>>().Value.Airwallex.Enabled
          ? ActivatorUtilities.CreateInstance<AirwallexAuthenticator>(sp)
          : new DisabledGatewayAuthenticator()
      )
      .AutoTrace<IGatewayAuthenticator>();

    s.AddScoped<IPaymentGateway, AirwallexGateway>().AutoTrace<IPaymentGateway>();

    // gateway-fee capture (Airwallex financial transactions -> GatewayFees)
    s.AddScoped<IGatewayFeeRepository, GatewayFeeRepository>().AutoTrace<IGatewayFeeRepository>();

    s.AddScoped<IGatewayFeeSource, AirwallexGatewayFeeSource>().AutoTrace<IGatewayFeeSource>();

    s.AddScoped<IGatewayFeeSyncService, GatewayFeeSyncService>()
      .AutoTrace<IGatewayFeeSyncService>();

    s.AddScoped<GatewayFeeSyncRunner>();

    // account-level FEE sweep (fees billed against no movement we track)
    s.AddScoped<IGatewayAccountFeeSource, AirwallexAccountFeeSource>()
      .AutoTrace<IGatewayAccountFeeSource>();

    s.AddScoped<GatewayAccountFeeSweep>();

    // KTMB card top-up sweep (Airwallex issuing ledger -> KtmbTopups), the
    // invoice's blended FX rate
    s.AddScoped<IKtmbTopupRepository, KtmbTopupRepository>().AutoTrace<IKtmbTopupRepository>();

    s.AddScoped<IKtmbTopupSource, AirwallexKtmbTopupSource>().AutoTrace<IKtmbTopupSource>();

    s.AddScoped<KtmbTopupSweep>();

    // recurring sync so fee data accrues without the manual endpoint
    if (enablePaymentWorkers)
      s.AddHostedService<GatewayFeeSyncWorker>();

    // card on file (CARD-V1 section 2.3)
    s.AddScoped<ICardRepository, CardRepository>().AutoTrace<ICardRepository>();
    s.AddScoped<ICardGateway, AirwallexCardGateway>().AutoTrace<ICardGateway>();
    s.AddSingleton(TimeProvider.System);
    s.AddScoped(sp =>
    {
      var c = sp.GetRequiredService<IOptionsMonitor<PaymentOption>>().CurrentValue.Card;
      return new CardSettings
      {
        ReactivationsPerCard = c.ReactivationsPerCard,
        MaxSetupsPerDay = c.MaxSetupsPerDay,
        EmailTokenKey = c.EmailTokenKey,
        TokenValidDays = c.EmailTokenValidDays,
        StrictConsentChecks = c.StrictConsentChecks,
        Require3ds = c.Require3ds,
        ThreeDsSuccessValues = c.ThreeDsSuccessValues.Select(x => x.Trim().ToUpperInvariant()).ToArray(),
        AuthTimeoutSeconds = c.AuthTimeoutSeconds,
        DeclineEmailWindowHours = c.DeclineEmailWindowHours,
      };
    });
    s.AddScoped<CardTokenSigner>();
    s.AddScoped<ICardService, CardService>().AutoTrace<ICardService>();
    if (enablePaymentWorkers)
      s.AddHostedService<CardConsentWorker>();
    s.AddScoped<ICardChargeRepository, CardChargeRepository>().AutoTrace<ICardChargeRepository>();
    s.AddScoped<ICardPaymentGateway, AirwallexCardPaymentGateway>().AutoTrace<ICardPaymentGateway>();
    s.AddScoped<ICardNotificationService, CardNotificationService>().AutoTrace<ICardNotificationService>();
    s.AddScoped<ICardBuyer, CardBuyer>().AutoTrace<ICardBuyer>();
    s.AddScoped<ICardWipeGuard, CardWipeGuard>();
    s.AddScoped<CardChargeReconciler>();
    s.AddScoped<ICardSettlement, CardSettlement>();
    s.AddScoped<ICardRefundRepository, CardRefundRepository>().AutoTrace<ICardRefundRepository>();
    s.AddScoped<ICardRefunds, CardRefundService>();
    s.AddScoped<IBookingCancellationOutbox, BookingCancellationRepository>();
    s.AddScoped<ITicketDeletionJobs, TicketDeletionJobs>();
    if (enablePaymentWorkers)
      s.AddHostedService<TicketDeletionWorker>();
    // Logto account deletion of erased users (no-op unless LogtoUserDeletion:Enabled)
    // (no redirects, no URL logging: see AddLogtoUserDeletionClient)
    App.Modules.Users.Logto.LogtoUserDeletionClientExtensions.AddLogtoUserDeletionClient(s);
    s.AddScoped<Domain.User.ILogtoUserDeletionJobs, App.Modules.Users.Data.LogtoUserDeletionJobs>();
    // not tied to EnablePaymentWorkers: it has its own flag and does nothing while that is off, so
    // turning LogtoUserDeletion:Enabled on always drains the jobs queued earlier
    s.AddHostedService<App.Modules.Users.LogtoUserDeletionWorker>();
    if (enablePaymentWorkers)
      s.AddHostedService<CardChargeSweepWorker>();

    // PayNow at buy: one QR per order of 1..N bookings (Domain.PayNow)
    s.AddScoped<App.Modules.PayNow.Data.PayNowOrderRepository>();
    s.AddScoped<Domain.PayNow.IPayNowOrderRepository>(sp => sp.GetRequiredService<App.Modules.PayNow.Data.PayNowOrderRepository>());
    s.AddScoped<Domain.PayNow.IPayNowRefundLedger>(sp => sp.GetRequiredService<App.Modules.PayNow.Data.PayNowOrderRepository>());
    s.AddScoped<Domain.PayNow.IPayNowGateway, App.Modules.PayNow.Data.AirwallexPayNowGateway>()
      .AutoTrace<Domain.PayNow.IPayNowGateway>();
    s.AddScoped<Domain.PayNow.IPayNowPayeeSource, App.Modules.PayNow.PayNowPayeeSource>();
    s.AddScoped<Domain.PayNow.IPayNowNotifier, App.Modules.PayNow.PayNowNotifier>();
    s.AddScoped(sp =>
    {
      var o = sp.GetRequiredService<IOptionsMonitor<PaymentOption>>().CurrentValue.PayNow;
      return new Domain.PayNow.PayNowSettings { Ttl = TimeSpan.FromMinutes(o.OrderTtlMinutes) };
    });
    s.AddScoped<Domain.PayNow.IPayNowOrderService, Domain.PayNow.PayNowOrderService>()
      .AutoTrace<Domain.PayNow.IPayNowOrderService>();
    if (enablePaymentWorkers)
      s.AddHostedService<App.Modules.PayNow.PayNowOrderSweepWorker>();

    // PayNow booking refunds: sent by PayNow transfer (Domain.PayNow.PayNowRefundService)
    s.AddScoped<Domain.PayNow.IPayNowRefundRepository, App.Modules.PayNow.Data.PayNowRefundRepository>()
      .AutoTrace<Domain.PayNow.IPayNowRefundRepository>();
    s.AddScoped<Domain.PayNow.IPayNowRefundNotifier, App.Modules.PayNow.PayNowRefundNotifier>();
    s.AddScoped(sp =>
    {
      var o = sp.GetRequiredService<IOptionsMonitor<PaymentOption>>().CurrentValue.PayNow;
      return new Domain.PayNow.PayNowRefundSettings { AutoSend = o.Enabled && o.AutoRefundEnabled };
    });
    s.AddScoped<Domain.PayNow.IPayNowRefundService, Domain.PayNow.PayNowRefundService>()
      .AutoTrace<Domain.PayNow.IPayNowRefundService>();
    if (enablePaymentWorkers)
      s.AddHostedService<App.Modules.PayNow.PayNowRefundWorker>();

    s.AddScoped<AirWallexClient>();
    s.AddScoped<AirwallexEventAdapter>();
    s.AddScoped<AirwallexHmacCalculator>();
    s.AddScoped<AirwallexWebhookService>();

    // Booking Email Notifications
    s.AddScoped<IBookingEmailNotifier, BookingEmailNotifierAdapter>()
      .AutoTrace<IBookingEmailNotifier>();
    s.AddScoped<IBookingNotificationService, BookingNotificationService>()
      .AutoTrace<IBookingNotificationService>();

    // Announcements
    s.AddScoped<Announcements.IAnnouncementService, Announcements.AnnouncementService>()
      .AutoTrace<Announcements.IAnnouncementService>();

    return s;
  }
}
