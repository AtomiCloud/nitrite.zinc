using App.Modules.Bookings.Data;
using App.Modules.Cards.Data;
using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.Modules.Invoices.Data;
using App.Modules.Milestones.Data;
using App.Modules.Passengers.Data;
using App.Modules.Payments.Data;
using App.Modules.PayNow.Data;
using App.Modules.Pii.Data;
using App.Modules.Schedules.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Services;
using App.Utility;
using Domain.Invoice;
using Domain.Timings;
using EntityFramework.Exceptions.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.StartUp.Database;

public class MainDbContext(
  IOptionsMonitor<Dictionary<string, DatabaseOption>> options,
  ILoggerFactory factory
) : DbContext
{
  public const string Key = "MAIN";

  public DbSet<PaymentData> Payments { get; set; }

  // card on file (CARD-V1 section 2.3)
  public DbSet<PaymentCustomerData> PaymentCustomers { get; set; }

  public DbSet<SavedCardData> SavedCards { get; set; }

  public DbSet<ConsentDisableJobData> ConsentDisableJobs { get; set; }

  public DbSet<CardConsentData> CardConsents { get; set; }
  public DbSet<App.Modules.Bookings.Data.TicketDeletionJobData> TicketDeletionJobs { get; set; }
  public DbSet<LogtoUserDeletionJobData> LogtoUserDeletionJobs { get; set; }
  // one row per authorisation attempt of a card booking
  public DbSet<CardChargeData> CardCharges { get; set; }
  public DbSet<CardRefundData> CardRefunds { get; set; }

  public DbSet<App.Modules.PayNow.Data.PayNowOrderData> PayNowOrders { get; set; }

  public DbSet<App.Modules.PayNow.Data.PayNowRefundData> PayNowRefunds { get; set; }

  public DbSet<BookingCancellationData> BookingCancellations { get; set; }
  public DbSet<BookingCdcOutboxData> BookingCdcOutbox { get; set; }

  // Airwallex's own per-movement fees (financial transactions), captured
  // after the fact by the gateway-fee sync
  public DbSet<GatewayFeeData> GatewayFees { get; set; }

  public DbSet<KtmbTopupData> KtmbTopups { get; set; }

  // the partner invoice's agreed terms, effective-dated and insert-only
  public DbSet<InvoiceSettingsData> InvoiceSettings { get; set; }

  public DbSet<InvoicePartnerData> InvoicePartners { get; set; }

  // issued partner invoices, frozen at issue
  public DbSet<InvoiceDocumentData> InvoiceDocuments { get; set; }

  public DbSet<DiscountData> Discounts { get; set; }
  public DbSet<CostData> Costs { get; set; }

  public DbSet<CostPolicyData> CostPolicies { get; set; }

  public DbSet<WalletData> Wallets { get; set; }

  public DbSet<WithdrawalData> Withdrawals { get; set; }

  public DbSet<WithdrawalRefundData> WithdrawalRefunds { get; set; }

  public DbSet<WithdrawalSettingsData> WithdrawalSettings { get; set; }

  public DbSet<FeeData> Fees { get; set; }

  public DbSet<TransactionData> Transactions { get; set; }

  public DbSet<UserData> Users { get; set; }

  public DbSet<PayNowProfileData> PayNowProfiles { get; set; }

  public DbSet<PassengerData> Passengers { get; set; }

  public DbSet<BookingData> Bookings { get; set; }
  public DbSet<BookingSubmissionData> BookingSubmissions { get; set; }

  // multi-slot plan §3 / §4.3: parties, the singleton passport guard, KTMB ticket ownership, append-only evidence
  public DbSet<BookingPartyData> BookingParties { get; set; }

  public DbSet<MultiSlotSafetyData> MultiSlotSafety { get; set; }

  public DbSet<KtmbTicketData> KtmbTickets { get; set; }

  public DbSet<BookingAttemptEvidenceData> BookingAttemptEvidence { get; set; }

  // append-only audit of every KTMB payment check of a feature row's buy attempt (a DB trigger blocks UPDATE/DELETE)
  public DbSet<BookingPaymentCheckData> BookingPaymentChecks { get; set; }

  // admin "check our KTMB account" requests + tin's answers
  public DbSet<BookingKtmbCheckData> BookingKtmbChecks { get; set; }

  // effective-dated per-direction KTMB ticket cost queue (analysis costing)
  public DbSet<KtmbCostData> KtmbCosts { get; set; }

  // effective-dated MYR -> SGD rate queue for actual-KTMB-cost conversion
  public DbSet<KtmbFxRateData> KtmbFxRates { get; set; }

  // keyless read-only projection of the booking_stats materialized view
  public DbSet<BookingStatData> BookingStats { get; set; }

  public DbSet<MilestoneData> Milestones { get; set; }

  // append-only audit of staff PII reveal attempts (a DB trigger blocks UPDATE/DELETE)
  public DbSet<PiiRevealAuditData> PiiRevealAudits { get; set; }

  public DbSet<PrioritySettingsData> PrioritySettings { get; set; }

  public DbSet<PriorityAccessData> PriorityAccesses { get; set; }

  public DbSet<ScheduleData> Schedules { get; set; }

  public DbSet<TimingData> Timings { get; set; }

  private static readonly string[] J2WTiming =
  [
    "05:00:00",
    "05:30:00",
    "06:00:00",
    "06:30:00",
    "07:00:00",
    "07:30:00",
    "08:45:00",
    "10:00:00",
    "11:30:00",
    "12:45:00",
    "14:00:00",
    "15:15:00",
    "16:30:00",
    "17:45:00",
    "19:00:00",
    "20:15:00",
    "21:30:00",
    "22:45:00",
  ];

  private static readonly string[] W2JTiming =
  [
    "08:30:00",
    "09:45:00",
    "11:00:00",
    "12:30:00",
    "13:45:00",
    "15:00:00",
    "16:15:00",
    "17:30:00",
    "18:45:00",
    "20:00:00",
    "21:15:00",
    "22:30:00",
    "23:45:00",
  ];

  protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
  {
    optionsBuilder
      .UseLoggerFactory(factory)
      .AddPostgres(options.CurrentValue, Key)
      .UseExceptionProcessor();
  }

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    var user = modelBuilder.Entity<UserData>();
    user.HasIndex(x => x.Username).IsUnique();
    // pre-existing rows get an empty array, never NULL — ExtraRoles must
    // always be safe to union with the JWT roles
    user.Property(x => x.ExtraRoles).HasDefaultValueSql("'{}'::text[]");
    // existing users keep receiving booking emails
    user.Property(x => x.EmailNotifications).HasDefaultValue(true);
    // existing users have NOT opted in to marketing
    user.Property(x => x.MarketingConsent).HasDefaultValue(false);

    // one PayNow payout profile per user; it goes with the user row
    var payNowProfile = modelBuilder.Entity<PayNowProfileData>();
    payNowProfile.HasOne<UserData>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

    var passenger = modelBuilder.Entity<PassengerData>();
    passenger.HasIndex(x => new { x.UserId, x.PassportNumber }).IsUnique();

    var booking = modelBuilder.Entity<BookingData>();
    // A booking is a money and audit record: it never goes with a deleted
    // account. The database itself refuses that DELETE, not only the check in
    // UserRepository.Delete, so a booking committed after the check cannot be
    // cascaded away either. Forward-only migration KeepBookingsOnUserDelete.
    booking.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
    // every pre-card booking is a wallet booking
    booking.Property(x => x.PaymentMethod).HasDefaultValue((byte)0);
    booking.HasIndex(x => x.SubmissionId);
    booking.HasOne<BookingSubmissionData>().WithMany().HasForeignKey(x => x.SubmissionId)
      .OnDelete(DeleteBehavior.Restrict);
    // multi-slot / party (multi-slot plan §3): every new column is nullable, ordinary rows keep NULL
    booking.HasOne(x => x.Party).WithMany().HasForeignKey(x => x.PartyId).OnDelete(DeleteBehavior.Restrict);
    booking.HasIndex(x => x.PartyId);
    booking.HasIndex(x => x.SlotOptions).HasMethod("gin");
    // the passport guard's lookup: same passenger (key), date and direction, any account
    booking.HasIndex(x => new { x.Date, x.Direction, x.PassportKey });
    // the fence sweep's worklist: fenced rows not yet resolved
    booking
      .HasIndex(x => x.PayStartedAt)
      .HasFilter("\"PayStartedAt\" IS NOT NULL AND \"FenceResolvedAt\" IS NULL")
      .HasDatabaseName("IX_Bookings_UnresolvedFence");
    var party = modelBuilder.Entity<BookingPartyData>();
    modelBuilder.Entity<BookingCdcOutboxData>().HasIndex(x => new { x.AvailableAt, x.CreatedAt });
    party.HasOne<UserData>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
    var safety = modelBuilder.Entity<MultiSlotSafetyData>();
    safety.ToTable("MultiSlotSafety", t => t.HasCheckConstraint("CK_MultiSlotSafety_Singleton", "\"Id\" = 1"));
    // the guard starts OFF; only the admin endpoint turns it on (after both backfills)
    safety.HasData(
      new MultiSlotSafetyData
      {
        Id = MultiSlotSafetyData.SingletonId,
        PassportGuard = false,
        UpdatedAt = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
      }
    );
    var ktmbTicket = modelBuilder.Entity<KtmbTicketData>();
    ktmbTicket.HasIndex(x => new { x.BookingNumber, x.TicketNumber, x.BookingId }).IsUnique();
    ktmbTicket.HasIndex(x => x.BookingId);
    // Ownership follows permitted booking deletion (a booking never goes with
    // a deleted account). Retained attempt evidence below separately protects
    // its booking from hard deletion.
    ktmbTicket.HasOne<BookingData>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Cascade);
    var evidence = modelBuilder.Entity<BookingAttemptEvidenceData>();
    evidence.HasIndex(x => new { x.BookingId, x.AttemptId });
    evidence
      .HasIndex(x => x.BookingId)
      .HasFilter("\"Unreconciled\"")
      .HasDatabaseName("IX_BookingAttemptEvidence_Unreconciled");
    // A booking with attempt evidence is never hard-deleted: the evidence is
    // append-only, and this foreign key keeps the booking it refers to.
    // Personal-data erasure stays available without removing the evidence.
    evidence.HasOne<BookingData>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
    var paymentCheck = modelBuilder.Entity<BookingPaymentCheckData>();
    paymentCheck.HasIndex(x => new { x.BookingId, x.AttemptId, x.CheckedAt });
    // Same delete rule as the attempt evidence: the audit trail keeps its booking.
    paymentCheck.HasOne<BookingData>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);

    var submission = modelBuilder.Entity<BookingSubmissionData>();
    submission.HasIndex(x => new { x.UserId, x.IdempotencyKey }).IsUnique();
    submission.HasOne<UserData>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
    submission.HasOne<SavedCardData>().WithMany().HasForeignKey(x => x.SavedCardId).OnDelete(DeleteBehavior.Restrict);
    booking.Property(x => x.CreatedAt).HasDefaultValueSql("NOW()");
    booking.Property(x => x.CompletedAt).HasDefaultValue(null);
    booking.Property(x => x.Status).HasDefaultValue(0);
    // pre-existing rows have never been recovery-recycled — default 0 keeps
    // the retry cap meaningful for them without a backfill
    booking
      .Property(x => x.RecoveryRetries)
      .HasDefaultValue(0)
      .HasComment(
        "Times this booking was recycled from Recovering back to Pending (RecoverRevert); capped by Recovery:MaxRetries"
      );
    var ktmbCheck = modelBuilder.Entity<BookingKtmbCheckData>();
    ktmbCheck
      .HasOne(x => x.Booking)
      .WithMany()
      .HasForeignKey(x => x.BookingId)
      .OnDelete(DeleteBehavior.Cascade);
    ktmbCheck.HasIndex(x => new { x.BookingId, x.RequestedAt });

    booking
      .Property(x => x.FirstRecoveringAt)
      .HasComment(
        "When the booking first entered Recovering (first duplicate-passport rejection); start of the Recovery:MaxWindowMinutes retry window"
      );

    // materialized view (created via raw SQL in a migration, refreshed on
    // read by BookingRepository) — ToView keeps it out of EF migrations
    var bookingStats = modelBuilder.Entity<BookingStatData>();
    bookingStats.HasNoKey();
    bookingStats.ToView(BookingStatsView.Name);

    var milestone = modelBuilder.Entity<MilestoneData>();
    milestone.HasIndex(x => x.Date);

    var piiAudit = modelBuilder.Entity<PiiRevealAuditData>();
    // rate limiting reads (actor, time); the audit page filters by subject / actor / time
    piiAudit.HasIndex(x => new { x.ActorUserId, x.CreatedAt });
    piiAudit.HasIndex(x => new { x.SubjectUserId, x.CreatedAt });
    piiAudit.HasIndex(x => x.CreatedAt);

    var timings = modelBuilder.Entity<TimingData>();
    timings.HasData(
      new TimingData
      {
        Direction = TrainDirection.JToW.ToData(),
        Timings = J2WTiming.Select(x => x.ToTime()).ToArray(),
      },
      new TimingData
      {
        Direction = TrainDirection.WToJ.ToData(),
        Timings = W2JTiming.Select(x => x.ToTime()).ToArray(),
      }
    );

    var cost = modelBuilder.Entity<CostData>();
    cost.HasIndex(x => x.CreatedAt).IsUnique();
    // FIXED id + FIXED early timestamp: dynamic Guid.NewGuid()/UtcNow here
    // made every migration delete and re-insert this seed row with a fresh
    // CreatedAt — and since pricing is newest-CreatedAt-wins, each deploy
    // could silently revert an admin-set cost back to the seed value
    cost.HasData(
      new CostData
      {
        Id = new Guid("6dfd5a2b-37a0-4c65-9d05-1c8dbd5237a2"),
        CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Cost = 14,
      }
    );

    var discount = modelBuilder.Entity<DiscountData>();
    discount.HasIndex(x => x.Name);
    discount.OwnsOne(
      x => x.Target,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );

    // priority-boost targeting: two owned JSON blobs, same shape and storage
    // convention as DiscountData.Target; null column = target not configured
    var prioritySettings = modelBuilder.Entity<PrioritySettingsData>();
    prioritySettings.OwnsOne(
      x => x.FreeTarget,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );
    prioritySettings.OwnsOne(
      x => x.AccessTarget,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );
    // the ordered policy chain: one JSON array column, each rule optionally
    // carrying its own target blob (same shape as the two targets above)
    prioritySettings.OwnsMany(
      x => x.Policies,
      p =>
      {
        p.ToJson();
        p.OwnsOne(x => x.Target, t => t.OwnsMany(dt => dt.Matches));
      }
    );

    var withdrawal = modelBuilder.Entity<WithdrawalData>();
    // existing rows predate the method column and are all PayNow transfers
    withdrawal
      .Property(x => x.Method)
      .HasDefaultValue((byte)0)
      .HasComment("Payout rail: 0 = PayNow transfer, 1 = card refunds (Airwallex)");
    withdrawal.HasIndex(x => new { x.CreatedAt, x.Id });

    var paymentCustomer = modelBuilder.Entity<PaymentCustomerData>();
    paymentCustomer.HasKey(x => x.UserId);
    paymentCustomer.HasIndex(x => x.AirwallexCustomerId).IsUnique();
    paymentCustomer
      .HasOne(x => x.User)
      .WithMany()
      .HasForeignKey(x => x.UserId)
      .OnDelete(DeleteBehavior.Cascade);

    var savedCard = modelBuilder.Entity<SavedCardData>();
    savedCard.HasIndex(x => x.ConsentId).IsUnique();
    savedCard.HasIndex(x => x.SetupRef).IsUnique();
    // ONE live setup per user. A DIFFERENT column set from the Current index below: two
    // HasIndex(x => x.UserId) calls address the same index and the last one silently wins.
    savedCard
      .HasIndex(x => new { x.UserId, x.Status })
      .IsUnique()
      .HasFilter("\"Status\" = 0")
      .HasDatabaseName("IX_SavedCards_UserId_Pending");
    var cardConsent = modelBuilder.Entity<CardConsentData>();
    cardConsent.HasKey(x => x.ConsentId);
    cardConsent.HasIndex(x => x.UserId);
    modelBuilder.Entity<CardChargeData>().HasIndex(x => new { x.State, x.NextAttemptAt });
    var ticketJob = modelBuilder.Entity<App.Modules.Bookings.Data.TicketDeletionJobData>();
    ticketJob.HasIndex(x => x.ObjectKey).IsUnique();
    ticketJob.HasIndex(x => x.DoneAt);
    var logtoJob = modelBuilder.Entity<LogtoUserDeletionJobData>();
    logtoJob.HasIndex(x => x.LogtoUserId).IsUnique();
    logtoJob.HasIndex(x => x.DoneAt);
    var disableJob = modelBuilder.Entity<ConsentDisableJobData>();
    disableJob.HasIndex(x => x.ConsentId).IsUnique();
    disableJob.HasIndex(x => x.DoneAt);
    savedCard.HasIndex(x => new { x.UserId, x.CreatedAt });
    // ONE current card per user: Active (1) or Invalid (2)
    savedCard
      .HasIndex(x => x.UserId)
      .IsUnique()
      .HasFilter("\"Status\" IN (1, 2)")
      .HasDatabaseName("IX_SavedCards_UserId_Current");
    savedCard
      .HasOne(x => x.User)
      .WithMany()
      .HasForeignKey(x => x.UserId)
      .OnDelete(DeleteBehavior.Cascade);

    var cardCharge = modelBuilder.Entity<CardChargeData>();
    cardCharge.HasIndex(x => x.IntentId).IsUnique();
    cardCharge.HasIndex(x => new { x.UserId, x.DeclineEmailSentAt });
    // at most ONE live charge per booking (Authorizing, Unknown, Authorized, Capturing, Captured, Voiding)
    cardCharge
      .HasIndex(x => x.BookingId)
      .IsUnique()
      .HasFilter("\"State\" IN (0, 1, 3, 5, 6, 9)")
      .HasDatabaseName("IX_CardCharges_BookingId_Live");
    cardCharge
      .HasOne(x => x.Booking)
      .WithMany()
      .HasForeignKey(x => x.BookingId)
      .OnDelete(DeleteBehavior.Restrict);
    cardCharge
      .HasOne(x => x.SavedCard)
      .WithMany()
      .HasForeignKey(x => x.SavedCardId)
      .OnDelete(DeleteBehavior.Restrict);

    var cancellation = modelBuilder.Entity<BookingCancellationData>();
    cancellation.HasIndex(x => new { x.ConfirmedAt, x.CreatedAt });

    var cardRefund = modelBuilder.Entity<CardRefundData>();
    cardRefund.HasIndex(x => x.BookingId).IsUnique();
    cardRefund.HasIndex(x => x.AirwallexRefundId).IsUnique();
    cardRefund.HasIndex(x => new { x.Status, x.UpdatedAt });
    cardRefund.HasIndex(x => x.UserId);
    cardRefund.HasOne(x => x.CardCharge).WithMany().HasForeignKey(x => x.CardChargeId).OnDelete(DeleteBehavior.Restrict);
    cardRefund.HasOne(x => x.Booking).WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);

    // PayNow orders (one QR for 1..N bookings) and the refunds their bookings are owed
    var payNowOrder = modelBuilder.Entity<App.Modules.PayNow.Data.PayNowOrderData>();
    payNowOrder.HasIndex(x => x.IntentId).IsUnique();
    payNowOrder.HasIndex(x => new { x.Status, x.ExpiresAt });
    payNowOrder.HasIndex(x => new { x.UserId, x.CreatedAt });
    payNowOrder.HasOne<BookingSubmissionData>().WithOne().HasForeignKey<App.Modules.PayNow.Data.PayNowOrderData>(x => x.Id)
      .OnDelete(DeleteBehavior.Restrict);
    var payNowRefund = modelBuilder.Entity<App.Modules.PayNow.Data.PayNowRefundData>();
    payNowRefund.HasIndex(x => x.BookingId).IsUnique();
    payNowRefund.HasIndex(x => new { x.Status, x.UpdatedAt });
    payNowRefund.HasIndex(x => x.OrderId);
    payNowRefund.HasIndex(x => x.UserId);
    payNowRefund.HasOne(x => x.Booking).WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
    payNowRefund.HasOne(x => x.Order).WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);

    var withdrawalRefund = modelBuilder.Entity<WithdrawalRefundData>();
    withdrawalRefund.HasIndex(x => x.WithdrawalId);
    withdrawalRefund.HasIndex(x => x.PaymentId);
    // the gateway idempotency key is unique by construction; the index makes
    // webhook routing by request id an O(1) lookup and enforces the invariant
    withdrawalRefund.HasIndex(x => x.RequestId).IsUnique();

    // price breakdown captured at purchase: owned JSON, same convention as
    // PaymentData.Statuses; NULL column = booking predates persistence
    booking.OwnsOne(
      x => x.PriceBreakdown,
      d =>
      {
        d.ToJson();
        d.OwnsMany(b => b.Lines);
      }
    );

    // the gateway's fee ledger: FinancialTransactionId is the idempotent
    // upsert key (unique); SourceId is the sync's pending-lookup pivot
    var gatewayFee = modelBuilder.Entity<GatewayFeeData>();
    gatewayFee.HasIndex(x => x.SourceId);
    gatewayFee.HasIndex(x => x.FinancialTransactionId).IsUnique();
    gatewayFee.HasIndex(x => x.TransactedAt);

    // the KTMB card top-up ledger: IssuingTransactionId is the idempotent
    // upsert key (unique); PostedAt carries both the sweep watermark and the
    // invoice's month bucketing
    var ktmbTopup = modelBuilder.Entity<KtmbTopupData>();
    ktmbTopup.HasIndex(x => x.IssuingTransactionId).IsUnique();
    ktmbTopup.HasIndex(x => x.PostedAt);

    // effective-dated invoice terms queues, same shape as the KTMB cost
    // queue. Partner Suffix is deliberately NOT unique — one partner has many
    // rows over time and the effective row is resolved per suffix.
    modelBuilder.Entity<InvoiceSettingsData>().HasIndex(x => x.EffectiveAt);
    var invoicePartner = modelBuilder.Entity<InvoicePartnerData>();
    invoicePartner.HasIndex(x => new { x.Suffix, x.EffectiveAt });

    // Issued invoices. The unique index is PARTIAL — one issued invoice per
    // month, with any number of drafts and voids alongside it. A plain unique
    // index on PeriodMonth would make a voided month unreissuable, and a
    // voided invoice is precisely the case where a replacement is needed.
    // This is the database's own guarantee rather than the repository's,
    // because two concurrent issues both pass an application-level check.
    var invoiceDoc = modelBuilder.Entity<InvoiceDocumentData>();
    invoiceDoc
      .HasIndex(x => x.PeriodMonth)
      .IsUnique()
      .HasFilter($"\"Status\" = {(byte)InvoiceStatus.Issued}");
    invoiceDoc.HasIndex(x => x.CreatedAt);

    // effective-dated per-direction KTMB cost queue: reads scan the newest
    // effective row per direction, exactly like the withdrawal fee queue
    var ktmbCost = modelBuilder.Entity<KtmbCostData>();
    ktmbCost.HasIndex(x => new { x.Direction, x.EffectiveAt });

    // effective-dated MYR -> SGD rate queue: reads scan the newest effective
    // row (per booking CompletedAt in the analysis LATERAL)
    var ktmbFxRate = modelBuilder.Entity<KtmbFxRateData>();
    ktmbFxRate.HasIndex(x => x.EffectiveAt);

    var payments = modelBuilder.Entity<PaymentData>();
    payments.HasIndex(x => x.ExternalReference);
    payments.OwnsOne(
      x => x.Statuses,
      d =>
      {
        d.ToJson();
        d.OwnsMany(x => x.Statuses);
      }
    );
  }
}
