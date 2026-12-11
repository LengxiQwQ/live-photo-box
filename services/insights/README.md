# Live Photo Box Insights

The collector uses Node 22 and SQLite. Its only public collection route is `POST /v1/batches`; it has no client-callable deletion route. The administrator reports stay behind SSH.

## Verify with test data

`node services/insights/verify.mjs` starts temporary loopback collectors and databases and checks authorization, field filtering, duplicate receipts, deletion-route rejection, retention and online backup restoration. It removes its temporary files when it exits. Run it locally or in a temporary VPS directory before touching deployment configuration.

## Deploy and open the private dashboard

1. Build the Compose service in a dedicated project, for example `docker compose -p lpb-insights up -d --build`. Its internal Docker network and SQLite volume are dedicated to Insights. No TCP port is published. From the container, check `fetch('http://127.0.0.1:8080/health')`.
2. Open the owner-only Unix socket through SSH. Get the host volume directory with `docker volume inspect lpb-insights_insights-data --format '{{.Mountpoint}}'`. Forward the socket with `ssh -N -L 127.0.0.1:8081:/path/from/inspect/admin.sock server` using an SSH account that can access it. Open `http://127.0.0.1:8081/`. The dashboard and structured reports use the same private connection.
3. Before opening the public endpoint, attach only the existing Caddy service to the dedicated collector network. Persist that attachment in Caddy's Compose configuration so it survives recreation. Attach no other applications to this network. Save the previous Caddy configuration before installing the example site block. Validate it, change the DNS record, and reload Caddy. Verify the collection route and check the existing routes before and after. The example overwrites the inbound IP header with Caddy's connection address and skips access logging for collector requests.
4. Enable `INSIGHTS_TRUST_CADDY=1` only once the dedicated network is in place. For optional region reporting, mount an operator-licensed GeoLite2 City database read-only, set `INSIGHTS_GEOLITE_CITY`, and use MaxMind's GeoIP Update with credentials stored on the server. The collector reads the database locally, saves country and subdivision at most once per installation per day, and cannot determine location if the database is absent. [MaxMind GeoLite terms](https://www.maxmind.com/en/geolite/eula) · [Automatic database updates](https://dev.maxmind.com/geoip/updating-databases/)

For rollback, restore the prior Caddy configuration and validate and reload it. Verify the pre-existing sites, remove or revert the collector DNS record, and stop the dedicated service with `docker compose -p lpb-insights stop`. Keep the SQLite volume and legacy deletion ledger together so old backups cannot revive records deleted by an earlier version.

## Back up and restore

Run `docker compose -p lpb-insights exec -T lpb-insights node backup.mjs` daily. It makes an online backup, checks SQLite integrity and removes daily snapshots older than seven days at the next backup run. Secure the data volume and backups with the same access restrictions. Protect the current `insights.db.deletions` ledger separately from point-in-time snapshots. An SQLite backup of the current ledger includes committed entries still in its write-ahead log. A raw copy of the main file alone can miss those entries.

To restore, stop writes to the destination. Copy the chosen data snapshot to an isolated destination. Start it with `INSIGHTS_RESTORE=1` and set `INSIGHTS_DELETIONS_DB` to the **latest** deletion ledger. Restore mode requires that the configured ledger already exist. Startup reapplies deletions before accepting requests. Check the restored private reports in isolation, then restore the data and current ledger together. Keep the pre-restore copy until checks pass.

Task and diagnostic detail expire after 30 days from receipt. Activity records expire after 90 days from receipt and region rows after 90 days by reporting day. The hourly cleanup rolls up expired records into totals grouped by day, version and type, without installation identifiers. This service has no public route or client command to delete records on demand. The legacy deletion ledger is kept only to prevent older backups from reviving records removed by an earlier version.
