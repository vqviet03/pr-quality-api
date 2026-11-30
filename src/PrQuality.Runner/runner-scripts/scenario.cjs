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
  const context = await browser.newContext({ viewport: { width: w, height: h }, deviceScaleFactor: 1 });
  if (cfg.trace) await context.tracing.start({ screenshots: true, snapshots: true });
  const page = await context.newPage();
  const consoleLines = [];
  page.on('console', (m) => consoleLines.push({ type: m.type(), text: m.text() }));
  page.on('pageerror', (e) => consoleLines.push({ type: 'error', text: String(e) }));
  const steps = [];
  let status = 'passed';
  const base = `http://127.0.0.1:${port}`;
  try {
    await page.goto(base + (cfg.route || '/'), { waitUntil: 'networkidle', timeout: 15000 });
    for (const s of cfg.steps || []) {
      const name = s.name || `${s.action} ${s.selector || ''}`.trim();
      try {
        if (s.action === 'click') await page.click(s.selector, { timeout: 5000 });
        else if (s.action === 'fill') await page.fill(s.selector, s.value ?? '', { timeout: 5000 });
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
          if (hits.length) throw new Error(`Có ${hits.length} dòng console ${s.level || ''} khớp /${s.pattern}/: ${hits[0].text}`);
        } else if (s.action === 'wait') await page.waitForTimeout(s.ms || 300);
        steps.push({ name, status: 'passed' });
      } catch (e) {
        steps.push({ name, status: 'failed', error: String(e.message || e).split('\n')[0] });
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
  await page.screenshot({ path: shot, fullPage: false }).catch(() => {});
  let trace = null;
  if (cfg.trace) { trace = path.join(cfg.outDir, 'trace.zip'); await context.tracing.stop({ path: trace }).catch(() => { trace = null; }); }
  await browser.close();
  forwarder.close();
  console.log('PRQ_RESULT ' + JSON.stringify({ status, steps, console: consoleLines, screenshot: shot, trace, viewport: [w, h], route: cfg.route }));
}
main().catch((e) => { console.log('PRQ_RESULT ' + JSON.stringify({ status: 'error', steps: [{ name: 'runner', status: 'error', error: String(e) }], console: [] })); });
