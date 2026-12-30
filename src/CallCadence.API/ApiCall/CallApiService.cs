using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using BugLogger.Interfaces;
using CallCadence.API.Dashboard;
using CallCadence.API.Hubs;
using CallCadence.Application.ApiCall;
using CallCadence.Domain.ApiCall;
using CallCadence.Infrastructure.OAuth;
using Cronos;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;

namespace CallCadence.Infrastructure.ApiCall;

/// <summary>
/// Service for executing API calls and logging the results.
/// </summary>
public sealed class CallApiService
{
    private const string MaskedSensitiveValue = "***";
    private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie",
        "Set-Cookie",
        "X-API-Key",
        "Api-Key"
    };

    private static readonly SemaphoreSlim CleanupSemaphore = new(1, 1);

    private readonly IApiCallRepository _apiCallRepository;
    private readonly IApiCallLogRepository _logRepository;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISentryService _sentryService;
    private readonly ApiCallActivityTracker _activityTracker;
    private readonly IHubContext<GenericHub> _hubContext;
    private readonly CallCadenceDbContext _dbContext;
    private readonly IRecurringJobManager _recurringJobManager;
    private readonly IOAuthTokenService? _oauthTokenService;

    public CallApiService(
        IApiCallRepository apiCallRepository,
        IApiCallLogRepository logRepository,
        IHttpClientFactory httpClientFactory,
        ISentryService sentryService,
        ApiCallActivityTracker activityTracker,
        IHubContext<GenericHub> hubContext,
        CallCadenceDbContext dbContext,
        IRecurringJobManager recurringJobManager,
        IOAuthTokenService? oauthTokenService = null)
    {
        _oauthTokenService = oauthTokenService;
        _apiCallRepository = apiCallRepository;
        _logRepository = logRepository;
        _httpClientFactory = httpClientFactory;
        _sentryService = sentryService;
        _activityTracker = activityTracker;
        _hubContext = hubContext;
        _dbContext = dbContext;
        _recurringJobManager = recurringJobManager;
    }

    /// <summary>
    /// Executes an API call by ID. This is called by Hangfire jobs.
    /// </summary>
    public async Task ExecuteApiCallAsync(Guid apiCallId, Guid scheduleId)
    {
        using (SentrySdk.PushScope())
        {
            var title = "Unknown API Call";
            var startedAt = DateTime.UtcNow;
            var logErrorsToSentry = false;

            try
            {
                var apiCall = await _apiCallRepository.GetByIdAsync(apiCallId);

                if (apiCall == null)
                {
                    await UnscheduleApiCallAsync(apiCallId);
                    return;
                }

                title = apiCall.Title;
                logErrorsToSentry = apiCall.LogErrorsToSentry;
                if (!apiCall.IsActive)
                {
                    await UnscheduleApiCallAsync(apiCall.Id);
                    return;
                }

                if (await ShouldSkipDueToIntersectingScheduleAsync(apiCallId, scheduleId))
                {
                    return;
                }

                startedAt = DateTime.UtcNow;
                var startedEvent = _activityTracker.MarkStarted(apiCall.Id, apiCall.Title, startedAt);
                await _hubContext.Clients.All.SendAsync("ApiCallStarted", startedEvent);

                await ExecuteAndLogAsync(apiCall, startedAt);
            }
            catch (Exception ex)
            {
                await RegisterImmediateErrorAsync(
                    apiCallId,
                    title,
                    startedAt,
                    $"Unexpected error: {ex.Message}",
                    logErrorsToSentry,
                    ex);
            }
        }
    }

    /// <summary>
    /// Deletes expired API call logs in batches. Concurrency is guarded by an in-process semaphore:
    /// if a cleanup is already running, overlapping invocations are skipped immediately and return
    /// without performing any work. Note this guard is per-process only and does not coordinate
    /// across multiple application instances.
    /// </summary>
    /// <param name="logRetentionDays">
    /// Number of days of logs to retain. A value of -1 disables cleanup and the method exits immediately.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the batched cleanup loop.</param>
    public async Task CleanupApiCallLogsAsync(int logRetentionDays, CancellationToken cancellationToken = default)
    {
        if (logRetentionDays == -1)
        {
            return;
        }

        if (!CleanupSemaphore.Wait(0))
        {
            // Another cleanup is already running in this process; skip this invocation.
            return;
        }

        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-logRetentionDays);

            while (!cancellationToken.IsCancellationRequested)
            {
                int rowsDeleted;

                if (_dbContext.Database.IsRelational())
                {
                    rowsDeleted = await _dbContext.Database.ExecuteSqlRawAsync(
                        "DELETE FROM [ApiCallLogs] WHERE [PkId] IN (SELECT TOP (100) [PkId] FROM [ApiCallLogs] WHERE [ExecutedAt] < {0})",
                        new object[] { cutoff },
                        cancellationToken);
                }
                else
                {
                    // Fallback for non-relational providers (e.g. in-memory database used in tests)
                    var expiredLogs = await _dbContext.ApiCallLogs
                        .Where(log => log.ExecutedAt < cutoff)
                        .OrderBy(log => log.PkId)
                        .Take(100)
                        .ToListAsync(cancellationToken);

                    if (expiredLogs.Count > 0)
                    {
                        _dbContext.ApiCallLogs.RemoveRange(expiredLogs);
                        await _dbContext.SaveChangesAsync(cancellationToken);
                    }

                    rowsDeleted = expiredLogs.Count;
                }

                if (rowsDeleted == 0)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
        }
        finally
        {
            CleanupSemaphore.Release();
        }
    }

    /// <summary>
    /// Executes a test API call from the provided definition without saving to the database.
    /// </summary>
    public async Task<TestApiCallResponse> TestApiCallAsync(TestApiCallRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        var response = new TestApiCallResponse();

        try
        {
            var httpClient = _httpClientFactory.CreateClient();

            var endpointUrl = request.EndpointUrl;
            var processedParameters = request.Parameters
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => new NamedValue
                {
                    Name = p.Name,
                    Value = p.Value == null ? null : MacroSubstitutionProcessor.Process(p.Value)
                })
                .ToList();

            if (processedParameters.Count > 0)
            {
                var paramPairs = processedParameters.Select(p =>
                    $"{Uri.EscapeDataString(p.Name ?? string.Empty)}{(p.Value != null ? "=" + Uri.EscapeDataString(p.Value) : string.Empty)}");
                var queryString = string.Join("&", paramPairs);
                if (!string.IsNullOrEmpty(queryString))
                {
                    endpointUrl = endpointUrl.Contains('?')
                        ? $"{endpointUrl}&{queryString}"
                        : $"{endpointUrl}?{queryString}";
                }
            }

            var httpRequest = new HttpRequestMessage(new HttpMethod(request.HttpMethod), endpointUrl);
            var processedHeaders = new List<NamedValue>();
            string? contentTypeHeaderValue = null;

            foreach (var header in request.Headers)
            {
                if (!string.IsNullOrWhiteSpace(header.Name))
                {
                    var headerValue = header.Value == null ? null : MacroSubstitutionProcessor.Process(header.Value);
                    if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        contentTypeHeaderValue = headerValue;
                    }
                    else
                    {
                        httpRequest.Headers.TryAddWithoutValidation(header.Name, headerValue);
                    }

                    processedHeaders.Add(new NamedValue
                    {
                        Name = header.Name,
                        Value = IsSensitiveHeader(header.Name) ? MaskedSensitiveValue : headerValue
                    });
                }
            }

            string? processedPayload = null;
            if (!string.IsNullOrWhiteSpace(request.Payload) &&
                (request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
                 request.HttpMethod.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
                 request.HttpMethod.Equals("PATCH", StringComparison.OrdinalIgnoreCase)))
            {
                processedPayload = MacroSubstitutionProcessor.Process(request.Payload);
                httpRequest.Content = CreateBodyContent(processedPayload, request.BodyEncoding, contentTypeHeaderValue);
            }

            response.RequestUri = endpointUrl;
            response.RequestHeaders = processedHeaders;
            response.RequestParameters = processedParameters;
            response.RequestBody = processedPayload;

            await ApplyOAuthTokenAsync(httpRequest, request.OAuthConfigurationId, processedHeaders);

            var httpResponse = await httpClient.SendAsync(httpRequest);
            stopwatch.Stop();

            response.ResponseCode = (int)httpResponse.StatusCode;
            response.ResponseBody = await httpResponse.Content.ReadAsStringAsync();
            response.Success = IsSuccessfulResponse(httpResponse, request.ExpectedStatusCode);
            response.DurationMs = stopwatch.ElapsedMilliseconds;

            if (!response.Success)
            {
                response.ErrorMessage = $"HTTP {response.ResponseCode} returned.";
            }
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            response.ResponseCode = 0;
            response.Success = false;
            response.ErrorMessage = ex.Message;
            response.DurationMs = stopwatch.ElapsedMilliseconds;
        }

        return response;
    }

    private async Task ExecuteAndLogAsync(Domain.ApiCall.ApiCall apiCall, DateTime startedAt)
    {
        var stopwatch = Stopwatch.StartNew();
        var log = new ApiCallLog
        {
            Id = Guid.NewGuid(),
            ApiCallId = apiCall.Id,
            HttpMethod = apiCall.HttpMethod,
            ExecutedAt = DateTime.UtcNow
        };

        using (SentrySdk.PushScope())
        {
            try
            {
                var httpClient = _httpClientFactory.CreateClient();

                // Build URL with query parameters if present
                var endpointUrl = apiCall.EndpointUrl;
                var processedParameters = apiCall.Parameters
                    .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                    .Select(p => new NamedValue
                    {
                        Name = p.Name,
                        Value = p.Value == null ? null : MacroSubstitutionProcessor.Process(p.Value)
                    })
                    .ToList();

                if (processedParameters.Count > 0)
                {
                    var paramPairs = processedParameters.Select(p =>
                        $"{Uri.EscapeDataString(p.Name ?? string.Empty)}{(p.Value != null ? "=" + Uri.EscapeDataString(p.Value) : string.Empty)}");
                    var queryString = string.Join("&", paramPairs);
                    if (!string.IsNullOrEmpty(queryString))
                    {
                        endpointUrl = endpointUrl.Contains('?')
                            ? $"{endpointUrl}&{queryString}"
                            : $"{endpointUrl}?{queryString}";
                    }
                }

                var request = new HttpRequestMessage(new HttpMethod(apiCall.HttpMethod), endpointUrl);
                var processedHeaders = new List<NamedValue>();
                string? contentTypeHeaderValue = null;

                // Add headers if present
                foreach (var header in apiCall.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(header.Name))
                    {
                        var headerValue = header.Value == null ? null : MacroSubstitutionProcessor.Process(header.Value);
                        if (header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            contentTypeHeaderValue = headerValue;
                        }
                        else
                        {
                            request.Headers.TryAddWithoutValidation(header.Name, headerValue);
                        }

                        processedHeaders.Add(new NamedValue
                        {
                            Name = header.Name,
                            Value = IsSensitiveHeader(header.Name) ? MaskedSensitiveValue : headerValue
                        });
                    }
                }

                string? processedPayload = null;
                // Add payload for POST/PUT/PATCH requests
                if (!string.IsNullOrWhiteSpace(apiCall.Payload) &&
                    (apiCall.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
                     apiCall.HttpMethod.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
                     apiCall.HttpMethod.Equals("PATCH", StringComparison.OrdinalIgnoreCase)))
                {
                    processedPayload = MacroSubstitutionProcessor.Process(apiCall.Payload);
                    request.Content = CreateBodyContent(processedPayload, apiCall.BodyEncoding, contentTypeHeaderValue);
                }

                log.RequestUri = endpointUrl;
                log.RequestHeaders = processedHeaders;
                log.RequestParameters = processedParameters;
                log.RequestBody = processedPayload;

                await ApplyOAuthTokenAsync(request, apiCall.OAuthConfigurationId, processedHeaders);

                var response = await httpClient.SendAsync(request);
                stopwatch.Stop();

                log.ResponseCode = (int)response.StatusCode;
                log.ResponseBody = await response.Content.ReadAsStringAsync();
                log.Success = IsSuccessfulResponse(response, apiCall.ExpectedStatusCode);
                log.DurationMs = stopwatch.ElapsedMilliseconds;

                if (!log.Success)
                {
                    log.ErrorMessage = $"HTTP {log.ResponseCode} returned.";
                    TryLogToSentry(apiCall, exception: null, log.ErrorMessage);
                }
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                log.ResponseCode = 0;
                log.Success = false;
                log.ErrorMessage = ex.Message;
                log.DurationMs = stopwatch.ElapsedMilliseconds;
                TryLogToSentry(apiCall, ex, log.ErrorMessage);
            }
        }

        var completedAt = DateTime.UtcNow;
        var completionEvent = _activityTracker.MarkCompleted(
            apiCall.Id,
            apiCall.Title,
            startedAt,
            completedAt,
            log.Success,
            log.ErrorMessage);

        await _hubContext.Clients.All.SendAsync("ApiCallCompleted", completionEvent);
        await _logRepository.CreateAsync(log);
        await UpdateApiCallStatsAsync(log.Success, completedAt);
    }

    private async Task RegisterImmediateErrorAsync(
        Guid apiCallId,
        string title,
        DateTime startedAt,
        string errorMessage,
        bool logErrorsToSentry,
        Exception? exception = null)
    {
        await LogErrorAsync(apiCallId, errorMessage, logErrorsToSentry, exception);

        var completionEvent = _activityTracker.MarkCompleted(
            apiCallId,
            title,
            startedAt,
            DateTime.UtcNow,
            success: false,
            errorMessage);

        await _hubContext.Clients.All.SendAsync("ApiCallCompleted", completionEvent);
    }

    // The OAuth token replaces any manually configured Authorization header.
    private async Task ApplyOAuthTokenAsync(
        HttpRequestMessage request,
        Guid? oauthConfigurationId,
        List<NamedValue> loggedHeaders)
    {
        if (!oauthConfigurationId.HasValue)
        {
            return;
        }

        var tokenService = _oauthTokenService
            ?? throw new InvalidOperationException("OAuth token service is not available.");
        var token = await tokenService.GetAccessTokenAsync(oauthConfigurationId.Value);

        const string headerName = "Authorization";
        request.Headers.Remove(headerName);
        request.Headers.TryAddWithoutValidation(headerName, $"Bearer {token}");
        loggedHeaders.RemoveAll(h => string.Equals(h.Name, headerName, StringComparison.OrdinalIgnoreCase));
        loggedHeaders.Add(new NamedValue { Name = headerName, Value = MaskedSensitiveValue });
    }

    private static HttpContent CreateBodyContent(string payload, int? bodyEncoding, string? contentTypeHeaderValue = null)
    {
        var effectiveBodyEncoding = bodyEncoding ?? ApiBodyEncoding.Json;
        var defaultContentType = ApiBodyEncoding.GetContentType(effectiveBodyEncoding);
        var hasExplicitContentType = MediaTypeHeaderValue.TryParse(contentTypeHeaderValue, out var explicitContentType);

        if (effectiveBodyEncoding == ApiBodyEncoding.FormUrlEncoded)
        {
            var formContent = new FormUrlEncodedContent(ParseFormUrlEncodedPayload(payload));
            if (hasExplicitContentType &&
                string.Equals(explicitContentType!.MediaType, ApiBodyEncoding.GetContentType(ApiBodyEncoding.FormUrlEncoded), StringComparison.OrdinalIgnoreCase))
            {
                formContent.Headers.ContentType = explicitContentType;
            }

            return formContent;
        }

        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload));
        var resolvedContentType = hasExplicitContentType
            ? explicitContentType!
            : MediaTypeHeaderValue.Parse(defaultContentType);
        content.Headers.ContentType = resolvedContentType;
        if (string.IsNullOrWhiteSpace(resolvedContentType.CharSet))
        {
            resolvedContentType.CharSet = Encoding.UTF8.WebName;
        }

        return content;
    }

    private static IEnumerable<KeyValuePair<string, string>> ParseFormUrlEncodedPayload(string payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return [];
        }

        return payload
            .Split('&', StringSplitOptions.TrimEntries)
            .Select(part =>
            {
                var separatorIndex = part.IndexOf('=');
                if (separatorIndex < 0)
                {
                    return new KeyValuePair<string, string>(DecodeFormUrlEncodedValue(part), string.Empty);
                }

                var key = part[..separatorIndex];
                var value = part[(separatorIndex + 1)..];
                return new KeyValuePair<string, string>(
                    DecodeFormUrlEncodedValue(key),
                    DecodeFormUrlEncodedValue(value));
            });
    }

    private static string DecodeFormUrlEncodedValue(string value)
    {
        return Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));
    }

    private async Task LogErrorAsync(Guid apiCallId, string errorMessage, bool logErrorsToSentry, Exception? exception = null)
    {
        var log = new ApiCallLog
        {
            Id = Guid.NewGuid(),
            ApiCallId = apiCallId,
            ExecutedAt = DateTime.UtcNow,
            ResponseCode = 0,
            Success = false,
            ErrorMessage = errorMessage,
            DurationMs = 0
        };

        if (logErrorsToSentry)
        {
            var sentryTag = apiCallId.ToString();
            _sentryService.LogException(exception ?? new Exception(errorMessage), errorMessage, sentryTag);
        }

        await _logRepository.CreateAsync(log);
        await UpdateApiCallStatsAsync(success: false, log.ExecutedAt);
    }

    private void TryLogToSentry(Domain.ApiCall.ApiCall apiCall, Exception? exception, string? errorMessage)
    {
        if (!apiCall.LogErrorsToSentry)
        {
            return;
        }

        var message = string.IsNullOrWhiteSpace(errorMessage)
            ? exception?.Message ?? "Unknown API call failure."
            : errorMessage;
        _sentryService.LogException(exception ?? new Exception(message), message, apiCall.Id.ToString());
    }

    private async Task UpdateApiCallStatsAsync(bool success, DateTime executedAt)
    {
        if (_dbContext.Database.IsRelational())
        {
            // Use atomic SQL to avoid lost-update races when concurrent API calls complete
            var successVal = success ? 1 : 0;
            var errorVal = success ? 0 : 1;
            await _dbContext.Database.ExecuteSqlRawAsync(@"
MERGE [ApiCallStats] WITH (HOLDLOCK) AS target
USING (SELECT 1 AS [PkId]) AS source ON target.[PkId] = source.[PkId]
WHEN MATCHED THEN
    UPDATE SET
        [TotalApiCalls] = target.[TotalApiCalls] + 1,
        [TotalSuccessfulCalls] = target.[TotalSuccessfulCalls] + {0},
        [LastSuccessfulCallAt] = CASE WHEN {0} = 1 THEN {2} ELSE target.[LastSuccessfulCallAt] END,
        [TotalErroredCalls] = target.[TotalErroredCalls] + {1},
        [LastErroredCallAt] = CASE WHEN {1} = 1 THEN {2} ELSE target.[LastErroredCallAt] END,
        [FirstApiCallAt] = COALESCE(target.[FirstApiCallAt], {2})
WHEN NOT MATCHED THEN
    INSERT ([PkId], [TotalApiCalls], [TotalSuccessfulCalls], [LastSuccessfulCallAt], [TotalErroredCalls], [LastErroredCallAt], [FirstApiCallAt])
    VALUES (1, 1, {0}, CASE WHEN {0} = 1 THEN {2} END, {1}, CASE WHEN {1} = 1 THEN {2} END, {2});",
                successVal, errorVal, executedAt);
            return;
        }

        // Fallback for non-relational providers (e.g. in-memory database used in tests)
        var stats = await _dbContext.ApiCallStats.FindAsync(1);
        if (stats == null)
        {
            stats = new ApiCallStats { PkId = 1 };
            _dbContext.ApiCallStats.Add(stats);
        }

        stats.TotalApiCalls++;

        if (success)
        {
            stats.TotalSuccessfulCalls++;
            stats.LastSuccessfulCallAt = executedAt;
        }
        else
        {
            stats.TotalErroredCalls++;
            stats.LastErroredCallAt = executedAt;
        }

        stats.FirstApiCallAt ??= executedAt;

        await _dbContext.SaveChangesAsync();
    }

    private async Task UnscheduleApiCallAsync(Guid apiCallId)
    {
        var schedules = await _dbContext.ApiCallSchedules
            .Where(schedule => schedule.ApiCallId == apiCallId)
            .ToListAsync();
        if (schedules.Count == 0)
        {
            return;
        }

        _dbContext.ApiCallSchedules.RemoveRange(schedules);
        await _dbContext.SaveChangesAsync();

        foreach (var schedule in schedules)
        {
            _recurringJobManager.RemoveIfExists($"schedule-{schedule.Id}");
        }
    }

    private static bool IsSuccessfulResponse(HttpResponseMessage response, int? expectedStatusCode)
    {
        if (expectedStatusCode.HasValue)
        {
            return (int)response.StatusCode == expectedStatusCode.Value;
        }

        return response.IsSuccessStatusCode;
    }

    private static bool IsSensitiveHeader(string headerName)
    {
        if (SensitiveHeaderNames.Contains(headerName))
        {
            return true;
        }

        return headerName.Contains("authorization", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> ShouldSkipDueToIntersectingScheduleAsync(Guid apiCallId, Guid scheduleId)
    {
        var schedules = await _dbContext.ApiCallSchedules
            .Where(s => s.ApiCallId == apiCallId && s.IsEnabled)
            .ToListAsync();

        if (schedules.Count <= 1)
        {
            return false;
        }

        var mostFrequentId = GetMostFrequentScheduleId(schedules);

        if (scheduleId == mostFrequentId)
        {
            return false;
        }

        // Skip this schedule only if the most frequent schedule also fires in the same minute window
        var mostFrequentSchedule = schedules.First(s => s.Id == mostFrequentId);
        var now = DateTime.UtcNow;
        var minuteStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
        var minuteEnd = minuteStart.AddMinutes(1);

        return FiresInWindow(mostFrequentSchedule.CronExpression, minuteStart, minuteEnd);
    }

    private static Guid GetMostFrequentScheduleId(IList<ApiCallSchedule> schedules)
    {
        return schedules
            .Select(s => new { s.Id, Interval = GetApproximateInterval(s.CronExpression) })
            .OrderBy(x => x.Interval)
            .First()
            .Id;
    }

    private static TimeSpan GetApproximateInterval(string cronExpression)
    {
        try
        {
            var expr = CronExpression.Parse(cronExpression, CronFormat.Standard);
            var reference = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var first = expr.GetNextOccurrence(reference, TimeZoneInfo.Utc);
            if (!first.HasValue) return TimeSpan.MaxValue;
            var second = expr.GetNextOccurrence(first.Value, TimeZoneInfo.Utc);
            if (!second.HasValue) return TimeSpan.MaxValue;
            return second.Value - first.Value;
        }
        catch
        {
            return TimeSpan.MaxValue;
        }
    }

    private static bool FiresInWindow(string cronExpression, DateTime windowStart, DateTime windowEnd)
    {
        try
        {
            var expr = CronExpression.Parse(cronExpression, CronFormat.Standard);
            var next = expr.GetNextOccurrence(windowStart, TimeZoneInfo.Utc);
            return next.HasValue && next.Value < windowEnd;
        }
        catch
        {
            return false;
        }
    }
}
