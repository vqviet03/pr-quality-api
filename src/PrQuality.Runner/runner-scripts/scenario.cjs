// Runs one Playwright scenario against a Runbox/verification app listening on a unix socket.
// Usage: node scenario.cjs <config.json>. Prints "PRQ_RESULT {json}" as the last line.
const fs = require('fs');
const net = require('net');
const path = require('path');
const { chromium } = require('playwright');

async function main() {
  const cfg = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
  const forwarder = net.createServer((c) => {
    const u = net.connect(cfg.socket);
    c.pipe(u).pipe(c);
    u.on('error', () => c.destroy());
    c.on('error', () => u.destroy());
  });
  await new Promise((r) => forwarder.listen(0, '127.0.0.1', r));
  const port = forwarder.address().port;
  const [w, h] = cfg.viewport || [1280, 800];
  const browser = await chromium.launch();
  const context = await browser.newContext({ viewport: { width: w, height: h }, deviceScaleFactor: 1, serviceWorkers: 'block' });
  const page = await context.newPage();
  const consoleLines = [];
  const steps = [];
  let status = 'passed';
  const base = `http://127.0.0.1:${port}`;
  // Frames for replaying the run to people: where each step acted (box) and how the page looked after it (small JPEG).
  let frames = 0;
  const frame = async () => {
    if (cfg.capture === false || frames >= 12) return undefined;
    frames++;
    try { return (await page.screenshot({ type: 'jpeg', quality: 55 })).toString('base64'); } catch { return undefined; }
  };
  const boxOf = async (selector) => {
    if (!selector) return undefined;
    try { const b = await page.locator(selector).first().boundingBox({ timeout: 1500 }); return b ? { x: b.x, y: b.y, w: b.width, h: b.height } : undefined; } catch { return undefined; }
  };
  let tracing = false;
  const navigate = async (route, exact = true) => {
    if (typeof route !== 'string' || !route.startsWith('/') || route.startsWith('//') || route.includes('\\'))
      throw new Error('Invalid app route');
    const response = await page.goto(base + route, { waitUntil: 'domcontentloaded', timeout: 35000 });
    const actual = new URL(page.url());
    const expected = new URL(route, base);
    const path = (url) => url.pathname.replace(/\/$/, '') + url.search + url.hash;
    if (!response?.ok() || actual.origin !== base || (exact && path(actual) !== path(expected)))
      throw new Error(`Không mở được đúng trang ${route} (${response?.status() ?? 'không phản hồi'})`);
  };
  try {
    let mocks = [];
    if (cfg.mockFile && fs.existsSync(cfg.mockFile)) mocks = JSON.parse(fs.readFileSync(cfg.mockFile, 'utf8'));
    const matchesPath = (pattern, pathname) => {
      if (pattern.endsWith('*')) return pathname.startsWith(pattern.slice(0, -1));
      const expected = pattern.split('/').filter(Boolean);
      const actual = pathname.split('/').filter(Boolean);
      return expected.length === actual.length && expected.every((segment, index) => segment.startsWith(':') || segment === actual[index]);
    };
    await context.route('**/*', async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      if (['fetch', 'xhr'].includes(request.resourceType())) {
        const method = request.method();
        const origin = request.headers().origin || base;
        const cors = { 'access-control-allow-origin': origin, 'access-control-allow-credentials': 'true',
          'access-control-allow-headers': request.headers()['access-control-request-headers'] || '*',
          'access-control-allow-methods': 'GET,POST,PUT,PATCH,DELETE,OPTIONS' };
        const matchesTarget = (mock) => url.origin === cfg.mockOrigin ||
          (url.origin === base ? mock.target === 'app-api' : mock.target === url.hostname);
        const mock = mocks.find((mock) => matchesTarget(mock) && matchesPath(mock.path || '/', url.pathname) &&
          (method === 'OPTIONS' || mock.method === '*' || (mock.method || 'GET').toUpperCase() === method));
        if (mock && method === 'OPTIONS') return route.fulfill({ status: 204, headers: cors });
        if (mock) {
          const scenario = (mock.scenarios || []).find((scenario) => scenario.name === mock.active);
          const body = scenario?.body ?? mock.body ?? '';
          const status = scenario?.status ?? mock.status ?? 200;
          if (mock.delayMs > 0) await new Promise((resolve) => setTimeout(resolve, Math.min(mock.delayMs, 3000)));
          return route.fulfill({ status, headers: { ...(mock.headers || {}), ...cors },
            contentType: /^\s*[\[{]/.test(body) ? 'application/json' : 'text/plain', body });
        }
        if (url.origin === cfg.mockOrigin)
          return route.fulfill({ status: 404, headers: cors, json: { error: 'no_mock', path: url.pathname } });
      }
      return url.origin === base ? route.continue() : route.abort();
    });
    await context.routeWebSocket('**/*', (socket) => {
      const url = new URL(socket.url());
      if (url.host === new URL(base).host && url.protocol === 'ws:') socket.connectToServer();
      else socket.close();
    });
    if (cfg.role) {
      let phase = 'mở trang đăng nhập';
      try {
        await navigate(cfg.role.loginRoute, false);
        phase = 'thực hiện các bước đăng nhập';
        for (const step of cfg.role.steps) {
          if (step.action === 'fill') await page.fill(step.selector, step.value ?? '', { timeout: 5000 });
          else if (step.action === 'click') await page.click(step.selector, { timeout: 5000 });
          else throw new Error('Unsupported login action');
        }
        phase = 'xác nhận vai trò';
        await page.locator(cfg.role.verifySelector).filter({ hasText: cfg.role.verifyText }).first()
          .waitFor({ state: 'visible', timeout: 5000 });
        steps.push({ name: 'Xác nhận vai trò thử nghiệm', status: 'passed' });
      } catch {
        // Do not log login step content, which can contain test credentials.
        throw new Error(`Không xác nhận được phiên đăng nhập của tài khoản thử nghiệm (${phase})`);
      }
    }
    page.on('console', (m) => consoleLines.push({ type: m.type(), text: m.text() }));
    page.on('pageerror', (e) => consoleLines.push({ type: 'error', text: String(e) }));
    await navigate(cfg.route || '/');
    if (cfg.role)
      await page.locator(cfg.role.verifySelector).filter({ hasText: cfg.role.verifyText }).first()
        .waitFor({ state: 'visible', timeout: 5000 });
    if (cfg.trace) {
      await context.tracing.start({ screenshots: true, snapshots: true });
      tracing = true;
    }
    steps.push({ name: `open ${cfg.route || '/'}`, status: 'passed', action: 'open', frame: await frame() });
    for (const s of cfg.steps || []) {
      const name = s.name || `${s.action} ${s.selector || ''}`.trim();
      const box = await boxOf(s.selector);
      try {
        if (s.action === 'click') await page.click(s.selector, { timeout: 5000 });
        else if (s.action === 'fill') await page.fill(s.selector, s.value ?? '', { timeout: 5000 });
        else if (s.action === 'select') await page.selectOption(s.selector, s.value, { timeout: 5000 });
        else if (s.action === 'expectHidden') await page.locator(s.selector).waitFor({ state: 'hidden', timeout: 5000 });
        else if (s.action === 'expectDownload') {
          const [download] = await Promise.all([
            page.waitForEvent('download', { timeout: 5000 }),
            page.click(s.selector, { timeout: 5000 }),
          ]);
          if (await download.failure()) throw new Error('Không tải được tệp');
          if (s.text && !download.suggestedFilename().includes(s.text)) throw new Error('Tên tệp tải về không khớp');
        }
        else if (s.action === 'expectText') {
          const t = await page.textContent(s.selector, { timeout: 5000 });
          if (!t || !t.includes(s.text)) throw new Error(`Không thấy "${s.text}" trong ${s.selector}`);
        } else if (s.action === 'expectVisibleInViewport') {
          const el = await page.waitForSelector(s.selector, { state: 'visible', timeout: 5000 });
          const box = await el.boundingBox();
          const vw = page.viewportSize().width;
          const info = await page.evaluate((sel) => {
            const e = document.querySelector(sel);
            const r = e.getBoundingClientRect();
            const cx = Math.min(Math.max(r.left + r.width / 2, 0), innerWidth - 1);
            const cy = r.top + r.height / 2;
            const hit = document.elementFromPoint(cx, cy);
            let clipped = false;
            for (let p = e.parentElement; p; p = p.parentElement) {
              const cs = getComputedStyle(p);
              if (cs.overflowX !== 'visible') { const pr = p.getBoundingClientRect(); if (r.right > pr.right + 0.5 || r.left < pr.left - 0.5) clipped = true; }
            }
            return { covered: !(hit === e || e.contains(hit)), clipped, scrollWidth: document.documentElement.scrollWidth, innerWidth };
          }, s.selector);
          const problems = [];
          if (!box || box.x < 0 || box.x + box.width > vw + 0.5) problems.push(`nằm ngoài viewport (${box ? Math.round(box.x) + '..' + Math.round(box.x + box.width) : '?'} / ${vw}px)`);
          if (info.clipped) problems.push('bị cắt bởi vùng chứa');
          if (info.covered) problems.push('bị phần tử khác che');
          if (problems.length) throw new Error(`${s.selector} ${problems.join(', ')}`);
        } else if (s.action === 'expectNoConsole') {
          const re = new RegExp(s.pattern || '.', 'i');
          const hits = consoleLines.filter((l) => (!s.level || l.type === s.level) && re.test(l.text));
          if (hits.length) throw new Error(`Có ${hits.length} dòng console${s.level ? ` mức ${s.level}` : ''}${s.pattern ? ` khớp /${s.pattern}/` : ''}: ${hits[0].text}`);
        } else if (s.action === 'wait') await page.waitForTimeout(Math.max(0, Math.min(3000, Number(s.ms) || 300)));
        else throw new Error('Unsupported browser action');
        steps.push({ name, status: 'passed', action: s.action, box, frame: await frame() });
      } catch (e) {
        steps.push({ name, status: 'failed', error: String(e.message || e).split('\n')[0], action: s.action, box, frame: await frame() });
        status = 'failed';
        if (!s.continueOnFailure) break;
      }
    }
  } catch (e) {
    status = 'error';
    steps.push({ name: 'load', status: 'error', error: String(e.message || e).split('\n')[0] });
  }
  fs.mkdirSync(cfg.outDir, { recursive: true });
  const shot = path.join(cfg.outDir, 'screenshot.png');
  if (cfg.capture !== false && steps.some((step) => step.action === 'open' && step.status === 'passed'))
    await page.screenshot({ path: shot, fullPage: false }).catch(() => {});
  let trace = null;
  if (tracing) { trace = path.join(cfg.outDir, 'trace.zip'); await context.tracing.stop({ path: trace }).catch(() => { trace = null; }); }
  await browser.close();
  forwarder.close();
  console.log('PRQ_RESULT ' + JSON.stringify({ status, steps, console: consoleLines, screenshot: shot, trace, viewport: [w, h], route: cfg.route }));
}
main().catch((e) => { console.log('PRQ_RESULT ' + JSON.stringify({ status: 'error', steps: [{ name: 'runner', status: 'error', error: String(e) }], console: [] })); });
