// Runbox mock server: serves .runbox/mocks.json (re-read on every request, so switching a scenario needs no restart)
// on 127.0.0.1:<port> and records every call in .runbox/mock-hits.jsonl. Usage: node mock-server.cjs <port>
const http = require('http');
const fs = require('fs');
const path = require('path');
const port = Number(process.argv[2]);
const file = path.join(process.cwd(), '.runbox', 'mocks.json');
const hits = path.join(process.cwd(), '.runbox', 'mock-hits.jsonl');

function load() { try { return JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return []; } }

function match(pattern, p) {
  if (pattern.endsWith('*')) return p.startsWith(pattern.slice(0, -1));
  const a = pattern.split('/').filter(Boolean), b = p.split('/').filter(Boolean);
  return a.length === b.length && a.every((seg, i) => seg.startsWith(':') || seg === b[i]);
}

function log(entry) { try { fs.appendFileSync(hits, JSON.stringify({ at: new Date().toISOString(), ...entry }) + '\n'); } catch {} }

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://mock');
  const cors = { 'access-control-allow-origin': req.headers.origin || '*', 'access-control-allow-credentials': 'true', 'access-control-allow-headers': req.headers['access-control-request-headers'] || '*', 'access-control-allow-methods': 'GET,POST,PUT,PATCH,DELETE,OPTIONS' };
  if (req.method === 'OPTIONS') { res.writeHead(204, cors); return res.end(); }
  const mocks = load();
  const m = mocks.find((x) => (x.method === '*' || (x.method || 'GET').toUpperCase() === req.method) && match(x.path || '/', url.pathname));
  if (!m) {
    log({ method: req.method, path: url.pathname, mockId: null, status: 404 });
    res.writeHead(404, { ...cors, 'content-type': 'application/json' });
    return res.end(JSON.stringify({ error: 'no_mock', method: req.method, path: url.pathname }));
  }
  const sc = m.active ? (m.scenarios || []).find((s) => s.name === m.active) : null;
  const status = sc ? sc.status : m.status || 200;
  const body = sc ? sc.body : m.body || '';
  const isJson = /^\s*[\[{]/.test(body);
  log({ method: req.method, path: url.pathname, mockId: m.id, scenario: sc ? sc.name : null, status });
  setTimeout(() => {
    res.writeHead(status, { 'content-type': isJson ? 'application/json' : 'text/plain; charset=utf-8', ...cors, ...(m.headers || {}) });
    res.end(body);
  }, m.delayMs || 0);
}).listen(port, '127.0.0.1');
