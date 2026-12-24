// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

namespace idunno.Bluesky.Cleanup;

/// <summary>Shows the user that a long rate-limit wait is in progress.</summary>
internal interface IWaitIndicator
{
    /// <summary>Displays progress until <paramref name="wait"/> completes.</summary>
    /// <param name="wait">The wait to display; its exception or cancellation is propagated.</param>
    /// <param name="message">What is being waited for.</param>
    /// <param name="remaining">Returns the time left until the wait ends.</param>
    /// <returns>A task that completes when <paramref name="wait"/> completes and the display has finished.</returns>
    Task ShowAsync(Task wait, string message, Func<TimeSpan> remaining);
}
