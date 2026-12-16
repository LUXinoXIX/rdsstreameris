import { useState } from 'react';
import type { AppAssignment, AssignmentKind } from '../../lib/api';

export const kindLabel = (k: AssignmentKind) => (k === 'User' ? 'používateľ' : 'skupina');
export const kindIcon = (k: AssignmentKind) => (k === 'User' ? '👤' : '👥');

/** Rovnaké priradenie: rovnaký druh a SID, alebo (keď SID chýba) rovnaký názov. */
export const sameAssignment = (a: { kind: AssignmentKind; name: string; sid?: string }, b: { kind: AssignmentKind; name: string; sid?: string }) =>
  a.kind === b.kind && (a.sid && b.sid ? a.sid.toUpperCase() === b.sid.toUpperCase() : a.name.toLowerCase() === b.name.toLowerCase());

/** Meno bez domény (DOMENA\\meno → meno). */
export const shortName = (s: string) => s.trim().replace(/^.*\\/, '').trim();

export function AssignmentTag({ a, onRemove }: { a: AppAssignment; onRemove?: () => void }) {
  return (
    <span className={'assign-tag' + (a.sid ? '' : ' nosid')} title={a.sid ? `${kindLabel(a.kind)} · ${a.sid}` : `${kindLabel(a.kind)} · platí podľa názvu`}>
      <span aria-hidden>{kindIcon(a.kind)}</span>
      <b>{a.name}</b>
      {a.displayName && <span className="muted">{a.displayName}</span>}
      {onRemove && <button type="button" className="link" aria-label={`Odobrať ${a.name}`} onClick={onRemove}>✕</button>}
    </span>
  );
}

/** Výber používateľov a skupín, ktorí aplikáciu vidia. */
export function AssignmentPicker({ value, onChange }: { value: AppAssignment[]; onChange: (v: AppAssignment[]) => void }) {
  const [query, setQuery] = useState('');
  const [kind, setKind] = useState<AssignmentKind>('Group');
  const name = shortName(query);

  const add = (a: AppAssignment) => {
    if (!value.some((v) => sameAssignment(v, a))) onChange([...value, a]);
    setQuery('');
  };

  return (
    <div className="assign">
      <div className="assign-tags">
        {value.length === 0 && <span className="muted small">Nikto nepriradený: aplikáciu uvidia len administrátori.</span>}
        {value.map((a, i) => <AssignmentTag key={a.kind + (a.sid ?? a.name)} a={a} onRemove={() => onChange(value.filter((_, j) => j !== i))} />)}
      </div>
      <div className="row assign-add">
        <select value={kind} onChange={(e) => setKind(e.target.value as AssignmentKind)} aria-label="Typ">
          <option value="Group">skupina</option>
          <option value="User">používateľ</option>
        </select>
        <input
          value={query}
          onChange={(e) => setQuery(e.target.value)}
          onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); if (name) add({ kind, name }); } }}
          placeholder={kind === 'Group' ? 'názov skupiny, napr. APP-Uctovnictvo' : 'prihlasovacie meno, napr. jan.vzor'}
          aria-label="Názov"
        />
        <button type="button" disabled={!name} onClick={() => add({ kind, name })}>Pridať</button>
      </div>
    </div>
  );
}
