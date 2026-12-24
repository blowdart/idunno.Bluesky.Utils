// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.Text;

using idunno.AtProto;
using idunno.AtProto.Authentication;
using idunno.AtProto.OAuthCallback;
using idunno.Bluesky;

using Microsoft.Extensions.Logging;

namespace idunno.Bluesky.Cleanup;

/// <summary>Previews or removes obsolete Bluesky subscriptions after browser-based OAuth login.</summary>
internal static class Program
{
    /// <summary>Parses the cleanup options and returns a nonzero exit code on failure.</summary>
    /// <param name="args">The command line arguments.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Option<string?> handleOption = new("--handle", "-u")
        {
            Description = "The login handle; defaults to _BlueskyHandle.",
            DefaultValueFactory = _ => Environment.GetEnvironmentVariable("_BlueskyHandle"),
            Required = true
        };
        Option<Uri?> proxyOption = new("--proxy") { Description = "An optional HTTP proxy." };
        handleOption.Validators.Add(result =>
        {
            if (string.IsNullOrWhiteSpace(result.GetValue(handleOption)))
            {
                result.AddError("Supply --handle or set _BlueskyHandle.");
            }
        });
        Option<bool> dryRunOption = new("--dryrun", "--dry-run")
        {
            Description = "List DIDs, available handles and counts without changing subscriptions."
        };
        Option<bool> includeUnavailableOption = new("--include-unavailable")
        {
            Description = "Also select explicitly deactivated accounts or accounts whose profile returns ProfileNotFound."
        };
        Option<bool> followsOption = new("--follows") { Description = "Scan follows (the default when no category is selected)." };
        Option<bool> blocksOption = new("--blocks") { Description = "Scan account blocks." };
        Option<bool> listsOption = new("--lists") { Description = "Scan saved/pinned, blocked and visible muted lists, including deleted lists." };
        Option<bool> labellersOption = new("--labellers", "--labelers") { Description = "Scan explicitly subscribed labellers." };
        Option<bool> allOption = new("--all") { Description = "Scan all supported subscription categories." };
        RootCommand command = new("Clean up subscriptions to taken-down or deleted accounts and deleted lists. Use --dryrun to preview.")
        {
            handleOption,
            proxyOption,
            dryRunOption,
            includeUnavailableOption,
            followsOption,
            blocksOption,
            listsOption,
            labellersOption,
            allOption
        };
        command.SetAction((parseResult, cancellationToken) => PerformOperations(
            handle: parseResult.GetValue(handleOption),
            proxyUri: parseResult.GetValue(proxyOption),
            dryRun: parseResult.GetValue(dryRunOption),
            includeUnavailable: parseResult.GetValue(includeUnavailableOption),
            targets: (parseResult.GetValue(allOption) ? CleanupTargets.All : CleanupTargets.None) |
                (parseResult.GetValue(followsOption) ? CleanupTargets.Follows : CleanupTargets.None) |
                (parseResult.GetValue(blocksOption) ? CleanupTargets.Blocks : CleanupTargets.None) |
                (parseResult.GetValue(listsOption) ? CleanupTargets.Lists : CleanupTargets.None) |
                (parseResult.GetValue(labellersOption) ? CleanupTargets.Labellers : CleanupTargets.None),
            cancellationToken: cancellationToken));

