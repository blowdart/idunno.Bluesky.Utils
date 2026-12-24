// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

using idunno.AtProto;
using idunno.AtProto.Repo;
using idunno.AtProto.Sync;
using idunno.Bluesky;
using idunno.Bluesky.Actor;
using idunno.Bluesky.Graph;
using idunno.Bluesky.Record;

namespace idunno.Bluesky.Cleanup;

/// <summary>Scans selected subscriptions completely before changing any account state.</summary>
internal static class SubscriptionCleaner
{
    // Normal request pacing is 200 ms; a longer wait before a preference write means a recheck started a cooldown.
    private static readonly TimeSpan s_maxRecheckToWriteDelay = TimeSpan.FromSeconds(1);

    /// <summary>Previews or removes subscriptions to unavailable accounts and deleted lists.</summary>
    /// <param name="agent">The authenticated agent.</param>
    /// <param name="repo">The subscription owner's DID.</param>
    /// <param name="relay">The relay to query for repository status.</param>
    /// <param name="dryRun"><see langword="true"/> to preview without changing subscriptions.</param>
    /// <param name="output">The destination for candidates and counts.</param>
    /// <param name="errors">The destination for diagnostics.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="handleResolver">An optional verified-handle resolver.</param>
    /// <param name="includeUnavailable"><see langword="true"/> to include deactivated accounts and missing profiles.</param>
    /// <param name="targets">The selected subscription categories.</param>
    /// <param name="pdsResolver">An optional resolver for list owners' PDS endpoints.</param>
    /// <param name="progress">The optional destination for scan progress.</param>
    /// <param name="waitIndicator">The optional live display for rate-limit waits.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(
        CleanupAgent agent,
        Did repo,
        Uri relay,
        bool dryRun,
        TextWriter output,
        TextWriter errors,
        CancellationToken cancellationToken,
        IDidHandleResolver? handleResolver = null,
        bool includeUnavailable = false,
        CleanupTargets targets = CleanupTargets.Follows,
        Func<Did, CancellationToken, Task<Uri?>>? pdsResolver = null,
        TextWriter? progress = null,
        IWaitIndicator? waitIndicator = null)
    {
        if (targets == CleanupTargets.None || (targets & ~CleanupTargets.All) != 0)
        {
            await errors.WriteLineAsync("❌ Select at least one valid subscription category.").ConfigureAwait(false);
            return (int)ExitCode.InvalidArguments;
        }

        RequestPacer pacer = new(TimeProvider.System, errors, progress, waitIndicator);
        List<Subscription> subscriptions = [];
        ExitCode collectionResult;
        if (targets.HasFlag(CleanupTargets.Follows))
        {
            collectionResult = await ReadRecordsAsync<Follow>(
                agent: agent,
                repo: repo,
                collection: "app.bsky.graph.follow",
                subscriptions: subscriptions,
                pacer: pacer,
                dryRun: dryRun,
                errors: errors,
                cancellationToken: cancellationToken,
                progress: progress).ConfigureAwait(false);
            if (collectionResult != ExitCode.Success)
            {
                return (int)collectionResult;
            }
        }
        if (targets.HasFlag(CleanupTargets.Blocks))
        {
            collectionResult = await ReadRecordsAsync<Block>(
                agent: agent,
                repo: repo,
                collection: "app.bsky.graph.block",
                subscriptions: subscriptions,
                pacer: pacer,
                dryRun: dryRun,
                errors: errors,
                cancellationToken: cancellationToken,
                progress: progress).ConfigureAwait(false);
            if (collectionResult != ExitCode.Success)
            {
                return (int)collectionResult;
            }
        }
        JsonArray? preferences = null;
        if ((targets & (CleanupTargets.Lists | CleanupTargets.Labellers)) != 0)
        {
            if (progress is not null)
            {
                await progress.WriteLineAsync("📥 Reading saved-list and labeller preferences from your PDS...").ConfigureAwait(false);
            }
            AtProtoHttpResult<string> response = await pacer.SendAsync(
                service: agent.Service,
                send: () => agent.ReadPreferencesAsync(cancellationToken),
                isDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!response.Succeeded)
            {
                await errors.WriteLineAsync($"❌ Cannot read preferences: {response.StatusCode}, {response.AtErrorDetail?.Error}. Scan incomplete.").ConfigureAwait(false);
                return (int)ReadFailure(response.StatusCode);
            }
            if (!TryParsePreferences(response.Result, out preferences))
            {
                await errors.WriteLineAsync("❌ The preferences response was malformed. Scan incomplete; no subscriptions changed.").ConfigureAwait(false);
                return (int)ExitCode.IncompleteScan;
            }
            if (!CollectPreferences(preferences, targets, subscriptions))
            {
                await errors.WriteLineAsync("❌ A saved list or labeller preference is invalid. Scan incomplete; no subscriptions changed.").ConfigureAwait(false);
                return (int)ExitCode.IncompleteScan;
            }
        }
        if (targets.HasFlag(CleanupTargets.Lists))
        {
            collectionResult = await ReadRecordsAsync<ListBlock>(
                agent: agent,
                repo: repo,
                collection: "app.bsky.graph.listblock",
                subscriptions: subscriptions,
                pacer: pacer,
                dryRun: dryRun,
                errors: errors,
                cancellationToken: cancellationToken,
                progress: progress).ConfigureAwait(false);
            if (collectionResult != ExitCode.Success)
            {
                return (int)collectionResult;
            }
            collectionResult = await ReadListMutesAsync(
                agent: agent,
                subscriptions: subscriptions,
                pacer: pacer,
                errors: errors,
                cancellationToken: cancellationToken,
                progress: progress).ConfigureAwait(false);
            if (collectionResult != ExitCode.Success)
            {
                return (int)collectionResult;
            }
        }

        using DidHandleCache handles = new();
        handleResolver ??= handles;
        pdsResolver ??= (did, token) => ResolveDidPdsAsync(agent, did, token);
        Dictionary<AtUri, StatusCheck> lists = [];
        HashSet<AtUri> deletedLists = [];
        List<Subscription> candidates = [];
        List<Subscription> notRemoved = [];
        List<Subscription> unknown = [];
        List<IGrouping<Did, Subscription>> accounts = [.. subscriptions.GroupBy(subscription => subscription.Owner)];
        if (progress is not null)
        {
            await progress.WriteLineAsync($"📊 Collected {subscriptions.Count} subscriptions; checking {accounts.Count} unique accounts.").ConfigureAwait(false);
        }
        int accountNumber = 0;
        foreach (IGrouping<Did, Subscription> account in accounts)
        {
            accountNumber++;
            Did did = account.Key;
            Task<Uri?>? serviceResolution = null;
            Task<Uri?> GetOwnerPdsAsync() =>
                serviceResolution ??= ResolveOwnerPdsAsync(pdsResolver, did, errors, cancellationToken);

            if (progress is not null && (accountNumber == 1 || accountNumber % 10 == 0 || accountNumber == accounts.Count))
            {
                await progress.WriteLineAsync($"🔍 Checking account {accountNumber} of {accounts.Count} ({did})...").ConfigureAwait(false);
            }
            StatusCheck status = await CheckAccountAsync(
                agent: agent,
                did: did,
                relay: relay,
                resolveOwnerPds: GetOwnerPdsAsync,
                pacer: pacer,
                errors: errors,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (status.State == CheckState.RateLimited)
            {
                return (int)ExitCode.RateLimited;
            }
            bool unavailable = status.State is CheckState.Deactivated or CheckState.ProfileNotFound;
            bool removeAccount = status.State is CheckState.TakenDown or CheckState.Deleted || (includeUnavailable && unavailable);
            foreach (Subscription subscription in account)
            {
                if (removeAccount)
                {
                    if (status.State == CheckState.Deleted && subscription.ListUri is AtUri deletedList)
                    {
                        deletedLists.Add(deletedList);
                    }
                    candidates.Add(subscription with { Reason = status.Description });
                    continue;
                }
                if (subscription.ListUri is AtUri listUri)
                {
                    if (!lists.TryGetValue(listUri, out StatusCheck? list))
                    {
                        if (progress is not null)
                        {
                            await progress.WriteLineAsync($"🔍 Checking list {listUri} on its owner's server...").ConfigureAwait(false);
                        }
                        list = await CheckListAsync(
                            agent: agent,
                            uri: listUri,
                            service: await GetOwnerPdsAsync().ConfigureAwait(false),
                            pacer: pacer,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        lists.Add(listUri, list);
                    }
                    if (list.State == CheckState.RateLimited)
                    {
                        await errors.WriteLineAsync("🛑 List requests remain rate limited; scan stopped before changing subscriptions.").ConfigureAwait(false);
                        return (int)ExitCode.RateLimited;
                    }
                    if (list.State == CheckState.ListDeleted)
                    {
                        deletedLists.Add(listUri);
                        candidates.Add(subscription with { Reason = list.Description });
                        continue;
                    }
                    if (list.State == CheckState.Unknown && status.State != CheckState.Unknown && !unavailable)
                    {
                        notRemoved.Add(subscription with { Reason = list.Description });
                        unknown.Add(subscription);
                        continue;
                    }
                }
                if (status.State == CheckState.Unknown)
                {
                    notRemoved.Add(subscription with { Reason = status.Description });
                    unknown.Add(subscription);
                }
                else if (unavailable)
                {
                    notRemoved.Add(subscription with { Reason = $"{status.Description}. Rerun with --include-unavailable to remove it" });
                }
            }
        }

        await WriteReportAsync(
            subscriptions: subscriptions,
            candidates: candidates,
            notRemoved: notRemoved,
            deletedLists: deletedLists.Count,
            targets: targets,
            dryRun: dryRun,
            handleResolver: handleResolver,
            output: output,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        int matched = candidates.Select(item => item.Owner).Distinct().Count();
        ExitCode completed = unknown.Count == 0 ? ExitCode.Success : ExitCode.StatusUnknown;
        string leftAlone = $"{Entries(notRemoved)} left alone ({Entries(unknown)} because their status is unknown)";
        if (dryRun)
        {
            await output.WriteLineAsync($"🧪 Dry run: nothing was changed. {Entries(candidates)} subscriptions would be removed; {leftAlone}.").ConfigureAwait(false);
            return (int)completed;
        }
        if (candidates.Count == 0)
        {
            await output.WriteLineAsync($"✅ Nothing to remove. {leftAlone}.").ConfigureAwait(false);
            return (int)completed;
        }
        if (candidates.Any(item => item.RecordUri is not null && item.Cid is null) ||
            !agent.IsAuthenticated || agent.Did != repo)
        {
            await errors.WriteLineAsync("🛑 Cleanup refused: a subscription record has no CID, or the signed-in account does not match the scanned account. Nothing was changed.").ConfigureAwait(false);
            return (int)ExitCode.CleanupRefused;
        }

        List<Subscription> preferenceCandidates = [.. candidates.Where(item => item.Kind is "saved list" or "labeller")];
        int changed = 0;
        string currentOperation = "preference update";
        try
        {
            if (preferences is not null && preferenceCandidates.Count != 0)
            {
                if (progress is not null)
                {
                    await progress.WriteLineAsync("⚙️ Updating saved-list and labeller preferences...").ConfigureAwait(false);
                }
                // putPreferences replaces the whole set, so the write must follow a fresh read that still matches the
                // scanned preferences. Any cooldown is waited out before that read, and if the read itself starts a
                // cooldown it is repeated afterwards, so only normal request pacing separates the read and the write.
                const int maxPreferenceRetries = 3;
                AtProtoHttpResult<string> result;
                int writeAttempts = 0;
                for (int attempt = 0; ; attempt++)
                {
                    await pacer.WaitAsync(agent.Service, isDelete: true, cancellationToken).ConfigureAwait(false);
                    AtProtoHttpResult<string> latest = await pacer.SendAsync(
                        service: agent.Service,
                        send: () => agent.ReadPreferencesAsync(cancellationToken),
                        isDelete: false,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!latest.Succeeded)
                    {
                        await errors.WriteLineAsync($"❌ Cannot recheck preferences: {latest.StatusCode}, {latest.AtErrorDetail?.Error}. No subscriptions changed.").ConfigureAwait(false);
                        return (int)ReadFailure(latest.StatusCode);
                    }
                    if (!TryParsePreferences(latest.Result, out JsonArray? current))
                    {
                        await errors.WriteLineAsync("❌ Cannot recheck preferences: the response was malformed. No subscriptions changed.").ConfigureAwait(false);
                        return (int)ExitCode.CleanupRefused;
                    }
                    if (!JsonNode.DeepEquals(preferences, current))
                    {
                        await errors.WriteLineAsync(attempt == 0
                            ? "🛑 Cleanup refused: preferences changed during the scan. No subscriptions changed; scan again."
                            : "🛑 Cleanup refused: preferences changed while waiting for the rate limit. No subscriptions changed; scan again.").ConfigureAwait(false);
                        return (int)ExitCode.CleanupRefused;
                    }
                    if (pacer.PendingDelay(agent.Service, isDelete: true) > s_maxRecheckToWriteDelay)
                    {
                        if (attempt == maxPreferenceRetries)
                        {
                            await errors.WriteLineAsync("❌ Your PDS is still rate limiting preference requests. No subscriptions changed; try again later.").ConfigureAwait(false);
                            return (int)ExitCode.RateLimited;
                        }
                        await errors.WriteLineAsync("⏳ The preference recheck used up the rate limit. Waiting for it to reset, then rechecking your preferences before updating them.").ConfigureAwait(false);
                        continue;
                    }
                    if (writeAttempts != 0)
                    {
                        await errors.WriteLineAsync($"🔁 Preferences are unchanged; retrying the preference update ({writeAttempts} of {maxPreferenceRetries}).").ConfigureAwait(false);
                    }

                    writeAttempts++;
                    string updated = new JsonObject { ["preferences"] = RemovePreferences(current, preferenceCandidates) }.ToJsonString();
                    result = await pacer.SendAsync(
                        service: agent.Service,
                        send: () => agent.WritePreferencesAsync(updated, cancellationToken),
                        isDelete: true,
                        cancellationToken: cancellationToken,
                        maxRetries: 0).ConfigureAwait(false);
                    if (result.StatusCode != HttpStatusCode.TooManyRequests || attempt == maxPreferenceRetries)
                    {
                        break;
                    }
                    await errors.WriteLineAsync("⏳ The preference update was rate-limited. Waiting for the cooldown, then rechecking your preferences before retrying.").ConfigureAwait(false);
                }
                if (!result.Succeeded)
                {
                    await errors.WriteLineAsync($"❌ Preference update failed: {result.StatusCode}, {result.AtErrorDetail?.Error}. No cleanup operations confirmed; scan again.").ConfigureAwait(false);
                    return (int)WriteFailure(result.StatusCode, ExitCode.PreferenceUpdateFailed);
                }
                changed += preferenceCandidates.Count;
            }
            foreach (Subscription subscription in candidates.Where(item => item.RecordUri is not null))
            {
                currentOperation = $"deleting {subscription.RecordUri}";
                if (progress is not null)
                {
                    await progress.WriteLineAsync($"🗑️ Removing subscription record {subscription.RecordUri}...").ConfigureAwait(false);
                }
                AtProtoHttpResult<DeleteResult> result = await pacer.SendAsync(
                    service: agent.Service,
                    send: () => agent.DeleteRecord(
                        strongReference: new StrongReference(subscription.RecordUri!, subscription.Cid!),
                        swapRecord: subscription.Cid,
                        cancellationToken: cancellationToken),
                    isDelete: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    await errors.WriteLineAsync($"❌ Could not delete {subscription.RecordUri}: {result.StatusCode}, {result.AtErrorDetail?.Error}: {result.AtErrorDetail?.Message}. Cleanup stopped after {changed} confirmed subscription changes.").ConfigureAwait(false);
                    return (int)WriteFailure(result.StatusCode);
                }
                changed++;
            }
            HashSet<AtUri> observedMutes = [.. candidates.Where(item => item.Kind == "muted list").Select(item => item.ListUri!)];
            foreach (AtUri listUri in observedMutes.Union(deletedLists))
            {
                currentOperation = $"unmuting {listUri}";
                if (progress is not null)
                {
                    await progress.WriteLineAsync($"🔕 Clearing list mute {listUri}...").ConfigureAwait(false);
                }
                AtProtoHttpResult<EmptyResponse> result = await pacer.SendAsync(
                    service: agent.Service,
                    send: () => agent.UnmuteActorList(listUri: listUri, cancellationToken: cancellationToken),
                    isDelete: true,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    await errors.WriteLineAsync($"❌ Could not unmute {listUri}: {result.StatusCode}, {result.AtErrorDetail?.Error}. Cleanup stopped after {changed} confirmed subscription changes.").ConfigureAwait(false);
                    return (int)WriteFailure(result.StatusCode, ExitCode.UnmuteFailed);
                }
                if (observedMutes.Contains(listUri))
                {
                    changed++;
                }
                else
                {
                    await output.WriteLineAsync($"🔕 Cleared possible orphaned mute for {listUri}; previous mute state unavailable.").ConfigureAwait(false);
                }
            }
        }
        catch (HttpRequestException exception)
        {
            await errors.WriteLineAsync($"🌐 Network failure {currentOperation}: {exception.Message}. Cleanup stopped after {changed} confirmed changes; the current operation's outcome is unknown.").ConfigureAwait(false);
            return (int)ExitCode.NetworkFailure;
        }
        catch (OperationCanceledException)
        {
            await errors.WriteLineAsync($"🛑 Cleanup interrupted {currentOperation} after {changed} confirmed changes; the current operation's outcome may be unknown.").ConfigureAwait(false);
            return (int)(cancellationToken.IsCancellationRequested ? ExitCode.Cancelled : ExitCode.Timeout);
        }

        await output.WriteLineAsync($"✅ Removed {Entries(candidates)} subscriptions for {matched} accounts ({changed} records or settings changed). {leftAlone}.").ConfigureAwait(false);
        return (int)completed;
    }

    /// <summary>Pages raw records, retaining their original compare-and-swap CIDs.</summary>
    /// <typeparam name="TRecord">The selected repository record type.</typeparam>
    /// <param name="agent">The authenticated agent.</param>
    /// <param name="repo">The subscription owner's DID.</param>
    /// <param name="collection">The record collection.</param>
    /// <param name="subscriptions">The destination for validated subscriptions.</param>
    /// <param name="pacer">The shared request pacer.</param>
    /// <param name="dryRun">The preview flag.</param>
    /// <param name="errors">The diagnostic destination.</param>
    /// <param name="progress">The optional progress destination.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The collection outcome.</returns>
    private static async Task<ExitCode> ReadRecordsAsync<TRecord>(
        CleanupAgent agent,
        Did repo,
        string collection,
        List<Subscription> subscriptions,
        RequestPacer pacer,
        bool dryRun,
        TextWriter errors,
        TextWriter? progress,
        CancellationToken cancellationToken) where TRecord : BlueskyRecord
    {
        HashSet<string> cursors = [];
        string? cursor = null;
        var metadata = (JsonTypeInfo<AtProtoRepositoryRecord<TRecord>>)BlueskyServer.BlueskyJsonSerializerOptions.GetTypeInfo(
            typeof(AtProtoRepositoryRecord<TRecord>));
        string title = collection switch
        {
            "app.bsky.graph.follow" => "follows",
            "app.bsky.graph.block" => "blocks",
            "app.bsky.graph.listblock" => "list blocks",
            _ => collection
        };
        int pageNumber = 0;
        int recordsRead = 0;
        if (progress is not null)
        {
            await progress.WriteLineAsync($"📥 Reading {title} from your PDS...").ConfigureAwait(false);
        }
        do
        {
            // The SDK's typed listRecords API can skip malformed rows, including rows without a CID.
            AtProtoHttpResult<string> page = await pacer.SendAsync(
                service: agent.Service,
                send: () => agent.ReadRecordPageAsync(
                    repo: repo,
                    collection: collection,
                    cursor: cursor,
                    cancellationToken: cancellationToken),
                isDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!page.Succeeded)
            {
                await errors.WriteLineAsync($"❌ Cannot read {collection}; scan incomplete: {page.StatusCode}, {page.AtErrorDetail?.Error}: {page.AtErrorDetail?.Message}").ConfigureAwait(false);
                return ReadFailure(page.StatusCode);
            }
            try
            {
                using JsonDocument document = JsonDocument.Parse(page.Result);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("records", out JsonElement records) ||
                    records.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException("The response did not contain a records array.");
                }

                foreach (JsonElement entry in records.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        throw new JsonException("A subscription record was not a JSON object.");
                    }

                    if (!entry.TryGetProperty("cid", out JsonElement cid) || cid.ValueKind == JsonValueKind.Null)
                    {
                        await errors.WriteLineAsync($"❌ A {collection} record has no CID; no subscriptions changed.").ConfigureAwait(false);
                        return dryRun ? ExitCode.IncompleteScan : ExitCode.CleanupRefused;
                    }

                    // The SDK ignores unrecognized $type discriminators, so a mistyped row could otherwise deserialize as this collection.
                    if (!entry.TryGetProperty("value", out JsonElement value) ||
                        value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("$type", out JsonElement recordType) ||
                        recordType.ValueKind != JsonValueKind.String ||
                        recordType.GetString() != collection)
                    {
                        await errors.WriteLineAsync($"❌ A {collection} record has a missing or different $type; no subscriptions changed.").ConfigureAwait(false);
                        return dryRun ? ExitCode.IncompleteScan : ExitCode.CleanupRefused;
                    }

                    AtProtoRepositoryRecord<TRecord>? record = entry.Deserialize(metadata);
                    Subscription? subscription = record?.Value switch
                    {
                        Follow follow => new(follow.Subject, "follow"),
                        Block block => new(block.Subject, "block"),
                        ListBlock block when TryGetListOwner(block.Subject, out Did? owner) => new(owner, "blocked list", block.Subject),
                        _ => null
                    };
                    if (record is null || subscription is null || !record.Uri.Authority.Equals(repo) ||
                        record.Uri.Collection?.ToString() != collection || record.Uri.RecordKey is null)
                    {
                        await errors.WriteLineAsync($"❌ Invalid subscription record {record?.Uri}; no subscriptions changed.").ConfigureAwait(false);
                        return dryRun ? ExitCode.IncompleteScan : ExitCode.CleanupRefused;
                    }
                    subscriptions.Add(subscription with { RecordUri = record.Uri, Cid = record.HasCid ? record.Cid : null });
                    recordsRead++;
                }

                cursor = null;
                if (root.TryGetProperty("cursor", out JsonElement nextCursor))
                {
                    if (nextCursor.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    {
                        throw new JsonException("The response cursor was not a string.");
                    }
                    cursor = nextCursor.GetString();
                }
            }
            catch (JsonException exception)
            {
                await errors.WriteLineAsync($"❌ Cannot read {collection}; scan incomplete: {exception.Message}").ConfigureAwait(false);
                return ExitCode.IncompleteScan;
            }
            pageNumber++;
            if (progress is not null)
            {
                await progress.WriteLineAsync($"📄 Read page {pageNumber} of {title} ({recordsRead} records so far).").ConfigureAwait(false);
            }
            if (!string.IsNullOrEmpty(cursor) && !cursors.Add(cursor))
            {
                await errors.WriteLineAsync("❌ The PDS repeated a cursor; scan incomplete.").ConfigureAwait(false);
                return ExitCode.IncompleteScan;
            }
        }
        while (!string.IsNullOrEmpty(cursor));
        return ExitCode.Success;
    }

    /// <summary>Collects saved lists and explicitly configured labellers without synthesizing default subscriptions.</summary>
    /// <param name="preferences">The raw preference objects.</param>
    /// <param name="targets">The selected categories.</param>
    /// <param name="subscriptions">The destination for subscriptions.</param>
    /// <returns><see langword="true"/> if every selected list and labeller entry is well formed.</returns>
    private static bool CollectPreferences(JsonArray preferences, CleanupTargets targets, List<Subscription> subscriptions)
    {
        HashSet<AtUri> savedLists = [];
        HashSet<Did> labellers = [];
        foreach (JsonObject preference in preferences.Cast<JsonObject>())
        {
            string? type = TypeOf(preference);
            if (targets.HasFlag(CleanupTargets.Lists) && type is SavedFeedsType or SavedFeedsV2Type)
            {
                List<AtUri> uris = [];
                if (type == SavedFeedsType)
                {
                    foreach (string property in (string[])["saved", "pinned"])
                    {
                        if (preference[property] is not JsonArray values)
                        {
                            return false;
                        }
                        foreach (JsonNode? value in values)
                        {
                            if (!TryGetString(value, out string? text) || !AtUri.TryParse(text, out AtUri? uri))
                            {
                                return false;
                            }
                            if (uri.Collection?.ToString() == "app.bsky.graph.list")
                            {
                                uris.Add(uri);
                            }
                        }
                    }
                }
                else
                {
                    if (preference["items"] is not JsonArray items)
                    {
                        return false;
                    }
                    foreach (JsonNode? item in items)
                    {
                        if (item is not JsonObject entry || !TryGetString(entry["type"], out string? itemType))
                        {
                            return false;
                        }
                        if (itemType == "list")
                        {
                            if (!TryGetString(entry["value"], out string? value) || !AtUri.TryParse(value, out AtUri? uri))
                            {
                                return false;
                            }
                            uris.Add(uri);
                        }
                    }
                }
                foreach (AtUri uri in uris)
                {
                    if (!TryGetListOwner(uri, out Did? owner))
                    {
                        return false;
                    }
                    if (savedLists.Add(uri))
                    {
                        subscriptions.Add(new(owner, "saved list", uri));
                    }
                }
            }
            if (targets.HasFlag(CleanupTargets.Labellers) && type == LabelersType)
            {
                if (preference["labelers"] is not JsonArray labelers)
                {
                    return false;
                }
                foreach (JsonNode? labeler in labelers)
                {
                    if (labeler is not JsonObject entry || !TryGetString(entry["did"], out string? text) || !Did.TryParse(text, out Did? did))
                    {
                        return false;
                    }
                    if (labellers.Add(did))
                    {
                        subscriptions.Add(new(did, "labeller"));
                    }
                }
            }
        }
        return true;
    }

    /// <summary>Pages visible moderation-list mutes without using a list lookup during removal.</summary>
    /// <param name="agent">The authenticated agent.</param>
    /// <param name="subscriptions">The destination for subscriptions.</param>
    /// <param name="pacer">The shared request pacer.</param>
    /// <param name="errors">The diagnostic destination.</param>
    /// <param name="progress">The optional progress destination.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The collection outcome.</returns>
    private static async Task<ExitCode> ReadListMutesAsync(
        CleanupAgent agent,
        List<Subscription> subscriptions,
        RequestPacer pacer,
        TextWriter errors,
        TextWriter? progress,
        CancellationToken cancellationToken)
    {
        HashSet<string> cursors = [];
        HashSet<AtUri> seen = [];
        string? cursor = null;
        int pageNumber = 0;
        if (progress is not null)
        {
            await progress.WriteLineAsync("📥 Reading visible moderation-list mutes from the Bluesky AppView...").ConfigureAwait(false);
        }
        do
        {
            AtProtoHttpResult<string> page = await pacer.SendAsync(
                service: agent.Service,
                send: () => agent.ReadListMutesPageAsync(cursor, cancellationToken),
                isDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!page.Succeeded)
            {
                await errors.WriteLineAsync($"❌ Cannot read list mutes: {page.StatusCode}, {page.AtErrorDetail?.Error}. Scan incomplete.").ConfigureAwait(false);
                return ReadFailure(page.StatusCode);
            }
            // The SDK drops null list entries, so the raw page is validated to stop a malformed page passing as complete.
            try
            {
                using JsonDocument document = JsonDocument.Parse(page.Result);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("lists", out JsonElement lists) ||
                    lists.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException("The response did not contain a lists array.");
                }
                foreach (JsonElement list in lists.EnumerateArray())
                {
                    string? uriText = list.ValueKind == JsonValueKind.Object &&
                        list.TryGetProperty("uri", out JsonElement uriValue) &&
                        uriValue.ValueKind == JsonValueKind.String ? uriValue.GetString() : null;
                    string? creatorText = list.ValueKind == JsonValueKind.Object &&
                        list.TryGetProperty("creator", out JsonElement creator) &&
                        creator.ValueKind == JsonValueKind.Object &&
                        creator.TryGetProperty("did", out JsonElement creatorDid) &&
                        creatorDid.ValueKind == JsonValueKind.String ? creatorDid.GetString() : null;
                    if (uriText is null || !AtUri.TryParse(uriText, out AtUri? listUri) ||
                        creatorText is null || !Did.TryParse(creatorText, out Did? creatorId) ||
                        !TryGetListOwner(listUri, out Did? owner) || owner != creatorId)
                    {
                        await errors.WriteLineAsync($"❌ Invalid muted list {uriText ?? "entry"}; scan incomplete.").ConfigureAwait(false);
                        return ExitCode.IncompleteScan;
                    }
                    if (seen.Add(listUri))
                    {
                        subscriptions.Add(new(owner, "muted list", listUri));
                    }
                }
                cursor = null;
                if (root.TryGetProperty("cursor", out JsonElement nextCursor))
                {
                    if (nextCursor.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    {
                        throw new JsonException("The response cursor was not a string.");
                    }
                    cursor = nextCursor.GetString();
                }
            }
            catch (JsonException exception)
            {
                await errors.WriteLineAsync($"❌ Cannot read list mutes; scan incomplete: {exception.Message}").ConfigureAwait(false);
                return ExitCode.IncompleteScan;
            }
            pageNumber++;
            if (progress is not null)
            {
                await progress.WriteLineAsync($"📄 Read page {pageNumber} of visible moderation-list mutes ({seen.Count} so far).").ConfigureAwait(false);
            }
            if (!string.IsNullOrEmpty(cursor) && !cursors.Add(cursor))
            {
                await errors.WriteLineAsync("❌ The AppView repeated a list-mute cursor; scan incomplete.").ConfigureAwait(false);
                return ExitCode.IncompleteScan;
            }
        }
        while (!string.IsNullOrEmpty(cursor));
        return ExitCode.Success;
    }

    /// <summary>Determines an account's state from Bluesky's AppView profile and the relay's repository status.</summary>
    /// <remarks>
    /// An explicit relay status (taken down, deleted or deactivated) is authoritative. Otherwise the AppView's explicit
    /// profile errors are used. Any combination that does not establish a state is <see cref="CheckState.Unknown"/>,
    /// and its description names the responses that could not be interpreted.
    /// </remarks>
    /// <param name="agent">The agent providing the HTTP client.</param>
    /// <param name="did">The account DID.</param>
    /// <param name="relay">The relay service.</param>
    /// <param name="resolveOwnerPds">Resolves the current owner PDS once for this account.</param>
    /// <param name="pacer">The shared request pacer.</param>
    /// <param name="errors">The diagnostic destination.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account state and a human-readable explanation.</returns>
    private static async Task<StatusCheck> CheckAccountAsync(
        BlueskyAgent agent,
        Did did,
        Uri relay,
        Func<Task<Uri?>> resolveOwnerPds,
        RequestPacer pacer,
        TextWriter errors,
        CancellationToken cancellationToken)
    {
        AtProtoHttpResult<ProfileViewDetailed> profile = await pacer.SendAsync(
            service: DefaultServiceUris.PublicAppViewUri,
            send: () => BlueskyServer.GetProfile(
                actor: did,
                service: DefaultServiceUris.PublicAppViewUri,
                accessCredentials: null,
                httpClient: agent.HttpClient,
                cancellationToken: cancellationToken),
            isDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (profile.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await errors.WriteLineAsync("🛑 Profile requests remain rate limited; scan stopped before changing subscriptions.").ConfigureAwait(false);
            return new(CheckState.RateLimited, string.Empty);
        }
        if (profile.Succeeded && profile.Result.Did != did)
        {
            return new(CheckState.Unknown, "Status unknown: Bluesky AppView returned a profile for a different account");
        }
        if (profile.AtErrorDetail is AccountTakedown)
        {
            return new(CheckState.TakenDown, "Taken down (Bluesky AppView)");
        }
        AtProtoHttpResult<RepoHostingStatus> status = await pacer.SendAsync(
            service: relay,
            send: () => AtProtoServer.GetRepoStatus(
                did: did,
                service: relay,
                httpClient: agent.HttpClient,
                cancellationToken: cancellationToken),
            isDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (status.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await errors.WriteLineAsync("🛑 Relay requests remain rate limited; scan stopped before changing subscriptions.").ConfigureAwait(false);
            return new(CheckState.RateLimited, string.Empty);
        }
        bool relayAnswered = status.Succeeded && status.Result.Did == did;
        if (relayAnswered && !status.Result!.Active)
        {
            switch (status.Result.Status)
            {
                case RepoStatus.Takendown:
                    return new(CheckState.TakenDown, "Taken down (relay)");
                case RepoStatus.Deleted:
                    return new(CheckState.Deleted, "Account deleted (relay)");
                case RepoStatus.Deactivated:
                    return new(CheckState.Deactivated, "Account deactivated (relay)");
                case RepoStatus.Suspended or RepoStatus.Desynchronized or RepoStatus.Throttled:
                    return new(CheckState.Available, string.Empty);
            }
        }
        if (profile.AtErrorDetail?.Error == "AccountDeactivated")
        {
            return new(CheckState.Deactivated, "Account deactivated (Bluesky AppView)");
        }
        if (!(relayAnswered && !status.Result!.Active))
        {
            bool relayHasNoRepo = IsRepoNotFound(status);
            if (profile.AtErrorDetail?.Error == "ProfileNotFound" ||
                (profile.StatusCode == HttpStatusCode.BadRequest &&
                 profile.AtErrorDetail is { Error: "InvalidRequest", Message: "Profile not found" }))
            {
                if (relayHasNoRepo)
                {
                    return await CheckMissingRepoAsync(
                        agent, did, relay, resolveOwnerPds, pacer, errors, cancellationToken).ConfigureAwait(false);
                }
                return new(CheckState.ProfileNotFound, "Profile not found (Bluesky AppView)");
            }
            if (profile.Succeeded && ((relayAnswered && status.Result!.Active) || relayHasNoRepo))
            {
                return new(CheckState.Available, string.Empty);
            }
        }

        string profileText = profile.Succeeded
            ? "profile found"
            : $"profile request failed ({(int)profile.StatusCode} {profile.AtErrorDetail?.Error})".Replace(" )", ")", StringComparison.Ordinal);
        string relayText = relayAnswered
            ? (status.Result!.Active ? "account active" : $"account inactive with unrecognised status '{status.Result.Status}'")
            : $"status request failed ({(int)status.StatusCode} {status.AtErrorDetail?.Error})".Replace(" )", ")", StringComparison.Ordinal);
        return new(CheckState.Unknown, $"Status unknown, so left alone. Bluesky AppView: {profileText}; relay: {relayText}");
    }

    private static bool IsRepoNotFound(AtProtoHttpResult<RepoHostingStatus> result) =>
        result.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound &&
        result.AtErrorDetail?.Error == "RepoNotFound";

    private static async Task<Uri?> ResolveDidPdsAsync(BlueskyAgent agent, Did did, CancellationToken cancellationToken)
    {
        DidDocument? document = await agent.ResolveDidDocument(did, cancellationToken).ConfigureAwait(false);
        if (document is null || document.Id != did)
        {
            return null;
        }
        const string pdsFragment = "#atproto_pds";
        string qualifiedPdsId = $"{did}{pdsFragment}";
        Uri? service = document.Services?.FirstOrDefault(entry =>
            entry.Type == "AtprotoPersonalDataServer" && (entry.Id == pdsFragment || entry.Id == qualifiedPdsId))?.ServiceEndpoint;
        return service is { IsAbsoluteUri: true } &&
            (service.Scheme == Uri.UriSchemeHttps || (service.Scheme == Uri.UriSchemeHttp && service.IsLoopback))
            ? service
            : null;
    }

    private static async Task<Uri?> ResolveOwnerPdsAsync(
        Func<Did, CancellationToken, Task<Uri?>> resolver,
        Did did,
        TextWriter errors,
        CancellationToken cancellationToken)
    {
        try
        {
            return await resolver(did, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            await errors.WriteLineAsync($"🌐 Could not resolve the server for {did}: {exception.Message}").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await errors.WriteLineAsync($"🌐 Resolving the server for {did} timed out.").ConfigureAwait(false);
        }
        return null;
    }

    private static async Task<StatusCheck> CheckMissingRepoAsync(
        BlueskyAgent agent,
        Did did,
        Uri relay,
        Func<Task<Uri?>> resolveOwnerPds,
        RequestPacer pacer,
        TextWriter errors,
        CancellationToken cancellationToken)
    {
        const string unknown = "Status unknown, so left alone. Bluesky AppView: profile not found; relay: RepoNotFound";
        Uri? service = await resolveOwnerPds().ConfigureAwait(false);
        if (service is null)
        {
            return new(CheckState.Unknown, $"{unknown}; the owner's server could not be found");
        }
        if (Uri.Compare(service, relay, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
        {
            return new(CheckState.Unknown, $"{unknown}; the owner's server is the same as the relay");
        }

        AtProtoHttpResult<RepoHostingStatus> result;
        try
        {
            result = await pacer.SendAsync(
                service: service,
                send: () => AtProtoServer.GetRepoStatus(did: did, service: service, httpClient: agent.HttpClient, cancellationToken: cancellationToken),
                isDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            return new(CheckState.Unknown, $"{unknown}; owner's server: {exception.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(CheckState.Unknown, $"{unknown}; owner's server: status request timed out");
        }
        if (result.StatusCode == HttpStatusCode.TooManyRequests)
        {
            await errors.WriteLineAsync("🛑 Owner server status requests remain rate limited; scan stopped before changing subscriptions.").ConfigureAwait(false);
            return new(CheckState.RateLimited, string.Empty);
        }
        if (IsRepoNotFound(result))
        {
            return new(CheckState.Deleted, "Account deleted (owner's server and relay: RepoNotFound)");
        }
        if (result.Succeeded && result.Result.Did == did && result.Result.Active)
        {
            return new(CheckState.ProfileNotFound, "Profile not found (Bluesky AppView)");
        }
        return new(CheckState.Unknown, $"{unknown}; owner's server did not confirm deletion ({(int)result.StatusCode} {result.AtErrorDetail?.Error})".Replace(" )", ")", StringComparison.Ordinal));
    }

    /// <summary>Confirms a deleted list from its owner's PDS, not an AppView indexing failure.</summary>
    /// <param name="agent">The agent providing the HTTP client.</param>
    /// <param name="uri">The list record URI.</param>
    /// <param name="service">The resolved owner PDS.</param>
    /// <param name="pacer">The shared request pacer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The list state and a human-readable explanation.</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Graph.List and its repository envelope are registered in BlueskyServer.BlueskyJsonSerializerOptions.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Graph.List and its repository envelope use source-generated metadata.")]
    private static async Task<StatusCheck> CheckListAsync(
        BlueskyAgent agent,
        AtUri uri,
        Uri? service,
        RequestPacer pacer,
        CancellationToken cancellationToken)
    {
        if (service is null)
        {
            return new(CheckState.Unknown, "Status unknown, so left alone: the list owner's server could not be found");
        }
        AtProtoHttpResult<AtProtoRepositoryRecord<idunno.Bluesky.Graph.List>> result;
        try
        {
            result = await pacer.SendAsync(
                service: service,
                send: () => AtProtoServer.GetRecord<idunno.Bluesky.Graph.List>(
                    repo: uri.Authority,
                    collection: uri.Collection!,
                    rKey: uri.RecordKey!,
                    cid: null,
                    service: service,
                    accessCredentials: null,
                    httpClient: agent.HttpClient,
                    jsonSerializerOptions: BlueskyServer.BlueskyJsonSerializerOptions,
                    cancellationToken: cancellationToken),
                isDelete: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            return new(CheckState.Unknown, $"Status unknown, so left alone: the list owner's server could not be reached ({exception.Message})");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(CheckState.Unknown, "Status unknown, so left alone: the list request to the owner's server timed out");
        }
        if (result.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new(CheckState.RateLimited, string.Empty);
        }
        if (result.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound && result.AtErrorDetail?.Error == "RecordNotFound")
        {
            return new(CheckState.ListDeleted, "List deleted (owner's server: RecordNotFound)");
        }
        if (result.Succeeded && result.Result.Uri.Equals(uri))
        {
            return new(CheckState.Available, string.Empty);
        }
        return new(
            CheckState.Unknown,
            $"Status unknown, so left alone: the list owner's server returned {(int)result.StatusCode} {result.AtErrorDetail?.Error}".TrimEnd());
    }

    /// <summary>Writes the scan results grouped by subscription category, stating the action for each listed subscription.</summary>
    /// <param name="subscriptions">Every scanned subscription.</param>
    /// <param name="candidates">The subscriptions selected for removal.</param>
    /// <param name="notRemoved">Unavailable or unknown subscriptions that are deliberately left alone.</param>
    /// <param name="deletedLists">The number of distinct deleted lists.</param>
    /// <param name="targets">The selected categories.</param>
    /// <param name="dryRun">The preview flag, which selects "would" rather than "will" wording.</param>
    /// <param name="handleResolver">The verified-handle resolver.</param>
    /// <param name="output">The report destination.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the report is written.</returns>
    private static async Task WriteReportAsync(
        List<Subscription> subscriptions,
        List<Subscription> candidates,
        List<Subscription> notRemoved,
        int deletedLists,
        CleanupTargets targets,
        bool dryRun,
        IDidHandleResolver handleResolver,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        Dictionary<Did, string> names = [];
        foreach (Did did in candidates.Concat(notRemoved).Select(item => item.Owner).Distinct())
        {
            Handle handle = await handleResolver.ResolveHandleAsync(did, cancellationToken).ConfigureAwait(false);
            names.Add(did, handle.IsValid ? $"@{handle} ({did})" : $"{did} (handle unavailable)");
        }
        (CleanupTargets Target, string Title, string[] Kinds)[] sections =
        [
            (CleanupTargets.Follows, "👥 Follows", ["follow"]),
            (CleanupTargets.Blocks, "🚫 Blocks", ["block"]),
            (CleanupTargets.Lists, "📋 Lists", ["saved list", "blocked list", "muted list"]),
            (CleanupTargets.Labellers, "🏷️ Labellers", ["labeller"])
        ];
        foreach ((CleanupTargets target, string title, string[] kinds) in sections.Where(section => targets.HasFlag(section.Target)))
        {
            List<IGrouping<(string, Did, AtUri?), Subscription>> remove = [.. candidates.Where(item => kinds.Contains(item.Kind)).GroupBy(Key)];
            List<IGrouping<(string, Did, AtUri?), Subscription>> keep = [.. notRemoved.Where(item => kinds.Contains(item.Kind)).GroupBy(Key)];
            int checkedCount = Entries(subscriptions.Where(item => kinds.Contains(item.Kind)));
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync($"{title}: {checkedCount} checked").ConfigureAwait(false);
            List<(string Icon, string Action, string Target, string Reason)> lines =
            [
                .. remove.Select(group => ("🧹", $"{(dryRun ? "Would" : "Will")} {Verb(group.First().Kind)}", Describe(group.First(), names), Reason(group))),
                .. keep.Select(group => ("✋", "Not removing", Describe(group.First(), names), Reason(group)))
            ];
            int width = lines.Count == 0 ? 0 : lines.Max(line => line.Action.Length);
            foreach ((string icon, string action, string subject, string reason) in lines)
            {
                await output.WriteLineAsync($"  {icon} {action.PadRight(width)}  {subject}: {reason}.").ConfigureAwait(false);
            }
            if (target == CleanupTargets.Lists)
            {
                if (deletedLists != 0)
                {
                    string listCount = deletedLists == 1 ? "1 deleted list" : $"{deletedLists} deleted lists";
                    await output.WriteLineAsync($"  ℹ️ {listCount} found. Cleanup {(dryRun ? "would also try" : "will also try")} to clear any leftover mutes for these lists; Bluesky does not report whether they exist.").ConfigureAwait(false);
                }
                await output.WriteLineAsync("  ℹ️ Note: Bluesky does not report mutes of deleted lists, so a deleted list that is only muted cannot be found.").ConfigureAwait(false);
            }
            await output.WriteLineAsync($"  📊 {remove.Count} to remove, {keep.Count} not removed, {checkedCount - remove.Count - keep.Count} fine.").ConfigureAwait(false);
        }
        await output.WriteLineAsync().ConfigureAwait(false);
    }

    /// <summary>Identifies one report line; duplicate records for the same target share a line.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <returns>The category, owner and list of the subscription.</returns>
    private static (string, Did, AtUri?) Key(Subscription subscription) => (subscription.Kind, subscription.Owner, subscription.ListUri);

    /// <summary>Counts report lines, so totals match the lines shown rather than the underlying duplicate records.</summary>
    /// <param name="subscriptions">The subscriptions to count.</param>
    /// <returns>The number of distinct targets.</returns>
    private static int Entries(IEnumerable<Subscription> subscriptions) => subscriptions.DistinctBy(Key).Count();

    /// <summary>Gets the reason for a report line, noting when several duplicate records are affected.</summary>
    /// <param name="group">The records sharing the line.</param>
    /// <returns>The reason text.</returns>
    private static string Reason(IGrouping<(string, Did, AtUri?), Subscription> group)
    {
        int count = group.Count();
        string reason = group.First().Reason!;
        return count == 1 ? reason : $"{reason} ({count} duplicate records)";
    }

    /// <summary>Names the removal action for a subscription category.</summary>
    /// <param name="kind">The subscription category.</param>
    /// <returns>The verb phrase used in the report.</returns>
    private static string Verb(string kind) => kind switch
    {
        "follow" => "unfollow",
        "block" => "unblock",
        "saved list" => "unsave list",
        "blocked list" => "delete subscription to block list",
        "muted list" => "unmute list",
        "labeller" => "unsubscribe from labeller",
        _ => $"remove {kind}"
    };

    /// <summary>Identifies a subscription's target account or list for the report.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="names">The display names of the owning accounts.</param>
    /// <returns>The target description.</returns>
    private static string Describe(Subscription subscription, Dictionary<Did, string> names) =>
        subscription.ListUri is AtUri list ? $"{list} owned by {names[subscription.Owner]}" : names[subscription.Owner];

    /// <summary>Removes only selected list and labeller entries, leaving every other preference and field untouched.</summary>
    /// <param name="preferences">The raw preferences, matching the scanned snapshot.</param>
    /// <param name="candidates">The selected subscriptions.</param>
    /// <returns>A modified copy of the preferences, in their original order.</returns>
    private static JsonArray RemovePreferences(JsonArray preferences, List<Subscription> candidates)
    {
        HashSet<AtUri> lists = [.. candidates.Where(item => item.Kind == "saved list").Select(item => item.ListUri!)];
        HashSet<Did> labellers = [.. candidates.Where(item => item.Kind == "labeller").Select(item => item.Owner)];
        bool IsRemovedList(JsonNode? node) => TryGetString(node, out string? text) && AtUri.TryParse(text, out AtUri? uri) && lists.Contains(uri);

        JsonArray updated = (JsonArray)preferences.DeepClone();
        foreach (JsonObject preference in updated.Cast<JsonObject>())
        {
            switch (TypeOf(preference))
            {
                case SavedFeedsType when lists.Count != 0:
                    JsonArray pinned = (JsonArray)preference["pinned"]!;
                    if (preference["timelineIndex"] is JsonValue index && index.TryGetValue(out int position))
                    {
                        preference["timelineIndex"] = position - pinned.Take(position).Count(IsRemovedList);
                    }
                    RemoveWhere(pinned, IsRemovedList);
                    RemoveWhere((JsonArray)preference["saved"]!, IsRemovedList);
                    break;
                case SavedFeedsV2Type when lists.Count != 0:
                    RemoveWhere(
                        (JsonArray)preference["items"]!,
                        item => TryGetString(item!["type"], out string? type) && type == "list" && IsRemovedList(item["value"]));
                    break;
                case LabelersType when labellers.Count != 0:
                    RemoveWhere(
                        (JsonArray)preference["labelers"]!,
                        item => TryGetString(item!["did"], out string? text) && Did.TryParse(text, out Did? did) && labellers.Contains(did));
                    break;
            }
        }
        return updated;
    }

    /// <summary>Parses a raw <c>getPreferences</c> response, requiring every entry to be a JSON object.</summary>
    /// <param name="json">The response body.</param>
    /// <param name="preferences">The preference objects, unchanged.</param>
    /// <returns><see langword="true"/> if the response is well formed.</returns>
    private static bool TryParsePreferences(string? json, [NotNullWhen(true)] out JsonArray? preferences)
    {
        preferences = null;
        try
        {
            if (json is not null &&
                JsonNode.Parse(json) is JsonObject root &&
                root["preferences"] is JsonArray array &&
                array.All(item => item is JsonObject))
            {
                root.Remove("preferences");
                preferences = array;
            }
        }
        catch (JsonException)
        {
        }
        return preferences is not null;
    }

    private const string SavedFeedsType = "app.bsky.actor.defs#savedFeedsPref";
    private const string SavedFeedsV2Type = "app.bsky.actor.defs#savedFeedsPrefV2";
    private const string LabelersType = "app.bsky.actor.defs#labelersPref";

    private static string? TypeOf(JsonObject preference) => TryGetString(preference["$type"], out string? type) ? type : null;

    private static bool TryGetString(JsonNode? node, [NotNullWhen(true)] out string? value)
    {
        value = node is JsonValue scalar && scalar.TryGetValue(out string? text) ? text : null;
        return value is not null;
    }

    private static void RemoveWhere(JsonArray array, Func<JsonNode?, bool> predicate)
    {
        for (int i = array.Count - 1; i >= 0; i--)
        {
            if (predicate(array[i]))
            {
                array.RemoveAt(i);
            }
        }
    }

    /// <summary>Validates the immutable DID owner and collection of a list record.</summary>
    /// <param name="uri">The subscription target.</param>
    /// <param name="owner">The list owner if the URI identifies a list record by DID.</param>
    /// <returns><see langword="true"/> if the URI identifies a list record by DID.</returns>
    private static bool TryGetListOwner(AtUri uri, [NotNullWhen(true)] out Did? owner)
    {
        if (uri.Authority is Did did && uri.Collection?.ToString() == "app.bsky.graph.list" && uri.RecordKey is not null)
        {
            owner = did;
            return true;
        }

        owner = null;
        return false;
    }

    /// <summary>Maps a failed read to its process outcome.</summary>
    /// <param name="status">The response status.</param>
    /// <returns>The read failure category.</returns>
    private static ExitCode ReadFailure(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests ? ExitCode.RateLimited : ExitCode.IncompleteScan;

    /// <summary>Maps a failed write to its process outcome.</summary>
    /// <param name="status">The response status.</param>
    /// <param name="failure">The operation-specific failure category.</param>
    /// <returns>The write failure category.</returns>
    private static ExitCode WriteFailure(HttpStatusCode status, ExitCode failure = ExitCode.DeletionFailed) =>
        status == HttpStatusCode.TooManyRequests ? ExitCode.RateLimited : failure;

    /// <summary>Retains the original subscription identity and optional record deletion guard.</summary>
    /// <param name="Owner">The target account or list owner.</param>
    /// <param name="Kind">The subscription category.</param>
    /// <param name="ListUri">The list URI, if applicable.</param>
    /// <param name="RecordUri">The subscriber's repository record, if applicable.</param>
    /// <param name="Cid">The original record CID.</param>
    /// <param name="Reason">The verified cleanup reason.</param>
    private sealed record Subscription(Did Owner, string Kind, AtUri? ListUri = null, AtUri? RecordUri = null, Cid? Cid = null, string? Reason = null);

    /// <summary>The determined state of an account or list, with the explanation shown in the report.</summary>
    /// <param name="State">The determined state.</param>
    /// <param name="Description">The explanation, naming the service that reported the state.</param>
    private sealed record StatusCheck(CheckState State, string Description);

    /// <summary>Identifies the states an account or list check can establish.</summary>
    private enum CheckState
    {
        /// <summary>The account or list exists and is not a removal candidate.</summary>
        Available,
        /// <summary>The account was taken down by moderation.</summary>
        TakenDown,
        /// <summary>The account was deactivated by its owner.</summary>
        Deactivated,
        /// <summary>The account was deleted.</summary>
        Deleted,
        /// <summary>The AppView has no profile for the account.</summary>
        ProfileNotFound,
        /// <summary>The list record was deleted.</summary>
        ListDeleted,
        /// <summary>The responses did not establish any state; the subscription is left alone.</summary>
        Unknown,
        /// <summary>The service continued to rate-limit requests.</summary>
        RateLimited
    }
}

/// <summary>Identifies independently selectable subscription categories.</summary>
[Flags]
internal enum CleanupTargets
{
    /// <summary>Selects no categories.</summary>
    None = 0,
    /// <summary>Selects follow records.</summary>
    Follows = 1,
    /// <summary>Selects account block records.</summary>
    Blocks = 2,
    /// <summary>Selects saved, pinned, blocked and visible muted lists.</summary>
    Lists = 4,
    /// <summary>Selects explicitly configured labellers.</summary>
    Labellers = 8,
    /// <summary>Selects every supported category.</summary>
    All = Follows | Blocks | Lists | Labellers
}
