using System.Globalization;
using System.Net;
using System.Net.Http;
using BugLogger.Interfaces;
using CallCadence.Application.ApiCall;
using CallCadence.API.Dashboard;
using CallCadence.API.Hubs;
using CallCadence.Domain.ApiCall;
using CallCadence.Infrastructure.ApiCall;
using CallCadence.Infrastructure.OAuth;
using FluentAssertions;
using Hangfire;
using Moq;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace CallCadence.UnitTests.Application;

[TestFixture]
public sealed class CallApiServiceTests
{
    [Test]
    public async Task ExecuteApiCallAsync_ShouldApplyMacroSubstitutionToParametersHeadersAndPayload()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var capturedLog = default(ApiCallLog);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Parameters =
            [
                new NamedValue { Name = "StartDate", Value = "@@yyyy@@-@@MMM@@-@@dd@@" },
                new NamedValue { Name = "KeepUnknown", Value = "@@NotSupported@@" }
            ],
            Headers =
            [
                new NamedValue { Name = "X-Month", Value = "@@MM@@" },
                new NamedValue { Name = "Authorization", Value = "Bearer @@yyyy@@" }
            ],
            Payload = "{\"year\":\"@@yyyy@@\",\"unknown\":\"@@NotSupported@@\"}"
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) =>
            {
                capturedLog = log;
                return log;
            });

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        capturedRequest.Should().NotBeNull();

        var decodedQuery = Uri.UnescapeDataString(capturedRequest!.RequestUri!.Query);
        decodedQuery.Should().Contain("StartDate=");
        decodedQuery.Should().Contain(now.ToString("yyyy", CultureInfo.InvariantCulture));
        decodedQuery.Should().Contain("KeepUnknown=@@NotSupported@@");

        capturedRequest.Headers.TryGetValues("X-Month", out var headerValues).Should().BeTrue();
        headerValues.Should().NotBeNull();
        headerValues!.Single().Should().Be(now.ToString("MM", CultureInfo.InvariantCulture));

        var payload = await capturedRequest.Content!.ReadAsStringAsync();
        payload.Should().Contain($"\"year\":\"{now.ToString("yyyy", CultureInfo.InvariantCulture)}\"");
        payload.Should().Contain("\"unknown\":\"@@NotSupported@@\"");
        capturedRequest.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        capturedLog.Should().NotBeNull();
        capturedLog!.RequestUri.Should().NotBeNull();
        capturedLog.RequestUri.Should().Contain("https://example.com/api?");
        capturedLog.RequestUri.Should().Contain("StartDate=");
        capturedLog.RequestParameters.Should().Contain(x => x.Name == "StartDate");
        capturedLog.RequestParameters.Should().Contain(x => x.Name == "KeepUnknown" && x.Value == "@@NotSupported@@");
        capturedLog.RequestHeaders.Should().Contain(x => x.Name == "X-Month" && x.Value == now.ToString("MM", CultureInfo.InvariantCulture));
        capturedLog.RequestHeaders.Should().Contain(x => x.Name == "Authorization" && x.Value == "***");
        capturedLog.RequestBody.Should().Contain($"\"year\":\"{now.ToString("yyyy", CultureInfo.InvariantCulture)}\"");

        mockLogRepository.Verify(r => r.CreateAsync(It.Is<ApiCallLog>(l => l.Success)), Times.Once);
    }

    [Test]
    public async Task TestApiCallAsync_ShouldUseSpecifiedXmlContentType()
    {
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<ok />")
            };
        });

        var httpClient = new HttpClient(handler);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.TestApiCallAsync(new TestApiCallRequest
        {
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            Payload = "<request />",
            BodyEncoding = ApiBodyEncoding.Xml
        });

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType!.MediaType.Should().Be("application/xml");
    }

    [Test]
    public async Task TestApiCallAsync_ShouldUseExplicitContentTypeHeaderForRequestBody()
    {
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.TestApiCallAsync(new TestApiCallRequest
        {
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            Payload = "{\"test\":true}",
            BodyEncoding = ApiBodyEncoding.Xml,
            Headers =
            [
                new NamedValue { Name = "Content-Type", Value = "application/merge-patch+json" }
            ]
        });

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType!.MediaType.Should().Be("application/merge-patch+json");
        capturedRequest.Content.Headers.ContentType!.CharSet.Should().Be("utf-8");
    }

    [Test]
    public async Task TestApiCallAsync_ShouldSerializeFormUrlEncodedPayload()
    {
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.TestApiCallAsync(new TestApiCallRequest
        {
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            Payload = "message=hello world&path=a%2Fb",
            BodyEncoding = ApiBodyEncoding.FormUrlEncoded
        });

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType!.MediaType.Should().Be("application/x-www-form-urlencoded");
        (await capturedRequest.Content.ReadAsStringAsync()).Should().Be("message=hello+world&path=a%2Fb");
    }

    [Test]
    public async Task TestApiCallAsync_ShouldPreserveEmptyFormSegments()
    {
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.TestApiCallAsync(new TestApiCallRequest
        {
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            Payload = "a=1&&b=2&",
            BodyEncoding = ApiBodyEncoding.FormUrlEncoded
        });

        capturedRequest.Should().NotBeNull();
        (await capturedRequest!.Content!.ReadAsStringAsync()).Should().Be("a=1&=&b=2&=");
    }

    [Test]
    public async Task TestApiCallAsync_ShouldIgnoreMismatchedContentTypeHeaderForFormUrlEncodedPayload()
    {
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.TestApiCallAsync(new TestApiCallRequest
        {
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            Payload = "message=hello world",
            BodyEncoding = ApiBodyEncoding.FormUrlEncoded,
            Headers =
            [
                new NamedValue { Name = "Content-Type", Value = "application/json" }
            ]
        });

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType!.MediaType.Should().Be("application/x-www-form-urlencoded");
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldUseExplicitContentTypeHeaderForRequestBody()
    {
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Payload = "{\"test\":true}",
            BodyEncoding = ApiBodyEncoding.Xml,
            Headers =
            [
                new NamedValue { Name = "Content-Type", Value = "application/merge-patch+json" }
            ]
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Content.Should().NotBeNull();
        capturedRequest.Content!.Headers.ContentType!.MediaType.Should().Be("application/merge-patch+json");
        capturedRequest.Content.Headers.ContentType!.CharSet.Should().Be("utf-8");
    }


    private static Mock<IHubContext<GenericHub>> CreateHubContextMock()
    {
        var clientProxy = new Mock<IClientProxy>();
        clientProxy
            .Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var hubClients = new Mock<IHubClients>();
        hubClients.Setup(x => x.All).Returns(clientProxy.Object);

        var hubContext = new Mock<IHubContext<GenericHub>>();
        hubContext.Setup(x => x.Clients).Returns(hubClients.Object);
        return hubContext;
    }

    private sealed class TestHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(handler(request));
        }
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldReplaceAuthorizationWithOAuthTokenAndMaskIt()
    {
        var apiCall = new ApiCall
        {
            Id = Guid.NewGuid(),
            Title = "Test",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Headers = [new NamedValue { Name = "Authorization", Value = "Basic manual" }],
            OAuthConfigurationId = Guid.NewGuid()
        };
        string? sentAuthorization = null;
        var capturedLog = default(ApiCallLog);
        var httpClient = new HttpClient(new TestHttpMessageHandler(request =>
        {
            sentAuthorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var repository = new Mock<IApiCallRepository>();
        repository.Setup(r => r.GetByIdAsync(apiCall.Id)).ReturnsAsync(apiCall);
        var logRepository = new Mock<IApiCallLogRepository>();
        logRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => capturedLog = log);
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);
        var tokenService = new Mock<IOAuthTokenService>();
        tokenService.Setup(t => t.GetAccessTokenAsync(apiCall.OAuthConfigurationId.Value, It.IsAny<CancellationToken>()))
            .ReturnsAsync("jwt");

        var service = new CallApiService(
            repository.Object,
            logRepository.Object,
            httpClientFactory.Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object,
            tokenService.Object);

        await service.ExecuteApiCallAsync(apiCall.Id, Guid.NewGuid());

        sentAuthorization.Should().Be("Bearer jwt");
        capturedLog!.RequestHeaders.Should().ContainSingle(h => h.Name == "Authorization")
            .Which.Value.Should().Be("***");
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldApplyEvalMacroToParameters()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Parameters =
            [
                new NamedValue { Name = "startDate", Value = "@@eval:today - 5 days:yyyy-MM-dd@@" },
                new NamedValue { Name = "endDate", Value = "@@eval:today:yyyy-MM-dd@@" }
            ]
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        capturedRequest.Should().NotBeNull();

        var decodedQuery = Uri.UnescapeDataString(capturedRequest!.RequestUri!.Query);
        var expectedStartDate = now.Date.AddDays(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedEndDate = now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        decodedQuery.Should().Contain($"startDate={expectedStartDate}");
        decodedQuery.Should().Contain($"endDate={expectedEndDate}");

        mockLogRepository.Verify(r => r.CreateAsync(It.Is<ApiCallLog>(l => l.Success)), Times.Once);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldApplyEvalMacroToHeaders()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Headers =
            [
                new NamedValue { Name = "X-Request-Date", Value = "@@eval:today:yyyy-MM-dd@@" },
                new NamedValue { Name = "X-Days-Ago", Value = "@@eval:5 + 2@@" }
            ]
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        capturedRequest.Should().NotBeNull();

        capturedRequest!.Headers.TryGetValues("X-Request-Date", out var dateHeaderValues).Should().BeTrue();
        var expectedDate = now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        dateHeaderValues!.Single().Should().Be(expectedDate);

        capturedRequest.Headers.TryGetValues("X-Days-Ago", out var numericHeaderValues).Should().BeTrue();
        numericHeaderValues!.Single().Should().Be("7");

        mockLogRepository.Verify(r => r.CreateAsync(It.Is<ApiCallLog>(l => l.Success)), Times.Once);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldApplyEvalMacroToPayload()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Payload = "{\"startDate\":\"@@eval:today - 7 days:yyyy-MM-dd@@\",\"endDate\":\"@@eval:today:yyyy-MM-dd@@\",\"count\":\"@@eval:10 + 5@@\"}"
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        capturedRequest.Should().NotBeNull();

        var payload = await capturedRequest!.Content!.ReadAsStringAsync();
        var expectedStartDate = now.Date.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedEndDate = now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        payload.Should().Contain($"\"startDate\":\"{expectedStartDate}\"");
        payload.Should().Contain($"\"endDate\":\"{expectedEndDate}\"");
        payload.Should().Contain("\"count\":\"15\"");

        mockLogRepository.Verify(r => r.CreateAsync(It.Is<ApiCallLog>(l => l.Success)), Times.Once);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldHandleMixedMacrosInPayload()
    {
        // Arrange
        var now = DateTime.UtcNow;
        var apiCallId = Guid.NewGuid();
        var capturedRequest = default(HttpRequestMessage);
        var handler = new TestHttpMessageHandler(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        });

        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Test",
            Description = "Test",
            HttpMethod = "POST",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            Payload = "{\"date\":\"@@eval:today:yyyy-MM-dd@@\",\"year\":\"@@yyyy@@\",\"month\":\"@@MM@@\"}"
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        capturedRequest.Should().NotBeNull();

        var payload = await capturedRequest!.Content!.ReadAsStringAsync();
        var expectedDate = now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var expectedYear = now.ToString("yyyy", CultureInfo.InvariantCulture);
        var expectedMonth = now.ToString("MM", CultureInfo.InvariantCulture);

        payload.Should().Contain($"\"date\":\"{expectedDate}\"");
        payload.Should().Contain($"\"year\":\"{expectedYear}\"");
        payload.Should().Contain($"\"month\":\"{expectedMonth}\"");

        mockLogRepository.Verify(r => r.CreateAsync(It.Is<ApiCallLog>(l => l.Success)), Times.Once);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldSkipLoggingAndUnschedule_WhenApiCallIsInactive()
    {
        // Arrange
        var apiCallId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Inactive API",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = false
        };

        var dbContext = CreateDbContext();
        dbContext.ApiCallSchedules.Add(new ApiCallSchedule
        {
            Id = scheduleId,
            ApiCallId = apiCallId,
            CronExpression = "0 * * * *",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow
        });
        await dbContext.SaveChangesAsync();

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockSentryService = new Mock<ISentryService>();
        var mockRecurringJobManager = new Mock<IRecurringJobManager>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            dbContext,
            mockRecurringJobManager.Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, scheduleId);

        // Assert
        mockLogRepository.Verify(r => r.CreateAsync(It.IsAny<ApiCallLog>()), Times.Never);
        mockRecurringJobManager.Verify(r => r.RemoveIfExists($"schedule-{scheduleId}"), Times.Once);
        (await dbContext.ApiCallSchedules.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldSkipLoggingAndUnschedule_WhenApiCallIsMissing()
    {
        // Arrange
        var apiCallId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();

        var dbContext = CreateDbContext();
        dbContext.ApiCallSchedules.Add(new ApiCallSchedule
        {
            Id = scheduleId,
            ApiCallId = apiCallId,
            CronExpression = "0 * * * *",
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow
        });
        await dbContext.SaveChangesAsync();

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync((ApiCall?)null);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockSentryService = new Mock<ISentryService>();
        var mockRecurringJobManager = new Mock<IRecurringJobManager>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            dbContext,
            mockRecurringJobManager.Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, scheduleId);

        // Assert
        mockLogRepository.Verify(r => r.CreateAsync(It.IsAny<ApiCallLog>()), Times.Never);
        mockRecurringJobManager.Verify(r => r.RemoveIfExists($"schedule-{scheduleId}"), Times.Once);
        (await dbContext.ApiCallSchedules.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldLogExceptionToSentry_WhenApiCallFailsAndFlagEnabled()
    {
        // Arrange
        var apiCallId = Guid.NewGuid();
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Sentry Enabled API",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            LogErrorsToSentry = true
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        mockSentryService.Verify(
            s => s.LogException(It.IsAny<Exception>(), "HTTP 500 returned.", apiCallId.ToString()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteApiCallAsync_ShouldNotLogExceptionToSentry_WhenApiCallFailsAndFlagDisabled()
    {
        // Arrange
        var apiCallId = Guid.NewGuid();
        var handler = new TestHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var httpClient = new HttpClient(handler);
        var apiCall = new ApiCall
        {
            Id = apiCallId,
            Title = "Sentry Disabled API",
            Description = "Test",
            HttpMethod = "GET",
            EndpointUrl = "https://example.com/api",
            IsActive = true,
            LogErrorsToSentry = false
        };

        var mockApiCallRepository = new Mock<IApiCallRepository>();
        mockApiCallRepository.Setup(r => r.GetByIdAsync(apiCallId))
            .ReturnsAsync(apiCall);

        var mockLogRepository = new Mock<IApiCallLogRepository>();
        mockLogRepository.Setup(r => r.CreateAsync(It.IsAny<ApiCallLog>()))
            .ReturnsAsync((ApiCallLog log) => log);

        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockSentryService = new Mock<ISentryService>();

        var service = new CallApiService(
            mockApiCallRepository.Object,
            mockLogRepository.Object,
            mockHttpClientFactory.Object,
            mockSentryService.Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            CreateDbContext(),
            new Mock<IRecurringJobManager>().Object);

        // Act
        await service.ExecuteApiCallAsync(apiCallId, Guid.NewGuid());

        // Assert
        mockSentryService.Verify(
            s => s.LogException(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Never);
    }

    [Test]
    public async Task CleanupApiCallLogsAsync_ShouldSkipConcurrentInvocation_WhileAnotherIsRunning()
    {
        // Arrange - seed more than one batch (100) of expired logs so the first run
        // deletes a batch, then enters its inter-batch delay while holding the semaphore.
        var dbContext = CreateDbContext();
        var oldTimestamp = DateTime.UtcNow.AddDays(-10);
        for (var i = 0; i < 150; i++)
        {
            dbContext.ApiCallLogs.Add(new ApiCallLog
            {
                Id = Guid.NewGuid(),
                ApiCallId = Guid.NewGuid(),
                ExecutedAt = oldTimestamp,
                ResponseCode = 200,
                Success = true,
                DurationMs = 1
            });
        }

        await dbContext.SaveChangesAsync();

        var firstService = CreateCleanupService(dbContext);
        var secondService = CreateCleanupService(dbContext);

        using var firstRunCts = new CancellationTokenSource();

        // Act - start the first cleanup. It deletes the first batch of 100 then awaits a
        // 10 second delay while still holding the semaphore.
        var firstRun = firstService.CleanupApiCallLogsAsync(1, firstRunCts.Token);

        // Wait until the first batch has been deleted (first run is now inside its delay).
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (await dbContext.ApiCallLogs.CountAsync() > 50 && DateTime.UtcNow < timeout)
        {
            await Task.Delay(25);
        }

        (await dbContext.ApiCallLogs.CountAsync()).Should().Be(50, "the first run should have deleted exactly one batch");

        // The second invocation should be skipped immediately because the semaphore is held.
        await secondService.CleanupApiCallLogsAsync(1);

        // Assert - the skipped run performed no deletions.
        (await dbContext.ApiCallLogs.CountAsync()).Should().Be(50, "the concurrent invocation should be skipped and delete nothing");

        // Cleanup - cancel the first run so the test does not wait for the full delay.
        firstRunCts.Cancel();
        try
        {
            await firstRun;
        }
        catch (OperationCanceledException)
        {
            // Expected when the inter-batch delay is cancelled.
        }
    }

    private static CallApiService CreateCleanupService(CallCadenceDbContext dbContext)
    {
        return new CallApiService(
            new Mock<IApiCallRepository>().Object,
            new Mock<IApiCallLogRepository>().Object,
            new Mock<IHttpClientFactory>().Object,
            new Mock<ISentryService>().Object,
            new ApiCallActivityTracker(),
            CreateHubContextMock().Object,
            dbContext,
            new Mock<IRecurringJobManager>().Object);
    }

    private static CallCadenceDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<CallCadenceDbContext>()
            .UseInMemoryDatabase($"CallApiServiceTests_{Guid.NewGuid()}")
            .Options;
        return new CallCadenceDbContext(options);
    }
}
