# Public SEO audit and deployment checklist

## Scope and audit

The requested origin `https://example.com`, brand `[Brand Name]`, product and
routes are template placeholders. The domain itself says it is for examples,
not a service. Confirm the real HTTPS origin and brand with the owner before
launch. The existing product calls itself **SARS Expense Companion**, a South
African small-business expense-recording application. The privacy policy uses
the short form “SARS Companion”; `web/README.md` references the Lovable host
`biz-zen-guard.lovable.app`. Verify those variants and any logos, outside
systems, and alternate domains with the owner; do not assume any is canonical.

Inspected: `web/src/routes/{__root,index,privacy,tutorials,sitemap[.]xml,_app}.*`,
`web/src/components/{SiteFooter,SiteHeader,Reveal}.tsx`, `web/src/server.ts`,
`web/public/robots.txt`, `web/vite.config.ts`, `web/Dockerfile`,
`web/compose.yml`, `web/package.json`, `web/README.md`, `docker-compose.apps.yml`,
`Makefile`, `infra/companion-ops.py`, `README.md`, API proxy configuration, and
expense schema/product documents. The public pages are SSR TanStack Start pages
using `HeadContent`; login and expense routes are account flows, not a public
directory. There are no public listings, detail IDs, categories, regions, browse
pagination, expiry states or public-content API to expose. Expense timestamps
belong to private user data. No changes were made to authentication, identifiers,
legacy routing, database timestamps or migrations.

Before: titles and descriptions existed; routes and 404 already rendered on the
server. Canonicals were absent, the sitemap used relative URLs and omitted
tutorials, robots allowed everything, tutorials had no homepage/footer link and
the tutorial cards had zero opacity without JavaScript. No deployed Nginx or
ingress configuration is present; root README says DNS, TLS and proxy routing
are owned separately. Existing SSR, HeadContent and public URLs were preserved.

Changed: `web/src/lib/seo.ts`, `web/src/routes/__root.tsx`, `index.tsx`,
`privacy.tsx`, `tutorials.tsx`, `sitemap[.]xml.ts`, `web/src/server.ts`,
`web/src/components/Reveal.tsx`, `SiteFooter.tsx`, `web/Dockerfile`,
`web/compose.yml`, `docker-compose.apps.yml`, both READMEs and this report;
removed the static `web/public/robots.txt`. Added `web/tests/seo-capture.mjs`,
`seo-http.mjs` and `seo-browser.mjs`. The sitemap has only three fixed URLs, so
sharding above 40,000 is not currently applicable; add it if the public set grows.

## Crawler observations

Bingbot GETs without JavaScript: baseline `http://127.0.0.1:3180` (Vite SSR);
after `http://127.0.0.1:3182` (built Nitro Node server; test-only canonical
`https://companion.test`). These are local results, not production. Full
URL/status/header/body captures are in `artifacts/seo-audit/before/` and
`artifacts/seo-audit/after-production/` locally (the HTML is one long line, so
the full body, including head and first 40 body lines, was retained); artifacts
are ignored by Git. Recreate with `node web/tests/seo-capture.mjs BASE DIR`.

| Route | Before | After |
| --- | --- | --- |
| `/` | 200 HTML; specific title, H1 and meaningful text, no canonical; privacy link only, no tutorial link | 200 HTML; same title/H1/text, `https://companion.test/` canonical and links to both inner pages |
| `/privacy` | 200 HTML; privacy title, H1 and policy text, no canonical | 200 HTML; branded title and policy text, canonical `/privacy`, visible breadcrumb |
| `/tutorials` | 200 HTML; tutorials title, H1 and text, no canonical; cards visually hidden without JS | 200 HTML; tutorials title/H1, canonical `/tutorials`, visible breadcrumb and cards without JS |
| `/missing-seo-audit` | 404 HTML with 404 H1 | 404 HTML with 404 H1 |
| `/sitemap.xml` | 200 XML; relative `/` and `/privacy` | 200 XML; three absolute public URLs, privacy lastmod matching visible policy date |
| `/robots.txt` | 200 text; allow all, no sitemap | 200 text; public pages/assets allowed, auth/account/API paths disallowed, absolute sitemap |

There are no applicable browse, listing or real public detail URLs, so listing
links and expiry checks do not apply. Public pages had no `X-Robots-Tag` in
the local Node response. Query variants return `noindex,follow` with a
query-inclusive self-canonical. Schema JSON parsed in local tests; externally
validate it after deploying. `FAQPage` is intentionally omitted.

## Verification and limitations

