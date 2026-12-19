using System.Net.Http.Headers;
using App.StartUp.Registry;
using App.Utility;
using CSharp_Result;
using Domain.Exceptions;

namespace App.Modules.Payments.Airwallex;

public partial class AirWallexClient(
  IHttpClientFactory factory,
  IGatewayAuthenticator authenticator,
  ILogger<AirWallexClient> logger
)
{
  private HttpClient HttpClient => factory.CreateClient(HttpClients.Airwallex);

  public Task<Result<AirwallexCreateIntentRes>> CreateIntent(AirwallexCreateIntentReq req)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/pa/payment_intents/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        using var response = await this.HttpClient.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        try
        {
          response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException e)
        {
          logger.LogError(
            e,
            "Failed to authenticate with Airwallex (HTTP Error), Error code: {ErrorCode}",
            SafeErrorCode(body)
          );
          return e;
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to authenticate with Airwallex");
          throw;
        }
        return body.ToObj<AirwallexCreateIntentRes>().ToResult();
      });
  }

  // notAfter: the transfer is never started after it (an authentication wait included) and is cancelled there
  // stillOwned: asked after the login, right before dispatch; false = not sent
  public Task<Result<AirwallexTransferRes>> CreateTransfer(AirwallexCreateTransferReq req, DateTime? notAfter = null,
    Func<Task<bool>>? stillOwned = null)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/transfers/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        // every failure below is returned as a failed Result, never thrown:
        // Approve's compensation logic must be able to classify it
        if (stillOwned != null && !await stillOwned())
          return (Result<AirwallexTransferRes>)new InvalidOperationException("Transfer not sent: its claim was revoked before dispatch");
        var left = notAfter is { } deadline ? deadline - DateTime.UtcNow : Timeout.InfiniteTimeSpan;
        if (notAfter != null && left <= TimeSpan.Zero)
          return (Result<AirwallexTransferRes>)new TimeoutException("Transfer not sent: its deadline passed before dispatch");
        try
        {
          using var cts = new CancellationTokenSource(left);
          using var response = await this.HttpClient.SendAsync(request, cts.Token);
          var body = await response.Content.ReadAsStringAsync(cts.Token);
          if (response.IsSuccessStatusCode)
            return body.ToObj<AirwallexTransferRes>().ToResult();

          logger.LogError(
            "Failed to create transfer with Airwallex, Status: {Status}, Error code: {ErrorCode}",
            (int)response.StatusCode,
            SafeErrorCode(body)
          );
          // a definitive validation rejection proves no transfer was created;
          // 408/429 give no such proof and stay ambiguous, like 5xx/network
          var status = (int)response.StatusCode;
          if (status is >= 400 and < 500 and not 408 and not 429)
            return (Result<AirwallexTransferRes>)
              new PayoutRejectedException($"Airwallex rejected the transfer ({status}): {SafeErrorCode(body)}");
          return (Result<AirwallexTransferRes>)
            new HttpRequestException($"Airwallex transfer creation failed ({status}): {SafeErrorCode(body)}");
        }
        catch (Exception e)
        {
          // network fault / timeout: the transfer may or may not exist —
          // ambiguous by definition
          logger.LogError(e, "Failed to create transfer with Airwallex (transport error)");
          return (Result<AirwallexTransferRes>)e;
        }
      });
  }

  public Task<Result<AirwallexRefundRes>> CreateRefund(AirwallexCreateRefundReq req)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/pa/refunds/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        // like CreateTransfer: every failure is a failed Result, never a
        // throw — the approve flow's compensation logic must classify it.
        // Unlike transfers, refunds are never bounced back to Pending on a
        // 4xx: sibling fragments may already exist at the gateway, so ALL
        // failures are treated as ambiguous by the caller.
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if (response.IsSuccessStatusCode)
            return body.ToObj<AirwallexRefundRes>().ToResult();

          // the body can carry card / personal data: only the status and a code of ours are kept
          logger.LogError(
            "Failed to create refund with Airwallex, Status: {Status}, Code: {Code}",
            (int)response.StatusCode,
            SafeErrorCode(body)
          );
          return (Result<AirwallexRefundRes>)
            new RefundCreateFailedException(
              $"Airwallex refund creation failed ({(int)response.StatusCode})",
              RefundCreateDiagnostic((int)response.StatusCode, body)
            );
        }
        catch (Exception e)
        {
          // a parse error carries the provider's own values: the type only
          logger.LogError("Failed to create refund with Airwallex (transport error: {Type})", e.GetType().Name);
          // the exception text is not ours to persist; a fixed summary is
          return (Result<AirwallexRefundRes>)
            new RefundCreateFailedException(
              "Airwallex refund creation failed (transport error)",
              "Airwallex could not be reached (network error or timeout)",
              e is HttpRequestException or OperationCanceledException or TimeoutException ? e : null
            );
        }
      });
  }

  // the gateway's documented error code when it is one WE know, else "other": never provider free text
  private static string? SafeErrorCode(string body)
  {
    try
    {
      return SafeCode(body.ToObj<AirwallexErrorRes>()?.Code);
    }
    catch (Exception)
    {
      return null;
    }
  }

  // A controlled one-line summary of a refund-create rejection: the HTTP
  // status plus a gateway error code only when it is one WE know. The
  // provider's message text is never kept: it can quote card or customer
  // details, and this string is stored and shown on the withdrawal.
  private static string RefundCreateDiagnostic(int status, string body)
  {
    AirwallexErrorRes? error = null;
    try
    {
      error = body.ToObj<AirwallexErrorRes>();
    }
    catch (Exception)
    {
      // not the documented envelope: the status alone is still useful
    }
    var code = SafeCode(error?.Code);
    return code == null
      ? $"Airwallex rejected the refund (HTTP {status})"
      : $"Airwallex rejected the refund (HTTP {status}, {code})";
  }

  // Point-in-time refund lookup for reconciliation. Returns null (not an
  // error) when the gateway definitively has no such refund.
  public Task<Result<AirwallexRefundRes?>> GetRefund(string refundId)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri($"api/v1/pa/refunds/{refundId}", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if ((int)response.StatusCode == 404)
            return (Result<AirwallexRefundRes?>)(AirwallexRefundRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to look up Airwallex refund, Status: {Status}, Code: {Code}",
              (int)response.StatusCode,
              SafeErrorCode(body)
            );
            return (Result<AirwallexRefundRes?>)
              new HttpRequestException($"Airwallex refund lookup failed ({(int)response.StatusCode})");
          }
          return body.ToObj<AirwallexRefundRes>()
            .ToResult()
            .Then(r => (AirwallexRefundRes?)r, Errors.MapNone);
        }
        catch (Exception e)
        {
          logger.LogError("Failed to look up Airwallex refund (transport error: {Type})", e.GetType().Name);
          return (Result<AirwallexRefundRes?>)new HttpRequestException("Airwallex refund lookup failed (transport error)");
        }
      });
  }

  // Every refund the gateway created in [fromUtc, toUtc), following page_num
  // until has_more is false. This is the comb side of the historic-refund
  // reconciliation: refunds issued manually before the CardRefund method
  // existed are addressable only this way, since zinc stored no refund id for
  // them and the single-refund lookup needs one.
  //
  // NOTE the hard limit this inherits from the gateway: a refund is queryable
  // for at most 2 YEARS since creation. A window older than that comes back
  // empty and those refunds are unrecoverable, permanently — the caller must
  // clamp rather than assume an empty page means "no refunds happened".
  public Task<Result<AirwallexRefundRes[]>> ListRefunds(DateTime fromUtc, DateTime toUtc)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexRefundRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/pa/refunds?from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no refunds in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex refunds in [{From}, {To}), "
                  + "Status: {Status}, Error code: {ErrorCode}",
                fromUtc,
                toUtc,
                (int)response.StatusCode,
                SafeErrorCode(body)
              );
              return (Result<AirwallexRefundRes[]>)
                new HttpRequestException(
                  $"Airwallex refund listing failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
                );
            }

            var list = body.ToObj<AirwallexRefundListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex refunds in [{From}, {To}) (transport error)",
            fromUtc,
            toUtc
          );
          return (Result<AirwallexRefundRes[]>)e;
        }
      });
  }

  // Every refund the gateway holds against ONE payment intent, whoever issued
  // it, following page_num until has_more is false. The refundable pool reads
  // this: refunds issued by hand on the dashboard (before the CardRefund rail
  // existed) live only here, never in zinc's fragment table. Same retention
  // limit as the window listing above.
  public Task<Result<AirwallexRefundRes[]>> ListRefundsByPaymentIntent(string paymentIntentId)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var intent = Uri.EscapeDataString(paymentIntentId);
          var items = new List<AirwallexRefundRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/pa/refunds?payment_intent_id={intent}&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // no special case for 404: the list endpoint answers an empty
            // items array when nothing matches, so a 404 is an unexpected
            // answer and the pool must fail rather than read it as "nothing
            // refunded yet"
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex refunds of intent '{IntentId}', "
                  + "Status: {Status}, Code: {Code}",
                paymentIntentId,
                (int)response.StatusCode,
                SafeErrorCode(body)
              );
              return (Result<AirwallexRefundRes[]>)
                new HttpRequestException(
                  $"Airwallex refund listing for intent '{paymentIntentId}' failed ({(int)response.StatusCode})"
                );
            }

            var list = body.ToObj<AirwallexRefundListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            "Failed to list Airwallex refunds of intent '{IntentId}' (transport error: {Type})",
            paymentIntentId,
            e.GetType().Name
          );
          return (Result<AirwallexRefundRes[]>)new HttpRequestException("Airwallex refund listing failed (transport error)");
        }
      });
  }

  // Point-in-time intent lookup: the gateway keys a payment's financial
  // transactions by the payment ATTEMPT id, so fee capture resolves the
  // intent's latest_payment_attempt through this. Returns null (not an
  // error) when the gateway definitively has no such intent.
  public Task<Result<AirwallexPaymentIntentRes?>> GetPaymentIntent(string intentId)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri(
            $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}",
            UriKind.Relative
          ),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if ((int)response.StatusCode == 404)
            return (Result<AirwallexPaymentIntentRes?>)(AirwallexPaymentIntentRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to look up Airwallex payment intent, Status: {Status}, Error code: {ErrorCode}",
              (int)response.StatusCode,
              SafeErrorCode(body)
            );
            return (Result<AirwallexPaymentIntentRes?>)
              new HttpRequestException(
                $"Airwallex payment intent lookup failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
              );
          }
          return body.ToObj<AirwallexPaymentIntentRes>()
            .ToResult()
            .Then(i => (AirwallexPaymentIntentRes?)i, Errors.MapNone);
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to look up Airwallex payment intent (transport error)");
          return (Result<AirwallexPaymentIntentRes?>)e;
        }
      });
  }

  // The gateway's own fee ledger for one money movement: every financial
  // transaction reported against source_id (an intent, transfer or refund
  // id), following page_num until has_more is false. An empty list is a
  // normal answer — fees post with delay.
  public Task<Result<AirwallexFinancialTransactionRes[]>> ListFinancialTransactionsBySource(
    string sourceId
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var items = new List<AirwallexFinancialTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/financial_transactions?source_id={Uri.EscapeDataString(sourceId)}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows for this source (yet)" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex financial transactions for '{SourceId}', "
                  + "Status: {Status}, Error code: {ErrorCode}",
                sourceId,
                (int)response.StatusCode,
                SafeErrorCode(body)
              );
              return (Result<AirwallexFinancialTransactionRes[]>)
                new HttpRequestException(
                  $"Airwallex financial transaction listing failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
                );
            }

            var list = body.ToObj<AirwallexFinancialTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex financial transactions for '{SourceId}' (transport error)",
            sourceId
          );
          return (Result<AirwallexFinancialTransactionRes[]>)e;
        }
      });
  }

  // The gateway's ledger filtered by transaction type over a created-at
  // window: every financial transaction of the given type (e.g. FEE — the
  // account-level fee billings that own no movement we track) created in
  // [fromUtc, toUtc), following page_num until has_more is false. Same
  // endpoint and paging as the source_id listing above; from_created_at /
  // to_created_at are the API's documented window params.
  public Task<Result<AirwallexFinancialTransactionRes[]>> ListFinancialTransactionsByType(
    string transactionType,
    DateTime fromUtc,
    DateTime toUtc
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexFinancialTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/financial_transactions?transaction_type={Uri.EscapeDataString(transactionType)}"
                  + $"&from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex financial transactions of type '{Type}', "
                  + "Status: {Status}, Error code: {ErrorCode}",
                transactionType,
                (int)response.StatusCode,
                SafeErrorCode(body)
              );
              return (Result<AirwallexFinancialTransactionRes[]>)
                new HttpRequestException(
                  $"Airwallex financial transaction listing failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
                );
            }

            var list = body.ToObj<AirwallexFinancialTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex financial transactions of type '{Type}' (transport error)",
            transactionType
          );
          return (Result<AirwallexFinancialTransactionRes[]>)e;
        }
      });
  }

  // Point-in-time lookup for reconciliation. Returns null (not an error) when
  // the gateway definitively has no such transfer.
  public Task<Result<AirwallexTransferRes?>> GetTransfer(string transferId)
  {
    return this.LookupTransfer($"api/v1/transfers/{transferId}", isList: false);
  }

  public Task<Result<AirwallexTransferRes?>> GetTransferByRequestId(string requestId)
  {
    return this.LookupTransfer(
      $"api/v1/transfers?request_id={Uri.EscapeDataString(requestId)}",
      isList: true,
      requestId
    );
  }

  private Task<Result<AirwallexTransferRes?>> LookupTransfer(string path, bool isList, string? requestId = null)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri(path, UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          // a transfer id the gateway does not know is "none"; the LIST route answering 404 proves nothing
          if ((int)response.StatusCode == 404 && !isList)
            return (Result<AirwallexTransferRes?>)(AirwallexTransferRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to look up Airwallex transfer, Status: {Status}, Error code: {ErrorCode}",
              (int)response.StatusCode,
              SafeErrorCode(body)
            );
            return (Result<AirwallexTransferRes?>)
              new HttpRequestException(
                $"Airwallex transfer lookup failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
              );
          }
          if (!isList)
            return body.ToObj<AirwallexTransferRes>().ToResult().Then(
              t => (AirwallexTransferRes?)t,
              Errors.MapNone
            );
          var list = body.ToObj<AirwallexTransferListRes>();
          // only a complete, well-formed list can certify "none": no items array, or more pages, is not an answer
          if (list.Items is not { } items || list.HasMore == true)
            return (Result<AirwallexTransferRes?>)
              new InvalidOperationException("Airwallex answered a request-id lookup with an incomplete list");
          // fail closed: the gateway ignores unknown query params, so any item that is not EXACTLY this request id
          // (another, or unnamed) means the filter did not apply; only an empty answer proves "not found"
          if (items.Any(i => i.RequestId != requestId))
            return (Result<AirwallexTransferRes?>)
              new InvalidOperationException("Airwallex answered a request-id lookup with other or unnamed transfers");
          if (items.Length > 1)
            return (Result<AirwallexTransferRes?>)
              new InvalidOperationException("Airwallex returned more than one transfer for one request id");
          return (Result<AirwallexTransferRes?>)items.FirstOrDefault();
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to look up Airwallex transfer (transport error)");
          return (Result<AirwallexTransferRes?>)e;
        }
      });
  }

  // The ISSUING ledger: card transactions (what we spend, as opposed to the
  // financial_transactions ledger of what customers pay us) over a created-at
  // window, following page_num until has_more is false.
  //
  // The window is not optional in practice. Called with no window the endpoint
  // answers with roughly the last month only — a silent truncation that would
  // make a backfill look complete while missing everything older. Verified
  // against production: unwindowed returns 40 rows back to 13 Aug, while an
  // explicit 25 May - 11 Sep window returns 118.
  //
  // Two quirks of this endpoint, both confirmed against production and both
  // deliberately encoded here rather than left to the caller:
  //
  //   - page_size has a MINIMUM. page_size=5 is rejected with
  //     BELOW_MIN_PAGE_SIZE; 10 is accepted. 100 is used, as elsewhere.
  //   - unknown query params are IGNORED, not rejected. A misspelled window
  //     param returns 200 with the unfiltered (truncated) answer rather than
  //     an error, so the param names below were each verified to actually
  //     narrow the result set.
  public Task<Result<AirwallexIssuingTransactionRes[]>> ListIssuingTransactions(
    DateTime fromUtc,
    DateTime toUtc
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexIssuingTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/issuing/transactions?from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexIssuingTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex issuing transactions, Status: {Status}, "
                  + "Error code: {ErrorCode}",
                (int)response.StatusCode,
                SafeErrorCode(body)
              );
              return (Result<AirwallexIssuingTransactionRes[]>)
                new HttpRequestException(
                  $"Airwallex issuing transaction listing failed ({(int)response.StatusCode}): {SafeErrorCode(body)}"
                );
            }

            var list = body.ToObj<AirwallexIssuingTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexIssuingTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to list Airwallex issuing transactions (transport error)");
          return (Result<AirwallexIssuingTransactionRes[]>)e;
        }
      });
  }
}
