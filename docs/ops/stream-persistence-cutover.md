# STREAM cache: moving to persistent storage without losing data

**Why this exists.** The existing `zinc-streamcache-master` StatefulSet has no
volume (Redis data lives on an `emptyDir`). A StatefulSet's `volumeClaimTemplates`
are immutable, so adding a claim in place is rejected by Kubernetes. The chart
therefore keeps `streamcache` exactly as it is (no claim template, safe to upgrade
in place) and offers a second, persistent release beside it: `streamcachepv`
(`zinc-streamcachepv`, 1 Gi claim, append-only persistence).

## Cutover (operator schedules it; queues and repair records survive)

1. Enable the new instance: set `streamcachepv.enable: true` for the landscape and
   sync. `zinc-streamcache` keeps serving; nothing changes for the app.
2. Copy the data (the old instance stays the source of truth until step 4):
   `redis-cli -h zinc-streamcache -a "$PW" --rdb /tmp/stream.rdb` then restore it
   into `zinc-streamcachepv-master-0` (stop it, place `dump.rdb` in `/data`, start),
   or run `REPLICAOF zinc-streamcache 6379` on the new instance and wait for
   `master_link_status:up` and equal `DBSIZE`.
3. Briefly stop writers (scale the zinc API to 0, or wait for the drain), re-check
   `DBSIZE` / last-save time match, then `REPLICAOF NO ONE` on the new instance.
4. Point the STREAM endpoint at `zinc-streamcachepv` (`ATOMI_CACHE__STREAM__ENDPOINTS`)
   and scale the API back up.
5. After a soak, set `streamcache.enable: false` to retire the old instance.

Rollback before step 4 is simply disabling `streamcachepv`. The chart never edits
the old StatefulSet's claim templates, so no step is rejected by Kubernetes.

The CI check `scripts/ci/chart-stream-immutable.sh` renders the chart and fails if
`zinc-streamcache` ever gains a `volumeClaimTemplates` entry again.
