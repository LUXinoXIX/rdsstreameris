export class ApiError extends Error {
  status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

async function handle<T>(r: Response): Promise<T> {
  if (r.status === 401) {
    if (!location.pathname.startsWith('/login')) location.href = '/login?next=' + encodeURIComponent(location.pathname);
    throw new ApiError(401, 'Neprihlásený');
  }
  const text = await r.text();
  const data = text ? JSON.parse(text) : null;
  if (!r.ok) throw new ApiError(r.status, data?.message ?? `Chyba ${r.status}`);
  return data as T;
}

const headers = { 'Content-Type': 'application/json', 'X-RSX': '1' };

export const api = {
  get: <T>(url: string) => fetch(url, { credentials: 'same-origin' }).then((r) => handle<T>(r)),
  post: <T>(url: string, body?: unknown) =>
    fetch(url, { method: 'POST', headers, body: JSON.stringify(body ?? {}), credentials: 'same-origin' }).then((r) => handle<T>(r)),
  put: <T>(url: string, body: unknown) =>
    fetch(url, { method: 'PUT', headers, body: JSON.stringify(body), credentials: 'same-origin' }).then((r) => handle<T>(r)),
  del: <T>(url: string) => fetch(url, { method: 'DELETE', headers: { 'X-RSX': '1' }, credentials: 'same-origin' }).then((r) => handle<T>(r)),
  upload: <T>(url: string, file: File, fields?: Record<string, string>) => {
    const fd = new FormData();
    fd.append('file', file);
    for (const [k, v] of Object.entries(fields ?? {})) fd.append(k, v);
    return fetch(url, { method: 'POST', headers: { 'X-RSX': '1' }, body: fd, credentials: 'same-origin' }).then((r) => handle<T>(r));
  },
};

export type Theme = 'Default' | 'Light' | 'Dark' | 'Sidebar';
export type Density = 'Compact' | 'Normal' | 'Spacious';
export type LoginBackground = 'Gradient' | 'Solid' | 'Image';

export interface PublicConfig {
  portalName: string;
  accentColor: string;
  loginMessage?: string;
  assetVersion: number;
  assets: string[];
  theme: Theme;
  cornerRadius: number;
  density: Density;
  logoLetter?: string;
  loginBackground: LoginBackground;
  loginImageDim: number;
  allowUserTheme: boolean;
  mfaMode: 'None' | 'Totp' | 'Radius';
  showCode: boolean;
  push: boolean;
  rememberDeviceDays: number;
  demo: boolean;
  printAgentPort: number;
}

export interface Me {
  username: string;
  displayName: string;
  isAdmin: boolean;
  groups: string[];
}

export interface AppTile {
  id: string;
  name: string;
  description?: string;
  category?: string;
  icon?: string;
  favorite: boolean;
  native: boolean;
}

export type PrintMode = 'Agent' | 'Pdf' | 'Disabled';

export type AssignmentKind = 'Group' | 'User';

export interface AppAssignment {
  kind: AssignmentKind;
  name: string;
  sid?: string;
  displayName?: string;
}

export interface DirectoryEntry {
  kind: AssignmentKind;
  name: string;
  sid?: string;
  displayName?: string;
  detail?: string;
}

export interface AccessReport {
  user: DirectoryEntry;
  isAdmin: boolean;
  groups: DirectoryEntry[];
  apps: { id: string; name: string; icon?: string; enabled: boolean; visible: boolean; via?: string }[];
}

export interface AppDefinition {
  id: string;
  name: string;
  description?: string;
  category?: string;
  alias: string;
  exePath: string;
  arguments?: string;
  workingDirectory?: string;
  icon?: string;
  assignments: AppAssignment[];
  /** Starý formát (len názvy skupín), server ho odvodzuje z priradení. */
  allowedGroups?: string[];
  printing: PrintMode;
  clipboardCopy: boolean;
  clipboardPaste: boolean;
  drive: boolean;
  upload: boolean;
  download: boolean;
  audio: boolean;
  requiresSmartCard: boolean;
  startMaximized?: boolean;
  enabled: boolean;
  sortOrder: number;
}