- Built unchanged and changed sources with Node 22 and `NITRO_PRESET=node-server`;
  the latter used `VITE_PUBLIC_ORIGIN=https://companion.test`. No Docker images
  were run locally. TypeScript `npx tsc --noEmit` and lint of changed files passed.
- `node tests/seo-http.mjs`: 200 sequential GETs across the three public pages,
  **200: 200, other statuses: 0**. It also checked metadata, JSON-LD parsing,
  sitemap, robots, 404, query handling, key bytes and wrong host/key. Test key:
  `abcdef1234567890` (not a production secret).
- `PLAYWRIGHT_CHANNEL=chrome node tests/seo-browser.mjs`: tutorial text visible
  without JavaScript; query canonical/noindex survived hydration, and navigation
  to tutorials restored its clean canonical and removed noindex.
- `npm run lint` fails with five `no-explicit-any` errors in existing
  `tests/receipt-capture.spec.ts` and `tests/receipt-real.spec.ts`; the same
  errors and eight warnings reproduce on the unchanged revision. The existing
  `npm run test:receipt` could not start: the pre-existing Cloudflare
  `.output/server/.wrangler/tmp` is not writable. No tests were disabled.
- With the origin unset, local Vite SSR returns sitemap 503 with `Retry-After:
  300` and public HTML is marked noindex. The public HTML and sitemap are
  generated from local content, not API fetches: API warm/cold-cache failure,
  upstream host allowlist and shared-IP limits are not applicable. There is no
  fabricated public data cache or 30-day listing policy. If public API-backed
  listings are added, implement those requirements and a 24-hour stale cache then.
- The external production proxy/CDN was unavailable: renderer-down 503 fallback,
  proxy preservation of 404/410/503, real proxy key routing, live TLS, CDN cache
  and challenges, and production schema validation remain unverified. Ensure
  a renderer failure serves a static 503 with `Retry-After` for HTML and an
  error for sitemap, never a 200 shell. The existing API requires explicit
  `ReverseProxy:TrustedProxies` for the immediate proxy and a real client IP as
  the last `X-Forwarded-For` value; do not trust arbitrary forwarded headers.

## Deployment and manual checks

1. Confirm the canonical host, DNS, product claims and brand. Set
   `COMPANION_PUBLIC_ORIGIN=https://REAL_HOST` and `COMPANION_WEB_API_URL` in the
   private `secrets/deployment.env`; set `INDEXNOW_KEY` there if using IndexNow.
   `make deploy-web` invokes Compose `up --detach --build --no-deps` with that
   environment file and the shared deployment profiles in `docker-compose.yml`.
   Vite uses the origin at build time, and the key is runtime-only. The shared web service uses
   the pre-existing external `COMPANION_FRONTEND_NETWORK` (default
   `ict-tender-prod_frontend-net`); verify its actual name. To run the local web
   container, use `docker compose --profile app up -d --build web` from the root.
   Commit the `web` submodule changes and update the parent gitlink when publishing.
2. Locate the real ingress and configure the canonical HTTPS host to forward
   `/`, `/privacy`, `/tutorials`, `/sitemap.xml`, `/robots.txt`, assets, and the
   exact `/<INDEXNOW_KEY>.txt` path to the Node service. Preserve Host, response
   status and `Retry-After`; never send the key or sitemap to an SPA fallback.
   Redirect noncanonical hosts to the canonical host while preserving paths and
   queries. Test unknown URLs return 404, then test renderer-down behavior.
3. In Cloudflare or the actual CDN, inspect rules and logs for the exact key
   path `https://REAL_HOST/<INDEXNOW_KEY>.txt`; if challenged or cached, add an
   exact-path WAF/bot challenge exemption and cache-bypass rule, without exposing
   private API routes. Verify `curl -i` returns 200, `text/plain; charset=utf-8`,
   exactly the configured key bytes, and wrong keys 404. Verify no unwanted
   `X-Robots-Tag`, HTML rewriting or stale sitemap at the edge.
4. Verify live `/robots.txt` and `/sitemap.xml` and that each sitemap URL returns
   200 with its HTTPS self-canonical. Use Google Search Console and Bing Webmaster
   Tools to verify the site, submit the sitemap, and inspect `/privacy` and
   `/tutorials`; validate rendered HTML and structured data with their tools.
5. Copyable IndexNow submission URL (replace placeholders and URL-encode values):
   `https://www.bing.com/indexnow?url=https%3A%2F%2FREAL_HOST%2Ftutorials&key=INDEXNOW_KEY&keyLocation=https%3A%2F%2FREAL_HOST%2FINDEXNOW_KEY.txt`.
   No live submission was made. Monitor indexing and server logs after release.
