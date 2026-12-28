# Live Photo Box Insights v2

Node 22 + SQLite WAL collector with automatic schema migrations, a password-protected [web dashboard](https://livephotobox.lengxiqwq.com/dashboard/) and a separate SSH-only troubleshooting endpoint.

The client posts to `https://livephotobox.lengxiqwq.com/api/insights/v2/events`. Keep the original `lpb-insights.lengxiqwq.com` site and its DNS active for shipped clients including 3.0.0-beta.1. Retire it only after a release with the new URL and an explicit cutover decision.

## Web dashboard

Deploy the contents of `dashboard/` to `/opt/lpb-dashboard` separately from the collector. The existing Caddy and collector must share the internal Docker network named in the dashboard Compose file. The live SQLite database and its WAL sidecars are mounted read-only. Start the collector first.

On the initial deployment run the following in the dashboard directory with Node 22 and Python 3 available.

```bash
mkdir -p state cache
chown 1000:1000 state
chmod 700 state
npm ci --ignore-scripts
python3 sync.py
read -rs -p 'New admin password: ' password
printf '%s' "$password" | docker compose run --rm -T dashboard node server.mjs reset
unset password
docker compose up -d
```

For a password change, rerun the three password commands and restart the dashboard service to invalidate prior sessions. The only account is `admin`. Never publish the state directory. Restart the dashboard after updating its files. Retain state and cache during upgrades.

Add the dashboard Caddyfile site alongside the existing collector site, validate and reload Caddy. Keep the root reserved for the official website. Run `python3 /opt/lpb-dashboard/sync.py` on the host every six hours. It replaces the public GitHub cache only after both downloads succeed. To roll back, remove just the new site and stop the dashboard project. Preserve the collector, its volume and the original hostname.

## Local Verification

```bash
node services/insights/verify.mjs
```

Verifies `/v2/events` ingestion, per-event poison-pill isolation, `/v1/batches` legacy compatibility, automatic migration from legacy v1 databases, retention rollups, online backup, and admin dashboard queries.

## Deploy & Dashboard

1. Build and start: `docker compose -p lpb-insights up -d --build`.
2. Ensure Caddy forwards `/v2/events` and `/v1/batches` with `X-Insights-Client-IP {remote_host}` and `INSIGHTS_TRUST_CADDY=1`.
3. Open private dashboard over SSH:
   - `docker volume inspect lpb-insights_insights-data --format '{{.Mountpoint}}'`
   - `ssh -N -L 127.0.0.1:8081:/path/to/admin.sock root@<vps>`
   - Visit `http://127.0.0.1:8081/`
4. Daily backup (cron): `docker compose -p lpb-insights exec -T lpb-insights node backup.mjs` (keeps 14 days).

## Retention

- Task, route, and error detail rows: 90 days (rolled up into permanent `daily_kpi`, `daily_routes`, `daily_errors` before deletion).
- Crash detail rows: 180 days (rolled up into `daily_kpi`).
- Daily active rows: 365 days (rolled up into `daily_kpi`).
- DAU counts one installation once per day (`COUNT(DISTINCT installation_id)`). `daily_active` keeps separate rows per surface and version (`(day, installation_id, surface, version)`), so GUI/CLI usage and same-day upgrades do not overwrite each other.
- In archived `daily_errors`, occurrences are totals. Affected installations are a lower bound if late details for one day were archived in separate batches; raw identifiers are not retained indefinitely to reconstruct the union.
