import { useEffect, useState, type CSSProperties, type FormEvent } from 'react';
import QRCode from 'qrcode';
import { api, type PublicConfig } from '../lib/api';
import { Logo, useBranding } from '../lib/branding';

interface LoginResponse {
  status: 'ok' | 'error' | 'mfa_required' | 'mfa_enroll' | 'password_expired' | 'password_changed';
  message?: string;
  otpAuthUri?: string;
  secret?: string;
  backupCodes?: string[];
}

type Stage = 'login' | 'enroll' | 'backup' | 'expired';

export default function Login() {
  const { config } = useBranding();
  const [stage, setStage] = useState<Stage>('login');
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [code, setCode] = useState('');
  const [remember, setRemember] = useState(false);
  const [showCode, setShowCode] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [info, setInfo] = useState<string | null>(() => {
    const r = new URLSearchParams(location.search).get('reason');
    return r === 'idle' ? 'Boli ste odhlásený pre nečinnosť. Prihláste sa znova.'
      : r === 'max' ? 'Uplynul najdlhší povolený čas prihlásenia. Prihláste sa znova.' : null;
  });
  const [busy, setBusy] = useState(false);
  const [enroll, setEnroll] = useState<{ uri: string; secret: string; qr: string } | null>(null);
  const [backupCodes, setBackupCodes] = useState<string[]>([]);
  const [newPassword, setNewPassword] = useState('');
  const [newPassword2, setNewPassword2] = useState('');

  useEffect(() => { if (config) setShowCode(config.showCode); }, [config]);

  const next = () => {
    const n = new URLSearchParams(location.search).get('next');
    location.href = n && n.startsWith('/') && !n.startsWith('//') ? n : '/';
  };

  const handle = async (r: LoginResponse) => {
    setError(null);
    switch (r.status) {
      case 'ok':
        if (r.backupCodes?.length) { setBackupCodes(r.backupCodes); setStage('backup'); }
        else next();
        break;
      case 'mfa_required':
        setShowCode(true);
        setInfo(r.message ?? null);
        break;
      case 'mfa_enroll':
        setEnroll({ uri: r.otpAuthUri!, secret: r.secret!, qr: await QRCode.toDataURL(r.otpAuthUri!, { margin: 1, width: 220 }) });
        setCode('');
        setStage('enroll');
        break;
      case 'password_expired':
        setInfo(r.message ?? null);
        setStage('expired');
        break;
      case 'password_changed':
        setInfo(r.message ?? null);
        setPassword('');
        setNewPassword('');
        setNewPassword2('');
        setStage('login');
        break;
      default:
        setError(r.message ?? 'Prihlásenie zlyhalo.');
    }
  };

  const run = async (fn: () => Promise<LoginResponse>) => {
    setBusy(true);
    try { await handle(await fn()); }
    catch (e) { setError(e instanceof Error ? e.message : 'Chyba spojenia so serverom.'); }
    finally { setBusy(false); }
  };

  const submitLogin = (e: FormEvent) => {
    e.preventDefault();
    setInfo(null);
    run(() => api.post<LoginResponse>('/api/auth/login', { username, password, code: code || null, rememberDevice: remember }));
  };

  const submitEnroll = (e: FormEvent) => {
    e.preventDefault();
    run(() => api.post<LoginResponse>('/api/auth/mfa/enroll', { code, rememberDevice: remember }));
  };

  const submitChange = (e: FormEvent) => {
    e.preventDefault();
    if (newPassword !== newPassword2) { setError('Nové heslá sa nezhodujú.'); return; }
    run(() => api.post<LoginResponse>('/api/auth/change-password', { oldPassword: password, newPassword }));
  };

  const canRemember = !!config && config.mfaMode !== 'None' && config.rememberDeviceDays > 0;

  return (
    <div className={'login-page ' + loginBackgroundClass(config)} style={loginBackgroundStyle(config)}>
      <div className="login-card">
        <div className="login-logo"><Logo height={48} /></div>
        {config?.loginMessage && stage === 'login' && <p className="muted center">{config.loginMessage}</p>}
        {config?.demo && <div className="notice warn">Demo režim: prihlásenie cez testovacie účty z config.json.</div>}
        {info && <div className="notice">{info}</div>}
        {error && <div className="notice error" role="alert">{error}</div>}

        {stage === 'login' && (
          <form onSubmit={submitLogin}>
            <label>Meno<input autoFocus autoComplete="username" value={username} onChange={(e) => setUsername(e.target.value)} placeholder="meno alebo DOMÉNA\meno" /></label>
            <label>Heslo<input type="password" autoComplete="current-password" value={password} onChange={(e) => setPassword(e.target.value)} /></label>
            {showCode && (
              <label>
                {config?.mfaMode === 'Radius' ? 'Kód' : 'Kód z autentifikátora'}
                <input inputMode="numeric" autoComplete="one-time-code" value={code} onChange={(e) => setCode(e.target.value)} placeholder="123456" maxLength={10} />
              </label>
            )}
            {config?.push && <p className="muted small">Po kliknutí na Prihlásiť potvrďte prihlásenie v telefóne.</p>}
            {canRemember && (
              <label className="check"><input type="checkbox" checked={remember} onChange={(e) => setRemember(e.target.checked)} /> Zapamätať toto zariadenie na {config!.rememberDeviceDays} dní</label>
            )}
            <button className="primary wide" disabled={busy}>{busy ? (config?.push ? 'Čakám na potvrdenie…' : 'Prihlasujem…') : 'Prihlásiť'}</button>
          </form>
        )}

        {stage === 'enroll' && enroll && (
          <form onSubmit={submitEnroll}>
            <h2>Registrácia autentifikátora</h2>
            <ol className="small">
              <li>Otvorte Microsoft Authenticator alebo Google Authenticator.</li>
              <li>Naskenujte QR kód (alebo zadajte kľúč ručne).</li>
              <li>Zadajte 6-miestny kód, ktorý aplikácia zobrazí.</li>
            </ol>
            <div className="center"><img src={enroll.qr} alt="QR kód pre autentifikátor" width={220} height={220} /></div>
            <p className="small center mono">{enroll.secret.replace(/(.{4})/g, '$1 ')}</p>
            <label>Kód z autentifikátora<input autoFocus inputMode="numeric" autoComplete="one-time-code" value={code} onChange={(e) => setCode(e.target.value)} maxLength={6} /></label>
            <button className="primary wide" disabled={busy}>Overiť a pokračovať</button>
          </form>
        )}

        {stage === 'backup' && (
          <div>
            <h2>Záložné kódy</h2>
            <p className="small">Uložte si ich na bezpečné miesto. Každý kód sa dá použiť raz, ak nebudete mať telefón po ruke. Znova sa už nezobrazia.</p>
            <ul className="backup-codes mono">{backupCodes.map((c) => <li key={c}>{c}</li>)}</ul>
            <button className="primary wide" onClick={next}>Uložil(a) som si ich, pokračovať</button>
          </div>
        )}

        {stage === 'expired' && (
          <form onSubmit={submitChange}>
            <h2>Zmena hesla</h2>
            <label>Nové heslo<input type="password" autoFocus autoComplete="new-password" value={newPassword} onChange={(e) => setNewPassword(e.target.value)} /></label>
            <label>Nové heslo znova<input type="password" autoComplete="new-password" value={newPassword2} onChange={(e) => setNewPassword2(e.target.value)} /></label>
            <button className="primary wide" disabled={busy || !newPassword}>Zmeniť heslo</button>
            <button type="button" className="link wide" onClick={() => { setStage('login'); setInfo(null); }}>Späť</button>
          </form>
        )}
      </div>
    </div>
  );
}

/** Pozadie prihlásenia podľa nastavenia v Admin → Vzhľad (predvolene farebný prechod ako doteraz). */
export function loginBackgroundClass(c: Pick<PublicConfig, 'loginBackground' | 'assets'> | null) {
  const bg = c?.loginBackground ?? 'Gradient';
  if (bg === 'Image' && c?.assets.includes('login-bg')) return 'bg-image';
  return bg === 'Solid' ? 'bg-solid' : 'bg-gradient';
}

export function loginBackgroundStyle(c: Pick<PublicConfig, 'loginBackground' | 'assets' | 'assetVersion' | 'loginImageDim'> | null): CSSProperties | undefined {
  if (!c || c.loginBackground !== 'Image' || !c.assets.includes('login-bg')) return undefined;
  const dim = Math.min(70, Math.max(0, c.loginImageDim ?? 30)) / 100;
  return {
    backgroundImage: `linear-gradient(rgba(0,0,0,${dim}), rgba(0,0,0,${dim})), url("/branding/login-bg?v=${c.assetVersion}")`,
  };
}
