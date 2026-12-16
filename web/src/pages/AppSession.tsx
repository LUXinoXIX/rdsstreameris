import { useCallback, useEffect, useRef, useState } from 'react';
import { useParams } from 'react-router-dom';
import Guacamole from 'guacamole-common-js';
import { api, type PrintMode } from '../lib/api';
import { useBranding } from '../lib/branding';
import { downloadBlob, printViaAgent } from '../lib/printAgent';
import { SmartCardAgent, base64ToBytes, bytesToBase64 } from '../lib/smartCardAgent';
import { AppIcon } from './Home';

interface AppInfo {
  id: string;
  name: string;
  icon?: string;
  printing: PrintMode;
  clipboardCopy: boolean;
  clipboardPaste: boolean;
  upload: boolean;
  download: boolean;
  drive: boolean;
  startMaximized?: boolean;
  native: boolean;
}

type Phase = 'checking' | 'confirm' | 'connecting' | 'reconnecting' | 'connected' | 'disconnected' | 'ended' | 'loggedOut' | 'error';

const PHASE_LABEL: Record<Phase, string> = {
  checking: 'Načítavam', confirm: 'Čaká na potvrdenie', connecting: 'Pripájam', reconnecting: 'Obnovujem spojenie',
  connected: 'Pripojené', disconnected: 'Odpojené', ended: 'Aplikácia ukončená', loggedOut: 'Odhlásené', error: 'Chyba spojenia',
};

// Kódy, pri ktorých sa po prerušení už fungujúceho spojenia pokúsime automaticky pripojiť znova.
const RETRYABLE = new Set([0x0200, 0x0202, 0x0203, 0x0207, 0x0208]);
const MAX_AUTO_RETRIES = 3;

const ERRORS: Record<number, string> = {
  0x0201: 'Server je preťažený. Skúste to o chvíľu.',
  0x0202: 'Server neodpovedá (časový limit).',
  0x0203: 'Spojenie so serverom aplikácií zlyhalo.',
  0x0205: 'Relácia sa používa inde.',
  0x0207: 'Streamovacie jadro portálu nie je dostupné. Kontaktujte správcu.',
  0x0208: 'Server aplikácií nie je dostupný.',
  0x0209: 'Aplikácia bola otvorená v inej karte alebo na inom zariadení. Pripojením ju presuniete sem.',
  0x020A: 'Relácia vypršala pre nečinnosť.',
  0x020B: 'Relácia bola ukončená na serveri.',
  0x0301: 'Server aplikácií odmietol prihlásenie. Skontrolujte heslo alebo oprávnenie na vzdialenú plochu.',
  0x0303: 'Spojenie bolo ukončené správcom.',
  0x0308: 'Spojenie vypršalo.',
  0x031D: 'Príliš veľa súčasných pripojení.',
};

const FAILSAFE_CAD = [0xffe3, 0xffe9, 0xffff]; // Ctrl, Alt, Delete

// Okno RemoteApp tak, ako ho posiela portál (inštrukcia rsx-windows). show: 2 minimalizované, 3 maximalizované, 5 zobrazené.
interface RemoteWindow { id: number; owner: number; title: string; show: number; x: number; y: number; w: number; h: number; style: number; ex: number; known?: boolean }
const WS_EX_TOOLWINDOW = 0x80;
const WS_MAXIMIZEBOX = 0x00010000;
const WS_THICKFRAME = 0x00040000;
const WIN_CMD = { activate: 1, minimize: 2, maximize: 3, restore: 4, close: 5 } as const;
// Hlavné okno aplikácie: bez vlastníka, nie pomocné (tooltip, menu), s titulkom.
const isMainWindow = (w: RemoteWindow) => w.owner === 0 && !(w.ex & WS_EX_TOOLWINDOW) && w.title !== '' && w.title !== 'RemoteApp Marker Window';
// Dialóg aplikácie (Uložiť ako, otázky…): má vlastníka a titulok. RemoteApp server štýl titulkového pruhu
// neposiela vždy (napr. otázka „Uložiť zmeny?“ má len WS_POPUP|WS_SYSMENU), preto rozhoduje titulok.
const isDialog = (w: RemoteWindow) => w.owner !== 0 && !(w.ex & WS_EX_TOOLWINDOW) && w.title !== '';
// Ako dlho po pripojení čakáme na prvé okno aplikácie (dovtedy úvodná plocha namiesto prihlasovania Windows).
/** Posledný známy stav Caps Lock v prehliadači (pre začiatok spojenia, kým nepríde udalosť klávesnice či myši). */
const CAPS_KEY = 'rsx-capslock';
const APP_START_TIMEOUT_MS = 90000;
// Po zatvorení posledného okna počkáme chvíľu (aplikácia môže hneď otvoriť ďalšie okno).
const APP_END_GRACE_MS = 3000;

