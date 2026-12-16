import { useEffect, useState } from 'react';
import { api, type Density, type LoginBackground, type Theme } from '../../lib/api';
import { lookAttrs, themeNames, useBranding } from '../../lib/branding';
import { loginBackgroundClass, loginBackgroundStyle } from '../Login';

export interface PortalSettings {
  branding: {
    portalName: string; accentColor: string; loginMessage?: string; assetVersion: number;
    theme: Theme; cornerRadius: number; density: Density; logoLetter?: string;
    loginBackground: LoginBackground; loginImageDim: number; allowUserTheme: boolean;
  };
  mfa: {
    mode: 'None' | 'Totp' | 'Radius';
    skipForInternalNetworks: boolean;
    internalNetworks: string[];
    rememberDeviceDays: number;
    maxFailedCodes: number;
    lockoutMinutes: number;
    idleLogoutMinutes: number;
    maxSessionHours: number;
    totp: { issuer: string; allowedDriftSteps: number; requireEnrollment: boolean };
    radius: { server: string; port: number; backupServer?: string; timeoutSeconds: number; pushMode: boolean; nasIdentifier: string };
  };
  system: {
    rdpHost: string; rdpPort: number; rdpSecurity: string; rdpIgnoreCertificate: boolean;
    rdpDomain?: string; gatewayHost?: string; nativeRdpHost?: string; keyboardLayout?: string; driveName: string;
    printAgentPort: number; timezone?: string; smartCardAgent?: boolean;
  };
}

export function useSettings() {
  const [settings, setSettings] = useState<PortalSettings | null>(null);
  const [radiusSecretSet, setRadiusSecretSet] = useState(false);
  const [msg, setMsg] = useState<{ kind: string; text: string } | null>(null);
  const { reload } = useBranding();
  const load = () => api.get<{ settings: PortalSettings; radiusSecretSet: boolean }>('/api/admin/settings').then((r) => { setSettings(r.settings); setRadiusSecretSet(r.radiusSecretSet); });
  useEffect(() => { load(); }, []);
  const save = async (radiusSecret?: string) => {
    try {
      await api.put('/api/admin/settings', { settings, radiusSecret: radiusSecret || null });
      setMsg({ kind: 'ok', text: 'Nastavenia sú uložené. Platia od ďalšieho prihlásenia alebo pripojenia.' });
      load();
      reload();
    } catch (e) {
      setMsg({ kind: 'error', text: (e as Error).message });
    }
  };
  return { settings, setSettings, radiusSecretSet, save, msg };
}

