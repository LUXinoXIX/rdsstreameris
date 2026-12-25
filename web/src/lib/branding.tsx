import { createContext, useContext, useEffect, useState, type ReactNode } from 'react';
import { api, type PublicConfig } from './api';

const Ctx = createContext<{ config: PublicConfig | null; reload: () => void }>({ config: null, reload: () => {} });

/** Farba textu na ploche v akcentovej farbe: biela, pri svetlej farbe tmavá (kontrast podľa WCAG). */
export function textOn(hex: string) {
  const [r, g, b] = [1, 3, 5].map((i) => {
    const c = parseInt(hex.slice(i, i + 2), 16) / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  const contrastWithWhite = 1.05 / (0.2126 * r + 0.7152 * g + 0.0722 * b + 0.05);
  return contrastWithWhite >= 4.5 ? '#ffffff' : '#17191f';
}

export function BrandingProvider({ children }: { children: ReactNode }) {
  const [config, setConfig] = useState<PublicConfig | null>(null);
  const reload = () => api.get<PublicConfig>('/api/public/config').then(setConfig).catch(() => {});
  useEffect(() => { reload(); }, []);
  useEffect(() => {
    if (!config) return;
    document.documentElement.style.setProperty('--accent', config.accentColor);
    document.documentElement.style.setProperty('--on-accent', textOn(config.accentColor));
    document.title = config.portalName;
    const fav = document.getElementById('favicon') as HTMLLinkElement | null;
    if (fav && config.assets.includes('favicon')) fav.href = `/branding/favicon?v=${config.assetVersion}`;
  }, [config]);
  return <Ctx.Provider value={{ config, reload }}>{children}</Ctx.Provider>;
}

export const useBranding = () => useContext(Ctx);

/** Logo podľa svetlého/tmavého režimu, s náhradou za text. S `plate` je vždy svetlé logo na bielom podklade (na farebnej ploche). */
export function Logo({ height = 32, plate = false }: { height?: number; plate?: boolean }) {
  const { config } = useBranding();
  const [dark, setDark] = useState(() => window.matchMedia('(prefers-color-scheme: dark)').matches);
  useEffect(() => {
    const mq = window.matchMedia('(prefers-color-scheme: dark)');
    const h = () => setDark(mq.matches);
    mq.addEventListener('change', h);
    return () => mq.removeEventListener('change', h);
  }, []);
  if (!config) return null;
  const kind = dark && !plate && config.assets.includes('logo-dark') ? 'logo-dark' : config.assets.includes('logo-light') ? 'logo-light' : null;
  if (!kind) return <span className="logo-text">{config.portalName}</span>;
  const img = <img className="logo" src={`/branding/${kind}?v=${config.assetVersion}`} alt={config.portalName} style={{ height }} />;
  return plate ? <span className="logo-plate">{img}</span> : img;
}
