# TorBox missing-submission watchdog

## Native semantics reviewed

The existing processing-stall evaluator requires a provider `RdAdded` timestamp and an active TorBox record reporting processing at 100%, finished, inactive, and without downloadable content. Its normal observed timeout and conservative provider-timestamp confirmation path are unchanged.

A different condition needs separate evidence: an NZB can have a submission reference and an active-looking local status, but no provider record and no `RdAdded`. A local `Added` timestamp cannot establish when submission occurred; it includes time spent waiting locally. The missing-submission evaluator never uses it.

The native terminal state is `Completed` plus `Error`, with `RetryCount` set to `TorrentRetryAttempts` and no scheduled `Retry`. `TorrentRunner` already excludes locally terminal jobs from provider-slot accounting. Failed-job cleanup and integration delete behavior remain existing policies, separate from the watchdog.

## Missing-submission rules

- Enabled only with the existing TorBox stalled-NZB timeout setting; zero disables both paths.
- Requires an NZB, TorBox or legacy-null `ClientKind`, nonblank `RdId`, local status `Processing` or `Downloading`, no completion/error/retry, no download rows, no selected files, no provider-end timestamp, no positive speed, and no provider files. `RdFiles` must be blank or exactly `[]`, the empty collection serialized by `TorBoxDebridClient.UpdateData`; other nonblank payloads remain excluded. `RdAdded` may be null.
- Uses the uncached `usenet/mylist` and `queued/getqueued?type=usenet` endpoints. A run makes at most one single-attempt request per endpoint, no per-job requests. The queue request is only needed when a complete active listing omits a qualifying reference.
- Matches the local NZB `RdId` literally to provider `hash`, case-insensitively. It does not trim or repair references, match numeric provider IDs, or substitute the local NZB `Hash`.
- Both responses must have successful array envelopes with unambiguous hashes. Null/malformed entries, missing/blank/wrong-typed hashes, duplicate hashes/properties, response errors, unknown envelope metadata (including pagination/truncation), and lists reaching the requested 1000-entry cap cannot prove absence. Individual processing-stall records retain the existing parser behavior.
- The first successful absent observation starts the clock **now**. At least two successful observations spanning `max(configured timeout, 6 hours)` are required. There is no retroactive/provider-timestamp shortcut for absence.
- History is persisted in the existing watchdog state file. Reappearance in either listing, changed local provider fields, changed account/timeout configuration observed by the watchdog, any backward clock movement, or a successful-observation gap longer than three hours restarts the missing clock. Incomplete evidence and provider errors discard missing history. Existing rate-limit/error backoff and processing-history behavior remain in place.
- Both paths share the existing ten-action per-run cap. Deferred observations remain eligible for a later hourly run.
- Account/timeout continuity invalidation is saved before cadence/backoff early returns, so an observed A→B→A switch cannot restore stale persisted absence history. A queued-list error, incomplete response, or 429 clears missing history and preserves backoff, but still evaluates the successful active snapshot for existing processing stalls. Such runs retain the provider-error/rate-limit outcome and may report processing failures and evaluation statistics.

## Mutation safety

The watchdog re-reads each eligible local row and checks the original reference and local-state fingerprint immediately before mutation. `TryMarkMissingSubmissionFailed` then repeats exact reference, provider identity, status, timestamp/progress/file/activity comparisons and terminal/no-download guards in one conditional SQLite update. This covers the null-`RdAdded` shape without weakening `TryMarkStalledFailed`.

The watchdog performs no provider deletion, filesystem action, automatic retry, or resubmission. Normal owner-configured failed-job cleanup is unchanged and may act later.

## Synthetic verification

Run from the repository root:

```sh
dotnet test server
```

The regression suite exercises real SQLite, provider-slot scheduling, and SAB history using synthetic TorBox payloads. It covers both the pre-existing processing-stall path and missing submissions with null `RdAdded`, failure releasing a slot, queued work advancing, retries exhausted without resubmission or provider deletion, persisted restart continuity, malformed/incomplete evidence, reappearance, clock/gap resets, local/account changes, shared action limits, and races between read and atomic write.

## Deliberate limitations

The two provider listings are sequential, not a transactional provider snapshot. Undocumented server-side omissions below the requested cap without any completeness metadata cannot be detected locally; repeated continuous observations and the six-hour minimum mitigate, but cannot prove away, that provider behavior. Unknown pagination/envelope metadata conservatively disables absence decisions rather than attempting pagination. These tests validate synthetic compatibility only, not live TorBox behavior. No database migration is required; older state files have empty missing-submission history and start observing from scratch.
