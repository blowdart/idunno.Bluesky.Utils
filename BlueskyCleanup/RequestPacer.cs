// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Net;

using idunno.AtProto;

namespace idunno.Bluesky.Cleanup;

/// <summary>Paces sequential requests by origin and honors server cooldowns without retrying ambiguous writes.</summary>
/// <param name="timeProvider">The clock used for deadlines and cancellable waits.</param>
/// <param name="errors">The destination for cooldown diagnostics.</param>
/// <param name="progress">The optional destination for request and cooldown progress.</param>
/// <param name="waitIndicator">The optional live display for rate-limit waits, replacing periodic progress lines for them.</param>
internal sealed class RequestPacer(
    TimeProvider timeProvider,
    TextWriter errors,
    TextWriter? progress = null,
    IWaitIndicator? waitIndicator = null)
{
    // Longer than any normal request or deletion cadence, so only server cooldowns are shown.
    private static readonly TimeSpan s_indicatorThreshold = TimeSpan.FromSeconds(3);

    private readonly Dictionary<string, DateTimeOffset> _nextRequest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _nextDelete = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Signals that a delay timer has been registered, allowing deterministic fake-clock tests.</summary>
    internal event Action<TimeSpan>? DelayScheduled;

    /// <summary>Sends a paced request and retries only explicit HTTP 429 responses, at most <paramref name="maxRetries"/> times.</summary>
    /// <typeparam name="T">The response model.</typeparam>
    /// <param name="service">The destination whose quota applies.</param>
    /// <param name="send">The operation to execute after the quota wait.</param>
    /// <param name="isDelete"><see langword="true"/> to apply the additional deletion cadence.</param>
    /// <param name="cancellationToken">The cancellation token for waiting and sending.</param>
    /// <param name="maxRetries">
    /// The number of HTTP 429 retries. Use zero for writes that are only valid against the state checked before the first attempt.
    /// </param>
    /// <returns>The response, including a final HTTP 429 if the retry budget is exhausted.</returns>
    internal async Task<AtProtoHttpResult<T>> SendAsync<T>(
        Uri service,
        Func<Task<AtProtoHttpResult<T>>> send,
        bool isDelete,
        CancellationToken cancellationToken,
        int maxRetries = 3)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        string origin = Origin(service);
        for (int attempt = 0; ; attempt++)
        {
            await WaitForTurnAsync(origin, isDelete, cancellationToken).ConfigureAwait(false);

            DateTimeOffset started = timeProvider.GetUtcNow();
            _nextRequest[origin] = started.AddMilliseconds(200);
            if (isDelete)
            {
                // One point per deletion: 3 seconds also stays below the 35,000-point daily quota.
                _nextDelete[origin] = started.AddSeconds(3);
            }

            AtProtoHttpResult<T> result = await AwaitWithProgressAsync(
                operation: send(),
                description: $"a response from {origin}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            DateTimeOffset now = timeProvider.GetUtcNow();
            DateTimeOffset serverNow = result.HttpResponseHeaders?.Date ?? now;
            DateTimeOffset cooldown = now;
            if (result.HttpResponseHeaders?.RetryAfter?.Delta is TimeSpan delta)
            {
                cooldown = now + delta;
            }
            else if (result.HttpResponseHeaders?.RetryAfter?.Date is DateTimeOffset retryDate)
            {
                cooldown = now + (retryDate - serverNow);
            }
            int? remaining = result.RateLimit?.Remaining;
            DateTimeOffset? resetDate = result.RateLimit?.Reset;
            // Some hosts omit the policy header required by the SDK's complete RateLimit model.
            if (remaining is null &&
                result.HttpResponseHeaders?.TryGetValues("ratelimit-remaining", out IEnumerable<string>? remainingValues) is true &&
                int.TryParse(remainingValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedRemaining))
            {
                remaining = parsedRemaining;
            }
            if (resetDate is null &&
                result.HttpResponseHeaders?.TryGetValues("ratelimit-reset", out IEnumerable<string>? resetValues) is true &&
                long.TryParse(resetValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) &&
                seconds is >= 0 and <= 253402300799)
            {
                resetDate = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
            if (remaining <= 0 || result.StatusCode == HttpStatusCode.TooManyRequests)
            {
                if (resetDate is DateTimeOffset resetValue)
                {
                    DateTimeOffset reset = now + (resetValue - serverNow);
                    if (reset > cooldown)
                    {
                        cooldown = reset;
                    }
                }
                if (cooldown <= now)
                {
                    cooldown = now.AddMinutes(5);
                }
            }
            if (cooldown > now)
            {
                cooldown = cooldown.AddSeconds(1);
                if (cooldown > _nextRequest[origin])
                {
                    _nextRequest[origin] = cooldown;
                }
                await errors.WriteLineAsync($"⏳ Rate-limit cooldown for {origin} until {cooldown:O}.").ConfigureAwait(false);
            }

            if (result.StatusCode != HttpStatusCode.TooManyRequests || attempt == maxRetries)
            {
                return result;
            }
            await errors.WriteLineAsync($"🔁 HTTP 429 (rate limited) from {origin}; retry {attempt + 1} of {maxRetries} after the cooldown.").ConfigureAwait(false);
        }
    }

    /// <summary>Waits until a request to <paramref name="service"/> may be sent, without sending one.</summary>
    /// <param name="service">The destination whose quota applies.</param>
    /// <param name="isDelete"><see langword="true"/> to also wait for the deletion cadence.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the request may be sent.</returns>
    internal Task WaitAsync(Uri service, bool isDelete, CancellationToken cancellationToken) =>
        WaitForTurnAsync(Origin(service), isDelete, cancellationToken);

    /// <summary>Gets how long a request to <paramref name="service"/> would currently have to wait.</summary>
    /// <param name="service">The destination whose quota applies.</param>
    /// <param name="isDelete"><see langword="true"/> to include the deletion cadence.</param>
    /// <returns>The remaining wait, or <see cref="TimeSpan.Zero"/> if a request may be sent now.</returns>
    internal TimeSpan PendingDelay(Uri service, bool isDelete)
    {
        TimeSpan delay = Deadline(Origin(service), isDelete) - timeProvider.GetUtcNow();
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    private static string Origin(Uri service) => service.GetLeftPart(UriPartial.Authority);

    private DateTimeOffset Deadline(string origin, bool isDelete)
    {
        DateTimeOffset deadline = _nextRequest.GetValueOrDefault(origin);
        return isDelete && _nextDelete.GetValueOrDefault(origin) > deadline ? _nextDelete[origin] : deadline;
    }

    private async Task WaitForTurnAsync(string origin, bool isDelete, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = Deadline(origin, isDelete);
        while (true)
        {
            TimeSpan delay = deadline - timeProvider.GetUtcNow();
            if (delay <= TimeSpan.Zero)
            {
                break;
            }
            // Split exceptionally long server deadlines without shortening the overall cooldown.
            delay = delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay;
            if (waitIndicator is not null && delay > s_indicatorThreshold)
            {
                Task rateLimitWait = Task.Delay(delay, timeProvider, cancellationToken);
                DelayScheduled?.Invoke(delay);
                await waitIndicator.ShowAsync(
                    wait: rateLimitWait,
                    message: $"Rate limited by {origin}; waiting",
                    remaining: () => deadline - timeProvider.GetUtcNow()).ConfigureAwait(false);
                continue;
            }
            TimeSpan waitInterval = progress is not null && delay > TimeSpan.FromSeconds(15)
                ? TimeSpan.FromSeconds(15)
                : delay;
            Task wait = Task.Delay(waitInterval, timeProvider, cancellationToken);
            DelayScheduled?.Invoke(waitInterval);
            await wait.ConfigureAwait(false);
            if (progress is not null && waitInterval < delay)
            {
                await progress.WriteLineAsync(
                    $"⏳ Rate-limit wait for {origin}; {deadline - timeProvider.GetUtcNow():g} remains.").ConfigureAwait(false);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Reports periodic progress while a request is taking longer than expected.</summary>
    /// <typeparam name="T">The response model.</typeparam>
    /// <param name="operation">The in-flight request.</param>
    /// <param name="description">The operation being awaited.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The request result.</returns>
    private async Task<T> AwaitWithProgressAsync<T>(
        Task<T> operation,
        string description,
        CancellationToken cancellationToken)
    {
        if (progress is null)
        {
            return await operation.ConfigureAwait(false);
        }

        using CancellationTokenSource heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (!operation.IsCompleted)
        {
            TimeSpan interval = TimeSpan.FromSeconds(15);
            Task heartbeat = Task.Delay(interval, timeProvider, heartbeatCancellation.Token);
            DelayScheduled?.Invoke(interval);
            Task completed = await Task.WhenAny(operation, heartbeat).ConfigureAwait(false);
            if (completed == operation)
            {
                await heartbeatCancellation.CancelAsync().ConfigureAwait(false);
                break;
            }

            await heartbeat.ConfigureAwait(false);
            await progress.WriteLineAsync($"⏳ Still waiting for {description}...").ConfigureAwait(false);
        }

        return await operation.ConfigureAwait(false);
    }
}
