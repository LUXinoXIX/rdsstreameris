import { useEffect, useState } from 'react';
import { api, type AppDefinition } from '../../lib/api';
import { AppIcon } from '../Home';
import { AssignmentPicker, AssignmentTag } from './Assignments';

const empty: AppDefinition = {
  id: '', name: '', alias: '', exePath: '', assignments: [], printing: 'Agent',
  clipboardCopy: true, clipboardPaste: true, drive: true, upload: true, download: true, audio: true,
  requiresSmartCard: false, startMaximized: false, enabled: true, sortOrder: 0,
};

const slug = (s: string) => s.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 60);

export default function AppsAdmin() {
  const [apps, setApps] = useState<AppDefinition[]>([]);
  const [edit, setEdit] = useState<AppDefinition | null>(null);
  const [isNew, setIsNew] = useState(false);
  const [msg, setMsg] = useState<{ kind: 'ok' | 'error' | 'warn'; text: string } | null>(null);

  const load = () => api.get<AppDefinition[]>('/api/admin/apps').then(setApps);
  useEffect(() => { load(); }, []);

  const save = async () => {
    if (!edit) return;
    try {
      const id = edit.id || slug(edit.name);
      // allowedGroups (starý formát) server odvodí z priradení; neposielame ho, aby sa odobraté skupiny nevrátili.
      const { allowedGroups: _legacy, ...body } = edit;
      const r = await api.put<{ warning?: string; published: boolean }>(`/api/admin/apps/${encodeURIComponent(id)}`, { ...body, id });
      setMsg(r.warning ? { kind: 'warn', text: 'Uložené, ale: ' + r.warning } : { kind: 'ok', text: r.published ? 'Uložené a publikované ako RemoteApp.' : 'Uložené.' });
      setEdit(null);
      load();
    } catch (e) {
      setMsg({ kind: 'error', text: (e as Error).message });
    }
  };

  const remove = async (a: AppDefinition) => {
    if (!confirm(`Odstrániť aplikáciu ${a.name}? Odstráni sa aj RemoteApp ${a.alias} zo servera.`)) return;
    await api.del(`/api/admin/apps/${a.id}`);
    load();
  };

  const onIcon = (f: File | undefined) => {
    if (!f || !edit) return;
    if (f.size > 256 * 1024) { setMsg({ kind: 'error', text: 'Ikona môže mať max. 256 kB.' }); return; }
    const r = new FileReader();
    r.onload = () => setEdit({ ...edit, icon: String(r.result) });
    r.readAsDataURL(f);
  };

  if (edit) {
    const set = (p: Partial<AppDefinition>) => setEdit({ ...edit, ...p });
    return (
      <div className="card">
        <h2>{isNew ? 'Publikovať aplikáciu' : `Upraviť: ${edit.name}`}</h2>
        {msg && <div className={'notice ' + msg.kind}>{msg.text}</div>}
        <div className="form-grid">
          <label>Názov<input value={edit.name} onChange={(e) => set({ name: e.target.value })} placeholder="napr. Účtovníctvo" /></label>
          <label>Kategória<input value={edit.category ?? ''} onChange={(e) => set({ category: e.target.value || undefined })} placeholder="napr. Kancelária" /></label>
          <label className="span2">Popis<input value={edit.description ?? ''} onChange={(e) => set({ description: e.target.value || undefined })} /></label>
          <label className="span2">Cesta k programu na serveri (.exe)<input value={edit.exePath} onChange={(e) => set({ exePath: e.target.value })} placeholder="C:\Program Files\Firma\App\app.exe" /></label>
          <label>Argumenty<input value={edit.arguments ?? ''} onChange={(e) => set({ arguments: e.target.value || undefined })} /></label>
          <label>Pracovný priečinok<input value={edit.workingDirectory ?? ''} onChange={(e) => set({ workingDirectory: e.target.value || undefined })} /></label>
          <label>Alias RemoteApp (prefix RSX_ sa doplní)<input value={edit.alias} onChange={(e) => set({ alias: e.target.value })} placeholder="automaticky z názvu" disabled={!isNew && !!edit.alias} /></label>
          <label>Poradie<input type="number" value={edit.sortOrder} onChange={(e) => set({ sortOrder: Number(e.target.value) })} /></label>
          <div className="span2 field">
            <span className="field-label">Kto aplikáciu vidí (používatelia a skupiny z AD)</span>
            <AssignmentPicker value={edit.assignments} onChange={(assignments) => set({ assignments })} />
          </div>
          <label>Tlač
            <select value={edit.printing} onChange={(e) => set({ printing: e.target.value as AppDefinition['printing'] })}>
              <option value="Agent">Lokálna tlačiareň cez agenta (PDF ako záloha)</option>
              <option value="Pdf">Len PDF na stiahnutie</option>
              <option value="Disabled">Zakázaná</option>
            </select>
          </label>
          <label>Ikona (PNG/SVG)
            <span className="row"><AppIcon icon={edit.icon} name={edit.name || '?'} size={32} /><input type="file" accept="image/png,image/svg+xml,image/jpeg,image/webp" onChange={(e) => onIcon(e.target.files?.[0])} />
            {edit.icon && <button type="button" className="link" onClick={() => set({ icon: undefined })}>odstrániť</button>}</span>
          </label>
        </div>
        <fieldset className="checks">
          <legend>Okno</legend>
          <label className="check"><input type="checkbox" checked={!!edit.startMaximized} onChange={(e) => set({ startMaximized: e.target.checked })} /> Spustiť maximalizovane (okno aplikácie sa roztiahne na celú kartu prehliadača)</label>
        </fieldset>
        <fieldset className="checks">
          <legend>Povolenia</legend>
          <label className="check"><input type="checkbox" checked={edit.clipboardCopy} onChange={(e) => set({ clipboardCopy: e.target.checked })} /> Kopírovanie zo servera do PC</label>
          <label className="check"><input type="checkbox" checked={edit.clipboardPaste} onChange={(e) => set({ clipboardPaste: e.target.checked })} /> Vkladanie z PC na server</label>
          <label className="check"><input type="checkbox" checked={edit.drive} onChange={(e) => set({ drive: e.target.checked })} /> Disk „Môj počítač – prenos“</label>
          <label className="check"><input type="checkbox" checked={edit.upload} onChange={(e) => set({ upload: e.target.checked })} /> Nahrávanie súborov</label>
          <label className="check"><input type="checkbox" checked={edit.download} onChange={(e) => set({ download: e.target.checked })} /> Sťahovanie súborov</label>
          <label className="check"><input type="checkbox" checked={edit.audio} onChange={(e) => set({ audio: e.target.checked })} /> Zvuk</label>
          <label className="check"><input type="checkbox" checked={edit.requiresSmartCard} onChange={(e) => set({ requiresSmartCard: e.target.checked })} /> Vyžaduje čítačku kariet (otvorí sa v RDP klientovi cez .rdp)</label>
          <label className="check"><input type="checkbox" checked={edit.enabled} onChange={(e) => set({ enabled: e.target.checked })} /> Aplikácia je zapnutá</label>
        </fieldset>
        <div className="row">
          <button className="primary" onClick={save} disabled={!edit.name || !edit.exePath}>Uložiť a publikovať</button>
          <button onClick={() => { setEdit(null); setMsg(null); }}>Zrušiť</button>
        </div>
      </div>
    );
  }

  return (
    <div className="card">
      <div className="row between">
        <h2>Aplikácie</h2>
        <button className="primary" onClick={() => { setEdit({ ...empty }); setIsNew(true); setMsg(null); }}>+ Publikovať aplikáciu</button>
      </div>
      {msg && <div className={'notice ' + msg.kind}>{msg.text}</div>}
      <table className="table">
        <thead><tr><th></th><th>Názov</th><th>Alias</th><th>Prístup</th><th>Tlač</th><th>Režim</th><th></th></tr></thead>
        <tbody>
          {apps.map((a) => (
            <tr key={a.id} className={a.enabled ? '' : 'disabled'}>
              <td><AppIcon icon={a.icon} name={a.name} size={28} /></td>
              <td><b>{a.name}</b><div className="muted small">{a.exePath}</div></td>
              <td className="mono small">{a.alias}</td>
              <td className="small">{a.assignments.length ? <div className="assign-tags">{a.assignments.map((x) => <AssignmentTag key={x.kind + (x.sid ?? x.name)} a={x} />)}</div> : <span className="muted">len admini</span>}</td>
              <td className="small">{{ Agent: 'agent + PDF', Pdf: 'PDF', Disabled: 'nie' }[a.printing]}</td>
              <td className="small">{a.requiresSmartCard ? 'RDP klient (karta)' : 'prehliadač'}</td>
              <td className="right nowrap">
                <button className="ghost small" onClick={() => { setEdit(a); setIsNew(false); setMsg(null); }}>Upraviť</button>
                <button className="ghost small danger" onClick={() => remove(a)}>Odstrániť</button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
