const http = require('http');
const fs = require('fs');
const path = require('path');
const { validateGroup } = require('./lib/validate');

const PUBLIC = path.join(__dirname, 'public');
const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json' };
const questions = [];
const groups = [];

function send(res, status, body, type = 'application/json') {
  res.writeHead(status, { 'Content-Type': type, 'Cache-Control': 'no-store' });
  res.end(typeof body === 'string' ? body : JSON.stringify(body));
}

function readMock(name) {
  const file = path.join(__dirname, 'mocks', `${name}.json`);
  return fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : null;
}

function readBody(req) {
  return new Promise((resolve) => {
    let data = '';
    req.on('data', (c) => { data += c; });
    req.on('end', () => { try { resolve(JSON.parse(data || '{}')); } catch { resolve(null); } });
  });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://local');
  if (url.pathname === '/health') return send(res, 200, { ok: true });
  if (req.method === 'GET' && url.pathname === '/api/questions') return send(res, 200, questions);
  if (req.method === 'GET' && url.pathname === '/api/groups') return send(res, 200, readMock('groups') ?? groups);
  if (req.method === 'POST' && url.pathname === '/api/groups') {
    const body = await readBody(req);
    const error = validateGroup(body);
    if (error) return send(res, 400, { error });
    const group = { id: `g-${groups.length + 1}`, title: body.title, sharedContext: body.sharedContext || '', questions: [] };
    groups.push(group);
    return send(res, 201, group);
  }
  let file = path.join(PUBLIC, decodeURIComponent(url.pathname));
  if (!file.startsWith(PUBLIC) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) file = path.join(PUBLIC, 'index.html');
  send(res, 200, fs.readFileSync(file, 'utf8'), TYPES[path.extname(file)] || 'text/plain');
});

server.listen(process.env.PORT || 3000, () => console.log('question-bank ready'));
