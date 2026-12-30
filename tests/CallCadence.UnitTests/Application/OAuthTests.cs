using System.Net;
using System.Text;
using CallCadence.Application.OAuth;
using CallCadence.Domain.ApiCall;
using CallCadence.Domain.OAuth;
using CallCadence.Infrastructure.ApiCall;
using CallCadence.Infrastructure.OAuth;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;

namespace CallCadence.UnitTests.Application;

[TestFixture]
public sealed class OAuthTests
{
    private CallCadenceDbContext _dbContext = null!;
    private MemoryCache _cache = null!;
    private SecretProtector _protector = null!;
    private OAuthConfigurationService _configurationService = null!;
    private List<string> _tokenRequests = null!;
    private int _expiresIn;

    [SetUp]
    public void SetUp()
    {
        _dbContext = new CallCadenceDbContext(new DbContextOptionsBuilder<CallCadenceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        _cache = new MemoryCache(new MemoryCacheOptions());
        _protector = CreateProtector(new string('k', 32));
        _configurationService = new OAuthConfigurationService(_dbContext, _protector);
        _tokenRequests = [];
        _expiresIn = 3600;
    }

    [TearDown]
    public void TearDown()
    {
        _cache.Dispose();
        _dbContext.Dispose();
    }

    [TestCase(OAuthAuthenticationType.UsernameAppPassword, "client_id=client&username=user&password=s%3Dcret")]
    [TestCase(OAuthAuthenticationType.EncodedSecret, "client_id=client&client_secret=s%3Dcret")]
    [TestCase(OAuthAuthenticationType.ClientSecret, "client_id=client&client_secret=s%3Dcret")]
    public async Task GetAccessTokenAsync_SendsFieldsForAuthenticationType(OAuthAuthenticationType type, string fields)
    {
        var configuration = await _configurationService.CreateAsync(CreateRequest(type));

        await CreateTokenService().GetAccessTokenAsync(configuration.Id);

        _tokenRequests.Should().Equal($"grant_type=client_credentials&{fields}&scope=openid+profile");
    }

    [Test]
    public async Task GetAccessTokenAsync_CachesTokenUntilConfigurationChanges()
    {
        var request = CreateRequest(OAuthAuthenticationType.ClientSecret);
        var configuration = await _configurationService.CreateAsync(request);
        var service = CreateTokenService();

        (await service.GetAccessTokenAsync(configuration.Id)).Should().Be("token-1");
        (await service.GetAccessTokenAsync(configuration.Id)).Should().Be("token-1");

        request.Scope = null;
        await _configurationService.UpdateAsync(configuration.Id, request);

        (await service.GetAccessTokenAsync(configuration.Id)).Should().Be("token-2");
    }

    [Test]
    public async Task GetAccessTokenAsync_RequestsNewTokenAfterExpiry()
    {
        _expiresIn = 1;
        var configuration = await _configurationService.CreateAsync(CreateRequest(OAuthAuthenticationType.ClientSecret));
        var service = CreateTokenService();

        await service.GetAccessTokenAsync(configuration.Id);
        await Task.Delay(TimeSpan.FromSeconds(1.1));

        (await service.GetAccessTokenAsync(configuration.Id)).Should().Be("token-2");
    }

    [Test]
    public async Task CreateAsync_StoresSecretEncryptedAndBoundToConfiguration()
    {
        var dto = await _configurationService.CreateAsync(CreateRequest(OAuthAuthenticationType.ClientSecret));
        var stored = await _dbContext.OAuthConfigurations.SingleAsync();

        stored.EncryptedSecret.Should().NotContain("s=cret");
        _protector.Unprotect(stored.EncryptedSecret, dto.Id).Should().Be("s=cret");

        var wrongOwner = () => _protector.Unprotect(stored.EncryptedSecret, Guid.NewGuid());
        wrongOwner.Should().Throw<InvalidOperationException>();

        var shortKey = () => CreateProtector("short").Protect("x", dto.Id);
        shortKey.Should().Throw<InvalidOperationException>().WithMessage("*OAuth:EncryptionKey*");
    }

    [Test]
    public async Task UpdateAsync_RequiresSecretOnlyWhenDestinationChanges()
    {
        var request = CreateRequest(OAuthAuthenticationType.ClientSecret);
        var configuration = await _configurationService.CreateAsync(request);
        request.Secret = null;

        await _configurationService.UpdateAsync(configuration.Id, request);
        request.TokenEndpoint = "https://elsewhere.example.com/token";
        var act = () => _configurationService.UpdateAsync(configuration.Id, request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*secret is required*");
    }

    [Test]
    public async Task DeleteAsync_RefusesConfigurationInUse()
    {
        var configuration = await _configurationService.CreateAsync(CreateRequest(OAuthAuthenticationType.ClientSecret));
        _dbContext.ApiCalls.Add(new ApiCall
        {
            Id = Guid.NewGuid(),
            Title = "Test",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com",
            OAuthConfigurationId = configuration.Id
        });
        await _dbContext.SaveChangesAsync();

        (await _configurationService.DeleteAsync(configuration.Id)).Should().Be(OAuthDeleteResult.InUse);
    }

    private static UpsertOAuthConfigurationRequest CreateRequest(OAuthAuthenticationType type) => new()
    {
        Name = "Shared",
        AuthenticationType = type,
        TokenEndpoint = "https://auth.example.com/token",
        ClientId = "client",
        Username = "user",
        Secret = "s=cret",
        Scope = "openid profile"
    };

    private static SecretProtector CreateProtector(string key) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [SecretProtector.KeySetting] = key })
        .Build());

    private OAuthTokenService CreateTokenService()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(OAuthTokenService.HttpClientName))
            .Returns(() => new HttpClient(new TokenHandler(body =>
            {
                _tokenRequests.Add(body);
                return $$"""{"access_token":"token-{{_tokenRequests.Count}}","expires_in":{{_expiresIn}}}""";
            })));
        return new OAuthTokenService(_dbContext, factory.Object, _cache, _protector);
    }

    private sealed class TokenHandler(Func<string, string> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(body), Encoding.UTF8, "application/json")
            };
        }
    }
}
