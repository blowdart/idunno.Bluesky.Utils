// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using idunno.AtProto;
using idunno.AtProto.Authentication;

namespace idunno.Bluesky.Cleanup;

internal sealed class CleanupAgent : BlueskyAgent
{
    internal CleanupAgent(BlueskyAgentOptions options) : base(options)
    {
    }

    internal CleanupAgent(IHttpClientFactory httpClientFactory) : base(httpClientFactory)
    {
    }

    internal async Task<AtProtoHttpResult<string>> ReadRecordPageAsync(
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

        Uri service = Service;
        AccessCredentials? credentials = IsAuthenticated && Credentials is { } current && current.Service == service ? current : null;
        AtProtoHttpClient transport = new(loggerFactory: LoggerFactory) { MaximumResponseSize = MaximumResponseSize };
        using HttpClient client = HttpClient;
        return await transport.Get(
            service: service,
            endpoint: endpoint,
            credentials: credentials,
            httpClient: client,
            onCredentialsUpdated: InternalOnCredentialsUpdatedCallBack,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
