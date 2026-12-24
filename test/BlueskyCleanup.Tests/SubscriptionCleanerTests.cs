// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

using idunno.AtProto;
using idunno.AtProto.Authentication;

using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace idunno.Bluesky.Cleanup.Tests;

public class SubscriptionCleanerTests
{
    private const string Repo = "did:plc:dddddddddddddddddddddddd";
    private const string RelayTakenDown = "did:plc:abcdefghijklmnopqrstuvwx";
    private const string AppViewTakenDown = "did:plc:bbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Active = "did:plc:cccccccccccccccccccccccc";
    private const string RecordCid = "bafyreififokk7ii62nxnsoldrnm33bro62a2k36xp5fhfhgptuanobuwuq";
    private const string AppViewProxy = "did:web:api.bsky.app#bsky_appview";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScanPagesAndDuplicateFollowsBeforePreviewingOrDeleting(bool dryRun)
    {
        int pages = 0;
        int profiles = 0;
        List<string> deletedKeys = [];
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    Assert.Equal(Repo, context.Request.Query["repo"]);
                    Assert.Equal("app.bsky.graph.follow", context.Request.Query["collection"]);
                    Assert.Equal("100", context.Request.Query["limit"]);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    pages++;
                    if (pages == 1)
                    {
                        Assert.Equal(0, context.Request.Query["cursor"].Count);
                        await context.Response.WriteAsync(
                            $$"""{"cursor":"next page","records":[{{FollowRecord(RelayTakenDown, "one")}},{{FollowRecord(Active, "two")}}]}""",
                            TestContext.Current.CancellationToken);
                    }
                    else
                    {
                        Assert.Equal("next page", context.Request.Query["cursor"]);
                        await context.Response.WriteAsync(
                            $$"""{"records":[{{FollowRecord(RelayTakenDown, "three")}},{{FollowRecord(AppViewTakenDown, "four")}}]}""",
                            TestContext.Current.CancellationToken);
                    }
                    break;

                case "/xrpc/app.bsky.actor.getProfile":
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(2, pages);
                    profiles++;
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    string error = context.Request.Query["actor"] == AppViewTakenDown ? "AccountTakedown" : "ProfileNotFound";
                    await context.Response.WriteAsync($$"""{"error":"{{error}}","message":"Profile unavailable"}""", TestContext.Current.CancellationToken);
                    break;

                case "/xrpc/com.atproto.sync.getRepoStatus":
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    string did = context.Request.Query["did"].ToString();
                    Assert.NotEqual(AppViewTakenDown, did);
                    string status = did == RelayTakenDown ? """false,"status":"takendown" """ : "true";
                    await context.Response.WriteAsync($$"""{"did":"{{did}}","active":{{status}}}""", TestContext.Current.CancellationToken);
                    break;

                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.False(dryRun);
                    Assert.Equal(3, profiles);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        Assert.Equal(Repo, body.RootElement.GetProperty("repo").GetString());
                        Assert.Equal("app.bsky.graph.follow", body.RootElement.GetProperty("collection").GetString());
                        Assert.Equal(RecordCid, body.RootElement.GetProperty("swapRecord").GetString());
                        deletedKeys.Add(body.RootElement.GetProperty("rkey").GetString()!);
                    }
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;

                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        using StringWriter progress = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: dryRun,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            progress: progress);

        Assert.Equal(0, exitCode);
        Assert.Empty(errors.ToString());
        Assert.Contains("Reading follows from your PDS", progress.ToString(), StringComparison.Ordinal);
        Assert.Contains("Checking account 1 of 3", progress.ToString(), StringComparison.Ordinal);
        Assert.Contains("Checking account 3 of 3", progress.ToString(), StringComparison.Ordinal);
        string verb = dryRun ? "Would" : "Will";
        Assert.Contains("Follows: 3 checked", output.ToString(), StringComparison.Ordinal);
        Assert.Contains($"{verb} unfollow  @taken-down.example ({RelayTakenDown}): Taken down (relay) (2 duplicate records).", output.ToString(), StringComparison.Ordinal);
        Assert.Contains($"{verb} unfollow  {AppViewTakenDown} (handle unavailable): Taken down (Bluesky AppView).", output.ToString(), StringComparison.Ordinal);
        string notRemovingPadding = dryRun ? "    " : "   ";
        Assert.Contains($"Not removing{notRemovingPadding}{Active} (handle unavailable): Profile not found (Bluesky AppView). Rerun with --include-unavailable to remove it.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("2 to remove, 1 not removed, 0 fine.", output.ToString(), StringComparison.Ordinal);
        if (dryRun)
        {
            Assert.Empty(deletedKeys);
            Assert.Contains("Dry run: nothing was changed. 2 subscriptions would be removed; 1 left alone (0 because their status is unknown).", output.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(["one", "three", "four"], deletedKeys);
            Assert.Contains("Removed 2 subscriptions for 2 accounts (3 records or settings changed).", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProfileWithMissingRelayRepoDoesNotBlockOtherTakedownCleanup(bool dryRun)
    {
        List<string> deletedKeys = [];
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync(
                        $$"""{"records":[{{FollowRecord(Active, "active")}},{{FollowRecord(RelayTakenDown, "takedown")}}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    string actor = context.Request.Query["actor"].ToString();
                    await context.Response.WriteAsync(
                        $$"""{"did":"{{actor}}","handle":"account.example"}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    string did = context.Request.Query["did"].ToString();
                    if (did == Active)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        await context.Response.WriteAsync("""{"error":"RepoNotFound"}""", TestContext.Current.CancellationToken);
                    }
                    else
                    {
                        Assert.Equal(RelayTakenDown, did);
                        await context.Response.WriteAsync(
                            $$"""{"did":"{{did}}","active":false,"status":"takendown"}""",
                            TestContext.Current.CancellationToken);
                    }
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.False(dryRun);
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        deletedKeys.Add(body.RootElement.GetProperty("rkey").GetString()!);
                        Assert.Equal(RecordCid, body.RootElement.GetProperty("swapRecord").GetString());
                    }
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: dryRun,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver());

        Assert.Equal((int)ExitCode.Success, exitCode);
        Assert.Empty(errors.ToString());
        Assert.DoesNotContain(Active, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Taken down (relay)", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 to remove, 0 not removed, 1 fine.", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(dryRun ? [] : ["takedown"], deletedKeys);
    }

    [Theory]
    [InlineData(400, "RepoNotFound", (int)ExitCode.Success)]
    [InlineData(404, "RepoNotFound", (int)ExitCode.Success)]
    [InlineData(500, "RepoNotFound", (int)ExitCode.StatusUnknown)]
    [InlineData(404, "OtherError", (int)ExitCode.StatusUnknown)]
    public async Task OnlyExpectedRelayRepoNotFoundIsToleratedForAFoundProfile(int status, string error, int expectedExitCode)
    {
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(Active, "one")}}]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    await context.Response.WriteAsync($$"""{"did":"{{Active}}","handle":"account.example"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    context.Response.StatusCode = status;
                    await context.Response.WriteAsync($$"""{"error":"{{error}}"}""", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: true,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver());

        Assert.Equal(expectedExitCode, exitCode);
        if (expectedExitCode == (int)ExitCode.Success)
        {
            Assert.Empty(errors.ToString());
            Assert.Contains("0 to remove, 0 not removed, 1 fine.", output.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"{Active} (handle unavailable): Status unknown, so left alone.", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("0 to remove, 1 not removed, 0 fine.", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, "takendown", 1, 0)]
    [InlineData(true, "takendown", 0, 0)]
    [InlineData(false, "deactivated", 0, 0)]
    [InlineData(false, "suspended", 0, 0)]
    [InlineData(false, "deleted", 1, 0)]
    [InlineData(false, "futureStatus", 0, (int)ExitCode.StatusUnknown)]
    [InlineData(false, null, 0, (int)ExitCode.StatusUnknown)]
    public async Task OnlyExplicitTakedownsAndDeletionsAreCandidates(bool active, string? status, int expectedCandidates, int expectedExitCode)
    {
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            if (context.Request.Path == "/xrpc/com.atproto.repo.listRecords")
            {
                await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(RelayTakenDown, "one")}}]}""", TestContext.Current.CancellationToken);
            }
            else if (context.Request.Path == "/xrpc/app.bsky.actor.getProfile")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("""{"error":"ProfileNotFound"}""", TestContext.Current.CancellationToken);
            }
            else if (context.Request.Path == "/xrpc/com.atproto.sync.getRepoStatus")
            {
                string statusProperty = status is null ? "" : $""","status":"{status}" """;
                await context.Response.WriteAsync(
                    $$"""{"did":"{{RelayTakenDown}}","active":{{(active ? "true" : "false")}}{{statusProperty}}}""",
                    TestContext.Current.CancellationToken);
            }
            else
            {
                Assert.Fail($"Dry run must not write: {context.Request.Path}");
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: true,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver());

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Contains($"{expectedCandidates} to remove", output.ToString(), StringComparison.Ordinal);
        Assert.Contains($"Dry run: nothing was changed. {expectedCandidates} subscriptions would be removed;", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, "#atproto_pds", "Profile not found", false, 1, (int)ExitCode.Success)]
    [InlineData(404, Active + "#atproto_pds", "Profile not found", false, 1, (int)ExitCode.Success)]
    [InlineData(500, "#atproto_pds", "Profile not found", true, 0, (int)ExitCode.StatusUnknown)]
    [InlineData(null, "#atproto_pds", "Profile not found", true, 0, (int)ExitCode.StatusUnknown)]
    [InlineData(200, "#atproto_pds", "Profile not found", false, 0, (int)ExitCode.Success)]
    [InlineData(200, "#atproto_pds", "Profile not found", true, 1, (int)ExitCode.Success)]
    [InlineData(400, "#atproto_pds", "Invalid profile request", true, 0, (int)ExitCode.StatusUnknown)]
    public async Task RelayMissWithMissingProfileRequiresOwnerServerConfirmation(
        int? pdsStatus, string serviceId, string profileMessage, bool includeUnavailable, int expectedCandidates, int expectedExitCode)
    {
        Uri ownerPds = new("https://owner.example");
        int ownerRequests = 0;
        const string didPath = $"/{Active}";
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            string body;
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    body = $$"""{"records":[{{FollowRecord(Active, "one")}}]}""";
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    body = $$"""{"error":"InvalidRequest","message":"{{profileMessage}}"}""";
                    break;
                case didPath:
                    Assert.Equal("plc.directory", context.Request.Host.Host);
                    Assert.Equal("Profile not found", profileMessage);
                    context.Response.StatusCode = pdsStatus is null ? StatusCodes.Status410Gone : StatusCodes.Status200OK;
                    body = pdsStatus is null
                        ? """{"message":"DID is tombstoned"}"""
                        : $$"""{"id":"{{Active}}","service":[{"id":"{{serviceId}}","type":"AtprotoPersonalDataServer","serviceEndpoint":"{{ownerPds}}"}]}""";
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    Assert.Equal(Active, context.Request.Query["did"]);
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    if (context.Request.Host.Host == ownerPds.Host)
                    {
                        ownerRequests++;
                        Assert.NotNull(pdsStatus);
                        context.Response.StatusCode = pdsStatus.Value;
                        body = pdsStatus == 200
                            ? $$"""{"did":"{{Active}}","active":true}"""
                            : """{"error":"RepoNotFound"}""";
                    }
                    else
                    {
                        Assert.Equal(CleanupTestServer.DefaultUri.Host, context.Request.Host.Host);
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        body = """{"error":"RepoNotFound"}""";
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected request: {context.Request.Path}");
            }
            await context.Response.WriteAsync(body, TestContext.Current.CancellationToken);
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: true,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            includeUnavailable: includeUnavailable);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(pdsStatus is not null && profileMessage == "Profile not found" ? 1 : 0, ownerRequests);
        Assert.Contains($"{expectedCandidates} to remove", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("statusUnknown")]
    [InlineData("repeatedCursor")]
    [InlineData("wrongRepo")]
    [InlineData("missingCid")]
    [InlineData("wrongType")]
    [InlineData("missingType")]
    [InlineData("nullSubject")]
    [InlineData("missingSubject")]
    [InlineData("malformedPage")]
    [InlineData("deleteFailure")]
    public async Task IncompleteScansDoNotDeleteAndFailedDeletesAreNotReportedAsSuccessful(string failure)
    {
        int deletes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            if (context.Request.Path == "/xrpc/com.atproto.repo.listRecords")
            {
                string cursor = failure == "repeatedCursor" ? "\"cursor\":\"same\"," : "";
                string owner = failure == "wrongRepo" ? Active : Repo;
                string follow = FollowRecord(RelayTakenDown, "one", owner);
                if (failure == "missingCid")
                {
                    follow = follow.Replace($"""
                        "cid":"{RecordCid}",
                        """, "", StringComparison.Ordinal);
                }
                else if (failure is "wrongType" or "missingType")
                {
                    // A follow-shaped row whose discriminator says it is something else, or nothing at all.
                    follow = follow.Replace(
                        "\"$type\":\"app.bsky.graph.follow\",",
                        failure == "wrongType" ? "\"$type\":\"app.bsky.graph.block\"," : "",
                        StringComparison.Ordinal);
                }
                else if (failure is "nullSubject" or "missingSubject")
                {
                    // The SDK reports a null or missing subject as a JsonException, which ends the scan as incomplete.
                    follow = follow.Replace(
                        $"\"subject\":\"{RelayTakenDown}\",",
                        failure == "nullSubject" ? "\"subject\":null," : "",
                        StringComparison.Ordinal);
                }
                await context.Response.WriteAsync(
                    failure == "malformedPage"
                        ? """{"records":{}}"""
                        : $$"""{ {{cursor}}"records":[{{follow}}]}""",
                    TestContext.Current.CancellationToken);
            }
            else if (context.Request.Path == "/xrpc/app.bsky.actor.getProfile")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                string error = failure == "statusUnknown" ? "InternalServerError" : "AccountTakedown";
                await context.Response.WriteAsync($$"""{"error":"{{error}}"}""", TestContext.Current.CancellationToken);
            }
            else if (context.Request.Path == "/xrpc/com.atproto.sync.getRepoStatus")
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync("""{"error":"Unavailable"}""", TestContext.Current.CancellationToken);
            }
            else if (context.Request.Path == "/xrpc/com.atproto.repo.deleteRecord")
            {
                Assert.Equal("deleteFailure", failure);
                deletes++;
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("""{"error":"InvalidSwap","message":"Record changed"}""", TestContext.Current.CancellationToken);
            }
            else
            {
                Assert.Fail($"Unexpected request: {context.Request.Path}");
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver());

        int expectedExitCode = failure switch
        {
            "deleteFailure" => (int)ExitCode.DeletionFailed,
            "repeatedCursor" or "malformedPage" or "nullSubject" or "missingSubject" => (int)ExitCode.IncompleteScan,
            "statusUnknown" => (int)ExitCode.StatusUnknown,
            _ => (int)ExitCode.CleanupRefused
        };
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(failure == "deleteFailure" ? 1 : 0, deletes);
        if (failure == "statusUnknown")
        {
            Assert.Empty(errors.ToString());
            Assert.Contains("Status unknown, so left alone.", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("1 not removed", output.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.NotEmpty(errors.ToString());
        }
        Assert.DoesNotContain("Removed ", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletedAndTakenDownAccountsAreRemovedEvenWhenAnotherAccountStatusIsUnknown()
    {
        List<string> deletedKeys = [];
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync(
                        $$"""{"records":[{{FollowRecord(RelayTakenDown, "deleted")}},{{FollowRecord(AppViewTakenDown, "takedown")}},{{FollowRecord(Active, "unknown")}}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    string did = context.Request.Query["actor"].ToString();
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    string error = did switch
                    {
                        RelayTakenDown => "InvalidRequest",
                        AppViewTakenDown => "AccountTakedown",
                        _ => "InternalServerError"
                    };
                    await context.Response.WriteAsync($$"""{"error":"{{error}}"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    string statusDid = context.Request.Query["did"].ToString();
                    if (statusDid == Active)
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        await context.Response.WriteAsync("""{"error":"Unavailable"}""", TestContext.Current.CancellationToken);
                    }
                    else
                    {
                        Assert.Equal(RelayTakenDown, statusDid);
                        await context.Response.WriteAsync(
                            $$"""{"did":"{{statusDid}}","active":false,"status":"deleted"}""",
                            TestContext.Current.CancellationToken);
                    }
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        deletedKeys.Add(body.RootElement.GetProperty("rkey").GetString()!);
                    }
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver());

        Assert.Equal((int)ExitCode.StatusUnknown, exitCode);
        Assert.Empty(errors.ToString());
        Assert.Equal(["deleted", "takedown"], deletedKeys);
        Assert.Contains($"Will unfollow  @taken-down.example ({RelayTakenDown}): Account deleted (relay).", output.ToString(), StringComparison.Ordinal);
        Assert.Contains($"Will unfollow  {AppViewTakenDown} (handle unavailable): Taken down (Bluesky AppView).", output.ToString(), StringComparison.Ordinal);
        Assert.Contains($"{Active} (handle unavailable): Status unknown, so left alone.", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Removed 2 subscriptions for 2 accounts (2 records or settings changed). 1 left alone (1 because their status is unknown).", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "ProfileNotFound", true)]
    [InlineData(true, "ProfileNotFound", true)]
    [InlineData(false, "ProfileNotFound", false)]
    [InlineData(true, "ProfileNotFound", false)]
    [InlineData(false, "AccountDeactivated", true)]
    [InlineData(true, "AccountDeactivated", true)]
    [InlineData(false, "AccountDeactivated", false)]
    [InlineData(true, "AccountDeactivated", false)]
    [InlineData(true, "InternalServerError", true)]
    [InlineData(true, "InternalServerError", false)]
    public async Task UnavailableAccountsRequireOptInAndRespectDryRun(bool includeUnavailable, string profileError, bool dryRun)
    {
        int deletes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(RelayTakenDown, "one")}}]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync($$"""{"error":"{{profileError}}"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    await context.Response.WriteAsync(
                        $$"""{"did":"{{RelayTakenDown}}","active":false,"status":"deactivated"}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.True(includeUnavailable);
                    Assert.False(dryRun);
                    deletes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();

        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: dryRun,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            includeUnavailable: includeUnavailable);

        Assert.Equal(0, exitCode);
        Assert.Equal(includeUnavailable && !dryRun ? 1 : 0, deletes);
        if (includeUnavailable)
        {
            string action = dryRun ? "Would unfollow" : "Will unfollow";
            Assert.Contains($"{action}  @taken-down.example ({RelayTakenDown}): Account deactivated (relay).", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("1 to remove, 0 not removed, 0 fine.", output.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"Not removing  @taken-down.example ({RelayTakenDown}): Account deactivated (relay). Rerun with --include-unavailable to remove it.", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("0 to remove, 1 not removed, 0 fine.", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData((int)CleanupTargets.All, true)]
    [InlineData((int)CleanupTargets.All, false)]
    [InlineData((int)CleanupTargets.Follows, true)]
    [InlineData((int)CleanupTargets.Blocks, true)]
    [InlineData((int)CleanupTargets.Lists, true)]
    [InlineData((int)CleanupTargets.Labellers, true)]
    public async Task SelectedCategoriesShareStatusChecksAndPreservePreferences(int selected, bool dryRun)
    {
        CleanupTargets targets = (CleanupTargets)selected;
        string badList = $"at://{RelayTakenDown}/app.bsky.graph.list/bad";
        string activeList = $"at://{Active}/app.bsky.graph.list/active";
        string feed = $"at://{Active}/app.bsky.feed.generator/feed";
        string preferences = $$"""
            {"preferences":[
                {"$type":"app.bsky.actor.defs#savedFeedsPref","saved":["{{badList}}","{{activeList}}","{{feed}}"],"pinned":["{{badList}}","{{activeList}}"],"timelineIndex":1,"custom":{"keep":true} },
                {"$type":"app.bsky.actor.defs#savedFeedsPrefV2","items":[
                    {"id":"bad","type":"list","value":"{{badList}}","pinned":true},
                    {"id":"active","type":"list","value":"{{activeList}}","pinned":true,"extra":{"keep":[1]} },
                    {"id":"feed","type":"feed","value":"{{badList}}","pinned":false},
                    {"id":"timeline","type":"timeline","value":"following","pinned":true},
                    {"id":"future","type":"futureType","value":"{{badList}}","pinned":false}]},
                {"$type":"app.bsky.actor.defs#labelersPref","labelers":[{"did":"{{RelayTakenDown}}"},{"did":"{{Active}}","extra":"keep"}]},
                {"$type":"com.example.future","enabled":true,"data":{"untouched":[1,2,3]} }]}
            """;
        HashSet<string> collections = [];
        int preferenceReads = 0;
        int muteReads = 0;
        int profiles = 0;
        int listReads = 0;
        int writes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    string collection = context.Request.Query["collection"].ToString();
                    Assert.True(collection switch
                    {
                        "app.bsky.graph.follow" => targets.HasFlag(CleanupTargets.Follows),
                        "app.bsky.graph.block" => targets.HasFlag(CleanupTargets.Blocks),
                        "app.bsky.graph.listblock" => targets.HasFlag(CleanupTargets.Lists),
                        _ => false
                    });
                    Assert.True(collections.Add(collection));
                    string subject = collection == "app.bsky.graph.listblock" ? badList : RelayTakenDown;
                    await context.Response.WriteAsync(
                        $$"""{"records":[{"uri":"at://{{Repo}}/{{collection}}/record","cid":"{{RecordCid}}","value":{"$type":"{{collection}}","subject":"{{subject}}","createdAt":"2026-01-01T00:00:00Z"} }]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getPreferences":
                    Assert.NotEqual(CleanupTargets.None, targets & (CleanupTargets.Lists | CleanupTargets.Labellers));
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(AppViewProxy, context.Request.Headers["atproto-proxy"]);
                    preferenceReads++;
                    await context.Response.WriteAsync(preferences, TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.getListMutes":
                    Assert.True(targets.HasFlag(CleanupTargets.Lists));
                    Assert.Equal("100", context.Request.Query["limit"]);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(AppViewProxy, context.Request.Headers["atproto-proxy"]);
                    muteReads++;
                    await context.Response.WriteAsync(
                        $$"""{"lists":[{"uri":"{{badList}}","cid":"{{RecordCid}}","name":"Bad list","purpose":"app.bsky.graph.defs#modlist","creator":{"did":"{{RelayTakenDown}}","handle":"taken-down.example"},"indexedAt":"2026-01-01T00:00:00Z"}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(targets.HasFlag(CleanupTargets.Lists) ? 1 : 0, muteReads);
                    profiles++;
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    string error = context.Request.Query["actor"] == RelayTakenDown ? "AccountTakedown" : "ProfileNotFound";
                    await context.Response.WriteAsync($$"""{"error":"{{error}}"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(Active, context.Request.Query["did"]);
                    await context.Response.WriteAsync($$"""{"did":"{{Active}}","active":true}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.getRecord":
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    Assert.True(targets.HasFlag(CleanupTargets.Lists));
                    Assert.Equal(Active, context.Request.Query["repo"]);
                    Assert.Equal("app.bsky.graph.list", context.Request.Query["collection"]);
                    Assert.Equal("active", context.Request.Query["rkey"]);
                    listReads++;
                    await context.Response.WriteAsync(
                        $$"""{"uri":"{{activeList}}","cid":"{{RecordCid}}","value":{"$type":"app.bsky.graph.list","name":"Active","purpose":"app.bsky.graph.defs#modlist","createdAt":"2026-01-01T00:00:00Z"} }""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.putPreferences":
                    Assert.False(dryRun);
                    Assert.Equal(2, preferenceReads);
                    Assert.Equal(2, profiles);
                    Assert.Equal(1, listReads);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(AppViewProxy, context.Request.Headers["atproto-proxy"]);
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        JsonElement updated = body.RootElement.GetProperty("preferences");
                        Assert.Equal(4, updated.GetArrayLength());
                        Assert.Equal([activeList, feed], updated[0].GetProperty("saved").EnumerateArray().Select(item => item.GetString()));
                        Assert.Equal(activeList, Assert.Single(updated[0].GetProperty("pinned").EnumerateArray()).GetString());
                        Assert.Equal(0, updated[0].GetProperty("timelineIndex").GetInt32());
                        Assert.True(updated[0].GetProperty("custom").GetProperty("keep").GetBoolean());
                        JsonElement items = updated[1].GetProperty("items");
                        Assert.Equal(["active", "feed", "timeline", "future"], items.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
                        Assert.Equal("futureType", items[3].GetProperty("type").GetString());
                        Assert.Equal(1, Assert.Single(items[0].GetProperty("extra").GetProperty("keep").EnumerateArray()).GetInt32());
                        JsonElement labeler = Assert.Single(updated[2].GetProperty("labelers").EnumerateArray());
                        Assert.Equal(Active, labeler.GetProperty("did").GetString());
                        Assert.Equal("keep", labeler.GetProperty("extra").GetString());
                        Assert.Equal("com.example.future", updated[3].GetProperty("$type").GetString());
                        Assert.True(updated[3].GetProperty("enabled").GetBoolean());
                        Assert.Equal([1, 2, 3], updated[3].GetProperty("data").GetProperty("untouched").EnumerateArray().Select(item => item.GetInt32()));
                    }
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.False(dryRun);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        Assert.Equal(Repo, body.RootElement.GetProperty("repo").GetString());
                        Assert.Equal(RecordCid, body.RootElement.GetProperty("swapRecord").GetString());
                        Assert.Contains(body.RootElement.GetProperty("collection").GetString()!, collections);
                    }
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.unmuteActorList":
                    Assert.False(dryRun);
                    Assert.NotEmpty(context.Request.Headers.Authorization.ToString());
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        Assert.Equal(badList, body.RootElement.GetProperty("list").GetString());
                    }
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: dryRun,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: targets,
            pdsResolver: (_, _) => Task.FromResult<Uri?>(CleanupTestServer.DefaultUri));

        Assert.Equal((int)ExitCode.Success, exitCode);
        Assert.Empty(errors.ToString());
        Assert.Equal(dryRun ? 0 : 5, writes);
        Assert.Equal((targets & (CleanupTargets.Lists | CleanupTargets.Labellers)) != 0 ? 2 : 1, profiles);
        Assert.Equal(targets.HasFlag(CleanupTargets.Lists) ? 1 : 0, listReads);
        string action = dryRun ? "Would" : "Will";
        if (targets.HasFlag(CleanupTargets.Follows))
        {
            Assert.Contains($"{action} unfollow", output.ToString(), StringComparison.Ordinal);
        }
        if (targets.HasFlag(CleanupTargets.Blocks))
        {
            Assert.Contains($"{action} unblock", output.ToString(), StringComparison.Ordinal);
        }
        if (targets.HasFlag(CleanupTargets.Lists))
        {
            Assert.Contains($"{action} unsave list", output.ToString(), StringComparison.Ordinal);
        }
        if (targets.HasFlag(CleanupTargets.Labellers))
        {
            Assert.Contains($"{action} unsubscribe from labeller", output.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(targets.HasFlag(CleanupTargets.Follows), output.ToString().Contains("Follows:", StringComparison.Ordinal));
        Assert.Equal(targets.HasFlag(CleanupTargets.Blocks), output.ToString().Contains("Blocks:", StringComparison.Ordinal));
        Assert.Equal(targets.HasFlag(CleanupTargets.Lists), output.ToString().Contains("Lists:", StringComparison.Ordinal));
        Assert.Equal(targets.HasFlag(CleanupTargets.Labellers), output.ToString().Contains("Labellers:", StringComparison.Ordinal));
        if (targets == CleanupTargets.All)
        {
            Assert.Contains("Follows: 1 checked", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Blocks: 1 checked", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Lists: 4 checked", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Labellers: 2 checked", output.ToString(), StringComparison.Ordinal);
            Assert.Contains(dryRun
                ? "Dry run: nothing was changed. 6 subscriptions would be removed;"
                : "Removed 6 subscriptions for 1 accounts", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("RecordNotFound", 400, true, 0, false, 200)]
    [InlineData("RecordNotFound", 404, false, 0, false, 200)]
    [InlineData("RecordNotFound", 500, false, (int)ExitCode.StatusUnknown, false, 200)]
    [InlineData("InvalidRequest", 400, true, (int)ExitCode.StatusUnknown, false, 200)]
    [InlineData(null, 404, false, (int)ExitCode.StatusUnknown, false, 200)]
    [InlineData("RecordNotFound", 404, false, (int)ExitCode.UnmuteFailed, true, 200)]
    [InlineData("RecordNotFound", 404, true, 0, false, 503)]
    [InlineData("InvalidRequest", 400, true, (int)ExitCode.StatusUnknown, false, 503)]
    [InlineData(null, 0, true, 0, false, 404)]
    [InlineData(null, 0, false, 0, false, 404)]
    public async Task DeletedModerationListsAreSelectedWithoutUnavailableAccountOptIn(
        string? error,
        int status,
        bool dryRun,
        int expectedExitCode,
        bool unmuteFails,
        int relayStatus)
    {
        string uri = $"at://{Active}/app.bsky.graph.list/deleted";
        string preferences = $$"""{"preferences":[{"$type":"app.bsky.actor.defs#savedFeedsPref","saved":["{{uri}}"],"pinned":["{{uri}}"]}]}""";
        int listReads = 0;
        int writes = 0;
        Uri ownerPds = new("https://owner.example");
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/app.bsky.actor.getPreferences":
                    await context.Response.WriteAsync(preferences, TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.listRecords":
                    Assert.Equal("app.bsky.graph.listblock", context.Request.Query["collection"]);
                    await context.Response.WriteAsync(
                        $$"""{"records":[{"uri":"at://{{Repo}}/app.bsky.graph.listblock/block","cid":"{{RecordCid}}","value":{"$type":"app.bsky.graph.listblock","subject":"{{uri}}","createdAt":"2026-01-01T00:00:00Z"} }]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.getListMutes":
                    await context.Response.WriteAsync("""{"lists":[]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = relayStatus == 404 ? 400 : 200;
                    await context.Response.WriteAsync(
                        relayStatus == 404
                            ? """{"error":"InvalidRequest","message":"Profile not found"}"""
                            : $$"""{"did":"{{Active}}","handle":"active.example"}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.sync.getRepoStatus":
                    context.Response.StatusCode = context.Request.Host.Host == ownerPds.Host ? 400 : relayStatus;
                    await context.Response.WriteAsync(
                        relayStatus switch
                        {
                            404 => """{"error":"RepoNotFound"}""",
                            503 => """{"error":"Unavailable"}""",
                            _ => $$"""{"did":"{{Active}}","active":true}"""
                        },
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.getRecord":
                    Assert.NotEqual(404, relayStatus);
                    Assert.Empty(context.Request.Headers.Authorization.ToString());
                    Assert.Equal(Active, context.Request.Query["repo"]);
                    Assert.Equal("deleted", context.Request.Query["rkey"]);
                    listReads++;
                    context.Response.StatusCode = status;
                    await context.Response.WriteAsync(error switch
                    {
                        null => "{}",
                        "InvalidRequest" => $$"""{"error":"InvalidRequest","message":"Could not find repo: {{Active}}"}""",
                        _ => $$"""{"error":"{{error}}"}"""
                    }, TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.putPreferences":
                    Assert.False(dryRun);
                    Assert.Equal(relayStatus == 404 ? 0 : 1, listReads);
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        JsonElement updated = body.RootElement.GetProperty("preferences")[0];
                        Assert.Empty(updated.GetProperty("saved").EnumerateArray());
                        Assert.Empty(updated.GetProperty("pinned").EnumerateArray());
                    }
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.False(dryRun);
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        Assert.Equal("app.bsky.graph.listblock", body.RootElement.GetProperty("collection").GetString());
                        Assert.Equal(RecordCid, body.RootElement.GetProperty("swapRecord").GetString());
                    }
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.unmuteActorList":
                    Assert.False(dryRun);
                    Assert.Equal(2, writes);
                    using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: TestContext.Current.CancellationToken))
                    {
                        Assert.Equal(uri, body.RootElement.GetProperty("list").GetString());
                    }
                    writes++;
                    context.Response.StatusCode = unmuteFails ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK;
                    await context.Response.WriteAsync(unmuteFails ? """{"error":"InternalServerError"}""" : "{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: dryRun,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Lists,
            pdsResolver: (_, _) => Task.FromResult<Uri?>(ownerPds));

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(relayStatus == 404 ? 0 : 1, listReads);
        Assert.Equal((expectedExitCode == 0 || unmuteFails) && !dryRun ? 3 : 0, writes);
        if (expectedExitCode == 0 || unmuteFails)
        {
            string action = dryRun ? "Would" : "Will";
            Assert.Contains($"{action} delete subscription to block list  {uri}", output.ToString(), StringComparison.Ordinal);
            Assert.Contains(
                relayStatus == 404 ? "Account deleted (owner's server and relay: RepoNotFound)" : "List deleted (owner's server: RecordNotFound)",
                output.ToString(), StringComparison.Ordinal);
            Assert.Contains("2 to remove", output.ToString(), StringComparison.Ordinal);
            Assert.Contains(
                $"1 deleted list found. Cleanup {(dryRun ? "would" : "will")} also try to clear any leftover mutes",
                output.ToString(), StringComparison.Ordinal);
            if (unmuteFails)
            {
                Assert.Contains("2 confirmed subscription changes", errors.ToString(), StringComparison.Ordinal);
            }
            else
            {
                Assert.Empty(errors.ToString());
                if (!dryRun)
                {
                    Assert.Contains($"Cleared possible orphaned mute for {uri}", output.ToString(), StringComparison.Ordinal);
                }
            }
        }
        else
        {
            Assert.DoesNotContain("List deleted", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Status unknown, so left alone", output.ToString(), StringComparison.Ordinal);
            Assert.Empty(errors.ToString());
        }
    }

    [Theory]
    [InlineData(true, (int)ExitCode.CleanupRefused)]
    [InlineData(false, (int)ExitCode.PreferenceUpdateFailed)]
    public async Task PreferenceChangesOrWriteFailuresStopBeforeRecordDeletions(bool changedDuringScan, int expectedExitCode)
    {
        int reads = 0;
        int writes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(RelayTakenDown, "one")}}]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getPreferences":
                    reads++;
                    // A nested field the SDK's typed LabelerPreference does not model.
                    string enabled = changedDuringScan && reads == 2 ? "false" : "true";
                    await context.Response.WriteAsync(
                        $$"""{"preferences":[{"$type":"app.bsky.actor.defs#labelersPref","labelers":[{"did":"{{RelayTakenDown}}","extra":{"enabled":{{enabled}}} }]},{"$type":"com.example.future","enabled":true}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("""{"error":"AccountTakedown"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.putPreferences":
                    Assert.False(changedDuringScan);
                    writes++;
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await context.Response.WriteAsync("""{"error":"InternalServerError"}""", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request, including a forbidden record deletion: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Follows | CleanupTargets.Labellers);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(2, reads);
        Assert.Equal(changedDuringScan ? 0 : 1, writes);
        Assert.NotEmpty(errors.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimitedPreferenceWritesRecheckPreferencesBeforeRetrying(bool changedDuringCooldown)
    {
        int reads = 0;
        int writes = 0;
        int deletes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(RelayTakenDown, "one")}}]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getPreferences":
                    reads++;
                    // Read 3 is the recheck made after the rate-limit cooldown.
                    string enabled = changedDuringCooldown && reads == 3 ? "false" : "true";
                    await context.Response.WriteAsync(
                        $$"""{"preferences":[{"$type":"app.bsky.actor.defs#labelersPref","labelers":[{"did":"{{RelayTakenDown}}"}]},{"$type":"com.example.future","enabled":{{enabled}}}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("""{"error":"AccountTakedown"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.putPreferences":
                    writes++;
                    Assert.Equal(writes + 1, reads);
                    if (writes == 1)
                    {
                        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                        context.Response.Headers.RetryAfter = "1";
                        await context.Response.WriteAsync("""{"error":"RateLimitExceeded"}""", TestContext.Current.CancellationToken);
                    }
                    else
                    {
                        await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    }
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    Assert.False(changedDuringCooldown);
                    deletes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Follows | CleanupTargets.Labellers);

        Assert.Equal(changedDuringCooldown ? (int)ExitCode.CleanupRefused : (int)ExitCode.Success, exitCode);
        Assert.Equal(3, reads);
        Assert.Equal(changedDuringCooldown ? 1 : 2, writes);
        Assert.Equal(changedDuringCooldown ? 0 : 1, deletes);
        Assert.Contains("The preference update was rate-limited. Waiting for the cooldown, then rechecking your preferences before retrying.", errors.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            changedDuringCooldown
                ? "Cleanup refused: preferences changed while waiting for the rate limit."
                : "Preferences are unchanged; retrying the preference update (1 of 3).",
            errors.ToString(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListMutePaginationMustFinishBeforeClassification(bool repeatedCursor)
    {
        int pages = 0;
        int profiles = 0;
        string uri = $"at://{RelayTakenDown}/app.bsky.graph.list/muted";
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/app.bsky.actor.getPreferences":
                    await context.Response.WriteAsync("""{"preferences":[]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync("""{"records":[]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.getListMutes":
                    pages++;
                    if (pages == 1)
                    {
                        Assert.Equal(0, context.Request.Query["cursor"].Count);
                        await context.Response.WriteAsync("""{"lists":[],"cursor":"next"}""", TestContext.Current.CancellationToken);
                    }
                    else
                    {
                        Assert.Equal("next", context.Request.Query["cursor"]);
                        await context.Response.WriteAsync(
                            repeatedCursor ? """{"lists":[],"cursor":"next"}""" :
                            $$"""{"lists":[{"uri":"{{uri}}","cid":"{{RecordCid}}","name":"Muted","purpose":"app.bsky.graph.defs#modlist","creator":{"did":"{{RelayTakenDown}}","handle":"taken-down.example"},"indexedAt":"2026-01-01T00:00:00Z"}]}""",
                            TestContext.Current.CancellationToken);
                    }
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    Assert.Equal(2, pages);
                    profiles++;
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("""{"error":"AccountTakedown"}""", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request, including a forbidden dry-run write: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: true,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Lists);

        Assert.Equal(repeatedCursor ? (int)ExitCode.IncompleteScan : (int)ExitCode.Success, exitCode);
        Assert.Equal(2, pages);
        Assert.Equal(repeatedCursor ? 0 : 1, profiles);
        if (!repeatedCursor)
        {
            Assert.Contains($"Would unmute list  {uri} owned by @taken-down.example ({RelayTakenDown}): Taken down (Bluesky AppView).", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreferenceRechecksThatStartACooldownAreRepeatedBeforeWriting(bool changedDuringCooldown)
    {
        int reads = 0;
        int writes = 0;
        int deletes = 0;
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync($$"""{"records":[{{FollowRecord(RelayTakenDown, "one")}}]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getPreferences":
                    reads++;
                    if (reads == 2)
                    {
                        // The first recheck succeeds but uses up the quota, so the write would otherwise wait after it.
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        context.Response.Headers.Date = now.ToString("R", CultureInfo.InvariantCulture);
                        context.Response.Headers["ratelimit-remaining"] = "0";
                        context.Response.Headers["ratelimit-reset"] = now.AddSeconds(2).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
                    }
                    string enabled = changedDuringCooldown && reads == 3 ? "false" : "true";
                    await context.Response.WriteAsync(
                        $$"""{"preferences":[{"$type":"app.bsky.actor.defs#labelersPref","labelers":[{"did":"{{RelayTakenDown}}"}]},{"$type":"com.example.future","enabled":{{enabled}}}]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("""{"error":"AccountTakedown"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.putPreferences":
                    Assert.False(changedDuringCooldown);
                    Assert.Equal(3, reads);
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.deleteRecord":
                    deletes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Follows | CleanupTargets.Labellers);

        Assert.Equal(changedDuringCooldown ? (int)ExitCode.CleanupRefused : (int)ExitCode.Success, exitCode);
        Assert.Equal(3, reads);
        Assert.Equal(changedDuringCooldown ? 0 : 1, writes);
        Assert.Equal(changedDuringCooldown ? 0 : 1, deletes);
        Assert.Contains("The preference recheck used up the rate limit.", errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NullListMuteEntriesMakeTheScanIncompleteAndPreventWrites()
    {
        int profiles = 0;
        int writes = 0;
        string uri = $"at://{RelayTakenDown}/app.bsky.graph.list/muted";
        await using CleanupTestServer server = await CleanupTestServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            switch (context.Request.Path.Value)
            {
                case "/xrpc/app.bsky.actor.getPreferences":
                    await context.Response.WriteAsync("""{"preferences":[]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/com.atproto.repo.listRecords":
                    await context.Response.WriteAsync("""{"records":[]}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.getListMutes":
                    // The SDK would silently drop the null entry and report a complete page.
                    await context.Response.WriteAsync(
                        $$"""{"lists":[{"uri":"{{uri}}","cid":"{{RecordCid}}","name":"Muted","purpose":"app.bsky.graph.defs#modlist","creator":{"did":"{{RelayTakenDown}}","handle":"taken-down.example"},"indexedAt":"2026-01-01T00:00:00Z"},null]}""",
                        TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.actor.getProfile":
                    profiles++;
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("""{"error":"AccountTakedown"}""", TestContext.Current.CancellationToken);
                    break;
                case "/xrpc/app.bsky.graph.unmuteActorList":
                    writes++;
                    await context.Response.WriteAsync("{}", TestContext.Current.CancellationToken);
                    break;
                default:
                    Assert.Fail($"Unexpected request: {context.Request.Path}");
                    break;
            }
        });
        using CleanupAgent agent = CreateAgent(server);
        using StringWriter output = new();
        using StringWriter errors = new();
        int exitCode = await SubscriptionCleaner.RunAsync(
            agent: agent,
            repo: new Did(Repo),
            relay: CleanupTestServer.DefaultUri,
            dryRun: false,
            output: output,
            errors: errors,
            cancellationToken: TestContext.Current.CancellationToken,
            handleResolver: new FixedHandleResolver(),
            targets: CleanupTargets.Lists);

        Assert.Equal((int)ExitCode.IncompleteScan, exitCode);
        Assert.Equal(0, profiles);
        Assert.Equal(0, writes);
        Assert.Contains("Invalid muted list entry; scan incomplete.", errors.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Creates a follower authenticated to the mock PDS, so delete requests exercise the SDK path.</summary>
    private static CleanupAgent CreateAgent(CleanupTestServer server)
    {
        using RSA rsa = RSA.Create(2048);
        string issuer = CleanupTestServer.DefaultUri.AbsoluteUri;
        string accessToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = issuer,
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = Repo },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256Signature)
        });

        return new CleanupAgent(server)
        {
            Credentials = new AccessCredentials(
                service: CleanupTestServer.DefaultUri,
                authenticationType: AuthenticationType.UsernamePassword,
                accessJwt: accessToken,
                refreshToken: "refreshToken")
        };
    }

    /// <summary>Builds a follow envelope with fixed inert timestamps and a stable compare-and-swap CID.</summary>
    private static string FollowRecord(string subject, string key, string owner = Repo)
    {
        return $$"""{"uri":"at://{{owner}}/app.bsky.graph.follow/{{key}}","cid":"{{RecordCid}}","value":{"$type":"app.bsky.graph.follow","subject":"{{subject}}","createdAt":"2026-01-01T00:00:00Z"} }""";
    }

    /// <summary>Provides deterministic identity results without resolving real accounts.</summary>
    private sealed class FixedHandleResolver : IDidHandleResolver
    {
        /// <inheritdoc/>
        public ValueTask<Handle> ResolveHandleAsync(Did did, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(did.Value == RelayTakenDown ? new Handle("taken-down.example") : Handle.Invalid);
        }

        /// <inheritdoc/>
        public bool TryGetCachedHandle(Did did, [NotNullWhen(true)] out Handle? handle)
        {
            handle = null;
            return false;
        }

        /// <inheritdoc/>
        public void Invalidate(Did did)
        {
        }
    }
}