export function MfaAdmin() {
  const { settings, setSettings, radiusSecretSet, save, msg } = useSettings();
  const [secret, setSecret] = useState('');
  const [users, setUsers] = useState<{ username: string; enrolledAt?: string; lockedUntil?: string }[]>([]);
  const [test, setTest] = useState({ username: '', code: '' });
  const [testResult, setTestResult] = useState<string | null>(null);
  const loadUsers = () => api.get<typeof users>('/api/admin/mfa').then(setUsers);
  useEffect(() => { loadUsers(); }, []);
  if (!settings) return null;
  const m = settings.mfa;
  const set = (p: Partial<PortalSettings['mfa']>) => setSettings({ ...settings, mfa: { ...m, ...p } });

  return (
    <div className="card">
      <h2>Prihlásenie a MFA</h2>
      {msg && <div className={'notice ' + msg.kind}>{msg.text}</div>}
      <div className="radio-cards">
        {([['None', 'Bez MFA', 'Meno a heslo z AD.'], ['Totp', 'AD heslo + kód z autentifikátora', 'Microsoft/Google Authenticator, QR registrácia pri prvom prihlásení, záložné kódy.'], ['Radius', 'RADIUS', 'Kód overí váš RADIUS server (aj push notifikácia).']] as const).map(([v, t, d]) => (
          <label key={v} className={'radio-card' + (m.mode === v ? ' on' : '')}>
            <input type="radio" name="mode" checked={m.mode === v} onChange={() => set({ mode: v })} />
            <b>{t}</b><span className="small muted">{d}</span>
          </label>
        ))}
      </div>

      <h3>Automatické odhlásenie</h3>
      <p className="muted small">Po uplynutí sa aplikácie vo všetkých kartách odpoja (na serveri bežia ďalej ako odpojená relácia) a používateľ sa musí znova prihlásiť. Minútu, resp. 5 minút vopred dostane upozornenie.</p>
      <div className="form-grid">
        <label>Po nečinnosti (minúty, 0 = vypnuté)<input type="number" min={0} max={1440} value={m.idleLogoutMinutes ?? 0} onChange={(e) => set({ idleLogoutMinutes: Math.max(0, Number(e.target.value)) })} /></label>
        <label>Najdlhšie prihlásenie (hodiny, 0 = bez limitu)<input type="number" min={0} max={240} value={m.maxSessionHours ?? 0} onChange={(e) => set({ maxSessionHours: Math.max(0, Number(e.target.value)) })} /></label>
      </div>

      {m.mode !== 'None' && (
        <div className="form-grid">
          <label className="check span2"><input type="checkbox" checked={m.skipForInternalNetworks} onChange={(e) => set({ skipForInternalNetworks: e.target.checked })} /> Z vnútornej siete nepýtať kód</label>
          <label className="span2">Vnútorné siete (CIDR, oddelené čiarkou)<input value={m.internalNetworks.join(', ')} onChange={(e) => set({ internalNetworks: e.target.value.split(',').map((s) => s.trim()) })} /></label>
          <label>Zapamätať zariadenie (dni, 0 = nie)<input type="number" min={0} max={90} value={m.rememberDeviceDays} onChange={(e) => set({ rememberDeviceDays: Number(e.target.value) })} /></label>
          <label>Zablokovať po počte zlých kódov<input type="number" min={3} max={20} value={m.maxFailedCodes} onChange={(e) => set({ maxFailedCodes: Number(e.target.value) })} /></label>
          <label>Dĺžka blokovania (min)<input type="number" min={1} max={1440} value={m.lockoutMinutes} onChange={(e) => set({ lockoutMinutes: Number(e.target.value) })} /></label>
        </div>
      )}

      {m.mode === 'Totp' && (
        <div className="form-grid">
          <label>Názov v autentifikátore<input value={m.totp.issuer} onChange={(e) => set({ totp: { ...m.totp, issuer: e.target.value } })} /></label>
          <label>Tolerancia času (kroky po 30 s)<input type="number" min={0} max={4} value={m.totp.allowedDriftSteps} onChange={(e) => set({ totp: { ...m.totp, allowedDriftSteps: Number(e.target.value) } })} /></label>
          <label className="check span2"><input type="checkbox" checked={m.totp.requireEnrollment} onChange={(e) => set({ totp: { ...m.totp, requireEnrollment: e.target.checked } })} /> Povinná registrácia autentifikátora pri prihlásení</label>
        </div>
      )}

      {m.mode === 'Radius' && (
        <>
          <div className="form-grid">
            <label>RADIUS server<input value={m.radius.server} onChange={(e) => set({ radius: { ...m.radius, server: e.target.value } })} /></label>
            <label>Port<input type="number" value={m.radius.port} onChange={(e) => set({ radius: { ...m.radius, port: Number(e.target.value) } })} /></label>
            <label>Záložný server<input value={m.radius.backupServer ?? ''} onChange={(e) => set({ radius: { ...m.radius, backupServer: e.target.value || undefined } })} /></label>
            <label>Timeout (s)<input type="number" min={2} max={120} value={m.radius.timeoutSeconds} onChange={(e) => set({ radius: { ...m.radius, timeoutSeconds: Number(e.target.value) } })} /></label>
            <label>Zdieľané tajomstvo<input type="password" value={secret} onChange={(e) => setSecret(e.target.value)} placeholder={radiusSecretSet ? '•••••• (nastavené, nechajte prázdne)' : ''} /></label>
            <label>NAS-Identifier<input value={m.radius.nasIdentifier} onChange={(e) => set({ radius: { ...m.radius, nasIdentifier: e.target.value } })} /></label>
            <label className="check span2"><input type="checkbox" checked={m.radius.pushMode} onChange={(e) => set({ radius: { ...m.radius, pushMode: e.target.checked } })} /> Push notifikácia (namiesto kódu sa pošle AD heslo a čaká sa na potvrdenie v telefóne)</label>
          </div>
          <div className="row">
            <input placeholder="meno" value={test.username} onChange={(e) => setTest({ ...test, username: e.target.value })} />
            <input placeholder="kód" value={test.code} onChange={(e) => setTest({ ...test, code: e.target.value })} />
            <button onClick={async () => setTestResult((await api.post<{ result: string }>('/api/admin/test/radius', test)).result)}>Otestovať uložené nastavenie</button>
            {testResult && <span className="muted">Výsledok: {testResult}</span>}
          </div>
        </>
      )}
      <div className="row"><button className="primary" onClick={() => save(secret)}>Uložiť</button></div>

      <h3>Registrované autentifikátory</h3>
      <table className="table">
        <thead><tr><th>Používateľ</th><th>Registrovaný</th><th>Blokovaný do</th><th></th></tr></thead>
        <tbody>
          {users.map((u) => (
            <tr key={u.username}>
              <td>{u.username}</td>
              <td>{u.enrolledAt ? new Date(u.enrolledAt).toLocaleString('sk') : '—'}</td>
              <td>{u.lockedUntil && new Date(u.lockedUntil) > new Date() ? new Date(u.lockedUntil).toLocaleString('sk') : '—'}</td>
              <td className="right"><button className="ghost small danger" onClick={async () => { if (confirm(`Resetovať MFA pre ${u.username}? Pri ďalšom prihlásení sa zaregistruje znova.`)) { await api.del(`/api/admin/mfa/${encodeURIComponent(u.username)}`); loadUsers(); } }}>Resetovať MFA</button></td>
            </tr>
          ))}
          {users.length === 0 && <tr><td colSpan={4} className="muted">Zatiaľ nikto.</td></tr>}
        </tbody>
      </table>
    </div>
  );
}

