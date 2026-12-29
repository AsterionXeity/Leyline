# Leyline website

A static page served by [Cloudflare Workers static assets](https://developers.cloudflare.com/workers/static-assets/). There is no build step and nothing to install: edit the files in `public/`.

- `public/index.html`, `styles.css`: the page
- `public/mixer.js`: the interactive routing model
- `public/_headers`: security headers (scripts, styles and images may only come from the site itself)
- `wrangler.jsonc`: the Worker's name and settings

## Run it locally

From this folder, with Node.js 22.19 or later:

```
npx wrangler dev
```

Cloudflare supports Wrangler on Windows 11, macOS 13.5+ and recent Linux. If it doesn't run on Windows 10, use the automatic deploy below, which runs on Cloudflare's side.

## Deploy

By hand: `npx wrangler deploy` from this folder (it asks you to sign in to Cloudflare the first time).

On every push to `main`: in the Cloudflare dashboard, connect this repository to a Worker named `leyline`, with

- **Root directory**: `website`
- **Build command**: empty
- **Deploy command**: `npx wrangler deploy`

The Worker's name in the dashboard must match `name` in `wrangler.jsonc`.
