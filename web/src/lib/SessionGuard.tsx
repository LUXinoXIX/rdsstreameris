import { useEffect, useRef, useState } from 'react';

/**
 * Automatické odhlásenie: sleduje aktivitu používateľa (myš, klávesnica) a stav prihlásenia na serveri.
 * Pred odhlásením pre nečinnosť ukáže upozornenie s tlačidlom Pokračovať, pred koncom najdlhšieho
 * prihlásenia upozornenie, aby si používateľ uložil prácu. Odhlasuje server; táto časť len upozorňuje
 * a po odhlásení oznámi ostatným kartám, aby sa aplikácie hneď odpojili.
 */
interface Status { idleSeconds: number | null; maxSeconds: number | null }

const IDLE_WARN_S = 60;
const MAX_WARN_S = 300;
const PING_EVERY_MS = 30_000;
const POLL_EVERY_MS = 20_000;

const fmt = (s: number) => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`;

export default function SessionGuard({ inApp }: { inApp: boolean }) {
  const [status, setStatus] = useState<{ s: Status; at: number } | null>(null);
  const [now, setNow] = useState(Date.now());
  const [maxDismissed, setMaxDismissed] = useState(false);
  const lastPing = useRef(0);
  const ended = useRef(false);
  const recheck = useRef(0);

  const endSession = (reason: 'idle' | 'max' | 'gone') => {
    if (ended.current) return;
    ended.current = true;
    if (typeof BroadcastChannel !== 'undefined') { const ch = new BroadcastChannel('rsx-auth'); ch.postMessage('logout'); ch.close(); }
    // karta s aplikáciou ukáže vlastné „Boli ste odhlásený“ (dostane správu z kanála alebo od servera)
    if (!inApp) location.href = `/login?reason=${reason}&next=` + encodeURIComponent(location.pathname);
  };

  const load = async (method: 'GET' | 'POST') => {
    try {
      const r = await fetch(method === 'GET' ? '/api/auth/session-status' : '/api/auth/activity', {
        method, credentials: 'same-origin', headers: { 'X-RSX': '1', 'Content-Type': 'application/json' }, body: method === 'POST' ? '{}' : undefined,
      });
      if (r.status === 401) {
        const last = status?.s;
        endSession(last?.maxSeconds != null && last.maxSeconds < 60 ? 'max' : last?.idleSeconds != null ? 'idle' : 'gone');
        return;
      }
      if (r.ok) setStatus({ s: await r.json(), at: Date.now() });
    } catch { /* sieť – skúsime pri ďalšej kontrole */ }
  };

  // aktivita v tejto karte (zachytávame ešte pred obrazom aplikácie, ktorý udalosti ďalej nepúšťa)
  useEffect(() => {
    const onActivity = () => {
      if (Date.now() - lastPing.current < PING_EVERY_MS) return;
      lastPing.current = Date.now();
      load('POST');
    };
    const opts = { capture: true, passive: true } as const;
    const evs = ['mousedown', 'mousemove', 'keydown', 'wheel', 'touchstart'];
    for (const e of evs) window.addEventListener(e, onActivity, opts);
    load('GET');
    const poll = window.setInterval(() => load('GET'), POLL_EVERY_MS);
    const tick = window.setInterval(() => setNow(Date.now()), 1000);
    return () => { for (const e of evs) window.removeEventListener(e, onActivity, opts); window.clearInterval(poll); window.clearInterval(tick); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  if (!status || ended.current) return null;
  const elapsed = (now - status.at) / 1000;
  const idleLeft = status.s.idleSeconds != null ? status.s.idleSeconds - elapsed : null;
  const maxLeft = status.s.maxSeconds != null ? status.s.maxSeconds - elapsed : null;
  if ((idleLeft != null && idleLeft <= 0) || (maxLeft != null && maxLeft <= 0)) {
    // server odhlasuje sám; overíme to hneď, nie až pri ďalšej pravidelnej kontrole
    if (Date.now() - recheck.current > 3000) { recheck.current = Date.now(); window.setTimeout(() => load('GET'), 1500); }
  }

  const cont = () => { lastPing.current = Date.now(); load('POST'); };

  if (idleLeft != null && idleLeft <= IDLE_WARN_S && (maxLeft == null || idleLeft < maxLeft)) {
    return (
      <div className="session-guard" role="alertdialog" aria-live="assertive">
        <div className="session-guard-card">
          <b>Odhlásenie pre nečinnosť</b>
          <p>Ak nebudete pokračovať, o <b>{fmt(Math.max(0, idleLeft))}</b> budete odhlásený a aplikácie sa odpoja. Neuložená práca na serveri zostane v odpojenej relácii.</p>
          <button className="primary" onClick={cont}>Pokračovať</button>
        </div>
      </div>
    );
  }
  if (maxLeft != null && maxLeft <= MAX_WARN_S && !maxDismissed) {
    return (
      <div className="session-guard" role="alertdialog" aria-live="assertive">
        <div className="session-guard-card">
          <b>Prihlásenie čoskoro vyprší</b>
          <p>O <b>{fmt(Math.max(0, maxLeft))}</b> uplynie najdlhší povolený čas prihlásenia. Uložte si prácu, potom sa budete musieť prihlásiť znova.</p>
          <button className="primary" onClick={() => setMaxDismissed(true)}>Rozumiem</button>
        </div>
      </div>
    );
  }
  return null;
}