const themeInfo: Record<Theme, string> = {
  Default: 'Súčasný vzhľad portálu, svetlý alebo tmavý podľa nastavenia systému.',
  Light: 'Vždy svetlý, s nenápadnou hlavičkou.',
  Dark: 'Vždy tmavý, šetrí oči pri dlhej práci.',
  Sidebar: 'Tmavý bočný panel s kategóriami aplikácií.',
};

export function BrandingAdmin() {
  const { settings, setSettings, save, msg } = useSettings();
  const { config, reload } = useBranding();
  const [err, setErr] = useState<string | null>(null);
  const [previewView, setPreviewView] = useState<'login' | 'apps'>('apps');
  if (!settings || !config) return null;
  const b = settings.branding;
  const set = (p: Partial<PortalSettings['branding']>) => setSettings({ ...settings, branding: { ...b, ...p } });
  const upload = async (kind: string, f?: File) => {
    if (!f) return;
    setErr(null);
    try { await api.upload(`/api/admin/branding/${kind}`, f); reload(); } catch (e) { setErr((e as Error).message); }
  };
  const remove = async (kind: string) => { await api.del(`/api/admin/branding/${kind}`); reload(); };
  const resetLook = () => set({ theme: 'Default', cornerRadius: 10, density: 'Normal', loginBackground: 'Gradient', loginImageDim: 30, logoLetter: undefined });
  const assets = [['logo-light', 'Logo – svetlý režim'], ['logo-dark', 'Logo – tmavý režim (aj na tmavom paneli)'], ['favicon', 'Favicon / ikona aplikácie']] as const;
  const hasBg = config.assets.includes('login-bg');
  // Náhľad zobrazuje neuložené nastavenie; logo a pozadie sú už nahrané súbory.
  const look = lookAttrs({ theme: b.theme, accentColor: /^#[0-9a-fA-F]{6}$/.test(b.accentColor) ? b.accentColor : '#2563eb', cornerRadius: b.cornerRadius, density: b.density });
  const pvConfig = { ...config, ...b, assets: config.assets, assetVersion: config.assetVersion };
  const pvLogo = config.assets.includes(b.theme === 'Dark' || b.theme === 'Sidebar' ? 'logo-dark' : 'logo-light')
    ? <img src={`/branding/${b.theme === 'Dark' || b.theme === 'Sidebar' ? 'logo-dark' : 'logo-light'}?v=${config.assetVersion}`} alt="" style={{ height: 26 }} />
    : config.assets.includes('logo-light') ? <img src={`/branding/logo-light?v=${config.assetVersion}`} alt="" style={{ height: 26 }} />
    : b.logoLetter ? <span className="logo-mark"><span className="logo-letter" style={{ width: 26, height: 26, fontSize: 13 }}>{b.logoLetter}</span><span className="logo-name">{b.portalName}</span></span>
    : <span className="logo-text">{b.portalName}</span>;
  const demoApps = ['Správa', 'Obrazy', 'Evidencia', 'Reporty', 'Sklad', 'Fakturácia'];

  return (
    <div className="card">
      <h2>Vzhľad a logo</h2>
      {msg && <div className={'notice ' + msg.kind}>{msg.text}</div>}
      {err && <div className="notice error">{err}</div>}

      <h3>Téma</h3>
      <div className="radio-cards themes">
        {(Object.keys(themeNames) as Theme[]).map((t) => (
          <label key={t} className={'radio-card' + (b.theme === t ? ' on' : '')}>
            <input type="radio" name="theme" checked={b.theme === t} onChange={() => set({ theme: t })} />
            <span className="theme-swatch" {...lookAttrs({ theme: t, accentColor: b.accentColor, cornerRadius: 6, density: 'Normal' })}><i /><i /><i /></span>
            <b>{themeNames[t]}</b><span className="small muted">{themeInfo[t]}</span>
          </label>
        ))}
      </div>
      <label className="check row"><input type="checkbox" checked={b.allowUserTheme} onChange={(e) => set({ allowUserTheme: e.target.checked })} /> Používateľ si môže zmeniť tému v hlavičke portálu (voľba sa pamätá v jeho prehliadači)</label>

      <div className="form-grid">
        <label>Názov portálu<input value={b.portalName} maxLength={80} onChange={(e) => set({ portalName: e.target.value })} /></label>
        <label>Hlavná farba<span className="row"><input type="color" value={b.accentColor} onChange={(e) => set({ accentColor: e.target.value })} /><input value={b.accentColor} onChange={(e) => set({ accentColor: e.target.value })} /></span></label>
        <label>Písmeno loga (keď logo nie je nahrané, prázdne = len názov)<input value={b.logoLetter ?? ''} maxLength={2} onChange={(e) => set({ logoLetter: e.target.value || undefined })} placeholder="napr. P" /></label>
        <label>Zaoblenie rohov: {b.cornerRadius} px<input type="range" min={0} max={24} value={b.cornerRadius} onChange={(e) => set({ cornerRadius: Number(e.target.value) })} /></label>
        <label>Hustota
          <select value={b.density} onChange={(e) => set({ density: e.target.value as Density })}>
            <option value="Compact">Kompaktná</option><option value="Normal">Normálna</option><option value="Spacious">Priestranná</option>
          </select>
        </label>
        <label>Pozadie prihlásenia
          <select value={b.loginBackground} onChange={(e) => set({ loginBackground: e.target.value as LoginBackground })}>
            <option value="Gradient">Farebný prechod</option><option value="Solid">Jednofarebné</option><option value="Image">Obrázok (nahraný na server)</option>
          </select>
        </label>
        {b.loginBackground === 'Image' && (
          <>
            <label>Obrázok pozadia (JPG/PNG/WebP, max. 2 MB)
              <span className="row">
                <input type="file" accept="image/jpeg,image/png,image/webp" onChange={(e) => upload('login-bg', e.target.files?.[0])} />
                {hasBg && <button type="button" className="ghost small danger" onClick={() => remove('login-bg')}>Odstrániť</button>}
              </span>
              {!hasBg && <span className="small">Kým obrázok nenahráte, použije sa farebný prechod.</span>}
            </label>
            <label>Stmavenie obrázka: {b.loginImageDim} %<input type="range" min={0} max={70} value={b.loginImageDim} onChange={(e) => set({ loginImageDim: Number(e.target.value) })} /></label>
          </>
        )}
        <label className="span2">Text na prihlasovacej stránke<input value={b.loginMessage ?? ''} onChange={(e) => set({ loginMessage: e.target.value || undefined })} /></label>
      </div>
      <div className="row">
        <button className="primary" onClick={() => save()}>Uložiť</button>
        <button type="button" onClick={resetLook} title="Téma, zaoblenie, hustota a pozadie ako v pôvodnom vzhľade (farba, názov a logo ostanú)">Obnoviť predvolený vzhľad</button>
        <span className="muted small">Zmeny vidíte v náhľade, používatelia až po uložení.</span>
      </div>

      <h3>Náhľad</h3>
      <div className="row">
        <button type="button" className={'chip' + (previewView === 'apps' ? ' on' : '')} onClick={() => setPreviewView('apps')}>Aplikácie</button>
        <button type="button" className={'chip' + (previewView === 'login' ? ' on' : '')} onClick={() => setPreviewView('login')}>Prihlásenie</button>
      </div>
      <div className="look-preview" {...look}>
        {previewView === 'login' ? (
          <div className={'login-page pv-login ' + loginBackgroundClass(pvConfig)} style={loginBackgroundStyle(pvConfig)}>
            <div className="login-card">
              <div className="login-logo">{pvLogo}</div>
              {b.loginMessage && <p className="muted center">{b.loginMessage}</p>}
              <div><input placeholder="Meno" readOnly /><input type="password" placeholder="Heslo" readOnly /><button type="button" className="primary wide">Prihlásiť</button></div>
            </div>
          </div>
        ) : (
          <>
            <div className="topbar pv-bar"><span className="brand">{pvLogo}</span><span className="spacer" /><span className="user">Ján Vzor</span><button type="button" className="ghost">Odhlásiť</button></div>
            <div className={b.theme === 'Sidebar' ? 'with-side' : 'no-side'}>
              {b.theme === 'Sidebar' && <nav className="portal-side"><button type="button" className="on">Všetky aplikácie</button><button type="button">Kancelária</button><button type="button">Sklad</button></nav>}
              <div className="content">
                <div className="grid">
                  {demoApps.map((n) => <div key={n} className="tile"><div className="app-icon placeholder" style={{ width: 44, height: 44, fontSize: 20 }}>{n[0]}</div><div className="tile-name">{n}</div></div>)}
                </div>
              </div>
            </div>
          </>
        )}
      </div>

      <h3>Súbory</h3>
      <div className="asset-grid">
        {assets.map(([kind, label]) => (
          <div key={kind} className={'asset' + (kind === 'logo-dark' ? ' dark' : '')}>
            <div className="asset-preview">
              {config.assets.includes(kind) ? <img src={`/branding/${kind}?v=${config.assetVersion}`} alt={label} /> : <span className="muted small">nenahraté</span>}
            </div>
            <div className="small">{label}</div>
            <div className="row">
              <input type="file" accept="image/png,image/svg+xml,image/jpeg,image/webp,image/x-icon" onChange={(e) => upload(kind, e.target.files?.[0])} />
              {config.assets.includes(kind) && <button className="ghost small danger" onClick={() => remove(kind)}>Odstrániť</button>}
            </div>
          </div>
        ))}
      </div>
      <p className="muted small">Logo a obrázky sa ukladajú do databázy portálu na serveri.</p>
    </div>
  );
}

export function SystemAdmin() {
  const { settings, setSettings, save, msg } = useSettings();
  const [status, setStatus] = useState<any>(null);
  const loadStatus = () => api.get('/api/admin/status').then(setStatus);
  const [certFile, setCertFile] = useState<File | null>(null);
  const [certPassword, setCertPassword] = useState('');
  const [certBusy, setCertBusy] = useState(false);
  const [certMsg, setCertMsg] = useState<{ kind: string; text: string; warnings?: string[] } | null>(null);
  const importCert = async () => {
    if (!certFile) return;
    setCertBusy(true);
    setCertMsg(null);
    try {
      const r = await api.upload<{ message: string; warnings: string[] }>('/api/admin/certificate', certFile, { password: certPassword });
      setCertMsg({ kind: r.warnings.length ? 'warn' : 'ok', text: r.message + ' Obnovte stránku (F5).', warnings: r.warnings });
      setCertFile(null);
      setCertPassword('');
      loadStatus();
    } catch (e) {
      setCertMsg({ kind: 'error', text: (e as Error).message });
    } finally {
      setCertBusy(false);
    }
  };
  useEffect(() => { loadStatus(); }, []);
  if (!settings) return null;
  const s = settings.system;
  const set = (p: Partial<PortalSettings['system']>) => setSettings({ ...settings, system: { ...s, ...p } });
  const Ok = ({ v }: { v: boolean }) => <span className={v ? 'ok' : 'bad'}>{v ? 'OK' : 'nedostupné'}</span>;
  return (
    <div className="card">
      <h2>Systém</h2>
      {status && (
        <table className="table kv">
          <tbody>
            <tr><td>Verzia portálu</td><td>{status.version}</td></tr>
            <tr><td>Streamovacie jadro (RDP knižnica)</td><td>{status.rdpLibrary ?? <span className="bad">nenačítaná</span>}</td></tr>
            <tr><td>RDP server</td><td>{status.rdpEndpoint} <Ok v={status.rdp} /></td></tr>
            <tr><td>HTTPS certifikát</td><td>{status.certificate?.configured
              ? <>{status.certificate.subject} <span className="small">(vydal {status.certificate.issuer}, platný do {new Date(status.certificate.notAfter).toLocaleDateString('sk-SK')})</span>{' '}
                  {status.certificate.selfSigned || !status.certificate.trusted
                    ? <span className="bad">dočasný / nedôveryhodný</span> : <span className="ok">dôveryhodný</span>}</>
              : <span className="bad">nenastavený</span>}</td></tr>
            <tr><td>Logy</td><td className="mono small">{status.logDir}</td></tr>
            <tr><td>Overovanie</td><td>{status.authProvider}, admin skupiny: {status.adminGroups.join(', ')}</td></tr>
            <tr><td>Publikovanie RemoteApp</td><td>{status.remoteAppPublishing ? `zapnuté (${status.publishedAliases.join(', ') || 'žiadne'})` : 'vypnuté (nie je Windows)'}</td></tr>
            <tr><td>Prihlásení / aktívne spojenia</td><td>{status.loggedInUsers} / {status.activeConnections}</td></tr>
            <tr><td>Dáta</td><td className="mono small">{status.dataDir}</td></tr>
          </tbody>
        </table>
      )}
      {status?.certificate && (!status.certificate.configured || status.certificate.selfSigned || !status.certificate.trusted) && (
        <div className="notice error">
          Portál beží s dočasným alebo nedôveryhodným certifikátom. Prehliadač potom môže zablokovať spojenie s aplikáciami
          (aplikácia zostane na „Pripájam…“). Nahrajte dôveryhodný certifikát nižšie (.pfx / .p12), alebo spustite inštalátor znova s voľbou „Automaticky“.
        </div>
      )}
      <h3>HTTPS certifikát portálu</h3>
      <p className="small">Nahrajte certifikát vo formáte <b>.pfx</b> alebo <b>.p12</b> (je to ten istý formát PKCS#12) so súkromným kľúčom.
        Certifikát sa uloží do úložiska servera (LocalMachine\My) a portál ho začne používať hneď, bez reštartu.</p>
      <div className="form-grid">
        <label>Súbor certifikátu<input type="file" accept=".pfx,.p12,application/x-pkcs12" onChange={(e) => setCertFile(e.target.files?.[0] ?? null)} /></label>
        <label>Heslo k súboru<input type="password" autoComplete="new-password" value={certPassword} onChange={(e) => setCertPassword(e.target.value)} /></label>
      </div>
      <div className="row"><button className="primary" disabled={!certFile || certBusy} onClick={importCert}>{certBusy ? 'Importujem…' : 'Importovať certifikát'}</button></div>
      {certMsg && (
        <div className={'notice ' + certMsg.kind}>
          {certMsg.text}
          {certMsg.warnings?.length ? <ul>{certMsg.warnings.map((w) => <li key={w}>{w}</li>)}</ul> : null}
        </div>
      )}

      <div className="row"><button onClick={loadStatus}>Obnoviť stav</button><button onClick={async () => { const r = await api.post<{ file: string }>('/api/admin/backup'); alert('Záloha: ' + r.file); }}>Zálohovať databázu</button></div>
      {msg && <div className={'notice ' + msg.kind}>{msg.text}</div>}
      <div className="form-grid">
        <label>RDP server (zvyčajne tento server)<input value={s.rdpHost} onChange={(e) => set({ rdpHost: e.target.value })} /></label>
        <label>RDP port<input type="number" value={s.rdpPort} onChange={(e) => set({ rdpPort: Number(e.target.value) })} /></label>
        <label>Zabezpečenie RDP
          <select value={s.rdpSecurity} onChange={(e) => set({ rdpSecurity: e.target.value })}>
            <option value="nla">NLA (odporúčané)</option><option value="tls">TLS</option><option value="any">Automaticky</option><option value="rdp">RDP</option>
          </select>
        </label>
        <label>RDP doména (ak meno nemá doménu)<input value={s.rdpDomain ?? ''} onChange={(e) => set({ rdpDomain: e.target.value || undefined })} /></label>
        <label className="check span2"><input type="checkbox" checked={s.rdpIgnoreCertificate} onChange={(e) => set({ rdpIgnoreCertificate: e.target.checked })} /> Ignorovať certifikát RDP servera (spojenie je len lokálne na serveri)</label>
        <label>RD Gateway (pre aplikácie s čítačkou kariet)<input value={s.gatewayHost ?? ''} onChange={(e) => set({ gatewayHost: e.target.value || undefined })} placeholder="gw.firma.example" /></label>
        <label>Verejné meno RDP servera pre .rdp<input value={s.nativeRdpHost ?? ''} onChange={(e) => set({ nativeRdpHost: e.target.value || undefined })} /></label>
        <label>Rozloženie klávesnice servera<input value={s.keyboardLayout ?? ''} onChange={(e) => set({ keyboardLayout: e.target.value || undefined })} placeholder="prázdne = predvolené" /></label>
        <label>Časové pásmo<input value={s.timezone ?? ''} onChange={(e) => set({ timezone: e.target.value || undefined })} /></label>
        <label>Názov disku na prenos<input value={s.driveName} onChange={(e) => set({ driveName: e.target.value })} /></label>
        <label>Port tlačového agenta<input type="number" value={s.printAgentPort} onChange={(e) => set({ printAgentPort: Number(e.target.value) })} /></label>
        <label className="check span2"><input type="checkbox" checked={!!s.smartCardAgent} onChange={(e) => set({ smartCardAgent: e.target.checked })} /> Čítačka kariet v prehliadači cez agenta (prototyp): presmeruje čítačku z klientskeho PC do aplikácií, ak tam beží agent. Platí pre nové spojenia.</label>
      </div>
      <div className="row"><button className="primary" onClick={() => save()}>Uložiť</button></div>
    </div>
  );
}
