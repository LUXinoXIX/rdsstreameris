import { useEffect, useState } from 'react';
import { BrowserRouter, Route, Routes, useLocation } from 'react-router-dom';
import { api, type Me } from './lib/api';
import { BrandingProvider } from './lib/branding';
import Login from './pages/Login';
import Home from './pages/Home';
import AppSession from './pages/AppSession';
import Admin from './pages/admin/Admin';
import SessionGuard from './lib/SessionGuard';

function Authed({ children }: { children: (me: Me | null) => React.ReactNode }) {
  const [me, setMe] = useState<Me | null>(null);
  const loc = useLocation();
  useEffect(() => { api.get<Me>('/api/me').then(setMe).catch(() => {}); }, [loc.pathname.split('/')[1]]);
  return <>{children(me)}<SessionGuard inApp={loc.pathname.startsWith('/app/')} /></>;
}

export default function App() {
  return (
    <BrandingProvider>
      <BrowserRouter>
        <Routes>
          <Route path="/login" element={<Login />} />
          <Route path="/app/:id" element={<Authed>{() => <AppSession />}</Authed>} />
          <Route path="/admin/*" element={<Authed>{(me) => <Admin me={me} />}</Authed>} />
          <Route path="*" element={<Authed>{(me) => <Home me={me} />}</Authed>} />
        </Routes>
      </BrowserRouter>
    </BrandingProvider>
  );
}
