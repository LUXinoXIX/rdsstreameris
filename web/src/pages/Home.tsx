import { useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { api, type AppTile, type Me, type Theme } from '../lib/api';
import { Logo, themeNames, useBranding } from '../lib/branding';

/** Téma, ktorá sa práve zobrazuje (používateľova voľba, ak ju admin povolil, inak téma od admina). */
export function useActiveTheme(): Theme {
  const { config, userTheme } = useBranding();
  return (config?.allowUserTheme && userTheme) || config?.theme || 'Default';
}

/** Výber témy v hlavičke – len keď to admin povolil. Voľba sa pamätá v prehliadači. */
function ThemePicker() {
  const { config, userTheme, setUserTheme } = useBranding();
  if (!config?.allowUserTheme) return null;
  return (
    <select className="theme-picker" value={userTheme ?? ''} onChange={(e) => setUserTheme((e.target.value || null) as Theme | null)} aria-label="Vzhľad" title="Vzhľad portálu">
      <option value="">Vzhľad: podľa správcu</option>
      {(Object.keys(themeNames) as Theme[]).map((t) => <option key={t} value={t}>{themeNames[t]}</option>)}
    </select>
  );
}

export function Header({ me }: { me: Me | null }) {
  const logout = async () => {
    await api.post('/api/auth/logout');
    // ostatné karty (spustené aplikácie) sa hneď dozvedia o odhlásení
    if (typeof BroadcastChannel !== 'undefined') { const ch = new BroadcastChannel('rsx-auth'); ch.postMessage('logout'); ch.close(); }
    location.href = '/login';
  };
  return (
    <header className="topbar">
      <Link to="/" className="brand"><Logo height={30} onBar /></Link>
      <div className="spacer" />
      <ThemePicker />
      {me?.isAdmin && <Link to="/admin" className="btn ghost">Administrácia</Link>}
      <span className="user" title={me?.username}>{me?.displayName}</span>
      <button className="ghost" onClick={logout}>Odhlásiť</button>
    </header>
  );
}

export function AppIcon({ icon, name, size = 48 }: { icon?: string; name: string; size?: number }) {
  if (icon) return <img src={icon} alt="" width={size} height={size} className="app-icon" />;
  return <div className="app-icon placeholder" style={{ width: size, height: size, fontSize: size * 0.45 }}>{name.slice(0, 1).toUpperCase()}</div>;
}

export function openApp(app: Pick<AppTile, 'id' | 'native'>) {
  if (app.native) {
    // Aplikácia s čítačkou kariet: stiahne sa .rdp pre natívny RDP klient (mstsc / Windows App).
    location.href = `/api/apps/${encodeURIComponent(app.id)}/rdp`;
    return;
  }
  // Každá aplikácia vo vlastnom okne; rovnaký názov okna = opätovné použitie existujúcej karty.
  window.open(`/app/${encodeURIComponent(app.id)}`, `rsx-${app.id}`);
}

export default function Home({ me }: { me: Me | null }) {
  const [apps, setApps] = useState<AppTile[] | null>(null);
  const [search, setSearch] = useState('');
  const [category, setCategory] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => { api.get<AppTile[]>('/api/apps').then(setApps).catch((e) => setError(e.message)); }, []);

  const categories = useMemo(() => [...new Set((apps ?? []).map((a) => a.category).filter(Boolean) as string[])].sort(), [apps]);
  const filtered = (apps ?? []).filter((a) =>
    (!category || a.category === category) &&
    (!search || a.name.toLowerCase().includes(search.toLowerCase()) || a.description?.toLowerCase().includes(search.toLowerCase())));
  const favorites = filtered.filter((a) => a.favorite);
  const sidebar = useActiveTheme() === 'Sidebar';

  const toggleFav = async (a: AppTile) => {
    await api.post(`/api/apps/${a.id}/favorite`, { favorite: !a.favorite });
    setApps((list) => list?.map((x) => (x.id === a.id ? { ...x, favorite: !x.favorite } : x)) ?? null);
  };

  const Tile = ({ a }: { a: AppTile }) => (
    <div className="tile" role="button" tabIndex={0} onClick={() => openApp(a)} onKeyDown={(e) => e.key === 'Enter' && openApp(a)} title={a.description ?? a.name}>
      <button className={'fav' + (a.favorite ? ' on' : '')} aria-label="Obľúbené" onClick={(e) => { e.stopPropagation(); toggleFav(a); }}>★</button>
      <AppIcon icon={a.icon} name={a.name} size={56} />
      <div className="tile-name">{a.name}</div>
      {a.native && <div className="badge" title="Otvorí sa v RDP klientovi s presmerovaním čítačky kariet">čítačka kariet</div>}
    </div>
  );

  return (
    <div className="page">
      <Header me={me} />
      <div className={sidebar ? 'with-side' : 'no-side'}>
      {sidebar && (
        <nav className="portal-side" aria-label="Kategórie">
          <button className={!category ? 'on' : ''} onClick={() => setCategory(null)}>Všetky aplikácie</button>
          {categories.map((c) => <button key={c} className={category === c ? 'on' : ''} onClick={() => setCategory(c)}>{c}</button>)}
          {me?.isAdmin && <Link to="/admin">Administrácia</Link>}
        </nav>
      )}
      <main className="content">
        <div className="toolbar">
          <input className="search" placeholder="Hľadať aplikáciu…" value={search} onChange={(e) => setSearch(e.target.value)} autoFocus />
          {!sidebar && categories.length > 0 && (
            <div className="chips">
              <button className={!category ? 'chip on' : 'chip'} onClick={() => setCategory(null)}>Všetky</button>
              {categories.map((c) => <button key={c} className={category === c ? 'chip on' : 'chip'} onClick={() => setCategory(c)}>{c}</button>)}
            </div>
          )}
        </div>
        {error && <div className="notice error">{error}</div>}
        {apps && apps.length === 0 && <div className="empty">Nemáte pridelené žiadne aplikácie. Kontaktujte správcu.</div>}
        {favorites.length > 0 && (
          <>
            <h3 className="section">Obľúbené</h3>
            <div className="grid">{favorites.map((a) => <Tile key={a.id} a={a} />)}</div>
            <h3 className="section">Všetky aplikácie</h3>
          </>
        )}
        <div className="grid">{filtered.map((a) => <Tile key={a.id} a={a} />)}</div>
      </main>
      </div>
    </div>
  );
}
