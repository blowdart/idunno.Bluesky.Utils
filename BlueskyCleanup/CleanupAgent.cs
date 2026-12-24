// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using idunno.AtProto;
using idunno.AtProto.Authentication;

namespace idunno.Bluesky.Cleanup;

internal sealed class CleanupAgent : BlueskyAgent
{
    // The SDK's AppView proxy for preference and list-mute calls; the OAuth scopes are granted for this audience.
    private const string AppViewProxy = "did:web:api.bsky.app#bsky_appview";

    internal CleanupAgent(BlueskyAgentOptions options) : base(options)
    {
    }

    internal CleanupAgent(IHttpClientFactory httpClientFactory) : base(httpClientFactory)
    {
    }

    internal Task<AtProtoHttpResult<string>> ReadRecordPageAsync(
        Did repo,
        string collection,
        string? cursor,
        CancellationToken cancellationToken)
    {
        string endpoint = $"/xrpc/com.atproto.repo.listRecords?repo={Uri.EscapeDataString(repo.ToString())}&collection={Uri.EscapeDataString(collection)}&limit=100";
        if (cursor is not null)
        {
            endpoint += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        return SendRawAsync(endpoint, body: null, serviceProxy: null, cancellationToken);
    }

    /// <summary>Reads the raw preferences, so entries the SDK would drop or reshape can be validated and preserved.</summary>
    internal Task<AtProtoHttpResult<string>> ReadPreferencesAsync(CancellationToken cancellationToken) =>
        SendRawAsync("/xrpc/app.bsky.actor.getPreferences", body: null, serviceProxy: AppViewProxy, cancellationToken);

    /// <summary>Replaces the preferences with a raw JSON <c>{"preferences":[...]}</c> body.</summary>
    internal Task<AtProtoHttpResult<string>> WritePreferencesAsync(string body, CancellationToken cancellationToken) =>
        SendRawAsync("/xrpc/app.bsky.actor.putPreferences", body: body, serviceProxy: AppViewProxy, cancellationToken);

    /// <summary>Reads a raw page of list mutes, so malformed entries the SDK would drop can be detected.</summary>
    internal Task<AtProtoHttpResult<string>> ReadListMutesPageAsync(string? cursor, CancellationToken cancellationToken)
    {
        string endpoint = "/xrpc/app.bsky.graph.getListMutes?limit=100";
        if (cursor is not null)
        {
            endpoint += $"&cursor={Uri.EscapeDataString(cursor)}";
        }

        return SendRawAsync(endpoint, body: null, serviceProxy: AppViewProxy, cancellationToken);
    }

    /// <summary>Sends a GET, or a POST when <paramref name="body"/> is supplied, returning the raw response body.</summary>
    private async Task<AtProtoHttpResult<string>> SendRawAsync(
        string endpoint,
        string? body,
        string? serviceProxy,
        CancellationToken cancellationToken)
    {
        Uri service = Service;
        AccessCredentials? credentials = IsAuthenticated && Credentials is { } current && current.Service == service ? current : null;
        AtProtoHttpClient transport = new(serviceProxy: serviceProxy, loggerFactory: LoggerFactory) { MaximumResponseSize = MaximumResponseSize };
        using HttpClient client = HttpClient;
        return body is null
            ? await transport.Get(
                service: service,
                endpoint: endpoint,
                credentials: credentials,
                httpClient: client,
                onCredentialsUpdated: InternalOnCredentialsUpdatedCallBack,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : await transport.Post(
                service: service,
                endpoint: endpoint,
                body: body,
                credentials: credentials,
                httpClient: client,
                onCredentialsUpdated: InternalOnCredentialsUpdatedCallBack,
                cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
