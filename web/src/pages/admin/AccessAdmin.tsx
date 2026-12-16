import { useState } from 'react';
import { api, type AccessReport } from '../../lib/api';
import { AppIcon } from '../Home';
import { useDirectorySearch } from './Assignments';

/** Prehľad: ktoré aplikácie uvidí konkrétny používateľ a cez aké priradenie. */
export default function AccessAdmin() {
  const [query, setQuery] = useState('');
  const [report, setReport] = useState<AccessReport | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [suggest, setSuggest] = useState(false);
  const { results } = useDirectorySearch(suggest ? query : '');
  const users = results.filter((r) => r.kind === 'User');

  const check = async (user: string) => {
    if (!user.trim()) return;
    setSuggest(false);
    setBusy(true);
    setError(null);
    try {
      setReport(await api.get<AccessReport>('/api/admin/access?user=' + encodeURIComponent(user.trim())));
    } catch (e) {
      setReport(null);
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  const visible = report?.apps.filter((a) => a.visible) ?? [];
  const hidden = report?.apps.filter((a) => !a.visible) ?? [];

  return (
    <div className="card">
      <h2>Prístupy</h2>
      <p className="muted small">Zadajte používateľa z AD a uvidíte, ktoré aplikácie mu portál ukáže. Zmena členstva v AD sa používateľovi prejaví po ďalšom prihlásení.</p>
      <form className="row assign-search" onSubmit={(e) => { e.preventDefault(); check(query); }}>
        <input value={query} onChange={(e) => { setQuery(e.target.value); setSuggest(true); }} placeholder="meno, napr. jan.vzor" aria-label="Používateľ" style={{ flex: 1 }} />
        <button className="primary" disabled={busy || !query.trim()}>{busy ? 'Zisťujem…' : 'Zobraziť'}</button>
        {suggest && users.length > 0 && (
          <div className="assign-results">
            {users.map((u) => (
              <button type="button" key={u.sid ?? u.name} className="assign-result" onClick={() => { setQuery(u.name); check(u.name); }}>
                <span aria-hidden>👤</span><span><b>{u.name}</b>{u.displayName && <> · {u.displayName}</>}{u.detail && <div className="muted small">{u.detail}</div>}</span>
              </button>
            ))}
          </div>
        )}
      </form>
      {error && <div className="notice error">{error}</div>}
      {report && (
        <>
          <h3>{report.user.displayName ? <>{report.user.displayName} <span className="muted small">({report.user.name})</span></> : report.user.name}</h3>
          {report.isAdmin && <div className="notice">Používateľ je administrátor portálu: vidí všetky zapnuté aplikácie.</div>}
          <table className="table">
            <thead><tr><th></th><th>Aplikácia</th><th>Vidí</th><th>Prečo</th></tr></thead>
            <tbody>
              {[...visible, ...hidden].map((a) => (
                <tr key={a.id} className={a.visible ? '' : 'disabled'}>
                  <td><AppIcon icon={a.icon} name={a.name} size={24} /></td>
                  <td><b>{a.name}</b>{!a.enabled && <span className="muted small"> (vypnutá)</span>}</td>
                  <td>{a.visible ? 'áno' : 'nie'}</td>
                  <td className="small">{a.via ?? <span className="muted">nemá priradenie</span>}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <details className="small" style={{ marginTop: 12 }}>
            <summary>Skupiny v AD ({report.groups.length})</summary>
            <p>{report.groups.map((g) => g.name).join(', ') || <span className="muted">žiadne</span>}</p>
          </details>
        </>
      )}
    </div>
  );
}
