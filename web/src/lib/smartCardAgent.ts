/**
 * Čítačka kariet cez lokálneho agenta (prototyp): portál posiela volania WinSCard zo servera ako inštrukciu
 * rsx-scard, prehliadač ich cez WebSocket ws://127.0.0.1:<port>/scard odovzdá agentovi a odpoveď vráti portálu.
 * Prehliadač obsah nečíta ani neukladá (sú v ňom APDU príkazy karty, aj PIN).
 * Správa pre agenta: u32 id (little-endian) + požiadavka; odpoveď: u32 id + odpoveď.
 */
export class SmartCardAgent {
  private ws: WebSocket | null = null;
  private opening: Promise<WebSocket | null> | null = null;
  private pending = new Map<number, (data: Uint8Array | null) => void>();
  private next = 1;
  private failedAt = 0;
  private closed = false;

  constructor(private readonly port: number) {}

  private open(): Promise<WebSocket | null> {
    if (this.ws && this.ws.readyState === WebSocket.OPEN) return Promise.resolve(this.ws);
    if (this.opening) return this.opening;
    // agent nebeží: neskúšame pri každom volaní znova (server sa pýta každých pár sekúnd)
    if (Date.now() - this.failedAt < 3000) return Promise.resolve(null);
    this.opening = new Promise<WebSocket | null>((resolve) => {
      let ws: WebSocket;
      try {
        ws = new WebSocket(`ws://127.0.0.1:${this.port}/scard`);
      } catch {
        this.failedAt = Date.now();
        resolve(null);
        return;
      }
      ws.binaryType = 'arraybuffer';
      const timer = window.setTimeout(() => { ws.close(); }, 3000);
      ws.onopen = () => {
        window.clearTimeout(timer);
        this.ws = ws;
        resolve(ws);
      };
      ws.onmessage = (e) => {
        if (!(e.data instanceof ArrayBuffer) || e.data.byteLength < 4) return;
        const id = new DataView(e.data).getUint32(0, true);
        const done = this.pending.get(id);
        if (done) { this.pending.delete(id); done(new Uint8Array(e.data, 4)); }
      };
      ws.onclose = () => {
        window.clearTimeout(timer);
        if (this.ws === ws) this.ws = null;
        else { this.failedAt = Date.now(); resolve(null); }
        for (const done of this.pending.values()) done(null);
        this.pending.clear();
      };
    }).finally(() => { this.opening = null; });
    return this.opening;
  }

  /** Vykoná volanie u agenta; null = agent nie je dostupný alebo neodpovedal. */
  async call(request: Uint8Array, timeoutMs = 120_000): Promise<Uint8Array | null> {
    if (this.closed) return null;
    const ws = await this.open();
    if (!ws) return null;
    const id = this.next++ >>> 0;
    if (this.next > 0x7fffffff) this.next = 1;
    const msg = new Uint8Array(4 + request.length);
    new DataView(msg.buffer).setUint32(0, id, true);
    msg.set(request, 4);
    return new Promise<Uint8Array | null>((resolve) => {
      const timer = window.setTimeout(() => { this.pending.delete(id); resolve(null); }, timeoutMs);
      this.pending.set(id, (data) => { window.clearTimeout(timer); resolve(data); });
      try { ws.send(msg); } catch { this.pending.delete(id); window.clearTimeout(timer); resolve(null); }
      msg.fill(0);
    });
  }

  close() {
    this.closed = true;
    this.ws?.close();
    this.ws = null;
  }
}

export function base64ToBytes(b64: string): Uint8Array {
  const bin = atob(b64);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

export function bytesToBase64(bytes: Uint8Array): string {
  let bin = '';
  for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(bin);
}
