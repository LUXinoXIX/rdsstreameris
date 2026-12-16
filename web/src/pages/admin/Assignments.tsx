import { useEffect, useRef, useState } from 'react';
import { api, type AppAssignment, type AssignmentKind, type DirectoryEntry } from '../../lib/api';

export const kindLabel = (k: AssignmentKind) => (k === 'User' ? 'používateľ' : 'skupina');
export const kindIcon = (k: AssignmentKind) => (k === 'User' ? '👤' : '👥');

/** Rovnaké priradenie: rovnaký druh a SID, alebo (keď SID chýba) rovnaký názov. */
export const sameAssignment = (a: { kind: AssignmentKind; name: string; sid?: string }, b: { kind: AssignmentKind; name: string; sid?: string }) =>
  a.kind === b.kind && (a.sid && b.sid ? a.sid.toUpperCase() === b.sid.toUpperCase() : a.name.toLowerCase() === b.name.toLowerCase());

/** Meno bez domény (DOMENA\\meno → meno). */
export const shortName = (s: string) => s.trim().replace(/^.*\\/, '').trim();

/** Vyhľadávanie používateľov a skupín v AD (s oneskorením pri písaní). */
export function useDirectorySearch(query: string) {
  const [results, setResults] = useState<DirectoryEntry[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  useEffect(() => {
    const q = query.trim();
    if (q.length < 2) { setResults([]); setError(null); setLoading(false); return; }
    let cancelled = false;
    setLoading(true);
    const t = setTimeout(() => {
      api.get<DirectoryEntry[]>('/api/admin/directory/search?q=' + encodeURIComponent(q))
        .then((r) => { if (!cancelled) { setResults(r); setError(null); } })
        .catch((e) => { if (!cancelled) { setResults([]); setError((e as Error).message); } })
        .finally(() => { if (!cancelled) setLoading(false); });
    }, 300);
    return () => { cancelled = true; clearTimeout(t); };
  }, [query]);
  return { results, error, loading };
}

export function AssignmentTag({ a, onRemove }: { a: AppAssignment; onRemove?: () => void }) {
  return (
    <span className={'assign-tag' + (a.sid ? '' : ' nosid')} title={a.sid ? `${kindLabel(a.kind)} · ${a.sid}` : `${kindLabel(a.kind)} · nenájdené v AD, platí podľa názvu`}>
      <span aria-hidden>{kindIcon(a.kind)}</span>
      <b>{a.name}</b>
      {a.displayName && <span className="muted">{a.displayName}</span>}
      {onRemove && <button type="button" className="link" aria-label={`Odobrať ${a.name}`} onClick={onRemove}>✕</button>}
    </span>
  );
}

/** Výber používateľov a skupín z AD pre aplikáciu; keď AD nevie odpovedať, dá sa pridať aj ručne podľa názvu. */
export function AssignmentPicker({ value, onChange }: { value: AppAssignment[]; onChange: (v: AppAssignment[]) => void }) {
  const [query, setQuery] = useState('');
  const [open, setOpen] = useState(false);
  const [manualKind, setManualKind] = useState<AssignmentKind>('Group');
  const { results, error, loading } = useDirectorySearch(query);
  const box = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const close = (e: MouseEvent) => { if (box.current && !box.current.contains(e.target as Node)) setOpen(false); };
    document.addEventListener('mousedown', close);
    return () => document.removeEventListener('mousedown', close);
  }, []);

  const add = (a: AppAssignment) => {
    if (!value.some((v) => sameAssignment(v, a))) onChange([...value, a]);
    setQuery('');
    setOpen(false);
  };
  const manual = shortName(query);

  return (
    <div className="assign">
      <div className="assign-tags">
        {value.length === 0 && <span className="muted small">Nikto nepriradený: aplikáciu uvidia len administrátori.</span>}
        {value.map((a, i) => <AssignmentTag key={a.kind + (a.sid ?? a.name)} a={a} onRemove={() => onChange(value.filter((_, j) => j !== i))} />)}
      </div>
      <div className="assign-search" ref={box}>
        <input
          value={query}
          onChange={(e) => { setQuery(e.target.value); setOpen(true); }}
          onFocus={() => setOpen(true)}
          onKeyDown={(e) => { if (e.key === 'Escape') setOpen(false); if (e.key === 'Enter') e.preventDefault(); }}
          placeholder="Pridať používateľa alebo skupinu z AD (aspoň 2 znaky)"
          aria-label="Pridať používateľa alebo skupinu"
        />
        {open && query.trim().length >= 2 && (
          <div className="assign-results" role="listbox">
            {loading && results.length === 0 && <div className="muted small pad">Hľadám v AD…</div>}
            {error && <div className="notice error small">{error}</div>}
            {!loading && !error && results.length === 0 && <div className="muted small pad">Nič sa nenašlo.</div>}
            {results.map((r) => {
              const taken = value.some((v) => sameAssignment(v, r));
              return (
                <button type="button" key={r.kind + (r.sid ?? r.name)} className="assign-result" disabled={taken} role="option" aria-selected={false}
                  onClick={() => add({ kind: r.kind, name: r.name, sid: r.sid, displayName: r.displayName })}>
                  <span aria-hidden>{kindIcon(r.kind)}</span>
                  <span><b>{r.name}</b>{r.displayName && <> · {r.displayName}</>}<div className="muted small">{kindLabel(r.kind)}{r.detail && <> · {r.detail}</>}{taken && ' · už priradené'}</div></span>
                </button>
              );
            })}
            {manual && (
              <div className="assign-manual small">
                <span className="muted">Nie je v zozname? Pridať ručne podľa názvu:</span>
                <select value={manualKind} onChange={(e) => setManualKind(e.target.value as AssignmentKind)} aria-label="Typ">
                  <option value="Group">skupina</option>
                  <option value="User">používateľ</option>
                </select>
                <button type="button" className="small" onClick={() => add({ kind: manualKind, name: manual })}>Pridať „{manual}“</button>
              </div>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
