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
  const [w, h] = cfg.viewport || [1280, 800];
  const browser = await chromium.launch();
  await new Promise((r) => forwarder.listen(0, '127.0.0.1', r));
  const port = forwarder.address().port;
  const context = await browser.newContext({ viewport: { width: w, height: h }, deviceScaleFactor: 2, serviceWorkers: 'block' });
  const page = await context.newPage();
  const consoleLines = new Map();
  const steps = [];
  let status = 'passed';
  const base = `http://127.0.0.1:${port}`;
  const recordConsole = (type, text, address) => {
    let path = null;
    if (address && URL.canParse(address, base)) {
      const url = new URL(address, base);
      if (url.origin === base) path = url.pathname;
    }
    const key = JSON.stringify([type, text, path]);
    const entry = consoleLines.get(key);
    if (entry) entry.count++;
    else consoleLines.set(key, { type, text, path, count: 1 });
  };
  const budget = Date.now() + 210_000;
  const remaining = (ms) => Math.max(1, Math.min(ms, budget - Date.now()));
  const navigationMs = Math.min(120_000, Math.max(5_000, cfg.evidence?.navigationTimeoutMs || 60_000));
  const dataMs = Math.min(120_000, Math.max(5_000, cfg.evidence?.dataTimeoutMs || 45_000));
  const pending = new Set();
  // What the page asked the network for and what came back: the evidence for "the page got no data" (a request with no mock,
  // one to a host the sandbox does not reach, an error status). Paths only, never query values or bodies.
  const network = [];
  const answered = new WeakSet(); // requests a mock (or the no-mock reply) answered: their response is not the app's
  const note = (entry) => { if (network.length < 200) network.push(entry); };
  page.on('response', (response) => {
    const request = response.request();
    if (answered.has(request) || !['fetch', 'xhr', 'document'].includes(request.resourceType())) return;
    const url = new URL(request.url());
    if (url.origin === base) note({ method: request.method(), url: url.origin + url.pathname, type: request.resourceType(), status: response.status(), outcome: 'app' });
  });
  page.on('requestfailed', (request) => {
    const url = new URL(request.url());
    if (url.origin === base) note({ method: request.method(), url: url.origin + url.pathname, type: request.resourceType(), status: null, outcome: 'failed', error: request.failure()?.errorText || null });
  });
  let lastActivity = Date.now();
  page.on('request', (request) => {
    if (['fetch', 'xhr', 'stylesheet', 'font'].includes(request.resourceType())) {
      pending.add(request);
      lastActivity = Date.now();
    }
  });
  const done = (request) => { if (pending.delete(request)) lastActivity = Date.now(); };
  page.on('response', (response) => {
    if (response.headers()['content-type']?.includes('text/event-stream')) done(response.request());
  });
  page.on('requestfinished', done);
  page.on('requestfailed', done);

  // Wait on this page, without replaying any clicks, writes or logins.
  const settle = async (timeout, selector, quietMs) => {
    const deadline = Date.now() + remaining(timeout);
    let stableSince = Date.now();
    let previous;
    let issue = 'empty';
    let reason = 'Giao diện chưa hiển thị nội dung.';
    while (Date.now() < deadline) {
      const view = await page.evaluate(() => {
        const visible = (node, withinViewport = true) => {
          const rect = node.getBoundingClientRect();
          const style = getComputedStyle(node);
          return rect.width > 0 && rect.height > 0 && (!withinViewport || (rect.bottom > 0 && rect.top < innerHeight)) &&
            style.visibility !== 'hidden' && style.display !== 'none';
        };
        const text = (document.body?.innerText || '').trim();
        const elements = document.querySelectorAll('img,canvas,svg,input,button,table,[role=list]');
        const busy = [...document.querySelectorAll('[aria-busy=true],[role=progressbar]:not([aria-valuenow]),[data-loading=true],[class*=skeleton i]')].some(node => visible(node));
        return {
          content: text.length > 0 || [...elements].some(node => visible(node)),
          loading: busy || /^(loading|đang tải)[\s.…]*$/i.test(text),
          key: JSON.stringify([text.slice(0, 24000), elements.length, document.documentElement.scrollWidth]),
        };
      });
      const target = !selector || await page.locator(selector).first().isVisible();
      if (previous !== view.key) { stableSince = Date.now(); previous = view.key; }
      const elapsed = Date.now() - Math.max(stableSince, lastActivity);
      if (view.content && !view.loading && target && (selector || pending.size === 0) && (selector ? Date.now() - stableSince : elapsed) >= quietMs) return null;
      issue = view.loading ? 'loading' : !target ? 'target_missing' : !view.content ? 'empty' : !selector && pending.size > 0 ? 'pending' : 'unstable';
      reason = view.loading ? 'Giao diện vẫn hiển thị trạng thái đang tải.' : !target ? 'Phần tử báo dữ liệu sẵn sàng chưa xuất hiện.' :
        !view.content ? 'Giao diện chưa hiển thị nội dung.' : !selector && pending.size > 0 ? 'Trang còn yêu cầu dữ liệu hoặc tài nguyên chưa hoàn tất.' : 'Nội dung vẫn đang thay đổi.';
      await page.waitForTimeout(Math.min(250, Math.max(1, deadline - Date.now())));
    }
    return { issue, reason };
  };
  // Frames for replaying the run to people: where each step acted (box) and how the page looked after it (small JPEG).
  let frames = 0;
  const frame = async () => {
    if (cfg.capture === false || cfg.evidence?.recordSteps === false || frames >= 12) return undefined;
    frames++;
    try { return (await page.screenshot({ type: 'jpeg', quality: 80, scale: 'css', timeout: remaining(4_000) })).toString('base64'); } catch { return undefined; }
  };
  const boxOf = async (selector) => {
    if (!selector) return undefined;
    try { const b = await page.locator(selector).first().boundingBox({ timeout: 1500 }); return b ? { x: b.x, y: b.y, w: b.width, h: b.height } : undefined; } catch { return undefined; }
  };
  const needsSelector = new Set(['click', 'fill', 'select', 'expectHidden', 'expectDownload', 'expectText', 'expectVisibleInViewport']);
  const routePath = url => url.pathname.replace(/\/$/, '') + url.search + url.hash;
  let tracing = false;
  const navigate = async (route, exact = true) => {
    if (typeof route !== 'string' || !route.startsWith('/') || route.startsWith('//') || route.includes('\\'))
      throw new Error('Invalid app route');
    const response = await page.goto(base + route, { waitUntil: 'domcontentloaded', timeout: remaining(navigationMs) });
    const actual = new URL(page.url());
    const expected = new URL(route, base);
    if (!response?.ok() || actual.origin !== base || (exact && routePath(actual) !== routePath(expected)))
      throw new Error(`Không mở được đúng trang ${route} (${response?.status() ?? 'không phản hồi'})`);
  };
  try {
    const mocks = cfg.mocks || [];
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
          answered.add(request);
          note({ method, url: url.origin + url.pathname, type: request.resourceType(), status, outcome: 'mock', mock: mock.id, scenario: scenario?.name || null });
          if (mock.delayMs > 0) await new Promise((resolve) => setTimeout(resolve, Math.min(mock.delayMs, 3000)));
          return route.fulfill({ status, headers: { ...(mock.headers || {}), ...cors },
            contentType: /^\s*[\[{]/.test(body) ? 'application/json' : 'text/plain', body });
        }
        if (url.origin === cfg.mockOrigin) {
          answered.add(request);
          note({ method, url: url.origin + url.pathname, type: request.resourceType(), status: 404, outcome: 'no_mock' });
          return route.fulfill({ status: 404, headers: cors, json: { error: 'no_mock', path: url.pathname } });
        }
      }
      if (url.origin === base) return route.continue();
      // Outside the app and its mocks: not reachable from the sandbox.
      note({ method: request.method(), url: url.origin + url.pathname, type: request.resourceType(), status: null, outcome: 'blocked' });
      return route.abort();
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
          if (step.action === 'fill') await page.fill(step.selector, step.value ?? '', { timeout: remaining(12_000) });
          else if (step.action === 'click') await page.click(step.selector, { timeout: remaining(12_000) });
          else throw new Error('Unsupported login action');
        }
        phase = 'xác nhận vai trò';
        await page.locator(cfg.role.verifySelector).filter({ hasText: cfg.role.verifyText }).first()
          .waitFor({ state: 'visible', timeout: remaining(12_000) });
        steps.push({ name: 'Xác nhận vai trò thử nghiệm', status: 'passed' });
      } catch {
        // Do not log login step content, which can contain test credentials.
        throw new Error(`Không xác nhận được phiên đăng nhập của tài khoản thử nghiệm (${phase})`);
      }
    }
    page.on('console', (m) => recordConsole(m.type(), m.text(), m.location().url));
    page.on('pageerror', (e) => recordConsole('error', String(e), page.url()));
    await navigate(cfg.route || '/');
    if (cfg.role)
      await page.locator(cfg.role.verifySelector).filter({ hasText: cfg.role.verifyText }).first()
        .waitFor({ state: 'visible', timeout: remaining(12_000) });
    if (cfg.trace) {
      await context.tracing.start({ screenshots: true, snapshots: true });
      tracing = true;
    }
    const initialLoading = cfg.evidence && cfg.evidence.recordSteps ? await settle(Math.min(dataMs, 5_000), null, 400) : null;
    steps.push({ name: `open ${cfg.route || '/'}`, status: 'passed', action: 'open', frame: initialLoading ? undefined : await frame() });
    for (const s of cfg.steps || []) {
      const name = s.name || `${s.action} ${s.selector || ''}`.trim();
      let box = await boxOf(s.selector);
      try {
        if (needsSelector.has(s.action) && (typeof s.selector !== 'string' || !s.selector.trim()))
          throw new Error(`Bước ${s.action} cần selector.`);
        if (s.action === 'click') await page.click(s.selector, { timeout: remaining(12_000) });
        else if (s.action === 'fill') await page.fill(s.selector, s.value ?? '', { timeout: remaining(12_000) });
        else if (s.action === 'select') await page.selectOption(s.selector, s.value, { timeout: remaining(12_000) });
        else if (s.action === 'expectHidden') await page.locator(s.selector).waitFor({ state: 'hidden', timeout: remaining(12_000) });
        else if (s.action === 'expectDownload') {
          const [download] = await Promise.all([
            page.waitForEvent('download', { timeout: remaining(12_000) }),
            page.click(s.selector, { timeout: remaining(12_000) }),
          ]);
          if (await download.failure()) throw new Error('Không tải được tệp');
          if (s.text && !download.suggestedFilename().includes(s.text)) throw new Error('Tên tệp tải về không khớp');
        }
        else if (s.action === 'expectText') {
          const literal = String(s.text || '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
          const target = page.locator(s.selector);
          try {
            await target.filter({ hasText: new RegExp(literal) }).first().waitFor({ state: 'visible', timeout: remaining(dataMs) });
          } catch (error) {
            if (error.name !== 'TimeoutError') throw error;
            const actual = await target.first().textContent({ timeout: remaining(500) }).catch(() => null);
            throw new Error(`Không thấy "${s.text}" trong ${s.selector}. Nội dung thấy được: ${actual?.trim().slice(0, 500) || 'không có'}`);
          }
        } else if (s.action === 'expectVisibleInViewport') {
          const el = page.locator(s.selector).first();
          await el.waitFor({ state: 'visible', timeout: remaining(12_000) });
          const bounds = await el.boundingBox({ timeout: remaining(3_000) });
          const vw = page.viewportSize().width;
          const vh = page.viewportSize().height;
          if (!s.initialViewport && bounds && bounds.x >= 0 && bounds.x + bounds.width <= vw + 0.5 &&
              (bounds.y < 0 || bounds.y + bounds.height > vh + 0.5)) {
            await el.evaluate(target => target.scrollIntoView({ block: 'center', inline: 'nearest', behavior: 'instant' }));
          }
          box = await boxOf(s.selector);
          const info = await el.evaluate(e => {
            const r = e.getBoundingClientRect();
            const left = Math.max(0, r.left);
            const right = Math.min(innerWidth, r.right);
            const top = Math.max(0, r.top);
            const bottom = Math.min(innerHeight, r.bottom);
            const outside = bottom <= top || right <= left;
            const hit = outside ? null : document.elementFromPoint((left + right) / 2, (top + bottom) / 2);
            let clipped = false;
            for (let p = e.parentElement; p; p = p.parentElement) {
              if (getComputedStyle(p).overflowX !== 'visible') {
                const pr = p.getBoundingClientRect();
                if (r.right > pr.right + 0.5 || r.left < pr.left - 0.5) clipped = true;
              }
            }
            return { outside, covered: hit !== null && hit !== e && !e.contains(hit), clipped };
          });
          const problems = [];
          if (!box || box.x < 0 || box.x + box.w > vw + 0.5 || info.outside ||
              (s.initialViewport && (box.y < 0 || box.y + box.h > vh + 0.5)))
            problems.push('nằm ngoài viewport');
          if (info.clipped) problems.push('bị cắt bởi vùng chứa');
          if (info.covered) problems.push('bị phần tử khác che');
          if (problems.length) throw new Error(`${s.selector} ${problems.join(', ')}`);
        } else if (s.action === 'expectNoConsole') {
          const re = new RegExp(s.pattern || '.', 'i');
          const hits = [...consoleLines.values()].filter((l) => (!s.level || l.type === s.level) && re.test(l.text));
          const count = hits.reduce((sum, hit) => sum + hit.count, 0);
          if (count) throw new Error(`Có ${count} dòng console${s.level ? ` mức ${s.level}` : ''}${s.pattern ? ` khớp /${s.pattern}/` : ''}: ${hits[0].text}`);
        } else if (s.action === 'wait') await page.waitForTimeout(Math.max(0, Math.min(10_000, Number(s.ms) || 300)));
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
  let captureError = null;
  let captureIssue = null;
  let firstRoute;
  let captureScope = null;
  let detailScope = null;
  const uiAssertions = new Set(['expectText', 'expectHidden', 'expectVisibleInViewport']);
  const failedSteps = steps.filter(step => step.status === 'failed');
  const failedUiAssertion = failedSteps.some(step => uiAssertions.has(step.action));
  const routeNow = () => {
    const url = new URL(page.url());
    return url.origin === base ? url.pathname + url.search + url.hash : null;
  };
  if (cfg.capture !== false && steps.some((step) => step.action === 'open' && step.status === 'passed')) {
    try {
      const ready = cfg.evidence?.readySelector || null;
      const capturePage = failedUiAssertion && ready && !await page.locator(ready).first().isVisible();
      const readiness = cfg.evidence ? await settle(dataMs, capturePage ? null : ready, 800) : null;
      captureError = readiness?.reason ?? null;
      captureIssue = readiness?.issue ?? null;
      const current = routeNow();
      const expected = cfg.evidence?.expectedRoute;
      if (current && expected && routePath(new URL(current, base)) !== routePath(new URL(expected, base))) {
        captureIssue = 'wrong_route';
        captureError = `Trang cần chụp là ${expected}, nhưng đang ở ${current}.`;
      }
      if (!captureError && failedUiAssertion && network.some(entry => entry.outcome === 'no_mock')) {
        captureIssue = 'no_mock';
        captureError = 'Thiếu dữ liệu giả lập cần thiết để kiểm tra giao diện.';
      }
      if (!captureError) {
        if (!current) throw new Error("Ảnh không thuộc ứng dụng đang kiểm thử.");
        const selector = cfg.evidence?.captureSelector || (!capturePage && ready);
        const target = selector ? page.locator(selector).first() : null;
        if (target && await target.isVisible())
          await target.scrollIntoViewIfNeeded({ timeout: remaining(5_000) }).catch(() => {});
        const options = { type: 'png', animations: 'disabled', timeout: remaining(8_000) };
        const size = await page.evaluate(() => ({
          width: Math.max(innerWidth, document.documentElement.scrollWidth, document.body?.scrollWidth || 0),
          height: Math.max(innerHeight, document.documentElement.scrollHeight, document.body?.scrollHeight || 0),
        }));
        const maxBytes = 3_500_000;
        const detail = await page.screenshot(options).catch(() => null);
        const overviewScale = Math.min(1, 7800 / Math.max(size.width, size.height), Math.sqrt(12_000_000 / (size.width * size.height)));
        const full = async () => {
          if (overviewScale === 1) {
            if (size.width * size.height * 4 <= 12_000_000 && Math.max(size.width, size.height) * 2 <= 7800) {
              const sharp = await page.screenshot({ ...options, fullPage: true });
              if (sharp.length <= maxBytes) return sharp;
            }
            const png = await page.screenshot({ ...options, fullPage: true, scale: 'css' });
            if (png.length <= maxBytes) return png;
          }
          const cdp = await context.newCDPSession(page);
          try {
            // Bound the encoded overview while keeping the entire document in frame.
            const scale = overviewScale < 1 ? overviewScale : 0.75;
            for (const ratio of [scale, scale * 0.6]) {
              const screenshot = await cdp.send('Page.captureScreenshot', {
                format: 'png', captureBeyondViewport: true, clip: { x: 0, y: 0, ...size, scale: ratio },
              });
              const png = Buffer.from(screenshot.data, 'base64');
              if (png.length <= maxBytes) return png;
            }
            return null;
          } finally {
            await cdp.detach();
          }
        };
        const detailFits = detail && detail.length <= maxBytes;
        const fitsViewport = size.width <= w && size.height <= h;
        const overview = fitsViewport && detailFits ? detail : await full().catch(() => null);
        const primary = overview || (detailFits ? detail : await page.screenshot({ ...options, scale: 'css' }));
        if (primary.length > maxBytes) throw new Error('Ảnh vượt dung lượng cho phép.');
        fs.writeFileSync(path.join(cfg.outDir, 'screenshot.png'), primary);
        captureScope = overview ? 'full_page' : 'viewport';
        if (overview && (!fitsViewport || cfg.evidence?.captureSelector)) {
          const focus = cfg.evidence?.captureSelector && target && await target.isVisible()
            ? await target.boundingBox({ timeout: remaining(1_000) }).catch(() => null) : null;
          // A small lossless crop survives provider-side resizing better than a wide desktop image.
          const crop = focus && focus.width <= 750 && focus.height <= 750
            ? await target.screenshot({ ...options, timeout: remaining(3_000) }).catch(() => null) : null;
          if (crop && crop.length <= maxBytes) {
            detailScope = 'target';
            fs.writeFileSync(path.join(cfg.outDir, 'screenshot-detail.png'), crop);
          } else if (!fitsViewport && detailFits) {
            detailScope = 'viewport';
            fs.writeFileSync(path.join(cfg.outDir, 'screenshot-detail.png'), detail);
          }
        }
        firstRoute = current;
      }
    } catch (e) {
      captureIssue ??= 'target_capture';
      captureError = String(e.message || e).split('\n')[0];
    }
  }
  const unreliablePage = ['wrong_route', 'loading', 'empty', 'pending', 'unstable', 'no_mock'];
  if (failedUiAssertion && failedSteps.every(step => uiAssertions.has(step.action)) && unreliablePage.includes(captureIssue)) {
    status = 'error';
    for (const step of failedSteps) step.status = 'unverified';
    steps.push({ name: 'Xác nhận trạng thái trang', status: 'error', error: captureError });
  }
  let trace = null;
  if (tracing) {
    if (status !== 'passed' || captureError || !cfg.evidence || cfg.evidence.keepTraceOnSuccess)
      trace = path.join(cfg.outDir, 'trace.zip');
    await context.tracing.stop(trace ? { path: trace } : {}).catch(() => { trace = null; });
  }
  const pageRoute = firstRoute || routeNow();
  // What a person would see now: the title and the visible text (the start of it), to tell a blank or error page from a real one.
  let pageInfo = null;
  try {
    pageInfo = await page.evaluate(() => ({ title: document.title, text: (document.body?.innerText || '').trim().slice(0, 2000), elements: document.querySelectorAll('body *').length,
      controls: [...document.querySelectorAll('a[href],button,[role=tab]')].filter(el => el.getClientRects().length > 0)
        .slice(0, 25).map(el => ({ tag: el.tagName.toLowerCase(), text: (el.textContent || '').trim().slice(0, 100),
          id: el.id.slice(0, 100) || undefined, testId: el.getAttribute('data-testid')?.slice(0, 100), href: el.getAttribute('href')?.split(/[?#]/)[0]?.slice(0, 160) })) }));
  } catch { /* the page is gone */ }
  await browser.close();
  forwarder.close();
  console.log('PRQ_RESULT ' + JSON.stringify({ status, steps, console: [...consoleLines.values()], captureError, captureIssue, captureScope, detailScope, trace, viewport: [w, h], route: cfg.route, capturedRoute: pageRoute, network, page: pageInfo }));
}
main().catch((e) => { console.log('PRQ_RESULT ' + JSON.stringify({ status: 'error', steps: [{ name: 'runner', status: 'error', error: String(e) }], console: [] })); });
