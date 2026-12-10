import { NavLink, Navigate, Route, Routes } from 'react-router-dom';
import type { Me } from '../../lib/api';
import { Header } from '../Home';
import AccessAdmin from './AccessAdmin';
import AppsAdmin from './AppsAdmin';
import { AuditAdmin, SessionsAdmin } from './MonitorAdmin';
import { BrandingAdmin, MfaAdmin, SystemAdmin } from './SettingsAdmin';

export default function Admin({ me }: { me: Me | null }) {
  if (me && !me.isAdmin) return <Navigate to="/" />;
  const tabs = [
    ['apps', 'Aplikácie'], ['access', 'Prístupy'], ['auth', 'Prihlásenie a MFA'], ['branding', 'Vzhľad'], ['sessions', 'Spojenia'], ['audit', 'Audit'], ['system', 'Systém'],
  ];
  return (
    <div className="page">
      <Header me={me} />
      <div className="admin">
        <nav className="side">
          {tabs.map(([k, l]) => <NavLink key={k} to={`/admin/${k}`} className={({ isActive }) => (isActive ? 'on' : '')}>{l}</NavLink>)}
        </nav>
        <main className="admin-main">
          <Routes>
            <Route index element={<Navigate to="apps" replace />} />
            <Route path="apps" element={<AppsAdmin />} />
            <Route path="access" element={<AccessAdmin />} />
            <Route path="auth" element={<MfaAdmin />} />
            <Route path="branding" element={<BrandingAdmin />} />
            <Route path="sessions" element={<SessionsAdmin />} />
            <Route path="audit" element={<AuditAdmin />} />
            <Route path="system" element={<SystemAdmin />} />
          </Routes>
        </main>
      </div>
    </div>
  );
}
