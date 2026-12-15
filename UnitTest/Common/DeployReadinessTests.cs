using Amazon.Runtime;
using App.StartUp.BlockStorage;
using App.StartUp.Options;
using App.StartUp.Services;
using FluentAssertions;
using Minio;

namespace UnitTest.Common;

// deploy-readiness G6 (BlockStorage default AWS chain), G9 (settings drift), G11 (Encryption:Secret)
public class DeployReadinessTests
{
  private static string RepoRoot()
  {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "App", "Config")))
      dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
  }

  // ---- G9 ----
  [Theory]
  [InlineData("api_chart")]
  [InlineData("migration_chart")]
  public void Chart_settings_match_App_Config(string chart)
  {
    // Arrange
    var root = RepoRoot();
    var source = Path.Combine(root, "App", "Config");
    var copy = Path.Combine(root, "infra", chart, "app");

    // Act
    var names = Directory.GetFiles(source).Select(Path.GetFileName).Order().ToArray();
    var copied = Directory.GetFiles(copy).Select(Path.GetFileName).Order().ToArray();

    // Assert
    copied.Should().Equal(names, "run scripts/local/config-sync.sh");
    foreach (var n in names)
      File.ReadAllText(Path.Combine(copy, n!)).Should().Be(File.ReadAllText(Path.Combine(source, n!)), $"{chart}/app/{n} drifted: run scripts/local/config-sync.sh");
  }

  // ---- G11 ----
  [Fact]
  public void An_unset_encryption_secret_is_reported_by_name()
  {
    // Arrange
    var option = new EncryptionOption();

    // Act + Assert
    option.IsSet.Should().BeFalse();
    EncryptionOption.MissingMessage.Should().Contain("Encryption:Secret").And.Contain("Atomi_Encryption__Secret");
  }

  [Theory]
  [InlineData("1234567812345678", true)]
  [InlineData("123456781234567812345678", true)]
  [InlineData("12345678123456781234567812345678", true)]
  [InlineData("short", false)]
  public void The_secret_must_be_an_AES_key_length(string secret, bool valid)
  {
    // Arrange
    var option = new EncryptionOption { Secret = secret };

    // Act + Assert
    option.IsValidKeyLength.Should().Be(valid);
  }

  [Fact]
  public void The_shipped_settings_document_Encryption_with_an_empty_default()
  {
    // Arrange
    var text = File.ReadAllText(Path.Combine(RepoRoot(), "App", "Config", "settings.yaml"));

    // Assert
    text.Should().Contain("Encryption:\n  Secret: ''");
  }

  // ---- G6 ----
  [Fact]
  public void Both_keys_empty_selects_the_default_chain_and_one_key_alone_is_rejected()
  {
    // Arrange
    var none = new BlockStorageOption();
    var both = new BlockStorageOption { AccessKey = "a", SecretKey = "b" };
    var half = new BlockStorageOption { AccessKey = "a" };

    // Act + Assert
    none.UsesStaticCredentials.Should().BeFalse();
    none.CredentialsConsistent.Should().BeTrue();
    both.UsesStaticCredentials.Should().BeTrue();
    both.CredentialsConsistent.Should().BeTrue();
    half.CredentialsConsistent.Should().BeFalse("a half-configured static key is a startup error");
  }

  [Fact]
  public async Task The_default_chain_provider_returns_the_chains_current_credentials()
  {
    // Arrange
    var calls = 0;
    var provider = new AwsDefaultChainProvider(() => new FakeCredentials(() => new ImmutableCredentials($"AK{++calls}", "SK", "TOKEN")));

    // Act
    var first = await provider.GetCredentialsAsync();
    var second = await provider.GetCredentialsAsync();

    // Assert
    first.AccessKey.Should().Be("AK1");
    second.AccessKey.Should().Be("AK2", "rotated Pod Identity credentials are picked up");
    first.SessionToken.Should().Be("TOKEN");
    first.AreExpired().Should().BeFalse();
  }

  [Fact]
  public void A_client_is_built_without_static_keys()
  {
    // Arrange
    var option = new BlockStorageOption { UseSSL = true };
    var chain = new AwsDefaultChainProvider(() => new FakeCredentials(() => new ImmutableCredentials("AK", "SK", "TOKEN")));

    // Act
    var client = BlockStorageService.ClientSource(option, "s3.ap-southeast-1.amazonaws.com:443", chain);

    // Assert
    client().Should().NotBeNull();
  }

  // the end-to-end proof: a real request carries the chain's credentials and token
  [Fact]
  public async Task A_request_is_signed_with_the_chains_current_credentials_and_token()
  {
    // Arrange
    using var listener = new System.Net.HttpListener();
    var port = System.Net.Sockets.TcpListener.Create(0);
    port.Start();
    var p = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
    port.Stop();
    listener.Prefixes.Add($"http://127.0.0.1:{p}/");
    listener.Start();
    var seen = new List<(string? Auth, string? Token)>();
    var server = Task.Run(async () =>
    {
      try
      {
        while (true)
        {
          var ctx = await listener.GetContextAsync();
          lock (seen)
            seen.Add((ctx.Request.Headers["Authorization"], ctx.Request.Headers["x-amz-security-token"]));
          ctx.Response.StatusCode = 200;
          ctx.Response.Close();
        }
      }
      catch (Exception) { } // listener stopped
    });
    var errors = new List<string>();
    var n = 0;
    var chain = new AwsDefaultChainProvider(() => new FakeCredentials(() => new ImmutableCredentials($"AKROTATED{++n}", "SK", $"TOKEN{n}")));
    var client = BlockStorageService.ClientSource(new BlockStorageOption { UseSSL = false }, $"127.0.0.1:{p}", chain);

    // Act
    for (var i = 0; i < 2; i++)
    {
      try
      {
        await client().StatObjectAsync(new Minio.DataModel.Args.StatObjectArgs().WithBucket("test-bucket").WithObject("o"));
      }
      catch (Exception e) { errors.Add(e.ToString()); }
    }
    listener.Stop();
    await server.WaitAsync(TimeSpan.FromSeconds(10));

    // Assert
    seen.Should().NotBeEmpty(string.Join("\n", errors));
    seen.Should().OnlyContain(s => s.Auth != null && s.Auth.Contains("Credential=AKROTATED"));
    seen.Should().OnlyContain(s => s.Token != null && s.Token.StartsWith("TOKEN"), "the provider's token, never the placeholder");
    n.Should().BeGreaterThanOrEqualTo(1);
  }

  private sealed class ManualClock : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  [Fact]
  public void The_client_is_rebuilt_with_rotated_credentials_once_the_old_ones_age_out()
  {
    // Arrange
    var clock = new ManualClock();
    var n = 0;
    var chain = new AwsDefaultChainProvider(() => new FakeCredentials(() => new ImmutableCredentials($"AK{++n}", "SK", $"TOKEN{n}")));
    var rotating = new RotatingMinioClient(
      chain,
      () => new MinioClient().WithEndpoint("127.0.0.1:1").WithSSL(false),
      clock,
      TimeSpan.FromSeconds(60)
    );

    // Act
    var first = rotating.Get();
    var again = rotating.Get();
    clock.Now += TimeSpan.FromSeconds(61);
    var rotated = rotating.Get();

    // Assert
    again.Should().BeSameAs(first, "credentials are still fresh");
    rotated.Should().NotBeSameAs(first, "aged-out credentials are re-read from the chain");
    rotating.Builds.Should().Be(2);
  }

  [Fact]
  public void A_pod_with_no_identity_fails_at_startup_with_a_clear_message()
  {
    // Arrange
    var option = new BlockStorageOption { UseSSL = true };
    var empty = new AwsDefaultChainProvider(() => throw new InvalidOperationException("no credentials"));

    // Act
    var act = () => BlockStorageService.ClientSource(option, "s3.ap-southeast-1.amazonaws.com:443", empty);

    // Assert
    act.Should().Throw<ApplicationException>().WithMessage("*default AWS credential chain*");
  }

  private sealed class FakeCredentials(Func<ImmutableCredentials> next) : AWSCredentials
  {
    public override ImmutableCredentials GetCredentials() => next();
  }
}
