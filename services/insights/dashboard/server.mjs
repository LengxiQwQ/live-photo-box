import { createServer } from 'node:http';
import { readFileSync, writeFileSync, renameSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import { randomBytes, scrypt, timingSafeEqual, createHash } from 'node:crypto';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { query } from './stats.mjs';
const state = process.env.STATE || '/state';
const rand = () => randomBytes(32).toString('hex');
const derive = (password, salt) =>
  promisify(scrypt)(password, salt, 64, { N: 131072, r: 8, p: 1, maxmem: 192 * 1024 * 1024 });
const key = state + '/admin.json';
if (process.argv[2] === 'reset') {
  const password = readFileSync(0, 'utf8').trimEnd();
  if (password.length < 14) throw Error('Password too short');
  const salt = rand();
  writeFileSync(
    key + '.new',
    JSON.stringify({ salt, hash: (await derive(password, salt)).toString('hex') }),
    { mode: 0o600 },
  );
  renameSync(key + '.new', key);
  process.exit();
}
const auth = JSON.parse(readFileSync(key));
const sessions = new DatabaseSync(state + '/sessions.db');
sessions.exec('CREATE TABLE IF NOT EXISTS sessions(hash TEXT PRIMARY KEY,expires INTEGER,revision TEXT)');
const triageDb = new DatabaseSync(state + '/triage.db');
triageDb.exec(
  "CREATE TABLE IF NOT EXISTS triage(fingerprint TEXT PRIMARY KEY, status TEXT NOT NULL, fixed_version TEXT NOT NULL DEFAULT '', note TEXT NOT NULL DEFAULT '', issue_url TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL)",
);
const upsertTriage = triageDb.prepare(`
  INSERT INTO triage (fingerprint, status, fixed_version, note, issue_url, updated_at)
  VALUES (?, ?, ?, ?, ?, ?)
  ON CONFLICT(fingerprint) DO UPDATE SET
    status = excluded.status,
    fixed_version = excluded.fixed_version,
    note = excluded.note,
    issue_url = excluded.issue_url,
    updated_at = excluded.updated_at
`);
const selectAllTriage = triageDb.prepare(
  'SELECT fingerprint, status, fixed_version, note, issue_url, updated_at FROM triage',
);
const loadTriageMap = () => {
  const map = {};
  for (const r of selectAllTriage.all()) {
    map[r.fingerprint] = {
      status: r.status,
      fixed_version: r.fixed_version,
      note: r.note,
      issue_url: r.issue_url,
      updated_at: r.updated_at,
    };
  }
  return map;
};
const TRIAGE_STATUSES = new Set(['open', 'investigating', 'fixed', 'ignored']);

async function openInsightsDbWithRetry(dbFile) {
  let lastErr;
  for (let attempt = 1; attempt <= 3; attempt++) {
    let db = null;
    try {
      db = new DatabaseSync(dbFile, { readOnly: true });
      db.exec('PRAGMA query_only=ON; PRAGMA busy_timeout=1500; BEGIN');
      return db;
    } catch (err) {
      lastErr = err;
      try {
        db?.close();
      } catch {}
      const msg = String(err?.message || err?.code || '');
      const retryable = /BUSY|LOCKED|READONLY|CANTOPEN|IOERR/i.test(msg);
      if (!retryable || attempt === 3) throw err;
      await delay(150 * attempt);
    }
  }
  throw lastErr;
}

async function readBody(req, maxBytes = 8192) {
  let raw = '';
  req.setEncoding('utf8');
  for await (const part of req) {
    raw += part;
    if (raw.length > maxBytes) throw new RangeError('payload too large');
  }
  return JSON.parse(raw);
}

const id = (s) => createHash('sha256').update(s).digest('hex');
const origin = process.env.ORIGIN || 'https://livephotobox.lengxiqwq.com';
const files = new Map(
  ['index.html', 'app.js', 'pages.js', 'theme.css', 'echarts.min.js'].map((f) => [
    f,
    readFileSync(f === 'echarts.min.js' ? 'node_modules/echarts/dist/' + f : f),
  ]),
);
let attempts = [],
  busy = false;
createServer(async (req, res) => {
  res.setHeader('Cache-Control', 'private, no-store');
  res.setHeader('X-Content-Type-Options', 'nosniff');
  res.setHeader('Referrer-Policy', 'no-referrer');
  res.setHeader(
    'Content-Security-Policy',
    "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'",
  );
  function send(status, data = {}) {
    res.writeHead(status, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(data));
  }
  try {
    const url = new URL(req.url, origin);
    if (!url.pathname.startsWith('/dashboard/')) return send(404);
    const path = url.pathname.slice(11) || 'index.html';
    if (files.has(path) && req.method === 'GET') {
      res.writeHead(200, {
        'Content-Type':
          { html: 'text/html', js: 'text/javascript', css: 'text/css' }[path.split('.').pop()] +
          '; charset=utf-8',
      });
      return res.end(files.get(path));
    }
    if (!path.startsWith('api/')) return send(404);
    const route = path.slice(4),
      now = Date.now();
    const sid = id(req.headers.cookie?.match(/(?:^|; *)__Host-lpb=([a-f0-9]{64})(?:;|$)/)?.[1] || '');
    const isAuthed = () =>
      Boolean(
        sessions
          .prepare('SELECT 1 FROM sessions WHERE hash=? AND revision=? AND expires>?')
          .get(sid, auth.salt, now),
      );
    const cookie = (value, age) =>
      res.setHeader(
        'Set-Cookie',
        '__Host-lpb=' +
          value +
          '; Path=/; HttpOnly; Secure; SameSite=Strict' +
          (age == null ? '' : '; Max-Age=' + age),
      );
    if (req.method === 'POST') {
      const contentType = String(req.headers['content-type'] || '').split(';')[0].trim().toLowerCase();
      if (req.headers.origin !== origin || contentType !== 'application/json') return send(403);
      if (route === 'auth/logout') {
        sessions.prepare('DELETE FROM sessions WHERE hash=?').run(sid);
        cookie('', 0);
        return send(200);
      }
      if (route === 'triage') {
        if (!isAuthed()) return send(401);
        let body;
        try {
          body = await readBody(req, 8192);
        } catch (err) {
          return send(err instanceof RangeError ? 413 : 400);
        }
        const fp = typeof body?.fingerprint === 'string' ? body.fingerprint.trim().toLowerCase() : '';
        const status = typeof body?.status === 'string' ? body.status.trim().toLowerCase() : '';
        const fixedVersion = typeof body?.fixed_version === 'string' ? body.fixed_version.trim().slice(0, 64) : '';
        const note = typeof body?.note === 'string' ? body.note.trim().slice(0, 500) : '';
        const issueUrl = typeof body?.issue_url === 'string' ? body.issue_url.trim().slice(0, 256) : '';
        if (
          !/^[a-f0-9]{8,32}$/.test(fp) ||
          !TRIAGE_STATUSES.has(status) ||
          (fixedVersion && !/^[A-Za-z0-9_.\-+]+$/.test(fixedVersion)) ||
          (issueUrl && !/^https?:\/\/\S+$/i.test(issueUrl))
        ) {
          return send(400, { error: 'Invalid triage fields' });
        }
        const updatedAt = new Date().toISOString();
        upsertTriage.run(fp, status, fixedVersion, note, issueUrl, updatedAt);
        return send(200, {
          ok: true,
          triage: {
            fingerprint: fp,
            status,
            fixed_version: fixedVersion,
            note,
            issue_url: issueUrl,
            updated_at: updatedAt,
          },
        });
      }
      if (route !== 'auth/login') return send(404);
      attempts = attempts.filter((t) => now - t < 60000);
      if (busy || attempts.length >= 10) return send(429);
      attempts.push(now);
      let body;
      try {
        body = await readBody(req, 2048);
      } catch (err) {
        return send(err instanceof RangeError ? 413 : 400);
      }
      if (typeof body?.password !== 'string') return send(400);
      if (busy) return send(429);
      busy = true;
      try {
        if (
          !timingSafeEqual(await derive(body.password, auth.salt), Buffer.from(auth.hash, 'hex')) ||
          body.username !== 'admin'
        )
          return send(401);
      } finally {
        busy = false;
      }
      const token = rand(),
        ttl = body.remember ? 2592000 : 43200;
      sessions
        .prepare('DELETE FROM sessions WHERE expires<=? OR revision<>? OR hash=?')
        .run(now, auth.salt, sid);
      sessions.prepare('INSERT INTO sessions VALUES(?,?,?)').run(id(token), now + ttl * 1000, auth.salt);
      cookie(token, body.remember ? ttl : null);
      return send(200);
    }
    if (req.method !== 'GET') return send(405);
    if (!isAuthed()) return send(401);
    if (route === 'auth/session') return send(200, { username: 'admin' });
    const db = await openInsightsDbWithRetry(process.env.INSIGHTS_DB || '/data/insights.db');
    try {
      const payload = query(db, route, url.searchParams);
      if (!payload) return send(404);
      if (['overview', 'acquisition', 'releases'].includes(route)) {
        try {
          payload.github = JSON.parse(readFileSync('/cache/github.json', 'utf8'));
        } catch {}
      }
      if (['overview', 'issues', 'releases'].includes(route) || route.startsWith('issues/')) {
        payload.triage = loadTriageMap();
      }
      if (route === 'overview') {
        try {
          payload.alerts = JSON.parse(
            readFileSync(process.env.INSIGHTS_ALERTS_STATE || '/data/alerts-state.json', 'utf8'),
          );
        } catch {
          payload.alerts = {};
        }
      }
      send(200, payload);
    } finally {
      db.close();
    }
  } catch (err) {
    console.error(err.code || err.name);
    send(err instanceof RangeError ? 400 : 500);
  }
}).listen(Number(process.env.PORT || 8090), process.env.BIND || '127.0.0.1');
