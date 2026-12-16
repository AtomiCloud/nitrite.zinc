# STREAM cache: moving to persistent storage without losing data

**Why.** The existing StatefulSet `zinc-streamcache-master` has no volume (Redis data is
on an `emptyDir`). `volumeClaimTemplates` are immutable, so a claim cannot be added in
place. The chart keeps `streamcache` claim-free and offers a second release,
`streamcachepv`, with a 1 Gi claim and append-only persistence.

**Names to use (these are the rendered Services; the short release names do not resolve):**

|              | Service (host:port)              | Pod                           |
| ------------ | -------------------------------- | ----------------------------- |
| old (source) | `zinc-streamcache-master:6379`   | `zinc-streamcache-master-0`   |
| new (target) | `zinc-streamcachepv-master:6379` | `zinc-streamcachepv-master-0` |

Both use the password in the `zinc` secret (`ATOMI_CACHE__STREAM__PASSWORD`). Run `redis-cli`
inside the pods (`kubectl exec -n <ns> <pod> -- env REDISCLI_AUTH="$PW" redis-cli ...`).

The STREAM cache holds queue streams, consumer-group state and the accelerator repair records
(hash `nitrite:accelerator:pending`). All of it must arrive intact, so writers are stopped
BEFORE the copy is declared complete.

## Sequence

1. **Start the target.** Set `streamcachepv.enable: true` and sync. The old instance keeps
   serving. Wait until `zinc-streamcachepv-master-0` is Ready.
2. **Attach it as a replica** (live catch-up while the app still runs):
   `redis-cli -h zinc-streamcachepv-master REPLICAOF zinc-streamcache-master 6379`
   (set `masterauth` first: `CONFIG SET masterauth "$PW"`). Wait for
   `INFO replication` -> `master_link_status:up` and `master_sync_in_progress:0`.
3. **Quiesce writers.** Scale zinc `api` (and any worker/consumer of these streams: tin,
   helium) to 0 and wait until the drain finished (pods gone). Nothing writes to the source from here.
4. **Verify catch-up while writes are stopped** (all must hold, otherwise wait and re-check):
   - source `INFO replication`: `master_repl_offset` **equals** the replica's
     `slave_repl_offset` (read both, twice, a few seconds apart; they must be equal and stable);
   - `DBSIZE` equal on both;
   - every stream: `XLEN <s>` equal, and `XINFO STREAM <s>` `last-generated-id` equal;
   - every consumer group: `XINFO GROUPS <s>` `last-delivered-id`, `pending`, `lag` equal;
   - repair records: `HLEN nitrite:accelerator:pending` equal and `HGETALL` identical;
   - optional strong check (if `DEBUG` is permitted): `DEBUG DIGEST` equal on both.
5. **Promote:** `redis-cli -h zinc-streamcachepv-master REPLICAOF NO ONE`. The old instance is
   NOT touched or deleted.
6. **Switch the write path:** set `ATOMI_CACHE__STREAM__ENDPOINTS__0=zinc-streamcachepv-master:6379`
   (chart/env override for the landscape), scale the app back up, and PROVE the new write path:
   `/readyz` ok, a canary enqueue is consumed, `XLEN` increases on the new instance, and
   `INFO replication` on the old instance shows no new writes (`DBSIZE`/offset unchanged).
7. **Soak** (at least one full worker cycle plus a restart of `zinc-streamcachepv-master-0`
   confirming the data survives). Only then retire the old instance
   (`streamcache.enable: false`). Until then the old instance is the rollback copy: to roll back
   before the soak ends, stop writers, replicate back (`REPLICAOF` from new to old) and repoint.

The CI check `scripts/ci/chart-stream-immutable.sh` renders every landscape and fails if the
legacy StatefulSet gains `volumeClaimTemplates`, if `streamcachepv` lacks a claim, or if the
Service names above stop matching this runbook.
