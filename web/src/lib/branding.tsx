import { createContext, useContext, useEffect, useState, type CSSProperties, type ReactNode } from 'react';
import { api, type Density, type PublicConfig, type Theme } from './api';

/** Nastavenie vzhľadu, ktoré sa dá použiť na celú stránku aj na náhľad v administrácii. */
export interface Look {
  theme: Theme;
  accentColor: string;
  cornerRadius: number;
  density: Density;
}

export const themeNames: Record<Theme, string> = { Default: 'Predvolená', Light: 'Svetlá', Dark: 'Tmavá', Sidebar: 'S bočným panelom' };

/** Atribúty a CSS premenné témy (pre <html> aj pre náhľad). */
export function lookAttrs(l: Look): { 'data-theme': string; 'data-density': string; style: CSSProperties } {
  return {
    'data-theme': l.theme.toLowerCase(),
    'data-density': l.density.toLowerCase(),
    style: { '--accent': l.accentColor, '--radius': `${l.cornerRadius}px` } as CSSProperties,
  };
}

const USER_THEME_KEY = 'rsx-theme';

/** Téma, ktorú si vybral používateľ v hlavičke (ak to admin povolil), inak null = podľa správcu. */
export function getUserTheme(): Theme | null {
  try {
    const v = localStorage.getItem(USER_THEME_KEY);
    return v && v in themeNames ? (v as Theme) : null;
  } catch { return null; }
}

const Ctx = createContext<{ config: PublicConfig | null; reload: () => void; userTheme: Theme | null; setUserTheme: (t: Theme | null) => void }>(
  { config: null, reload: () => {}, userTheme: null, setUserTheme: () => {} });

export function BrandingProvider({ children }: { children: ReactNode }) {
  const [config, setConfig] = useState<PublicConfig | null>(null);
  const [userTheme, setUserThemeState] = useState<Theme | null>(getUserTheme);
  const reload = () => api.get<PublicConfig>('/api/public/config').then(setConfig).catch(() => {});
  useEffect(() => { reload(); }, []);
  const setUserTheme = (t: Theme | null) => {
    try { if (t) localStorage.setItem(USER_THEME_KEY, t); else localStorage.removeItem(USER_THEME_KEY); } catch { /* súkromný režim */ }
    setUserThemeState(t);
  };
  useEffect(() => {
    // Zmena v inej karte portálu (napr. v karte aplikácie) sa prejaví aj tu.
    const h = (e: StorageEvent) => { if (e.key === USER_THEME_KEY) setUserThemeState(getUserTheme()); };
    window.addEventListener('storage', h);
    return () => window.removeEventListener('storage', h);
  }, []);
  useEffect(() => {
    if (!config) return;
    const root = document.documentElement;
    const theme = (config.allowUserTheme && userTheme) || config.theme || 'Default';
    const a = lookAttrs({ theme, accentColor: config.accentColor, cornerRadius: config.cornerRadius ?? 10, density: config.density ?? 'Normal' });
    root.setAttribute('data-theme', a['data-theme']);
    root.setAttribute('data-density', a['data-density']);
    for (const [k, v] of Object.entries(a.style)) root.style.setProperty(k, String(v));
    document.title = config.portalName;
    const fav = document.getElementById('favicon') as HTMLLinkElement | null;
    if (fav && config.assets.includes('favicon')) fav.href = `/branding/favicon?v=${config.assetVersion}`;
  }, [config, userTheme]);
  return <Ctx.Provider value={{ config, reload, userTheme, setUserTheme }}>{children}</Ctx.Provider>;
}

export const useBranding = () => useContext(Ctx);

/** Je práve zobrazená tmavá téma? (Predvolená téma sa riadi systémom.) */
export function useIsDark() {
  const { config, userTheme } = useBranding();
  const [systemDark, setSystemDark] = useState(() => window.matchMedia('(prefers-color-scheme: dark)').matches);
  useEffect(() => {
    const mq = window.matchMedia('(prefers-color-scheme: dark)');
    const h = () => setSystemDark(mq.matches);
    mq.addEventListener('change', h);
    return () => mq.removeEventListener('change', h);
  }, []);
  const theme = (config?.allowUserTheme && userTheme) || config?.theme || 'Default';
  return theme === 'Dark' || (theme === 'Default' && systemDark);
}

/**
 * Logo podľa svetlého/tmavého vzhľadu. Bez nahraného loga písmeno v štvorčeku s farbou akcentu (ak je nastavené),
 * inak názov portálu. onBar = logo je na lište, ktorá je pri téme s bočným panelom tmavá.
 */
export function Logo({ height = 32, onBar = false }: { height?: number; onBar?: boolean }) {
  const { config, userTheme } = useBranding();
  const isDark = useIsDark();
  if (!config) return null;
  const theme = (config.allowUserTheme && userTheme) || config.theme;
  const dark = isDark || (onBar && theme === 'Sidebar');
  const kind = dark && config.assets.includes('logo-dark') ? 'logo-dark' : config.assets.includes('logo-light') ? 'logo-light' : null;
  if (kind) return <img className="logo" src={`/branding/${kind}?v=${config.assetVersion}`} alt={config.portalName} style={{ height }} />;
  if (config.logoLetter) {
    return (
      <span className="logo-mark">
        <span className="logo-letter" style={{ width: height, height, fontSize: height * 0.5 }} aria-hidden>{config.logoLetter}</span>
        <span className="logo-name">{config.portalName}</span>
      </span>
    );
  }
  return <span className="logo-text">{config.portalName}</span>;
}
