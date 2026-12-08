import { createContext, useContext, useEffect, useState, type ReactNode } from 'react';
import { api, type PublicConfig } from './api';

const Ctx = createContext<{ config: PublicConfig | null; reload: () => void }>({ config: null, reload: () => {} });

export function BrandingProvider({ children }: { children: ReactNode }) {
  const [config, setConfig] = useState<PublicConfig | null>(null);
  const reload = () => api.get<PublicConfig>('/api/public/config').then(setConfig).catch(() => {});
  useEffect(() => { reload(); }, []);
  useEffect(() => {
    if (!config) return;
    document.documentElement.style.setProperty('--accent', config.accentColor);
    document.title = config.portalName;
    const fav = document.getElementById('favicon') as HTMLLinkElement | null;
    if (fav && config.assets.includes('favicon')) fav.href = `/branding/favicon?v=${config.assetVersion}`;
  }, [config]);
  return <Ctx.Provider value={{ config, reload }}>{children}</Ctx.Provider>;
}

export const useBranding = () => useContext(Ctx);

/** Logo podľa svetlého/tmavého režimu, s náhradou za text. */
export function Logo({ height = 32 }: { height?: number }) {
  const { config } = useBranding();
  const [dark, setDark] = useState(() => window.matchMedia('(prefers-color-scheme: dark)').matches);
  useEffect(() => {
    const mq = window.matchMedia('(prefers-color-scheme: dark)');
    const h = () => setDark(mq.matches);
    mq.addEventListener('change', h);
    return () => mq.removeEventListener('change', h);
  }, []);
  if (!config) return null;
  const kind = dark && config.assets.includes('logo-dark') ? 'logo-dark' : config.assets.includes('logo-light') ? 'logo-light' : null;
  if (!kind) return <span className="logo-text">{config.portalName}</span>;
  return <img className="logo" src={`/branding/${kind}?v=${config.assetVersion}`} alt={config.portalName} style={{ height }} />;
}
