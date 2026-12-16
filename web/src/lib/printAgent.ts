/** Lokálny tlačový agent (RsxPrintAgent) počúva na http://127.0.0.1:<port>. */
export async function agentStatus(port: number): Promise<{ version: string; printer: string } | null> {
  try {
    const ctrl = new AbortController();
    const t = setTimeout(() => ctrl.abort(), 1500);
    const r = await fetch(`http://127.0.0.1:${port}/status`, { signal: ctrl.signal });
    clearTimeout(t);
    return r.ok ? await r.json() : null;
  } catch {
    return null;
  }
}

export async function printViaAgent(port: number, pdf: Blob, title: string): Promise<boolean> {
  try {
    const r = await fetch(`http://127.0.0.1:${port}/print?title=${encodeURIComponent(title)}`, {
      method: 'POST',
      body: pdf,
      headers: { 'Content-Type': 'application/pdf' },
    });
    return r.ok;
  } catch {
    return false;
  }
}

export function downloadBlob(blob: Blob, filename: string) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}