export default function AppSession() {
  const { id } = useParams();
  const { config } = useBranding();
  const [app, setApp] = useState<AppInfo | null>(null);
  const [phase, setPhase] = useState<Phase>('checking');
  const [message, setMessage] = useState<string>('');
  const [errCode, setErrCode] = useState<number>(0);
  const [otherClient, setOtherClient] = useState<string | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const [fullscreen, setFullscreen] = useState(false);
  const [dragOver, setDragOver] = useState(false);
  const containerRef = useRef<HTMLDivElement>(null);
  const clientRef = useRef<any>(null);
  const fsRef = useRef<any>(null);
  const keyboardRef = useRef<any>(null);
  const lastClipboard = useRef<string>('');
  const fileInput = useRef<HTMLInputElement>(null);
  const [attempt, setAttempt] = useState(0);
  const autoRetries = useRef(0);
  const userDisconnect = useRef(false);
  const [wins, setWins] = useState<RemoteWindow[]>([]);
  const winsRef = useRef<RemoteWindow[]>([]);
  const tunnelRef = useRef<any>(null);
  // čítačka kariet cez lokálneho agenta (port je spoločný s tlačovým agentom)
  const scardAgent = useRef<SmartCardAgent | null>(null);
  const agentPort = useRef(47631);
  useEffect(() => { if (config) agentPort.current = config.printAgentPort; }, [config]);
  useEffect(() => () => { scardAgent.current?.close(); scardAgent.current = null; }, []);
  const seenMainWindow = useRef(false);
  const endTimer = useRef<number | undefined>(undefined);
  // 'starting' = pripojené, ale okno aplikácie ešte nie je (Windows sa prihlasuje); 'shown' = okno je; 'slow' = vypršal limit
  const [appStage, setAppStage] = useState<'starting' | 'shown' | 'slow'>('starting');
  const windowInfo = useRef(false);
  // okná, ktoré sme už (pri voľbe „Spustiť maximalizovane“) maximalizovali – po opätovnom pripojení ich nemeníme
  // stav podľa okna: kedy sa prvý raz ukázalo, koľkokrát sme poslali maximalizáciu, či je vybavené
  const closingApp = useRef(false);
  const closeTimer = useRef<number | undefined>(undefined);
  const autoMaximized = useRef(new Map<number, { first: number; tries: number; lastAt: number; done: boolean }>());
  // aktívne okno na serveri (má fokus) – zvýraznené v lište okien
  const [activeWin, setActiveWin] = useState(0);
  const knownApp = useRef(false);
  const start = () => {
    userDisconnect.current = false;
    setMessage('');
    setPhase((p) => (p === 'reconnecting' ? p : 'connecting'));
    setAttempt((a) => a + 1);
  };
  const manualStart = () => { autoRetries.current = 0; setPhase('connecting'); start(); };

  const showToast = (t: string) => { setToast(t); window.setTimeout(() => setToast(null), 6000); };

  // 1) Načítaj aplikáciu a skontroluj, či používateľ nemá reláciu v inom klientovi.
  useEffect(() => {
    if (!id) return;
    (async () => {
      try {
        const a = await api.get<AppInfo>(`/api/apps/${encodeURIComponent(id)}`);
        setApp(a);
        document.title = a.name;
        if (a.native) { location.href = `/api/apps/${encodeURIComponent(a.id)}/rdp`; return; }
        const st = await api.get<{ activeElsewhere: boolean; clientName?: string }>('/api/session-status').catch(() => null);
        if (st?.activeElsewhere) { setOtherClient(st.clientName ?? 'iný klient'); setPhase('confirm'); }
        else start();
      } catch (e) {
        setPhase('error');
        setMessage(e instanceof Error ? e.message : 'Aplikácia nie je dostupná.');
      }
    })();
  }, [id]);

  const handlePdf = useCallback(async (blob: Blob, filename: string) => {
    if (!app) return;
    if (app.printing === 'Agent' && config) {
      if (await printViaAgent(config.printAgentPort, blob, filename)) { showToast('Dokument bol odoslaný na lokálnu tlačiareň.'); return; }
      showToast('Tlačový agent nie je dostupný – dokument sa stiahol ako PDF.');
    } else {
      showToast('Dokument na tlač sa stiahol ako PDF.');
    }
    downloadBlob(blob, filename);
  }, [app, config]);
  const handlePdfRef = useRef(handlePdf);
  handlePdfRef.current = handlePdf;

  // 2) Pripojenie cez Guacamole klienta.
  useEffect(() => {
    if (attempt === 0 || !app || !containerRef.current) return;
    const container = containerRef.current;
    const tunnel = new Guacamole.WebSocketTunnel('/api/tunnel');
    const client = new Guacamole.Client(tunnel);
    clientRef.current = client;
    tunnelRef.current = tunnel;
    seenMainWindow.current = false;
    windowInfo.current = false;
    knownApp.current = false;
    setAppStage('starting');
    window.clearTimeout(endTimer.current);
    setWins([]);
    winsRef.current = [];
    // Spustiť maximalizovane: každé zobrazené hlavné okno, ktoré má tlačidlo Maximalizovať alebo meniteľnú veľkosť,
    // roztiahneme na celú kartu. Mnohé aplikácie po zobrazení samy obnovia uloženú veľkosť okna, preto počas prvých
    // 5 s maximalizáciu zopakujeme (najviac 4×). Pevné okná (napr. prihlásenie) nechávame tak; dôvod ide do logu portálu.
    let maxTimer: number | undefined;
    const autoMaximize = (mains: RemoteWindow[]): boolean => {
      const now = Date.now();
      const note = (t: string) => tunnel.sendMessage('rsx-note', t);
      let sent = false, recheck = false;
      for (const w of mains) {
        if (w.show === 2) continue; // minimalizované necháme
        let st = autoMaximized.current.get(w.id);
        if (!st) { st = { first: now, tries: 0, lastAt: 0, done: false }; autoMaximized.current.set(w.id, st); }
        if (st.done) continue;
        if (!(w.style & (WS_MAXIMIZEBOX | WS_THICKFRAME))) {
          st.done = true;
          note(`okno „${w.title}“ sa nemaximalizuje: nemá tlačidlo Maximalizovať ani meniteľnú veľkosť (štýl 0x${(w.style >>> 0).toString(16)})`);
          continue;
        }
        const late = now - st.first > 5000;
        if (w.show === 3) { if (late) st.done = true; else recheck = true; continue; }
        if (late || st.tries >= 4) {
          st.done = true;
          note(`okno „${w.title}“ ostalo nemaximalizované po ${st.tries} pokusoch – aplikácia si veľkosť okna nastavuje sama`);
          continue;
        }
        recheck = true;
        if (now - st.lastAt < 400) continue;
        st.tries++; st.lastAt = now;
        tunnel.sendMessage('rsx-win', WIN_CMD.maximize, w.id);
        sent = true;
      }
      // aplikácia môže okno zmenšiť hneď po našom príkaze – skontrolujeme ho ešte raz o chvíľu
      window.clearTimeout(maxTimer);
      if (recheck) maxTimer = window.setTimeout(() => {
        if (clientRef.current !== client) return;
        autoMaximize(winsRef.current.filter((w) => isMainWindow(w) && (!knownApp.current || w.known)));
      }, 600);
      return sent;
    };
    // Zoznam okien aplikácie posiela portál vlastnou inštrukciou; ostatné spracuje Guacamole klient.
    const guacInstruction = tunnel.oninstruction;
    tunnel.oninstruction = (opcode: string, args: string[]) => {
      if (opcode === 'rsx-logout') { if (clientRef.current === client) loggedOut(); return; }
      if (opcode === 'rsx-scard') {
        // volanie čipovej karty zo servera → lokálny agent → odpoveď späť (prázdna = agent nie je dostupný)
        const id = args[0] ?? '';
        let request: Uint8Array;
        try { request = base64ToBytes(args[1] ?? ''); } catch { tunnel.sendMessage('rsx-scard', id, ''); return; }
        const w = window as unknown as { __rsxScard?: number; __rsxScardOk?: number };
        w.__rsxScard = (w.__rsxScard ?? 0) + 1; // počet volaní (test)
        if (!scardAgent.current) scardAgent.current = new SmartCardAgent(agentPort.current);
        void scardAgent.current.call(request).then((response) => {
          request.fill(0);
          if (response) w.__rsxScardOk = (w.__rsxScardOk ?? 0) + 1;
          tunnel.sendMessage('rsx-scard', id, response ? bytesToBase64(response) : '');
          response?.fill(0);
        });
        return;
      }
      if (opcode === 'sync') (window as unknown as { __rsxSyncs?: number }).__rsxSyncs = ((window as unknown as { __rsxSyncs?: number }).__rsxSyncs ?? 0) + 1; // počet snímok (meranie v teste)
      if (opcode !== 'rsx-windows') { guacInstruction?.(opcode, args); return; }
      if (clientRef.current !== client) return;
      let list: RemoteWindow[] = [];
      try {
        const data = JSON.parse(args[0] ?? '{}');
        list = data.wins ?? [];
        maskLayers = data.layers ?? null;
        setActiveWin(data.active ?? 0);
      } catch { return; }
      drawMask();
      setWins(list);
      winsRef.current = list;
      // Keď server vie povedať, ktoré okná patria tejto aplikácii, rátame len tie (v relácii bývajú aj pomocné
      // okná Windows bez identifikácie – kvôli nim by sa koniec aplikácie nikdy nerozpoznal).
      if (list.some((w) => w.known)) knownApp.current = true;
      const mains = list.filter((w) => isMainWindow(w) && (!knownApp.current || w.known));
      window.clearTimeout(endTimer.current);
      // prvé okno aplikácie v tejto karte: daj ho navrch (v zdieľanom spojení ho môžu prekrývať okná iných kariet)
      if (mains.length > 0 && !seenMainWindow.current && document.visibilityState === 'visible') {
        const top = mains.find((w) => w.show !== 2);
        if (top) tunnel.sendMessage('rsx-win', WIN_CMD.activate, top.id);
      }
      windowInfo.current = true;
      // Spustiť maximalizovane: každé nové zobrazené hlavné okno, ktoré má tlačidlo Maximalizovať alebo meniteľnú
      // veľkosť, roztiahneme na celú kartu. Mnohé aplikácie po zobrazení samy obnovia uloženú veľkosť okna,
      // preto počas prvých 5 s maximalizáciu zopakujeme (najviac 4×). Pevné okná (napr. prihlásenie) nechávame tak.
      const maximizing = app.startMaximized ? autoMaximize(mains) : false;
      if (mains.length > 0) {
        seenMainWindow.current = true;
        // úvodnú plochu necháme chvíľu, kým sa okno maximalizuje (bez preblesknutia malého okna)
        if (maximizing) window.setTimeout(() => { if (clientRef.current === client) setAppStage('shown'); }, 700);
        else setAppStage('shown');
      }
      else if (seenMainWindow.current) {
        // Všetky okná aplikácie sa zavreli: aplikácia skončila (nie chyba spojenia).
        endTimer.current = window.setTimeout(() => {
          if (clientRef.current !== client) return;
          markEnded();
        }, APP_END_GRACE_MS);
      }
    };
    const display = client.getDisplay();
    const el: HTMLElement = display.getElement();
    container.innerHTML = '';
    container.appendChild(el);

    // Maska: pri viacerých aplikáciách v jednom spojení zakryje okná iných aplikácií (každá karta ukazuje len svoje).
    const mask = document.createElement('canvas');
    mask.className = 'window-mask';
    mask.style.display = 'none';
    el.appendChild(mask);
    let maskLayers: number[][] | null = null;
    const drawMask = () => {
      const w = display.getWidth(), h = display.getHeight();
      if (!w || !h) return;
      if (mask.width !== w || mask.height !== h) { mask.width = w; mask.height = h; }
      const scale = display.getScale();
      mask.style.width = `${w * scale}px`;
      mask.style.height = `${h * scale}px`;
      const g = mask.getContext('2d', { willReadFrequently: true });
      if (!g) return;
      g.clearRect(0, 0, w, h);
      // bez masky (jedna aplikácia v spojení) plátno skryjeme – prehliadač ho potom pri každom snímku neskladá
      mask.style.display = maskLayers ? '' : 'none';
      if (!maskLayers) return;
      // mimo okien tejto aplikácie je všetko čierne (portál tam neposiela zmeny, ostali by staré pixely)
      g.fillStyle = '#000';
      g.fillRect(0, 0, w, h);
      for (const [x, y, lw, lh, mine] of maskLayers) {
        if (mine) g.clearRect(x, y, lw, lh); else g.fillRect(x, y, lw, lh);
      }
    };
    // Klik do zakrytej oblasti by aktivoval okno inej aplikácie – takú myš neposielame.
    const covered = (x: number, y: number) => {
      if (!maskLayers) return false;
      const g = mask.getContext('2d', { willReadFrequently: true });
      const scale = display.getScale() || 1;
      return !!g && g.getImageData(Math.floor(x / scale), Math.floor(y / scale), 1, 1).data[3] > 0;
    };

    const fit = () => {
      const w = display.getWidth(), h = display.getHeight();
      if (!w || !h) return;
      display.scale(Math.min(container.clientWidth / w, container.clientHeight / h));
      drawMask();
    };
    display.onresize = fit;
    display.oncursor = (canvas: HTMLCanvasElement, x: number, y: number) => {
      el.style.cursor = `url(${canvas.toDataURL('image/png')}) ${x} ${y}, auto`;
    };

    // Ochrana pred nekonečným „Pripájam…“: 1) WebSocket sa musí otvoriť do 15 s, 2) RDP sa musí pripojiť do 90 s.
    let tunnelOpen = false;
    let connectedOnce = false;
    const failWith = async (text: string) => {
      if (clientRef.current !== client) return;
      // Ak portál medzitým stratil prihlásenie (napr. reštart služby), api.get presmeruje na prihlásenie.
      try { await api.get('/api/me'); } catch { return; }
      if (clientRef.current !== client) return;
      setPhase('error');
      setMessage(text);
      client.disconnect();
    };
    const wsTimer = window.setTimeout(() => {
      if (!tunnelOpen) failWith('Prehliadač sa nevie spojiť so streamovacou službou portálu (WebSocket). ' +
        'Najčastejšia príčina je nedôveryhodný (dočasný) certifikát portálu, alebo antivírus či proxy, ktoré kontrolujú HTTPS. ' +
        'Správca nájde podrobnosti v Administrácii → Systém.');
    }, 15000);
    const rdpTimer = window.setTimeout(() => {
      if (tunnelOpen && !connectedOnce) failWith('Server aplikácií neodpovedá. Skúste to o chvíľu znova; ak problém trvá, kontaktujte správcu (log: C:\\ProgramData\\RsxPortal\\logs).');
    }, 90000);

    // Aplikácia sa zavrela, ak sme jej okno už videli a teraz žiadne nemá (alebo práve beží odpočet ukončenia).
    // Server po zatvorení poslednej aplikácie reláciu hneď odhlási, takže spojenie skončí skôr než odpočet.
    let startTimer: number | undefined;
    const appClosed = () => seenMainWindow.current && !winsRef.current.some((w) => isMainWindow(w) && (!knownApp.current || w.known));
    const markEnded = () => {
      window.clearTimeout(endTimer.current);
      userDisconnect.current = true;
      clientRef.current = null;
      setPhase('ended');
      client.disconnect();
      // aplikácia sa ukončila po „Zavrieť kartu“ – teraz už kartu naozaj zavrieme
      if (closingApp.current) { closingApp.current = false; tryCloseTab(); }
    };
    client.onstatechange = (s: number) => {
      if (clientRef.current !== client) return;
      if (s === 5 && !userDisconnect.current && appClosed()) { markEnded(); return; }
      if (s >= 2) tunnelOpen = true;
      if (s === 3) connectedOnce = true;
      if (s === 3) {
        autoRetries.current = 0; setPhase('connected'); fit(); syncClipboardToRemote();
        // kým sa nepohne myš ani nestlačí kláves, platí posledný známy stav (predvolene vypnutý Caps Lock)
        sentLocks = -1;
        let lastCaps = false;
        try { lastCaps = localStorage.getItem(CAPS_KEY) === '1'; } catch { /* súkromný režim */ }
        sendLocks(lastCaps);
        window.clearTimeout(startTimer);
        startTimer = window.setTimeout(() => {
          if (clientRef.current !== client || seenMainWindow.current) return;
          // server okná neohlasuje (starší server) – ukážeme obraz; inak sa aplikácia nespustila včas
          setAppStage(windowInfo.current ? 'slow' : 'shown');
        }, APP_START_TIMEOUT_MS);
      }
      if (s === 5) setPhase((p) => (p === 'error' || p === 'ended' || p === 'reconnecting' ? p : 'disconnected'));
    };
    client.onerror = (status: { code: number; message?: string }) => {
      if (clientRef.current !== client) return;
      // Aplikácia sa zavrela (server reláciu riadne ukončil) – nie je to chyba.
      if (status.code === 0x020B || appClosed()) { markEnded(); return; }
      // Výpadok už fungujúceho spojenia: relácia na serveri beží ďalej, tak sa skúsime ticho pripojiť znova.
      if (connectedOnce && RETRYABLE.has(status.code) && !userDisconnect.current && autoRetries.current < MAX_AUTO_RETRIES) {
        autoRetries.current++;
        setPhase('reconnecting');
        client.disconnect();
        window.setTimeout(() => { if (clientRef.current === client) start(); }, 1000 * autoRetries.current);
        return;
      }
      setPhase('error');
      setErrCode(status.code);
      setMessage(ERRORS[status.code] ?? `Spojenie bolo prerušené (kód ${status.code}${status.message ? ': ' + status.message : ''}).`);
    };

    // Schránka: server → PC
    client.onclipboard = (stream: any, mimetype: string) => {
      if (!/^text\//.test(mimetype)) return;
      const reader = new Guacamole.StringReader(stream);
      let data = '';
      reader.ontext = (t: string) => { data += t; };
      reader.onend = () => {
        lastClipboard.current = data;
        navigator.clipboard?.writeText(data).catch(() => {});
      };
    };

    // Súbory zo servera (tlač = PDF, inak sťahovanie z disku „Môj počítač – prenos“).
    client.onfile = (stream: any, mimetype: string, filename: string) => {
      stream.sendAck('Ready', Guacamole.Status.Code.SUCCESS);
      const reader = new Guacamole.BlobReader(stream, mimetype);
      reader.onprogress = () => stream.sendAck('Received', Guacamole.Status.Code.SUCCESS);
      reader.onend = () => {
        const blob = reader.getBlob();
        if (mimetype === 'application/pdf' && app.printing !== 'Disabled') handlePdfRef.current(blob, filename || 'tlac.pdf');
        else { downloadBlob(blob, filename); showToast(`Stiahnuté: ${filename}`); }
      };
    };
    client.onfilesystem = (object: any) => { fsRef.current = object; };

    // Myš a klávesnica
    const mouse = new Guacamole.Mouse(el);
    let blockedPress = false;
    mouse.onEach(['mousedown', 'mousemove', 'mouseup'], (e: any) => {
      const st = e.state;
      const pressed = st.left || st.middle || st.right;
      // Klik do zakrytej oblasti (navrchu je okno inej aplikácie): neposielame ho, ale prenesieme
      // okno tejto karty dopredu – používateľ chce pracovať s aplikáciou, ktorú má v karte.
      if (e.type === 'mousedown' && covered(st.x, st.y)) { blockedPress = true; activateOwn(); }
      if (blockedPress) { if (!pressed) blockedPress = false; return; }
      client.sendMouseState(st, true);
    });
    const touch = new Guacamole.Mouse.Touchscreen(el);
    touch.onEach(['mousedown', 'mousemove', 'mouseup'], (e: any) => client.sendMouseState(e.state, true));
    const keyboard = new Guacamole.Keyboard(document);
    // Caps Lock a Num Lock neposielame ako stlačenie (prepínač by sa na serveri prepol inak ako na PC);
    // serveru namiesto toho posielame skutočný stav z prehliadača (rsx-locks).
    const LOCK_KEYS = new Set([0xffe5 /* Caps_Lock */, 0xff7f /* Num_Lock */, 0xff14 /* Scroll_Lock */]);
    keyboard.onkeydown = (keysym: number) => { if (!LOCK_KEYS.has(keysym)) client.sendKeyEvent(1, keysym); };
    keyboard.onkeyup = (keysym: number) => { if (!LOCK_KEYS.has(keysym)) client.sendKeyEvent(0, keysym); };
    keyboardRef.current = keyboard;

    // Stav Caps Lock: prehliadač ho prezradí pri každej udalosti klávesnice aj myši (getModifierState).
    // Num Lock držíme na serveri zapnutý – číslice z numerickej klávesnice prichádzajú len pri zapnutom Num Lock
    // v prehliadači a na Macu Num Lock vôbec nie je.
    let sentLocks = -1;
    const sendLocks = (caps: boolean) => {
      const flags = 2 | (caps ? 4 : 0);
      if (flags === sentLocks || clientRef.current !== client || !connectedOnce) return;
      sentLocks = flags;
      tunnel.sendMessage('rsx-locks', flags);
    };
    const onLockEvent = (e: KeyboardEvent | MouseEvent) => {
      if (typeof e.getModifierState !== 'function') return;
      const caps = e.getModifierState('CapsLock');
      try { localStorage.setItem(CAPS_KEY, caps ? '1' : '0'); } catch { /* súkromný režim */ }
      sendLocks(caps);
    };
    document.addEventListener('keydown', onLockEvent, true);
    document.addEventListener('keyup', onLockEvent, true);
    el.addEventListener('mousedown', onLockEvent, true);
    el.addEventListener('mousemove', onLockEvent, { capture: true, passive: true });

    // Automatické prispôsobenie rozlíšenia (aj HiDPI).
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    // Zmenu veľkosti posielame až po ustálení (prechod na celú obrazovku vyvolá niekoľko zmien za sebou
    // a každá by na serveri spustila prekreslenie celej plochy – výsledkom bol neúplne prekreslený obraz).
    let sizeTimer: number | undefined;
    let sentSize = '';
    const sendSizeNow = () => {
      const w = Math.floor(container.clientWidth * dpr), h = Math.floor(container.clientHeight * dpr);
      if (!w || !h || `${w}x${h}` === sentSize) return;
      sentSize = `${w}x${h}`;
      client.sendSize(w, h);
    };
    const ro = new ResizeObserver(() => {
      fit();
      window.clearTimeout(sizeTimer);
      sizeTimer = window.setTimeout(sendSizeNow, 350);
    });
    ro.observe(container);

    // Karta dostala fokus: klávesnica má ísť do okna tejto aplikácie (v zdieľanom spojení môže byť navrchu iná).
    const activateOwn = () => {
      if (clientRef.current !== client) return;
      tunnel.sendMessage('rsx-focus');
      const top = winsRef.current.find((w) => isMainWindow(w) && w.show !== 2);
      if (top) tunnel.sendMessage('rsx-win', WIN_CMD.activate, top.id);
    };
    const onVisible = () => { if (document.visibilityState === 'visible') activateOwn(); };
    document.addEventListener('visibilitychange', onVisible);
    const onFocus = () => { syncClipboardToRemote(); activateOwn(); };
    const onBlur = () => keyboard.reset();
    window.addEventListener('focus', onFocus);
    window.addEventListener('blur', onBlur);
    const onEnter = () => syncClipboardToRemote();
    el.addEventListener('mouseenter', onEnter);

    const params = new URLSearchParams({
      app: app.id,
      width: String(Math.floor(container.clientWidth * dpr)),
      height: String(Math.floor(container.clientHeight * dpr)),
      dpi: String(Math.round(96 * dpr)),
      timezone: Intl.DateTimeFormat().resolvedOptions().timeZone,
    });
    for (const t of Guacamole.AudioPlayer.getSupportedTypes()) params.append('audio', t);
    for (const t of ['image/png', 'image/jpeg', 'image/webp']) params.append('image', t);
    client.connect(params.toString());

    const onUnload = () => client.disconnect();
    window.addEventListener('beforeunload', onUnload);
    return () => {
      window.clearTimeout(wsTimer);
      window.clearTimeout(rdpTimer);
      window.clearTimeout(endTimer.current);
      window.clearTimeout(sizeTimer);
      window.clearTimeout(startTimer);
      window.clearTimeout(maxTimer);
      ro.disconnect();
      window.removeEventListener('focus', onFocus);
      window.removeEventListener('blur', onBlur);
      document.removeEventListener('visibilitychange', onVisible);
      window.removeEventListener('beforeunload', onUnload);
      el.removeEventListener('mouseenter', onEnter);
      document.removeEventListener('keydown', onLockEvent, true);
      document.removeEventListener('keyup', onLockEvent, true);
      el.removeEventListener('mousedown', onLockEvent, true);
      el.removeEventListener('mousemove', onLockEvent, true);
      keyboard.onkeydown = keyboard.onkeyup = null;
      if (clientRef.current === client) clientRef.current = null;
      client.disconnect();
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt, app]);

  // Schránka: PC → server (text). Chrome/Edge sa raz opýta na povolenie.
  const syncClipboardToRemote = async () => {
    const client = clientRef.current;
    if (!client || !app?.clipboardPaste || !navigator.clipboard?.readText) return;
    try {
      const text = await navigator.clipboard.readText();
      if (text === lastClipboard.current) return;
      lastClipboard.current = text;
      const stream = client.createClipboardStream('text/plain');
      const writer = new Guacamole.StringWriter(stream);
      writer.sendText(text);
      writer.sendEnd();
    } catch { /* bez povolenia */ }
  };

  const uploadFiles = (files: FileList | File[]) => {
    const fs = fsRef.current;
    if (!fs || !app?.upload) { showToast('Nahrávanie súborov nie je pre túto aplikáciu povolené.'); return; }
    for (const file of Array.from(files)) {
      const stream = fs.createOutputStream(file.type || 'application/octet-stream', '/' + file.name);
      const writer = new Guacamole.BlobWriter(stream);
      writer.onack = (status: any) => {
        writer.onack = null;
        if (status.isError()) { showToast(`Nahratie ${file.name} zlyhalo.`); return; }
        writer.sendBlob(file);
      };
      writer.oncomplete = () => { writer.sendEnd(); showToast(`Nahraté na disk „Môj počítač – prenos“: ${file.name}`); };
      writer.onerror = () => showToast(`Nahratie ${file.name} zlyhalo.`);
    }
  };

  const toggleFullscreen = async () => {
    if (!document.fullscreenElement) {
      await document.documentElement.requestFullscreen().catch(() => {});
      // Keyboard Lock: zachytí aj Alt+Tab, Win, Ctrl+W (Chrome/Edge v režime celej obrazovky).
      await (navigator as any).keyboard?.lock?.().catch(() => {});
    } else {
      (navigator as any).keyboard?.unlock?.();
      await document.exitFullscreen().catch(() => {});
    }
  };
  useEffect(() => {
    const h = () => setFullscreen(!!document.fullscreenElement);
    document.addEventListener('fullscreenchange', h);
    return () => document.removeEventListener('fullscreenchange', h);
  }, []);

  const sendCad = () => {
    const c = clientRef.current;
    if (!c) return;
    FAILSAFE_CAD.forEach((k) => c.sendKeyEvent(1, k));
    [...FAILSAFE_CAD].reverse().forEach((k) => c.sendKeyEvent(0, k));
  };

  const disconnect = () => {
    userDisconnect.current = true;
    const c = clientRef.current;
    clientRef.current = null;
    c?.disconnect();
    setPhase('disconnected');
  };

  // Pred novým pripojením overíme prihlásenie – po odhlásení presmeruje na prihlásenie (a potom späť sem).
  const reconnect = () => { api.get('/api/session-status').then(manualStart, () => {}); };
  // Odhlásenie z portálu (v tejto alebo inej karte) alebo vypršané prihlásenie: aplikácia sa odpojí.
  const loggedOut = () => {
    userDisconnect.current = true;
    const c = clientRef.current;
    clientRef.current = null;
    c?.disconnect();
    setPhase('loggedOut');
  };
  const loggedOutRef = useRef(loggedOut);
  loggedOutRef.current = loggedOut;
  useEffect(() => {
    if (typeof BroadcastChannel === 'undefined') return;
    const ch = new BroadcastChannel(AUTH_CHANNEL);
    ch.onmessage = (e) => { if (e.data === 'logout') loggedOutRef.current(); };
    return () => ch.close();
  }, []);
  const signIn = () => { location.href = '/login?next=' + encodeURIComponent(location.pathname); };
  // Názov karty ukáže stav, aby bolo vidieť aj v pruhu kariet, čo v ktorej karte bolo spustené.
  useEffect(() => {
    if (!app) return;
    document.title = phase === 'ended' ? `Ukončené – ${app.name}` : phase === 'loggedOut' ? `Odhlásené – ${app.name}` : phase === 'disconnected' || phase === 'error' ? `Odpojené – ${app.name}` : app.name;
  }, [phase, app]);
  const windowCommand = (cmd: number, w: RemoteWindow) => {
    // používateľ okno ovláda sám – automatickú maximalizáciu už neopakujeme
    const st = autoMaximized.current.get(w.id); if (st) st.done = true;
    if (clientRef.current) tunnelRef.current?.sendMessage('rsx-win', cmd, w.id);
  };
  const mainWindows = wins.filter((w) => isMainWindow(w) && (!knownApp.current || w.known));
  // dialógy len tie, o ktorých server vie, že patria tejto aplikácii (nie cudzie okná relácie)
  const listWindows = [...mainWindows, ...wins.filter((w) => isDialog(w) && w.known)];
  const allMinimized = mainWindows.length > 0 && mainWindows.every((w) => w.show === 2);
  // aktívne je okno s fokusom; ak má fokus jeho dialóg, ktorý v lište nie je, zvýrazníme vlastníka
  const isActiveChip = (w: RemoteWindow) => w.show !== 2 && (w.id === activeWin
    || (!listWindows.some((x) => x.id === activeWin) && wins.some((x) => x.id === activeWin && x.owner === w.id)));
  const focusWindow = (w: RemoteWindow) => windowCommand(w.show === 2 ? WIN_CMD.restore : WIN_CMD.activate, w);
  const mainWindow = mainWindows.length === 1 ? mainWindows[0] : undefined;
  // poloha hlavných okien na obrazovke prehliadača (pre automatický test)
  const windowGeom = () => {
    const el = containerRef.current?.firstElementChild as HTMLElement | null | undefined;
    const scale = clientRef.current?.getDisplay().getScale() ?? 1;
    if (!el) return '';
    const b = el.getBoundingClientRect();
    return JSON.stringify(mainWindows.map((w) => [Math.round(b.left + w.x * scale), Math.round(b.top + w.y * scale), Math.round(w.w * scale), Math.round(w.h * scale)]));
  };
  const closeTab = () => { window.close(); window.setTimeout(() => { location.href = '/'; }, 300); };
  // Zavrieť kartu z lišty: najprv odpojiť. Prehliadač dovolí zavrieť len kartu, ktorú otvoril portál –
  // inak ostaneme v karte s hláškou (nepresmerujeme na menu, aby používateľ nestratil prehľad).
  const tryCloseTab = () => {
    window.close();
    window.setTimeout(() => { if (!window.closed) showToast('Aplikácia je ukončená. Prehliadač nedovolil zavrieť kartu, zavrite ju prosím sami (Ctrl+W).'); }, 300);
  };
  // Zavrieť kartu z lišty: aplikáciu na serveri naozaj ukončí (pošle oknám Zavrieť), aby sa neskôr neobjavila
  // v inej karte zdieľaného spojenia. Ak sa aplikácia pýta na uloženie, karta ostane otvorená, kým používateľ
  // neodpovie; po ukončení aplikácie sa karta zavrie sama.
  const disconnectAndClose = () => {
    const mains = wins.filter((w) => isMainWindow(w) && (!knownApp.current || w.known));
    if (!clientRef.current || mains.length === 0) { disconnect(); tryCloseTab(); return; }
    closingApp.current = true;
    const st = (w: RemoteWindow) => autoMaximized.current.get(w.id);
    for (const w of mains) { const s = st(w); if (s) s.done = true; tunnelRef.current?.sendMessage('rsx-win', WIN_CMD.close, w.id); }
    showToast('Ukončujem aplikáciu…');
    window.clearTimeout(closeTimer.current);
    closeTimer.current = window.setTimeout(() => {
      if (closingApp.current && clientRef.current) showToast('Aplikácia sa ešte neukončila – ak sa pýta na uloženie, odpovedzte v jej okne. Karta sa potom zavrie sama.');
    }, 4000);
  };
  // Späť do menu portálu: prepne na kartu portálu, z ktorej sa aplikácia spustila (pomenovaná „rsx-portal“).
  // Ak už neexistuje, otvorí menu v novej karte; ak prehliadač nové okno nepovolí, menu otvorí v tejto karte.
  const goToMenu = () => {
    const w = window.open('', PORTAL_WINDOW);
    if (!w || w === window) { location.href = '/'; return; }
    try { if (w.location.href === 'about:blank') w.location.href = '/'; } catch { /* iný pôvod – necháme tak */ }
    w.focus();
  };
  const live = phase === 'connected';

  return (
    <div className={'session' + (fullscreen ? ' fullscreen' : '')}>
      <div className="session-bar" data-windows={mainWindows.map((w) => w.title).join(' | ')} data-geom={windowGeom()}>
        <button className="ghost small bar-btn menu-btn" onClick={goToMenu} title="Späť do menu portálu s aplikáciami" aria-label="Späť do menu">
          <BarIcon d={ICON.menu} /><span className="label">Menu</span>
        </button>
        {app && <AppIcon icon={app.icon} name={app.name} size={20} />}
        <span className="session-title">{app?.name ?? '…'}</span>
        <span className={'dot ' + phase} />
        <span className="session-status">{PHASE_LABEL[phase]}</span>
        {phase === 'connected' && listWindows.length > 1 && (
          <div className="window-list" role="tablist" aria-label="Okná aplikácie">
            {listWindows.map((w) => (
              <button key={w.id} className={'window-chip' + (w.show === 2 ? ' minimized' : '') + (isActiveChip(w) ? ' active' : '')}
                aria-selected={isActiveChip(w)} role="tab" onClick={() => focusWindow(w)}
                title={(w.show === 2 ? 'Obnoviť: ' : 'Prepnúť na: ') + w.title}>
                {w.title}
              </button>
            ))}
          </div>
        )}
        <div className="spacer" />
        {phase === 'connected' && mainWindow && (
          <>
            <BarButton icon={ICON.minimize} label="Minimalizovať" title="Minimalizovať okno aplikácie" onClick={() => windowCommand(WIN_CMD.minimize, mainWindow)} />
            {mainWindow.show === 3
              ? <BarButton icon={ICON.restore} label="Obnoviť veľkosť" title="Obnoviť pôvodnú veľkosť okna" onClick={() => windowCommand(WIN_CMD.restore, mainWindow)} />
              : <BarButton icon={ICON.maximize} label="Maximalizovať" title="Roztiahnuť okno na celú kartu" onClick={() => windowCommand(WIN_CMD.maximize, mainWindow)} />}
          </>
        )}
        {app?.upload && <BarButton icon={ICON.upload} label="Nahrať súbor" title="Nahrať súbor na disk Môj počítač – prenos" disabled={!live} onClick={() => fileInput.current?.click()} />}
        <BarButton icon={ICON.keys} label="Ctrl+Alt+Del" title="Odoslať Ctrl+Alt+Del (napr. zmena hesla, správca úloh)" disabled={!live} onClick={sendCad} />
        <BarButton icon={fullscreen ? ICON.exitFull : ICON.full} label={fullscreen ? 'Ukončiť celú obrazovku' : 'Celá obrazovka'} title="Celá obrazovka (zachytí aj klávesy ako Alt+Tab)" onClick={toggleFullscreen} />
        {live || phase === 'connecting' || phase === 'reconnecting'
          ? <>
            <BarButton icon={ICON.disconnect} label="Odpojiť" title="Odpojiť (aplikácia na serveri beží ďalej)" onClick={disconnect} />
            <BarButton icon={ICON.close} label="Zavrieť kartu" title="Ukončiť aplikáciu na serveri a zavrieť túto kartu" onClick={disconnectAndClose} />
          </>
          : phase !== 'checking' && phase !== 'confirm' && (
            phase === 'ended'
              ? <BarButton icon={ICON.play} label="Spustiť znova" title={`Spustiť ${app?.name ?? 'aplikáciu'} znova`} onClick={reconnect} />
              : <BarButton icon={ICON.play} label="Pripojiť" title="Pripojiť znova" onClick={reconnect} />)}
        <input ref={fileInput} type="file" multiple hidden onChange={(e) => e.target.files && uploadFiles(e.target.files)} />
      </div>
      <div
        className={'display' + (dragOver ? ' drag' : '')}
        ref={containerRef}
        onDragOver={(e) => { e.preventDefault(); setDragOver(true); }}
        onDragLeave={() => setDragOver(false)}
        onDrop={(e) => { e.preventDefault(); setDragOver(false); uploadFiles(e.dataTransfer.files); }}
      />
      {phase !== 'connected' && (
        <div className="overlay">
          <div className="overlay-card">
            {phase === 'checking' && <p>Načítavam…</p>}
            {phase === 'connecting' && <><div className="spinner" /><p>Pripájam {app?.name}…</p></>}
            {phase === 'reconnecting' && <><div className="spinner" /><p>Spojenie sa prerušilo, obnovujem ho…</p></>}
            {phase === 'ended' && (
              <>
                {app && <div className="overlay-app"><AppIcon icon={app.icon} name={app.name} size={48} /><span>{app.name}</span></div>}
                <h3>Aplikácia bola ukončená</h3>
                <p>V tejto karte bola spustená aplikácia <b>{app?.name ?? ''}</b>. Zavreli ste jej okno, takže sa ukončila.</p>
                <p><b>Túto kartu prehliadača môžete zavrieť.</b> Ak aplikáciu ešte potrebujete, spustite ju znova.</p>
                <div className="row">
                  <button className="primary" onClick={reconnect}>Spustiť znova</button>
                  <button onClick={closeTab}>Zavrieť kartu</button>
                  <button onClick={goToMenu}>Späť do menu</button>
                </div>
              </>
            )}
            {phase === 'loggedOut' && (
              <>
                {app && <div className="overlay-app"><AppIcon icon={app.icon} name={app.name} size={48} /><span>{app.name}</span></div>}
                <h3>Boli ste odhlásený</h3>
                <p>Z portálu ste sa odhlásili alebo vaše prihlásenie vypršalo, preto sa aplikácia <b>{app?.name ?? ''}</b> v tejto karte odpojila.</p>
                <p>Na serveri beží ďalej. Po prihlásení môžete pokračovať tam, kde ste skončili.</p>
                <div className="row">
                  <button className="primary" onClick={signIn}>Prihlásiť sa</button>
                  <button onClick={closeTab}>Zavrieť kartu</button>
                </div>
              </>
            )}
            {phase === 'confirm' && (
              <>
                <h3>Máte otvorenú reláciu v inom klientovi</h3>
                <p>Relácia je aktívna na zariadení <b>{otherClient}</b>. Pripojením ju prevezmete a aplikácie z druhého zariadenia sa presunú sem.</p>
                <div className="row">
                  <button className="primary" onClick={manualStart}>Pripojiť a prevziať</button>
                  <button onClick={() => window.close()}>Zrušiť</button>
                </div>
              </>
            )}
            {phase === 'disconnected' && (
              <>
                {app && <div className="overlay-app"><AppIcon icon={app.icon} name={app.name} size={48} /><span>{app.name}</span></div>}
                <h3>Spojenie s aplikáciou je prerušené</h3>
                <p>Aplikácia <b>{app?.name ?? ''}</b> na serveri beží ďalej. Po opätovnom pripojení budete pokračovať tam, kde ste skončili.</p>
                <div className="row">
                  <button className="primary" onClick={reconnect}>Pripojiť znova</button>
                  <button onClick={closeTab}>Zavrieť kartu</button>
                </div>
              </>
            )}
            {phase === 'error' && (
              <>
                <h3>{errCode === 0x0209 ? 'Aplikácia je otvorená inde' : errCode === 0x020A ? 'Relácia vypršala' : 'Spojenie zlyhalo'}</h3>
                <p>{message}</p>
                <div className="row">
                  {app && <button className="primary" onClick={reconnect}>{errCode === 0x0209 ? 'Pripojiť sem' : 'Skúsiť znova'}</button>}
                  <button onClick={goToMenu}>Späť do menu</button>
                </div>
              </>
            )}
          </div>
        </div>
      )}
      {phase === 'connected' && appStage !== 'shown' && (
        <div className="overlay splash">
          <div className="overlay-card">
            {app && <div className="overlay-app"><AppIcon icon={app.icon} name={app.name} size={56} /><span>{app.name}</span></div>}
            {appStage === 'starting' ? (
              <><div className="spinner" /><p>Spúšťam {app?.name ?? 'aplikáciu'}…</p></>
            ) : (
              <>
                <h3>Aplikácia sa nespustila</h3>
                <p>{app?.name ?? 'Aplikácia'} sa ani po dlhšom čase neotvorila. Skúste ju spustiť znova; ak problém trvá, kontaktujte správcu.</p>
                <div className="row">
                  <button className="primary" onClick={() => { disconnect(); manualStart(); }}>Spustiť znova</button>
                  <button onClick={() => setAppStage('shown')}>Zobraziť obrazovku servera</button>
                </div>
              </>
            )}
          </div>
        </div>
      )}
      {phase === 'connected' && allMinimized && (
        <div className="overlay">
          <div className="overlay-card">
            <h3>Minimalizované</h3>
            <p>{mainWindows.length === 1 ? `Okno ${mainWindows[0].title} je minimalizované.` : 'Všetky okná aplikácie sú minimalizované.'}</p>
            <div className="row">
              {mainWindows.map((w) => (
                <button key={w.id} className="primary" onClick={() => windowCommand(WIN_CMD.restore, w)}>
                  {mainWindows.length === 1 ? 'Obnoviť' : `Obnoviť: ${w.title}`}
                </button>
              ))}
            </div>
          </div>
        </div>
      )}
      {toast && <div className="toast">{toast}</div>}
    </div>
  );
}

// meno karty portálu (nastavuje main.tsx), aby sa na ňu dalo z karty aplikácie prepnúť
const PORTAL_WINDOW = 'rsx-portal';
// kanál medzi kartami portálu: odhlásenie v jednej karte odpojí aplikácie vo všetkých
const AUTH_CHANNEL = 'rsx-auth';

const ICON = {
  menu: 'M4 6h16M4 12h16M4 18h16',
  close: 'M6 6l12 12M18 6L6 18',
  minimize: 'M5 18h14',
  maximize: 'M5 5h14v14H5z',
  restore: 'M8 8h11v11H8zM5 16V5h11',
  upload: 'M12 16V4M7 9l5-5 5 5M5 20h14',
  keys: 'M3 7h18v10H3zM7 11h.01M11 11h.01M15 11h.01M8 14h8',
  full: 'M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5',
  exitFull: 'M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5',
  disconnect: 'M10 17l-5-5 5-5M5 12h11M14 4h5v16h-5',
  play: 'M7 4l12 8-12 8z',
};

function BarIcon({ d }: { d: string }) {
  return (
    <svg className="bar-icon" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={d} />
    </svg>
  );
}

/** Tlačidlo hornej lišty: ikona a popis; v úzkom okne ostane len ikona (popis je v tooltipe). */
function BarButton({ icon, label, title, onClick, disabled }: { icon: string; label: string; title: string; onClick: () => void; disabled?: boolean }) {
  return (
    <button className="ghost small bar-btn" disabled={disabled} onClick={onClick} title={title} aria-label={label}>
      <BarIcon d={icon} /><span className="label">{label}</span>
    </button>
  );
}
