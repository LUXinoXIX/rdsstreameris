import { useEffect, useState } from 'react';
import { api } from '../../lib/api';

export function SessionsAdmin() {
  const [list, setList] = useState<{ id: string; username: string; appName: string; clientIp?: string; started: string }[]>([]);
  const load = () => api.get<typeof list>('/api/admin/sessions').then(setList);
  useEffect(() => { load(); const t = setInterval(load, 10000); return () => clearInterval(t); }, []);
  return (
    <div className="card">
      <h2>Aktívne spojenia</h2>
      <table className="table">
        <thead><tr><th>Používateľ</th><th>Aplikácia</th><th>IP</th><th>Od</th><th></th></tr></thead>
        <tbody>
          {list.map((s) => (
            <tr key={s.id}>
              <td>{s.username}</td><td>{s.appName}</td><td className="mono small">{s.clientIp}</td><td>{new Date(s.started).toLocaleString('sk')}</td>
              <td className="right"><button className="ghost small danger" onClick={async () => { await api.del(`/api/admin/sessions/${encodeURIComponent(s.id)}`); load(); }}>Odpojiť</button></td>
            </tr>
          ))}
          {list.length === 0 && <tr><td colSpan={5} className="muted">Žiadne aktívne spojenia.</td></tr>}
        </tbody>
      </table>
      <p className="muted small">Odpojenie ukončí spojenie z prehliadača; relácia na serveri zostane odpojená a ukončí ju RDS podľa GPO.</p>
    </div>
  );
}

export function AuditAdmin() {
  const [list, setList] = useState<{ ts: string; username?: string; ip?: string; action: string; detail?: string }[]>([]);
  const [search, setSearch] = useState('');
  const load = () => api.get<typeof list>('/api/admin/audit?limit=500' + (search ? '&search=' + encodeURIComponent(search) : '')).then(setList);
  useEffect(() => { load(); }, []);
  return (
    <div className="card">
      <div className="row between"><h2>Audit</h2>
        <form className="row" onSubmit={(e) => { e.preventDefault(); load(); }}><input placeholder="Hľadať…" value={search} onChange={(e) => setSearch(e.target.value)} /><button>Hľadať</button></form>
      </div>
      <table className="table">
        <thead><tr><th>Čas</th><th>Používateľ</th><th>IP</th><th>Udalosť</th><th>Detail</th></tr></thead>
        <tbody>
          {list.map((a, i) => (
            <tr key={i}><td className="nowrap">{new Date(a.ts).toLocaleString('sk')}</td><td>{a.username}</td><td className="mono small">{a.ip}</td><td className="mono small">{a.action}</td><td className="small">{a.detail}</td></tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
