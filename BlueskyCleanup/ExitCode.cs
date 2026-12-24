// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

namespace idunno.Bluesky.Cleanup;

/// <summary>Identifies the outcome of the cleanup utility for callers and scripts.</summary>
internal enum ExitCode
{
    /// <summary>The requested preview or cleanup completed.</summary>
    Success = 0,
    /// <summary>The command line could not be parsed or validated.</summary>
    InvalidArguments = 1,
    /// <summary>OAuth login failed.</summary>
    AuthenticationFailed = 2,
    /// <summary>A network request failed.</summary>
    NetworkFailure = 3,
    /// <summary>The selected subscriptions could not all be read, so nothing was changed.</summary>
    IncompleteScan = 4,
    /// <summary>Cleanup was refused because its safety prerequisites were not satisfied.</summary>
    CleanupRefused = 5,
    /// <summary>A repository-record deletion failed; earlier cleanup operations may have succeeded.</summary>
    DeletionFailed = 6,
    /// <summary>A request timed out.</summary>
    Timeout = 7,
    /// <summary>The server continued to rate-limit requests after the bounded retries.</summary>
    RateLimited = 8,
    /// <summary>A preference update failed; no later cleanup operations were attempted.</summary>
    PreferenceUpdateFailed = 9,
    /// <summary>A list unmute failed; earlier cleanup operations may have succeeded.</summary>
    UnmuteFailed = 10,
    /// <summary>
    /// The scan or cleanup completed, but some subscriptions were left alone because the state of their account or list
    /// could not be determined.
    /// </summary>
    StatusUnknown = 11,
    /// <summary>The caller cancelled the operation.</summary>
    Cancelled = 130
}
