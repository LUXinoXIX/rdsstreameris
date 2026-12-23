import { useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { api, type AppTile, type Me } from '../lib/api';
import { Logo } from '../lib/branding';
import '@fontsource-variable/figtree';

async function logout() {
  await api.post('/api/auth/logout');
  // ostatné karty (spustené aplikácie) sa hneď dozvedia o odhlásení
  if (typeof BroadcastChannel !== 'undefined') { const ch = new BroadcastChannel('rsx-auth'); ch.postMessage('logout'); ch.close(); }
  location.href = '/login';
}

export function Header({ me }: { me: Me | null }) {
  return (
    <header className="topbar">
      <Link to="/" className="brand"><Logo height={30} /></Link>
      <div className="spacer" />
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

/** Text bez diakritiky a veľkosti písmen, aby „uctovnictvo“ našlo „Účtovníctvo“. */
const plain = (s: string) => s.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase();

function FavButton({ app, onToggle }: { app: AppTile; onToggle: (a: AppTile) => void }) {
  return (
    <button className={'fav' + (app.favorite ? ' on' : '')} aria-pressed={app.favorite} aria-label={`Obľúbené: ${app.name}`}
      title={app.favorite ? 'Odobrať z obľúbených' : 'Pridať medzi obľúbené'} onClick={() => onToggle(app)}>
      <svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" strokeWidth="1.7" strokeLinejoin="round">
        <path d="M12 3.5l2.6 5.4 5.9.8-4.3 4.1 1 5.9-5.2-2.8-5.2 2.8 1-5.9-4.3-4.1 5.9-.8z" />
      </svg>
    </button>
  );
}

/** Aplikácia v menu: veľká karta (obľúbené) alebo riadok (zoznam všetkých). */
function AppEntry({ app, big, onToggle }: { app: AppTile; big?: boolean; onToggle: (a: AppTile) => void }) {
  return (
    <div className={big ? 'app-card' : 'app-row'}>
      <button className="app-open" onClick={() => openApp(app)} title={app.description ?? app.name}>
        <AppIcon icon={app.icon} name={app.name} size={big ? 68 : 50} />
        <span className="app-text">
          <span className="app-name">{app.name}</span>
          {app.description && <span className="app-desc">{app.description}</span>}
          {app.native && <span className="app-native" title="Otvorí sa v RDP klientovi s presmerovaním čítačky kariet">Čítačka kariet</span>}
        </span>
      </button>
      <FavButton app={app} onToggle={onToggle} />
    </div>
  );
}

export default function Home({ me }: { me: Me | null }) {
  const [apps, setApps] = useState<AppTile[] | null>(null);
  const [search, setSearch] = useState('');
  const [category, setCategory] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => { api.get<AppTile[]>('/api/apps').then(setApps).catch((e) => setError(e.message)); }, []);

  const categories = useMemo(() => [...new Set((apps ?? []).map((a) => a.category).filter(Boolean) as string[])].sort((a, b) => a.localeCompare(b, 'sk')), [apps]);
  const query = plain(search.trim());
  const filtered = (apps ?? []).filter((a) =>
    (!category || a.category === category) &&
    (!query || plain(a.name).includes(query) || plain(a.description ?? '').includes(query)));
  // Pri hľadaní alebo vybranej kategórii sa ukáže len jeden zoznam výsledkov.
  const favorites = query || category ? [] : filtered.filter((a) => a.favorite);

  const toggleFav = async (a: AppTile) => {
    try {
      await api.post(`/api/apps/${encodeURIComponent(a.id)}/favorite`, { favorite: !a.favorite });
      setApps((list) => list?.map((x) => (x.id === a.id ? { ...x, favorite: !x.favorite } : x)) ?? null);
    } catch (e) {
      setError((e as Error).message);
    }
  };

  return (
    <div className="home">
      <div className={'home-band' + (favorites.length > 0 ? ' with-favorites' : '')}>
        <header className="home-top">
          <Link to="/" className="home-brand"><Logo height={30} plate /></Link>
          <div className="home-actions">
            {me?.isAdmin && <Link to="/admin" className="home-action">Administrácia</Link>}
            <button className="home-action" onClick={logout}>Odhlásiť</button>
          </div>
        </header>
        <div className="home-hero">
          <h1 title={me?.username}>Dobrý deň{me?.displayName ? `, ${me.displayName}` : ''}</h1>
          <label className="home-search">
            <svg aria-hidden="true" width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
              <circle cx="11" cy="11" r="7" /><path d="M16.2 16.2L21 21" />
            </svg>
            <input type="search" aria-label="Hľadať aplikáciu" placeholder="Hľadať aplikáciu" value={search} onChange={(e) => setSearch(e.target.value)} autoFocus />
          </label>
        </div>
      </div>
      <main className="home-main">
        {favorites.length > 0 && (
          <section className="home-favorites" aria-label="Obľúbené">
            {favorites.map((a) => <AppEntry key={a.id} app={a} big onToggle={toggleFav} />)}
          </section>
        )}
        {error && <div className="notice error">{error}</div>}
        {apps && apps.length === 0 && <div className="empty">Nemáte pridelené žiadne aplikácie. Kontaktujte správcu.</div>}
        {apps && apps.length > 0 && (
          <section>
            <div className="home-list-head">
              <h2>{query ? 'Výsledky hľadania' : category ?? 'Všetky aplikácie'}</h2>
              {categories.length > 0 && (
                <div className="home-tabs" role="group" aria-label="Kategória">
                  {[null, ...categories].map((c) => (
                    <button key={c ?? ''} aria-pressed={category === c} onClick={() => setCategory(c)}>{c ?? 'Všetky'}</button>
                  ))}
                </div>
              )}
            </div>
            <div className="home-list">{filtered.map((a) => <AppEntry key={a.id} app={a} onToggle={toggleFav} />)}</div>
            {filtered.length === 0 && <div className="empty">Nič sme nenašli. Skúste iný názov alebo inú kategóriu.</div>}
          </section>
        )}
      </main>
    </div>
  );
}
