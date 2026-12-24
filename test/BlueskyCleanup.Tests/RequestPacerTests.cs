// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Threading.Channels;

using idunno.AtProto;
using idunno.AtProto.Sync;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace idunno.Bluesky.Cleanup.Tests;

public class RequestPacerTests
{
    private static readonly DateTimeOffset s_start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Uri s_service = new("https://pds.example");

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 3000)]
    public async Task RequestsAndDeletesUseTheirOwnCadence(bool isDelete, int expectedMilliseconds)
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        int calls = 0;
        Task<AtProtoHttpResult<string>> Send()
        {
            calls++;
            return Task.FromResult(Response(HttpStatusCode.OK));
        }

        await pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: isDelete,
            cancellationToken: TestContext.Current.CancellationToken);
        Task<AtProtoHttpResult<string>> second = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: isDelete,
            cancellationToken: TestContext.Current.CancellationToken);
        TimeSpan delay = await NextDelay(delays);

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), delay);
        Assert.Equal(1, calls);
        time.Advance(delay);
        Assert.True((await second).Succeeded);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetAndRetryAfterUseTheLaterDeadlineAndServerClock(bool useDate)
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        DateTimeOffset serverTime = s_start.AddMinutes(-10);
        RetryConditionHeaderValue retryAfter = useDate
            ? new RetryConditionHeaderValue(serverTime.AddSeconds(20))
            : new RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
        AtProtoHttpResult<string> response = await ReadRateLimitResponse(
            HttpStatusCode.TooManyRequests, serverTime, serverTime.AddSeconds(40), retryAfter);
        int calls = 0;
        Task<AtProtoHttpResult<string>> Send()
        {
            calls++;
            return Task.FromResult(calls == 1 ? response : Response(HttpStatusCode.OK));
        }

        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);
        TimeSpan delay = await NextDelay(delays);

        Assert.Equal(TimeSpan.FromSeconds(41), delay);
        Assert.Equal(1, calls);
        time.Advance(delay);
        Assert.True((await pending).Succeeded);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ExhaustedSuccessfulResponseDelaysOnlyItsOwnOrigin()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        AtProtoHttpResult<string> exhausted = await ReadRateLimitResponse(
            HttpStatusCode.OK, s_start, s_start.AddSeconds(30));

        await pacer.SendAsync(
            service: s_service,
            send: () => Task.FromResult(exhausted),
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);
        await pacer.SendAsync(
            service: new Uri("https://public.api.bsky.app"),
            send: () => Task.FromResult(Response(HttpStatusCode.OK)),
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(s_start, time.GetUtcNow());
        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: () => Task.FromResult(Response(HttpStatusCode.OK)),
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);

        TimeSpan delay = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromSeconds(31), delay);
        time.Advance(delay);
        Assert.True((await pending).Succeeded);
    }

    [Fact]
    public async Task RateLimitsWithoutHeadersBackOffAndStopAfterThreeRetries()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        int calls = 0;
        Task<AtProtoHttpResult<string>> Send()
        {
            calls++;
            return Task.FromResult(Response(HttpStatusCode.TooManyRequests));
        }

        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: true,
            cancellationToken: TestContext.Current.CancellationToken);
        for (int retry = 0; retry < 3; retry++)
        {
            TimeSpan delay = await NextDelay(delays);
            Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1), delay);
            Assert.Equal(retry + 1, calls);
            time.Advance(delay);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await pending).StatusCode);
        Assert.Equal(4, calls);
        Assert.Contains("retry 3 of 3", errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowRequestsReportProgressWhileAwaitingAResponse()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        using StringWriter progress = new();
        RequestPacer pacer = new(time, errors, progress);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        TaskCompletionSource<AtProtoHttpResult<string>> response = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: () => response.Task,
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);

        TimeSpan delay = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromSeconds(15), delay);
        time.Advance(delay);
        Assert.Equal(TimeSpan.FromSeconds(15), await NextDelay(delays));
        Assert.Contains("Still waiting for a response from https://pds.example", progress.ToString(), StringComparison.Ordinal);

        response.SetResult(Response(HttpStatusCode.OK));
        Assert.True((await pending).Succeeded);
    }

    [Fact]
    public async Task LongRateLimitCooldownReportsProgressWhileWaiting()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        using StringWriter progress = new();
        RequestPacer pacer = new(time, errors, progress);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        using CancellationTokenSource cancellation = new();
        int calls = 0;

        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: () =>
            {
                calls++;
                return Task.FromResult(Response(HttpStatusCode.TooManyRequests));
            },
            isDelete: false,
            cancellationToken: cancellation.Token);

        TimeSpan delay = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromSeconds(15), delay);
        time.Advance(delay);
        Assert.Equal(TimeSpan.FromSeconds(15), await NextDelay(delays));
        Assert.Contains("Rate-limit wait for https://pds.example", progress.ToString(), StringComparison.Ordinal);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task LongRateLimitWaitsUseTheWaitIndicatorButNormalPacingDoesNot()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        using StringWriter progress = new();
        RecordingWaitIndicator indicator = new();
        RequestPacer pacer = new(time, errors, progress, indicator);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        int calls = 0;
        Task<AtProtoHttpResult<string>> Send()
        {
            calls++;
            return Task.FromResult(Response(calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK));
        }

        Task<AtProtoHttpResult<string>> rateLimited = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);
        TimeSpan cooldown = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1), cooldown);
        time.Advance(cooldown);
        Assert.True((await rateLimited).Succeeded);

        Task<AtProtoHttpResult<string>> paced = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);
        TimeSpan pacing = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromMilliseconds(200), pacing);
        time.Advance(pacing);
        Assert.True((await paced).Succeeded);

        (string message, TimeSpan remaining) = Assert.Single(indicator.Waits);
        Assert.Equal("Rate limited by https://pds.example; waiting", message);
        Assert.Equal(cooldown, remaining);
        Assert.DoesNotContain("Rate-limit wait for", progress.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationDuringCooldownDoesNotSendAnotherRequest()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        using CancellationTokenSource cancellation = new();
        int calls = 0;
        Task<AtProtoHttpResult<string>> Send()
        {
            calls++;
            return Task.FromResult(Response(HttpStatusCode.TooManyRequests));
        }

        Task<AtProtoHttpResult<string>> pending = pacer.SendAsync(
            service: s_service,
            send: Send,
            isDelete: false,
            cancellationToken: cancellation.Token);
        await NextDelay(delays);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RealSdkResponsesHonorResetHeadersEvenWithoutAPolicyHeader()
    {
        FakeTimeProvider time = new(s_start);
        using StringWriter errors = new();
        RequestPacer pacer = new(time, errors);
        Channel<TimeSpan> delays = ObserveDelays(pacer);
        int calls = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            calls++;
            context.Response.ContentType = "application/json";
            if (calls == 1)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.Date = s_start.ToString("R", CultureInfo.InvariantCulture);
                context.Response.Headers.RetryAfter = "1";
                context.Response.Headers["ratelimit-remaining"] = "0";
                context.Response.Headers["ratelimit-reset"] = s_start.AddSeconds(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                await context.Response.WriteAsync("""{"error":"RateLimitExceeded"}""", TestContext.Current.CancellationToken);
            }
            else
            {
                await context.Response.WriteAsync(
                    """{"did":"did:plc:abcdefghijklmnopqrstuvwx","active":true}""",
                    TestContext.Current.CancellationToken);
            }
        });
        using HttpClient client = server.CreateClient();
        Task<AtProtoHttpResult<RepoHostingStatus>> pending = pacer.SendAsync(
            service: CleanupTestServer.DefaultUri,
            send: async () => await AtProtoServer.GetRepoStatus(
                did: new Did("did:plc:abcdefghijklmnopqrstuvwx"),
                service: CleanupTestServer.DefaultUri,
                httpClient: client,
                cancellationToken: TestContext.Current.CancellationToken),
            isDelete: false,
            cancellationToken: TestContext.Current.CancellationToken);

        TimeSpan delay = await NextDelay(delays);
        Assert.Equal(TimeSpan.FromSeconds(11), delay);
        Assert.Equal(1, calls);
        time.Advance(delay);
        Assert.True((await pending).Succeeded);
        Assert.Equal(2, calls);
    }

    /// <summary>Obtains complete rate-limit metadata through the published SDK's response parser.</summary>
    private static async Task<AtProtoHttpResult<string>> ReadRateLimitResponse(
        HttpStatusCode status,
        DateTimeOffset serverTime,
        DateTimeOffset reset,
        RetryConditionHeaderValue? retryAfter = null)
    {
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(context =>
        {
            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.Date = serverTime.ToString("R", CultureInfo.InvariantCulture);
            if (retryAfter is not null)
            {
                context.Response.Headers.RetryAfter = retryAfter.ToString();
            }
            context.Response.Headers["ratelimit-limit"] = "100";
            context.Response.Headers["ratelimit-remaining"] = "0";
            context.Response.Headers["ratelimit-reset"] = reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["ratelimit-policy"] = "100;w=100";
            return context.Response.WriteAsync(
                status == HttpStatusCode.OK
                    ? """{"did":"did:plc:abcdefghijklmnopqrstuvwx","active":true}"""
                    : """{"error":"RateLimitExceeded"}""",
                TestContext.Current.CancellationToken);
        });
        using HttpClient client = server.CreateClient();
        AtProtoHttpResult<RepoHostingStatus> response = await AtProtoServer.GetRepoStatus(
            did: new Did("did:plc:abcdefghijklmnopqrstuvwx"),
            service: CleanupTestServer.DefaultUri,
            httpClient: client,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(response.RateLimit);

        return new AtProtoHttpResult<string>(
            result: response.Succeeded ? "ok" : null,
            statusCode: response.StatusCode,
            httpResponseHeaders: response.HttpResponseHeaders,
            rateLimit: response.RateLimit);
    }

    /// <summary>Captures registration signals rather than relying on real time or task scheduling.</summary>
    private static Channel<TimeSpan> ObserveDelays(RequestPacer pacer)
    {
        Channel<TimeSpan> delays = Channel.CreateUnbounded<TimeSpan>();
        pacer.DelayScheduled += delay => Assert.True(delays.Writer.TryWrite(delay));
        return delays;
    }

    /// <summary>Waits for a registered delay, with a real-time watchdog only to detect a hung test.</summary>
    private static async Task<TimeSpan> NextDelay(Channel<TimeSpan> delays)
    {
        return await delays.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    /// <summary>Creates a response with no server cooldown headers.</summary>
    private static AtProtoHttpResult<string> Response(HttpStatusCode status)
    {
        return new AtProtoHttpResult<string>(
            result: status == HttpStatusCode.OK ? "ok" : null,
            statusCode: status,
            httpResponseHeaders: null);
    }

    /// <summary>Records each displayed wait and its remaining time when the display starts.</summary>
    private sealed class RecordingWaitIndicator : IWaitIndicator
    {
        public List<(string Message, TimeSpan Remaining)> Waits { get; } = [];

        public async Task ShowAsync(Task wait, string message, Func<TimeSpan> remaining)
        {
            Waits.Add((message, remaining()));
            await wait;
        }
    }
}
