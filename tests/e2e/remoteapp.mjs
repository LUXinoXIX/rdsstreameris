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

// Malý JPEG aj do výpisu (base64 medzi značkami) – artefakty nemusia byť dostupné každému, kto výsledok číta.
async function shot(page, name) {
  name = (process.env.SHOT_PREFIX ?? '') + name;
  await page.screenshot({ path: path.join(out, `${name}.png`) });
  const jpg = await page.screenshot({ type: 'jpeg', quality: 45, scale: 'css' });
  console.log(`===IMG ${name} ${jpg.toString('base64')} IMG===`);
}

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

  // druhá aplikácia pre test viacerých kariet (Mapa znakov – klasická aplikácia s jedným oknom)
  {
    const apps = await (await page.request.get(`${base}/api/admin/apps`)).json();
    const groups = apps.find((a) => a.id === 'notepad')?.allowedGroups ?? [];
    const r = await page.request.put(`${base}/api/admin/apps/charmap`, {
      headers: { 'X-RSX': '1' },
      data: { name: 'Mapa znakov', exePath: 'C:\\Windows\\System32\\charmap.exe', allowedGroups: groups, enabled: true },
    });
    note(`druhá aplikácia: ${r.status()} ${(await r.text()).slice(0, 200)}`);
  }

  await page.goto(`${base}/app/notepad`);
  // prvé prihlásenie na čerstvom stroji trvá (Preparing Windows), preto dlhšie čakanie
  let prev = 0;
  for (const s of [15, 35, 60]) {
    await page.waitForTimeout((s - prev) * 1000); prev = s;
    await shot(page, `01-po-${s}s`);
    note(`stav po ${s}s: ${await page.getAttribute('.dot', 'class').catch(() => '?')}, overlay: ${await page.locator('.overlay').count() ? await page.locator('.overlay').innerText() : 'žiadny'}`);
  }
  await page.mouse.click(640, 420);
  await page.keyboard.type('Ahoj z automatickeho testu 123');
  await page.keyboard.press('Enter');
  await page.keyboard.type('Druhy riadok');
  // slovenská diakritika (keyboard.type by ju vložil bez klávesových udalostí)
  await page.keyboard.press('Enter');
  // Playwright tieto klávesy nepozná – pošleme skutočné (trusted) udalosti ako slovenská klávesnica cez CDP
  const cdp = await page.context().newCDPSession(page);
  const sk = { 'ľ': ['Digit2', 50], 'š': ['Digit3', 51], 'č': ['Digit4', 52], 'ť': ['Digit5', 53], 'ž': ['Digit6', 54],
    'ý': ['Digit7', 55], 'á': ['Digit8', 56], 'í': ['Digit9', 57], 'é': ['Digit0', 48], 'ú': ['BracketLeft', 219],
    'ä': ['BracketRight', 221], 'ô': ['Semicolon', 186], 'ň': ['Backslash', 220] };
  for (const ch of 'ľščťžýáíéúäôň') {
    const [code, vk] = sk[ch];
    await cdp.send('Input.dispatchKeyEvent', { type: 'keyDown', key: ch, code, windowsVirtualKeyCode: vk, text: ch, unmodifiedText: ch });
    await cdp.send('Input.dispatchKeyEvent', { type: 'keyUp', key: ch, code, windowsVirtualKeyCode: vk });
    await page.waitForTimeout(40);
  }
  await page.waitForTimeout(3000);
  await shot(page, '02-po-pisani');

  const statsNow = async () => page.evaluate(() => {
    const cs = [...document.querySelectorAll('canvas')];
    let total = 0, lit = 0;
    for (const c of cs) {
      // maska okien ostatných aplikácií je väčšinou priehľadná – do merania obrazu nepatrí
      if (!c.width || !c.height || c.classList.contains('window-mask')) continue;
      const d = c.getContext('2d')?.getImageData(0, 0, c.width, c.height).data;
      if (!d) continue;
      for (let i = 0; i < d.length; i += 16) { total++; if (d[i] + d[i + 1] + d[i + 2] > 30) lit++; }
    }
    return `${(100 * lit / Math.max(1, total)).toFixed(1)} % nečiernych`;
  });
  const state = async (p = page) => {
    const st = await p.locator('.session-status').innerText().catch(() => '?');
    const ov = await p.locator('.overlay').count() ? (await p.locator('.overlay').innerText()).replace(/\s+/g, ' ') : 'žiadny';
    const chips = await p.locator('.window-chip').allInnerTexts().catch(() => []);
    const activeChip = await p.locator('.window-chip.active').allInnerTexts().catch(() => []);
    const ctl = await p.locator('.session-bar button').allInnerTexts().catch(() => []);
    const own = await p.locator('.session-bar').getAttribute('data-windows').catch(() => '?');
    return `stav: ${st}, overlay: ${ov}, hlavné okná: [${own}], okná v lište: [${chips.join(' | ')}], aktívne: [${activeChip.join(' | ')}], tlačidlá: [${ctl.join(' | ')}]`;
  };
  const step = async (name, fn, wait = 3000) => {
    note(`--- krok ${name}`);
    try { await fn(); } catch (e) { note(`krok ${name} zlyhal: ${e?.message ?? e}`); }
    await page.waitForTimeout(wait);
    await shot(page, name);
    note(`${name}: ${await state()}, plátno ${await statsNow()}`);
  };
  note(`plátno po písaní: ${await statsNow()}`);

  // zmena veľkosti okna prehliadača (zmenší a zväčší plochu relácie)
  await step('03-mensie-okno', () => page.setViewportSize({ width: 1000, height: 650 }), 5000);
  await step('04-vacsie-okno', () => page.setViewportSize({ width: 1280, height: 800 }), 5000);
  // rýchle zmeny veľkosti ako pri prechode na celú obrazovku a späť – obraz sa má na konci prekresliť celý
  await step('04b-ako-cela-obrazovka', async () => {
    for (const [w, h] of [[1280, 760], [1366, 768], [1366, 740], [1280, 800]]) { await page.setViewportSize({ width: w, height: h }); await page.waitForTimeout(80); }
  }, 5000);
  // dialóg aplikácie (Otvoriť súbor) a jeho zatvorenie
  await step('05-dialog-otvorit', () => page.keyboard.press('Control+o'), 5000);
  await step('06-dialog-zavrety', () => page.keyboard.press('Escape'), 3000);
  // maximalizácia a obnovenie tlačidlami v lište portálu
  // zmena veľkosti okna aplikácie (ako ťahanie okraja): Alt+Space → Veľkosť → šípky; snímky počas a po
  const resizeWindow = async (p, name) => {
    await p.keyboard.press('Alt+Space'); await p.waitForTimeout(600); await p.keyboard.press('s'); await p.waitForTimeout(400);
    for (let i = 0; i < 25; i++) { await p.keyboard.press('ArrowRight'); if (i % 2) await p.keyboard.press('ArrowDown'); await p.waitForTimeout(30); }
    await shot(p, `${name}-pocas`);
    await p.keyboard.press('Enter');
    await p.waitForTimeout(2500);
    await shot(p, `${name}-po`);
  };
  const barButton = (text) => page.locator('.session-bar button', { hasText: text }).first();
  await step('07-maximalizovane', () => barButton('Maximalizovať').click({ timeout: 5000 }), 4000);
  // maximalizované okno a zväčšenie plochy (ako prechod na celú obrazovku) – okno má vyplniť novú plochu
  await step('07b-maximalizovane-vacsia-plocha', () => page.setViewportSize({ width: 1600, height: 1000 }), 7000);
  const fullStats = await statsNow();
  note(`maximalizované po zväčšení plochy: ${fullStats} => ${parseFloat(fullStats) > 90 ? 'OK – okno vyplnilo plochu' : 'CHYBA – okno nevyplnilo novú plochu'}`);
  await step('07c-spat-mensia-plocha', () => page.setViewportSize({ width: 1280, height: 800 }), 7000);
  // úzke okno: horná lišta sa nesmie orezať (tlačidlá ostanú ako ikony)
  await step('07d-uzke-okno', () => page.setViewportSize({ width: 700, height: 800 }), 3000);
  const barFit = await page.evaluate(() => { const b = document.querySelector('.session-bar'); return b ? `${b.scrollWidth}/${b.clientWidth}` : '?'; });
  const [bw, bc] = barFit.split('/').map(Number);
  note(`lišta v úzkom okne: ${barFit} => ${bw <= bc + 1 ? 'OK – lišta sa zmestí' : 'CHYBA – lišta je orezaná'}`);
  await step('07e-spat-sirsie', () => page.setViewportSize({ width: 1280, height: 800 }), 5000);
  await step('08-obnovene', () => barButton('Obnoviť veľkosť').click({ timeout: 5000 }), 4000);
  await page.mouse.click(640, 420);
  await resizeWindow(page, '08b-zmena-velkosti-okna');
  note(`po zmene veľkosti okna aplikácie: ${await state()}, plátno ${await statsNow()}`);
  // minimalizácia tlačidlom v lište – má sa ukázať „Minimalizované“ s tlačidlom Obnoviť
  await step('09-minimalizovane-lista', () => barButton('Minimalizovať').click({ timeout: 5000 }), 4000);
  const minOverlay = await page.locator('.overlay', { hasText: 'Minimalizované' }).count();
  note(`po minimalizácii: ${minOverlay ? 'OK – prekrytie Minimalizované' : 'CHYBA – prekrytie Minimalizované chýba'}`);
  await step('10-obnovene-z-minimalizacie', () => page.locator('.overlay button', { hasText: 'Obnoviť' }).first().click({ timeout: 5000 }), 4000);
  // druhá karta s inou aplikáciou – beží v tom istom RDP spojení, každá karta má ukázať len svoje okná
  const page2 = await page.context().newPage();
  page2.on('console', (m) => note(`karta2 console.${m.type()}: ${m.text()}`));
  await page2.goto(`${base}/app/charmap`);
  await page2.waitForTimeout(25000);
  await shot(page2, '11-druha-karta');
  note(`druhá karta: ${await state(page2)}`);
  // presúvanie okna v druhej karte – v pozadí sa nesmie ukázať Poznámkový blok z prvej karty
  const masked = async () => page2.evaluate(() => {
    // podiel viditeľných (nečiernych) pixelov po zakrytí maskou: vykreslíme obraz a masku do jedného plátna
    const cs = [...document.querySelectorAll('.display canvas')];
    const display = cs.filter((c) => !c.classList.contains('window-mask')).sort((a, b) => b.width * b.height - a.width * a.height)[0];
    const mask = document.querySelector('.display canvas.window-mask');
    if (!display) return -1;
    const o = document.createElement('canvas'); o.width = display.width; o.height = display.height;
    const g = o.getContext('2d'); g.drawImage(display, 0, 0); if (mask) g.drawImage(mask, 0, 0);
    const d = g.getImageData(0, 0, o.width, o.height).data; let t = 0, l = 0;
    for (let i = 0; i < d.length; i += 16) { t++; if (d[i] + d[i + 1] + d[i + 2] > 30) l++; }
    return Math.round(1000 * l / Math.max(1, t)) / 10;
  });
  await page2.bringToFront();
  await page2.waitForTimeout(1500);
  const before = await masked();
  await page2.keyboard.press('Alt+Space'); await page2.waitForTimeout(600); await page2.keyboard.press('m'); await page2.waitForTimeout(400);
  let worst = before;
  for (let i = 0; i < 30; i++) {
    await page2.keyboard.press('ArrowRight'); await page2.keyboard.press('ArrowDown');
    if (i % 5 === 4) { worst = Math.max(worst, await masked()); }
  }
  await shot(page2, '11b-presuvanie-okna');
  await page2.keyboard.press('Enter');
  await page2.waitForTimeout(1500);
  const after = await masked();
  await resizeWindow(page2, '11c-zmena-velkosti-druha-karta');
  // posúvanie mriežky znakov (klasický Win32 ovládací prvok – server posiela posun obsahu)
  const geom2 = JSON.parse((await page2.locator('.session-bar').getAttribute('data-geom')) || '[]');
  if (geom2[0]) await page2.mouse.click(geom2[0][0] + 60, geom2[0][1] + 112); // bunka v mriežke znakov
  note(`okno Mapy znakov na obrazovke: ${JSON.stringify(geom2)}`);
  await page2.waitForTimeout(1500);
  const beforeScroll = await masked();
  for (let i = 0; i < 4; i++) { await page2.keyboard.press('PageDown'); await page2.waitForTimeout(250); }
  await page2.waitForTimeout(1500);
  await shot(page2, '11d-mriezka-posunuta');
  // posun obsahu nesmie zmazať obraz okolo posúvanej oblasti (myš sa medzitým nehýbe, nič iné sa neprekreslí)
  const afterScroll = await masked();
  note(`obraz okolo posúvanej mriežky: pred ${beforeScroll} %, po posune ${afterScroll} % viditeľného => ${afterScroll >= beforeScroll - 5 ? 'OK – okolie ostalo nakreslené' : 'CHYBA – okolie po posune očernelo'}`);
  for (let i = 0; i < 4; i++) { await page2.keyboard.press('PageUp'); await page2.waitForTimeout(250); }
  await page2.waitForTimeout(1500);
  await shot(page2, '11e-mriezka-spat');
  note(`zmena veľkosti okna v druhej karte: viditeľné ${await masked()} %`);
  note(`presúvanie okna v druhej karte: pred ${before} %, najviac počas ${worst} %, po ${after} % viditeľného => ${worst <= Math.max(before, after) + 8 ? 'OK – pozadie ostalo zakryté' : 'CHYBA – počas presúvania vidno inú aplikáciu'}`);
  await page.bringToFront();
  await page.waitForTimeout(3000);
  await shot(page, '12-prva-karta-po-druhej');
  note(`prvá karta po otvorení druhej: ${await state()}`);
  // písanie v prvej karte má ísť do Poznámkového bloku, nie do Mapy znakov
  await page.mouse.click(640, 420);
  await page.keyboard.type(' a tretia');
  await page.waitForTimeout(2000);
  await shot(page, '12b-pisanie-prva-karta');
  // rýchle posúvanie veľkej plochy (overenie JPEG pre živé oblasti a ostrého PNG po upokojení)
  await page.bringToFront();
  await page.mouse.click(640, 420);
  for (let i = 1; i <= 45; i++) await page.keyboard.type(`riadok ${i} – test posúvania obrazu\n`, { delay: 0 });
  await page.keyboard.press('Control+Home');
  for (let i = 0; i < 8; i++) { await page.keyboard.press('PageDown'); await page.waitForTimeout(120); }
  for (let i = 0; i < 8; i++) { await page.keyboard.press('PageUp'); await page.waitForTimeout(120); }
  await page.waitForTimeout(150);
  await shot(page, '12c-pocas-posuvania');
  await page.waitForTimeout(2500);
  await shot(page, '12d-po-posuvani');
  note(`po posúvaní: ${await state()}, plátno ${await statsNow()}`);
  // odozva: čas od klávesy / kolieska myši po zmenu obrazu v prehliadači (ms)
  const waitChange = (p) => p.evaluate(() => new Promise((resolve) => {
    const c = [...document.querySelectorAll('.display canvas')].filter((x) => !x.classList.contains('window-mask'))
      .sort((a, b) => b.width * b.height - a.width * a.height)[0];
    const g = c?.getContext('2d');
    if (!g) { resolve(-1); return; }
    const hash = () => { const d = g.getImageData(0, 0, c.width, c.height).data; let h = 0; for (let i = 0; i < d.length; i += 64) h = (h * 31 + d[i] + d[i + 1] * 7 + d[i + 2] * 13) | 0; return h; };
    const h0 = hash(); const t0 = Date.now();
    const tick = () => { if (hash() !== h0) resolve(Date.now()); else if (Date.now() - t0 > 3000) resolve(-1); else requestAnimationFrame(tick); };
    requestAnimationFrame(tick);
  }));
  const measure = async (p, label, act, n = 8) => {
    const res = [];
    for (let i = 0; i < n; i++) {
      const waiter = waitChange(p);
      await p.waitForTimeout(50);
      const t = Date.now();
      await act(i);
      const at = await waiter;
      res.push(at > 0 ? at - t : 9999);
      await p.waitForTimeout(300);
    }
    res.sort((a, b) => a - b);
    note(`odozva ${label}: medián ${res[Math.floor(res.length / 2)]} ms, najhoršia ${res[res.length - 1]} ms (${res.join(', ')})`);
  };
  await page.mouse.click(640, 420);
  await page.keyboard.press('Control+End');
  await page.waitForTimeout(1000);
  await measure(page, 'PageUp/PageDown', (i) => page.keyboard.press(i % 2 ? 'PageDown' : 'PageUp'));
  await page.mouse.move(640, 420);
  await measure(page, 'koliesko myši', (i) => page.mouse.wheel(0, i % 2 ? 300 : -300));
  await measure(page, 'šípka (kurzor)', (i) => page.keyboard.press(i % 2 ? 'ArrowDown' : 'ArrowUp'));
  // plynulosť: rýchle posúvanie kolieskom 3 s – koľko snímok za sekundu prehliadač dostane
  const syncs0 = await page.evaluate(() => window.__rsxSyncs ?? 0);
  const fpsT0 = Date.now();
  const fps = await (async () => {
    const counter = page.evaluate(() => new Promise((resolve) => {
      const c = [...document.querySelectorAll('.display canvas')].filter((x) => !x.classList.contains('window-mask'))
        .sort((a, b) => b.width * b.height - a.width * a.height)[0];
      const g = c.getContext('2d'); let last = 0, changes = 0; const t0 = performance.now();
      const tick = () => {
        const d = g.getImageData(0, 0, c.width, c.height).data; let h = 0; for (let i = 0; i < d.length; i += 64) h = (h * 31 + d[i]) | 0;
        if (h !== last) { changes++; last = h; }
        if (performance.now() - t0 < 3000) requestAnimationFrame(tick); else resolve(changes / 3);
      };
      requestAnimationFrame(tick);
    }));
    for (let i = 0; i < 60; i++) { await page.mouse.wheel(0, i % 20 < 10 ? 120 : -120); await page.waitForTimeout(45); }
    return counter;
  })();
  const syncs1 = await page.evaluate(() => window.__rsxSyncs ?? 0);
  note(`plynulosť pri posúvaní kolieskom: ${Number(fps).toFixed(1)} zmien obrazu/s, ${((syncs1 - syncs0) * 1000 / (Date.now() - fpsT0)).toFixed(1)} snímok/s zo servera`);

  // zatvorenie aplikácie (Alt+F4, neuložiť) – očakávame „Aplikácia bola ukončená“, nie chybu
  await page.bringToFront();
  await page.mouse.click(640, 420);
  await step('13-zatvaranie', () => page.keyboard.press('Alt+F4'), 3000);
  await step('14-neulozit', () => page.keyboard.press('Alt+n'), 15000);
  await page.waitForTimeout(15000);
  await shot(page, '15-po-zatvoreni');
  const ended = await page.locator('.overlay', { hasText: 'Aplikácia bola ukončená' }).count();
  note(`po zatvorení aplikácie: ${await state()} => ${ended ? 'OK – čisté ukončenie' : 'CHYBA – neukázalo sa čisté ukončenie'}`);
  // druhá karta (Mapa znakov) má po zatvorení Poznámkového bloku bežať ďalej
  await page2.bringToFront();
  await page2.waitForTimeout(2000);
  await shot(page2, '15b-druha-karta-po-zatvoreni-prvej');
  note(`druhá karta po zatvorení prvej aplikácie: ${await state(page2)}`);
  await page2.close();
  await page.bringToFront();

  // znova spustiť a otestovať minimalizáciu
  const again = page.locator('button', { hasText: 'Spustiť znova' });
  if (await again.count()) {
    await again.first().click();
    await page.waitForTimeout(25000);
    await shot(page, '16-znova-spustene');
    note(`po opätovnom spustení: ${await state()}`);
    await page.mouse.click(640, 420);
  }
  // minimalizácia – okno má zostať dostupné (nesmie zmiznúť bez možnosti obnovenia)
  await step('17-minimalizovane', async () => { await page.keyboard.press('Alt+Space'); await page.waitForTimeout(700); await page.keyboard.press('n'); }, 5000);
  const restore = page.locator('button', { hasText: 'Obnoviť' });
  if (await restore.count()) await step('18-po-obnoveni', () => restore.first().click(), 4000);
  else note('tlačidlo Obnoviť po minimalizácii nie je');

  // zatvorenie jedinej aplikácie bez neuložených zmien – server reláciu hneď odhlási; má sa ukázať banner, nie „Odpojené“
  await page.mouse.click(640, 420);
  await step('19-zatvorenie-jedinej', () => page.keyboard.press('Alt+F4'), 8000);
  const ended2 = await page.locator('.overlay', { hasText: 'Aplikácia bola ukončená' }).count();
  note(`po zatvorení jedinej aplikácie: ${await state()}, názov karty: ${await page.title()} => ${ended2 ? 'OK – banner ukončenej aplikácie' : 'CHYBA – chýba banner ukončenej aplikácie'}`);
  // banner musí byť naozaj navrchu (nie zakrytý čiernou maskou okien)
  const onTop = await page.evaluate(() => { const el = document.elementFromPoint(innerWidth / 2, innerHeight / 2); return !!el?.closest('.overlay'); });
  note(`banner navrchu: ${onTop ? 'OK – banner je viditeľný' : 'CHYBA – banner je zakrytý'}`);

  // scenár z praxe: znova spustiť → odpojiť → iná aplikácia → zavrieť → znova Poznámkový blok (okno nesmie byť prázdne)
  const relaunch = page.locator('.overlay button', { hasText: 'Spustiť znova' });
  if (await relaunch.count()) await step('20-znova-po-ukonceni', () => relaunch.first().click(), 25000);
  note(`znova po ukončení: ${await state()}, plátno ${await statsNow()}`);
  await step('21-odpojene', () => barButton('Odpojiť').click({ timeout: 5000 }), 3000);
  await page.goto(`${base}/app/charmap`);
  await page.waitForTimeout(25000);
  await shot(page, '22-ina-aplikacia');
  note(`iná aplikácia po odpojení: ${await state()}`);
  await page.mouse.click(250, 114);
  await step('23-ina-aplikacia-zatvorena', () => page.keyboard.press('Alt+F4'), 8000);
  // voľba „Spustiť maximalizovane“: Poznámkový blok sa má otvoriť roztiahnutý na celú kartu
  {
    const apps = await (await page.request.get(`${base}/api/admin/apps`)).json();
    const np = apps.find((a) => a.id === 'notepad');
    const r = np ? await page.request.put(`${base}/api/admin/apps/notepad`, { headers: { 'X-RSX': '1' }, data: { ...np, startMaximized: true } }) : null;
    note(`Spustiť maximalizovane zapnuté: ${r ? r.status() : 'aplikácia notepad nenájdená'}`);
  }
  await page.goto(`${base}/app/notepad`);
  await page.waitForTimeout(25000);
  await shot(page, '24-notepad-znova');
  const st24 = await statsNow();
  note(`Poznámkový blok znova: ${await state()}, plátno ${st24} => ${parseFloat(st24) > 15 ? 'OK – okno je nakreslené' : 'CHYBA – okno je prázdne'}`);
  const maxed = await barButton('Obnoviť veľkosť').count();
  note(`spustenie maximalizovane: ${maxed ? 'OK – okno je maximalizované' : 'CHYBA – okno nie je maximalizované'}, okná ${await page.getAttribute('.session-bar', 'data-geom').catch(() => '?')}`);

  // tlačidlo Menu otvorí (alebo prepne na) kartu portálu
  const popup = page.context().waitForEvent('page', { timeout: 8000 }).catch(() => null);
  await barButton('Menu').click({ timeout: 5000 });
  const portal = await popup;
  if (portal) { await portal.waitForURL((u) => u.protocol !== 'about:', { timeout: 8000 }).catch(() => {}); await portal.waitForLoadState().catch(() => {}); }
  note(`tlačidlo Menu: ${portal ? `OK – otvorená karta portálu ${new URL(portal.url()).pathname}` : 'CHYBA – karta portálu sa neotvorila'}`);
  if (portal) {
    await shot(portal, '25-menu-portal');
    // odhlásenie v karte portálu: aplikácia v druhej karte sa má hneď odpojiť a ukázať „Boli ste odhlásený“
    await portal.locator('button', { hasText: 'Odhlásiť' }).first().click({ timeout: 5000 }).catch((e) => note(`Odhlásiť: ${e}`));
    await page.waitForTimeout(5000);
    await shot(page, '26-po-odhlaseni');
    const lo = await page.locator('.overlay', { hasText: 'Boli ste odhlásený' }).count();
    note(`po odhlásení v inej karte: ${await state()} => ${lo ? 'OK – aplikácia odpojená, výzva na prihlásenie' : 'CHYBA – aplikácia ostala pripojená'}`);
    await portal.close();
  }

  ok = true;
} catch (e) {
  note(`CHYBA: ${e?.stack ?? e}`);
  await shot(page, '99-chyba').catch(() => {});
} finally {
  fs.writeFileSync(path.join(out, 'priebeh.txt'), log.join('\n'), 'utf8');
  await browser.close();
}
process.exit(ok ? 0 : 1);
