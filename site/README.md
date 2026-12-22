# AI Usage site

The `aiusage` Cloudflare Worker serves `public/` at `https://aiusage.risanb.com` after deployment. There is no build step.

## Local preview

From `site/`, run `python -m http.server 8000 --bind 127.0.0.1 --directory public` (use `python3` if needed), then open `http://127.0.0.1:8000`.

## Images

`tools/site-captures.ps1` renders the app screenshots with sample data. Copy `dashboard-7d.png` to `public/dashboard.png` and the rest under their own names. Replace them all together so the dates and totals match, then update the totals in the `alt` text.

On phones the dashboard is cropped to its token history with CSS. The working buttons sit on top of the app's own controls, so check their positions in `style.css` if the app layout changes. The tray tooltip is text in `index.html` and has to match the sample data. The provider icons are cut from `widget.png` the same way.

`public/site.js` animates the screenshots by covering each bar with a patch and pulling it away. The patch positions are in screenshot pixels, so measure them again if a bar moves in the app.

`public/share.png` is a 1200x630 screenshot of `share.html`.

## Deploy

Cloudflare Workers Builds deploys the site when a push to `main` changes anything in `site/`. It runs `npx --yes cf@1.3.0 deploy ./public` from `site/`. The build settings and the pinned `cf` version are in the Cloudflare dashboard, under the `aiusage` Worker's **Settings > Build**.

### Manual fallback

Install the [Cloudflare CLI](https://developers.cloudflare.com/cf/get-started/) with `npm install --global cf`. From `site/`, replace `YOUR_PROFILE` with the authenticated profile for the Cloudflare account that owns the domain. Run the dry run first. The second command publishes the site.

```sh
cf deploy ./public --profile YOUR_PROFILE --dry-run
cf deploy ./public --profile YOUR_PROFILE
```
