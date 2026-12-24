// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;

using Spinner;

namespace idunno.Bluesky.Cleanup;

/// <summary>Shows a spinner and the time remaining. Only use this when stdout and stderr are both an interactive console.</summary>
internal sealed class ConsoleWaitIndicator : IWaitIndicator
{
    private const string FinishedFrame = "\u0001";
    private const int Width = 20;

    /// <inheritdoc/>
    public async Task ShowAsync(Task wait, string message, Func<TimeSpan> remaining)
    {
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(remaining);

        await Console.Error.WriteAsync($"⏳ {message} ").ConfigureAwait(false);
        await Console.Error.FlushAsync().ConfigureAwait(false);

        // The spinner always reports its end with the Success or Failed frame, so the wait's own state decides the text.
        string Frame(string frame, bool _) =>
            (frame.StartsWith(FinishedFrame, StringComparison.Ordinal)
                ? wait.IsCompletedSuccessfully ? "✅ done" : "🛑 stopped"
                : $"{frame} {Format(remaining())} remaining").PadRight(Width);

        using ConsoleSpinner spinner = ConsoleEx.StartSpinner(wait, new SpinnerOptions
        {
            Animation = Animations.Lines,
            CustomFrame = Frame,
            Success = FinishedFrame,
            Failed = FinishedFrame
        });
        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            await spinner.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Console.Error.WriteLineAsync().ConfigureAwait(false);
        }
    }

    private static string Format(TimeSpan value)
    {
        value = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}");
    }
}
