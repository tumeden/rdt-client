# Provider sync fixes

## "Not Yet Added to Provider" right after adding

The scheduler reads jobs without tracking. Saving the new provider id did not update that copy, so the refresh that
follows saw no id and did nothing. The job kept showing "Not Yet Added to Provider" until the next sync, which can take
minutes when that sync is rate limited or errors. Now the id is set on that copy, so the status comes from the provider
straight away. If the provider does not list the job yet, it shows Processing, because the provider did accept it.

## Provider deletes are no longer silently ignored

Before, a normal delete (manual, Sonarr/Radarr, Cleanuparr, Finished Action, retry) ignored any provider error, so a
job could disappear from rdt-client and stay on TorBox with nothing in the log. Now:
- every failure is logged and tried again later: one every 30 seconds, waiting 5, 10, 20, 40, 60 minutes, at most 5 tries
- a rate limit waits as long as TorBox asks, and isn't counted as a try
- after 5 tries it is logged as an error naming the provider job
- the provider job is kept if another listed job uses it, both on the first attempt and on every retry
- the ownership check and the delete run under the same locks as submission and provider sync, and ownership is checked
  again right before the delete request
- retries are in memory; a restart drops them, but each first failure is already in the log

## Jobs still in TorBox's own queue

A job waiting for a free TorBox slot is not in the job list, and the library's delete looks it up there. Now jobs are
looked for in the job list and then in TorBox's queue (`queued/getqueued`, matched by hash only, because queue ids are a
different number space; torrents tracked by job id are matched by their info hash there), and queued jobs are deleted with `queued/controlqueued`.

## One missing listing is not trusted

A job moving from TorBox's queue to its job list can be missing from both lookups for a moment. Now a job that TorBox
doesn't list is only treated as gone after a second lookup at least 5 minutes later. This applies to normal deletes
and to the failed-job cleanup. Also, "Automatically delete downloads removed from provider" no longer touches a job that
the provider has never listed yet.

## Provider requests

A lookup is the job list, plus TorBox's queue if the job isn't in the list. A delete is one more request. Retries share
the 30-second pacing with the failed-job cleanup. All requests are single attempts with no fast retries.

## Tests

`Regression/ProviderSyncFixesTests` and `TorBoxQueueRequestTest` use real SQLite, a stubbed TorBox and a real HTTP
pipeline with a stub handler. Mutation check: each of 15 safeguards was broken on purpose, and every break was caught.
