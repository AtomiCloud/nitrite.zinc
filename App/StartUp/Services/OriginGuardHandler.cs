namespace App.StartUp.Services;

// ZINC-03: the payment client is bound to the approved origin on the ACTUAL
// transport. A request to any other origin is refused, and a redirect is never
// followed (the response is refused), so a request cannot leave the checked origin.
public sealed class OriginGuardHandler(Uri approved) : DelegatingHandler
{
  private static string Origin(Uri u) => u.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

  protected override async Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request,
    CancellationToken cancellationToken
  )
  {
    var target = request.RequestUri ?? throw new HttpRequestException("request has no URI");
    if (!target.IsAbsoluteUri || Origin(target) != Origin(approved))
      throw new HttpRequestException(
        $"Blocked: request origin '{(target.IsAbsoluteUri ? Origin(target) : "relative")}' is not the approved provider origin"
      );

    var response = await base.SendAsync(request, cancellationToken);
    if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
    {
      response.Dispose();
      throw new HttpRequestException("Blocked: the provider answered with a redirect, which is never followed");
    }
    return response;
  }
}
