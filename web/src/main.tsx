import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import './styles.css';

// Karta portálu má stále meno, aby sa na ňu dalo prepnúť tlačidlom „Menu“ z karty spustenej aplikácie.
// Meno karty ostáva aj po prechode na inú stránku – karta aplikácie sa nesmie volať ako portál.
if (!location.pathname.startsWith('/app/')) window.name = 'rsx-portal';
else if (window.name === 'rsx-portal') window.name = '';

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);

if ('serviceWorker' in navigator && location.protocol === 'https:') {
  navigator.serviceWorker.register('/sw.js').catch(() => {});
}
