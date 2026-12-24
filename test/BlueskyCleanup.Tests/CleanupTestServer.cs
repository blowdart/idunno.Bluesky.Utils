// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

using Microsoft.Extensions.Logging;

namespace idunno.Bluesky.Cleanup.Tests;

internal sealed class CleanupTestServer(WebApplication app) : IAsyncDisposable, IHttpClientFactory
{
    internal static Uri DefaultUri { get; } = new("https://test.internal");

    internal static async Task<CleanupTestServer> StartAsync(RequestDelegate handler)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer(options => options.BaseAddress = DefaultUri);
        WebApplication application = builder.Build();
        application.Run(handler);
        await application.StartAsync(TestContext.Current.CancellationToken);

        return new CleanupTestServer(application);
    }

    internal HttpClient CreateClient()
    {
        return app.GetTestClient();
    }

    /// <inheritdoc/>
    HttpClient IHttpClientFactory.CreateClient(string name)
    {
        return CreateClient();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        return app.DisposeAsync();
    }
}
