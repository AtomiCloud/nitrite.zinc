using App.StartUp.Options;
using App.StartUp.Services;
using FluentAssertions;

namespace UnitTest.Common;

// ZINC-06 / ZINC-07: one validated portal origin, one place that builds the type URI
public class ErrorPortalTests
{
  public static TheoryData<string?, string, bool> Origins =>
    new()
    {
      { "https://errors.atomi.cloud", "lapras", true },
      { "https://errors.atomi.cloud:8443", "raichu", true },
      { "http://localhost:3000", "local", true },
      { "http://localhost:3000", "raichu", false },
      { "http://localhost:3000", "lapras", true },
      { "https://errors.atomi.cloud/a/..", "lapras", false },
      { "https://errors.atomi.cloud//", "lapras", false },
      { "https://user@errors.atomi.cloud", "lapras", false },
      { "HTTPS://Errors.Atomi.Cloud/", "lapras", true },
      { "https://errors.atomi.cloud/docs", "lapras", false },
      { "https://errors.atomi.cloud/a/../", "lapras", false },
      { "https://errors.atomi.cloud/?a=1", "lapras", false },
      { "https://errors.atomi.cloud/#x", "lapras", false },
      { "ftp://errors.atomi.cloud", "lapras", false },
      { "errors.atomi.cloud", "lapras", false },
      { "", "lapras", false },
      { null, "lapras", false },
    };

  [Theory]
  [MemberData(nameof(Origins))]
  public void Origin_IsValidated(string? url, string landscape, bool ok)
  {
    ErrorPortalOption.IsValidOrigin(url, landscape).Should().Be(ok);
  }

  [Fact]
  public void TypeUri_UsesTheSevenSegmentPath()
  {
    var portal = new ErrorPortalOption { Url = "https://errors.atomi.cloud/" };
    var app = new AppOption
    {
      Landscape = "lapras",
      Platform = "nitrite",
      Service = "zinc",
      Module = "api",
    };
    ProblemTypeUri
      .Build(portal, app, "v1", "entity_not_found")
      .Should()
      .Be("https://errors.atomi.cloud/docs/lapras/nitrite/zinc/api/v1/entity_not_found");
  }

  [Fact]
  public void Identity_MustMatchTheGeneratedPlatformAndService()
  {
    ProblemTypeUri.IdentityMatches(new AppOption { Platform = "nitrite", Service = "zinc" }).Should().BeTrue();
    ProblemTypeUri.IdentityMatches(new AppOption { Platform = "nitroso", Service = "zinc" }).Should().BeFalse();
  }
}