        return await command.Parse(args).InvokeAsync().ConfigureAwait(false);
    }

    /// <summary>Authenticates in the browser, scans subscriptions, and revokes the session when finished.</summary>
    /// <param name="handle">The login handle.</param>
    /// <param name="proxyUri">An optional HTTP proxy.</param>
    /// <param name="dryRun"><see langword="true"/> to preview without changing subscriptions.</param>
    /// <param name="includeUnavailable"><see langword="true"/> to also include deactivated accounts and missing profiles.</param>
    /// <param name="targets">The selected subscription categories.</param>
    /// <param name="cancellationToken">The cancellation token for login and scanning.</param>
    /// <returns>The process exit code.</returns>
    private static async Task<int> PerformOperations(
        string? handle,
        Uri? proxyUri,
        bool dryRun,
        bool includeUnavailable,
        CleanupTargets targets,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(handle);
        if (targets == CleanupTargets.None)
        {
            targets = CleanupTargets.Follows;
        }
        List<string> scopes = ["atproto"];
        const string appViewAudience = "did%3Aweb%3Aapi.bsky.app%23bsky_appview";
        if ((targets & (CleanupTargets.Lists | CleanupTargets.Labellers)) != 0)
        {
            scopes.Add($"rpc:app.bsky.actor.getPreferences?aud={appViewAudience}");
            if (!dryRun)
            {
                scopes.Add($"rpc:app.bsky.actor.putPreferences?aud={appViewAudience}");
            }
        }
        if (targets.HasFlag(CleanupTargets.Lists))
        {
            scopes.Add($"rpc:app.bsky.graph.getListMutes?aud={appViewAudience}");
            if (!dryRun)
            {
                scopes.Add($"rpc:app.bsky.graph.unmuteActorList?aud={appViewAudience}");
                scopes.Add("repo:app.bsky.graph.listblock?action=delete");
            }
        }
        if (!dryRun && targets.HasFlag(CleanupTargets.Follows))
        {
            scopes.Add("repo:app.bsky.graph.follow?action=delete");
        }
        if (!dryRun && targets.HasFlag(CleanupTargets.Blocks))
        {
            scopes.Add("repo:app.bsky.graph.block?action=delete");
        }

        using ILoggerFactory loggerFactory = LoggerFactory.Create(configure =>
        {
            configure.AddSimpleConsole(options =>
            {
                options.IncludeScopes = true;
                options.TimestampFormat = "G";
                options.UseUtcTimestamp = false;
            });
            configure.SetMinimumLevel(LogLevel.Warning);
        });
        using CleanupAgent agent = new(
            options: new BlueskyAgentOptions
            {
                LoggerFactory = loggerFactory,
                HttpClientOptions = new HttpClientOptions { ProxyUri = proxyUri },
                OAuthOptions = new OAuthOptions
                {
                    // Must match client_id in metadata\oauth-client-metadata.json.
                    ClientId = "https://utils.bluesky.idunno.dev/BlueskyCleanup/oauth-client-metadata.json",
                    Scopes = scopes
                }
            });

        try
        {
            CallbackServer callbackServer = await CallbackServer.CreateAsync(
                loggerFactory: loggerFactory,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await using (callbackServer.ConfigureAwait(false))
            {
                OAuthClient client = agent.CreateOAuthClient();
                Uri loginUri = await agent.BuildOAuth2LoginUri(
                    oAuthClient: client,
                    handle: handle,
                    returnUri: callbackServer.Uri,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                await Console.Error.WriteLineAsync(dryRun
                    ? "🧪 DRY RUN: no subscriptions will be changed."
                    : "🧹 CLEANUP: matching subscriptions will be removed after the scan.").ConfigureAwait(false);
                if (includeUnavailable)
                {
                    await Console.Error.WriteLineAsync("⚠️ Including deactivated accounts and ProfileNotFound responses; missing profiles may be temporary.").ConfigureAwait(false);
                }
                await Console.Error.WriteLineAsync("🔐 Complete OAuth login in your browser. Press Ctrl+C to cancel.").ConfigureAwait(false);
                OAuthClient.OpenBrowser(loginUri);
                string callbackData = await callbackServer.WaitForCallbackAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrEmpty(callbackData) ||
                    !await agent.ProcessOAuth2LoginResponse(client, callbackData, cancellationToken).ConfigureAwait(false) ||
                    !agent.IsAuthenticated)
                {
                    await Console.Error.WriteLineAsync("❌ OAuth login failed.").ConfigureAwait(false);
                    return (int)ExitCode.AuthenticationFailed;
                }
            }

            await Console.Error.WriteLineAsync($"🔍 Checking {targets} subscriptions for {agent.Did}...").ConfigureAwait(false);
            return await SubscriptionCleaner.RunAsync(
                agent: agent,
                repo: agent.Did,
                relay: new Uri("https://bsky.network"),
                dryRun: dryRun,
                includeUnavailable: includeUnavailable,
                targets: targets,
                output: Console.Out,
                errors: Console.Error,
                cancellationToken: cancellationToken,
                progress: Console.Error,
                waitIndicator: Console.IsOutputRedirected || Console.IsErrorRedirected ? null : new ConsoleWaitIndicator()).ConfigureAwait(false);
        }
        catch (OAuthException exception)
        {
            await Console.Error.WriteLineAsync($"❌ OAuth login failed: {exception.Message}").ConfigureAwait(false);
            return (int)ExitCode.AuthenticationFailed;
        }
        catch (HttpRequestException exception)
        {
            await Console.Error.WriteLineAsync($"🌐 Network request failed; the scan is incomplete: {exception.Message}").ConfigureAwait(false);
            return (int)ExitCode.NetworkFailure;
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync(cancellationToken.IsCancellationRequested
                ? "🛑 Cancelled; the scan is incomplete."
                : "⏱️ A request timed out; the scan is incomplete.").ConfigureAwait(false);
            return (int)(cancellationToken.IsCancellationRequested ? ExitCode.Cancelled : ExitCode.Timeout);
        }
        finally
        {
            if (agent.IsAuthenticated)
            {
                // A failed sign-out must not replace the cleanup outcome already being returned.
                try
                {
                    await agent.Logout(cancellationToken: CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is LogoutException or HttpRequestException or OperationCanceledException)
                {
                    await Console.Error.WriteLineAsync($"⚠️ Warning: signing out failed, so the session may not have been revoked: {exception.Message}").ConfigureAwait(false);
                }
            }
        }
    }
}
