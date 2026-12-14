import { createServer } from 'node:http';
import { readFileSync, writeFileSync, renameSync } from 'node:fs';
import { DatabaseSync } from 'node:sqlite';
import { randomBytes, scrypt, timingSafeEqual, createHash } from 'node:crypto';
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
    const cookie = (value, age) =>
      res.setHeader(
        'Set-Cookie',
        '__Host-lpb=' +
          value +
          '; Path=/; HttpOnly; Secure; SameSite=Strict' +
          (age == null ? '' : '; Max-Age=' + age),
      );
    if (req.method === 'POST') {
      if (req.headers.origin !== origin || req.headers['content-type'] !== 'application/json')
        return send(403);
      if (route === 'auth/logout') {
        sessions.prepare('DELETE FROM sessions WHERE hash=?').run(sid);
        cookie('', 0);
        return send(200);
      }
      if (route !== 'auth/login') return send(404);
      attempts = attempts.filter((t) => now - t < 60000);
      if (busy || attempts.length >= 10) return send(429);
      attempts.push(now);
      let raw = '';
      req.setEncoding('utf8');
      for await (const part of req) {
        raw += part;
        if (raw.length > 2048) return send(413);
      }
      let body;
      try {
        body = JSON.parse(raw);
      } catch {
        return send(400);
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
    if (
      !sessions
        .prepare('SELECT 1 FROM sessions WHERE hash=? AND revision=? AND expires>?')
        .get(sid, auth.salt, now)
    )
      return send(401);
    if (route === 'auth/session') return send(200, { username: 'admin' });
    const db = new DatabaseSync(process.env.INSIGHTS_DB || '/data/insights.db', { readOnly: true });
    try {
      db.exec('PRAGMA query_only=ON; PRAGMA busy_timeout=1000; BEGIN');
      const payload = query(db, route, url.searchParams);
      if (!payload) return send(404);
      if (['overview', 'acquisition', 'releases'].includes(route)) {
        try {
          payload.github = JSON.parse(readFileSync('/cache/github.json'));
        } catch {}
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
