import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import 'bootstrap/dist/css/bootstrap.min.css';
import 'bootstrap-icons/font/bootstrap-icons.css';
import './styles.css';
import App from './App';

// The build's Content Security Policy (vite.config.js) only lets fetch reach the origins it lists.
// A blocked call otherwise surfaces as a bare "Failed to fetch", so name the cause and the fix.
document.addEventListener('securitypolicyviolation', (e) => {
  const directive = e.effectiveDirective || e.violatedDirective;
  console.error(`[AR Workbench CSP] Blocked ${directive}: ${e.blockedURI}.` +
    (directive === 'connect-src'
      ? ' config.js points at an origin this build does not allow: add it to VITE_CSP_CONNECT_SRC in .env.production and rebuild.'
      : ''));
});

createRoot(document.getElementById('root')).render(
  <StrictMode>
    <App />
  </StrictMode>
);
