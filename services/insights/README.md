# Live Photo Box Insights v2

Node 22 + SQLite WAL collector with normalized relational tables, automatic schema migrations (`PRAGMA user_version`), `/v2/events` ingestion (plus `/v1/batches` compatibility for `3.0.0-beta.1` clients), and a private SSH-only troubleshooting dashboard.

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
