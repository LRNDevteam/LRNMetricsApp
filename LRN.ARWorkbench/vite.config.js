import { defineConfig, loadEnv } from 'vite';
import react from '@vitejs/plugin-react';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// Same local HTTPS convention as LRN.WebUI: drop a trusted localhost cert in .certs/ to serve over
// https (needed for the MVC login cookie to flow to AuthToken).
const projectDirectory = dirname(fileURLToPath(import.meta.url));
const certificatePath = resolve(projectDirectory, '.certs', 'localhost.pem');
const certificateKeyPath = resolve(projectDirectory, '.certs', 'localhost.key');
const httpsOptions = existsSync(certificatePath) && existsSync(certificateKeyPath)
  ? { cert: readFileSync(certificatePath), key: readFileSync(certificateKeyPath) }
  : false;

function originOf(url) {
  try { return new URL(url).origin; } catch { return null; }
}

/**
 * Content Security Policy, written into index.html as a <meta http-equiv> tag at build time.
 *
 * connect-src (where fetch may go) is the app's own origin, plus the origins of LRN Metrics
 * (AuthToken) and LRN.ReportsApi from the build's .env, plus VITE_CSP_CONNECT_SRC: the origins any
 * deployment's config.js may point at. A config.js pointing at an origin not in that list is
 * blocked by the browser: add the origin to VITE_CSP_CONNECT_SRC and rebuild.
 *
 * Build only: `npm run dev` runs Vite's inline React-refresh script, which script-src 'self'
 * would block.
 *
 * - script-src 'self': only the bundle and config.js; no inline script, no eval.
 * - style-src 'unsafe-inline': the email preview (User Management) renders stored email HTML in a
 *   sandboxed srcdoc iframe, which inherits this policy, and email HTML is inline-styled.
 *   Inline styles cannot run code; scripts stay strict.
 * - img-src https:: images referenced by those stored emails (logos).
 * - frame-ancestors / X-Frame-Options cannot be set from a meta tag: public/web.config sends them.
 */
function contentSecurityPolicy(env) {
  const connect = new Set(["'self'"]);
  [env.VITE_LRN_METRICS_BASE_URL, env.VITE_AR_WORKBENCH_API_BASE_URL]
    .map(originOf).filter(Boolean).forEach((o) => connect.add(o));
  String(env.VITE_CSP_CONNECT_SRC || '').split(/[\s,]+/)
    .map(originOf).filter(Boolean).forEach((o) => connect.add(o));

  const formAction = new Set(["'self'"]);
  const metrics = originOf(env.VITE_LRN_METRICS_BASE_URL);
  if (metrics) formAction.add(metrics);

  return [
    "default-src 'self'",
    "script-src 'self'",
    "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com",
    "font-src 'self' data: https://fonts.gstatic.com",
    "img-src 'self' data: blob: https:",
    `connect-src ${[...connect].join(' ')}`,
    "frame-src 'self'",
    "worker-src 'self'",
    "manifest-src 'self'",
    "media-src 'self'",
    "object-src 'none'",
    "base-uri 'self'",
    `form-action ${[...formAction].join(' ')}`,
    'upgrade-insecure-requests'
  ].join('; ');
}

function cspMetaPlugin(env) {
  return {
    name: 'arwb-csp-meta',
    apply: 'build',
    transformIndexHtml(html) {
      // Straight after <meta charset> (which must stay in the first 1024 bytes) and before every
      // script, stylesheet and font link: a meta policy only covers what loads after it.
      const tags = `\n    <meta http-equiv="Content-Security-Policy" content="${contentSecurityPolicy(env)}" />` +
        '\n    <meta name="referrer" content="strict-origin-when-cross-origin" />';
      const charset = /<meta charset="[^"]*"\s*\/?>/i;
      if (!charset.test(html)) throw new Error('arwb-csp-meta: index.html has no <meta charset> to place the CSP after.');
      return html.replace(charset, (m) => m + tags);
    }
  };
}

export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, projectDirectory, 'VITE_');
  return {
    plugins: [react(), cspMetaPlugin(env)],
    // Relative base + HashRouter: the build runs from any IIS sub-folder without rewrite rules.
    base: './',
    server: {
      host: '0.0.0.0',
      port: 5174,
      strictPort: true,
      https: httpsOptions
    },
    preview: {
      https: httpsOptions
    }
  };
});
