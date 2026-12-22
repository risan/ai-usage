# AI Usage site

The `aiusage` Cloudflare Worker serves `public/` at `https://aiusage.risanb.com` after deployment. There is no build step.

## Local preview

From `site/`, run `python -m http.server 8000 --bind 127.0.0.1 --directory public` (use `python3` if needed), then open `http://127.0.0.1:8000`.

## Images

`tools/site-captures.ps1` renders the app screenshots with sample data. `public/share.png` is a 1200x630 screenshot of `share.html`. The landscape SVG is inline in both `index.html` and `share.html` so CSS can recolor it. Change both together.

## Deploy

Cloudflare Workers Builds deploys the site when a push to `main` changes anything in `site/`. It runs `npx --yes cf@1.3.0 deploy ./public` from `site/`. The build settings and the pinned `cf` version are in the Cloudflare dashboard, under the `aiusage` Worker's **Settings > Build**.

### Manual fallback

Install the [Cloudflare CLI](https://developers.cloudflare.com/cf/get-started/) with `npm install --global cf`. From `site/`, replace `YOUR_PROFILE` with the authenticated profile for the Cloudflare account that owns the domain. Run the dry run first. The second command publishes the site.

```sh
cf deploy ./public --profile YOUR_PROFILE --dry-run
cf deploy ./public --profile YOUR_PROFILE
```
