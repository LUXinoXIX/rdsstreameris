// Automatický test RemoteApp cez prehliadač (beží v GitHub Actions na Windows runneri).
// Prihlási sa do portálu, otvorí Poznámkový blok, napíše text a uloží screenshoty do OUT_DIR.
// Meno a heslo testovacieho účtu prichádzajú z premenných prostredia (náhodné heslo vytvorené pri behu).
import { chromium } from 'playwright';
import fs from 'node:fs';
import path from 'node:path';

const base = process.env.PORTAL_URL ?? 'http://127.0.0.1:5080';
const user = process.env.TEST_USER;
const pass = process.env.TEST_PASS;
const out = process.env.OUT_DIR ?? 'e2e-out';
fs.mkdirSync(out, { recursive: true });

const log = [];
const note = (m) => { const l = `${new Date().toISOString()} ${m}`; console.log(l); log.push(l); };

const browser = await chromium.launch();
const page = await (await browser.newContext({ viewport: { width: 1280, height: 800 } })).newPage();
page.on('console', (m) => note(`console.${m.type()}: ${m.text()}`));
let ok = false;
try {
  await page.goto(`${base}/login`);
  await page.fill('input[autocomplete=username]', user);
  await page.fill('input[type=password]', pass);
  await page.click('button.primary');
  await page.waitForURL(`${base}/`, { timeout: 30000 });
  note('prihlásený');

  await page.goto(`${base}/app/notepad`);
  for (const s of [5, 10, 20]) {
    await page.waitForTimeout(s === 5 ? 5000 : (s === 10 ? 5000 : 10000));
    await page.screenshot({ path: path.join(out, `01-po-${s}s.png`) });
    note(`stav po ${s}s: ${await page.getAttribute('.dot', 'class').catch(() => '?')}, overlay: ${await page.locator('.overlay').count() ? await page.locator('.overlay').innerText() : 'žiadny'}`);
  }
  await page.mouse.click(640, 420);
  await page.keyboard.type('Ahoj z automatickeho testu 123');
  await page.keyboard.press('Enter');
  await page.keyboard.type('Druhy riadok');
  await page.waitForTimeout(3000);
  await page.screenshot({ path: path.join(out, '02-po-pisani.png') });

  // podiel nečiernych pixelov na plátne – hrubá kontrola, či sa okno vykreslilo
  const stats = await page.evaluate(() => {
    const cs = [...document.querySelectorAll('canvas')];
    let total = 0, lit = 0;
    for (const c of cs) {
      if (!c.width || !c.height) continue;
      const d = c.getContext('2d')?.getImageData(0, 0, c.width, c.height).data;
      if (!d) continue;
      for (let i = 0; i < d.length; i += 16) { total++; if (d[i] + d[i + 1] + d[i + 2] > 30) lit++; }
    }
    return { canvases: cs.length, total, lit };
  });
  note(`plátno: ${JSON.stringify(stats)}, nečierne ${(100 * stats.lit / Math.max(1, stats.total)).toFixed(1)} %`);
  ok = true;
} catch (e) {
  note(`CHYBA: ${e?.stack ?? e}`);
  await page.screenshot({ path: path.join(out, '99-chyba.png') }).catch(() => {});
} finally {
  fs.writeFileSync(path.join(out, 'priebeh.txt'), log.join('\n'), 'utf8');
  await browser.close();
}
process.exit(ok ? 0 : 1);
