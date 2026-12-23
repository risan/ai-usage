# AI Usage site

The `aiusage` Cloudflare Worker serves `public/` at `https://aiusage.risanb.com` after deployment. There is no build step.

## Local preview

From `site/`, run `python -m http.server 8000 --bind 127.0.0.1 --directory public` (use `python3` if needed), then open `http://127.0.0.1:8000`.

## Images

`tools/site-captures.ps1` renders the app screenshots with sample data as PNG. Rename `dashboard-7d.png` to `dashboard.png`, then convert each one to lossless WebP in `public/`:

```sh
ffmpeg -i widget.png -c:v libwebp -lossless 1 -compression_level 6 -quality 100 -pix_fmt bgra public/widget.webp
```

Replace them all together so the dates and totals match, then update the totals in the `alt` text. Also copy `dashboard.png` to `public/`, because the main README shows it.

On phones the dashboard is cropped to its token history with CSS. The working buttons sit on top of the app's own controls, so check their positions in `style.css` if the app layout changes. The tray tooltip is text in `index.html` and has to match the sample data. The provider icons are cut from `widget.webp` the same way.

`public/site.js` animates the screenshots by covering each bar with a patch and pulling it away. The patch positions are in screenshot pixels, so measure them again if a bar moves in the app.

`public/wallpaper.js` draws the hero background with WebGL, with one shape for each question. It keeps bright light away from the headline, so check the text contrast if you change a shape. Without WebGL the CSS background on `.stage` shows instead.

`public/share.jpg` is a 1200x630 JPEG screenshot of `share.html`. Serve `site/` to take it, because the page loads files from `public/`.

## Caching

Browsers check every file for changes on each visit, which is Cloudflare's default. Do not add a longer `Cache-Control` in `public/_headers`: it also applies to 404 responses, so a visitor who loads the page during a deploy can keep a missing file for that long. The `?v=2` on the screenshots and the headline font skips copies cached that way.

## Deploy

Cloudflare Workers Builds deploys the site when a push to `main` changes anything in `site/`. It runs `npx --yes cf@1.3.0 deploy ./public` from `site/`. The build settings and the pinned `cf` version are in the Cloudflare dashboard, under the `aiusage` Worker's **Settings > Build**.

### Manual fallback

Install the [Cloudflare CLI](https://developers.cloudflare.com/cf/get-started/) with `npm install --global cf`. From `site/`, replace `YOUR_PROFILE` with the authenticated profile for the Cloudflare account that owns the domain. Run the dry run first. The second command publishes the site.

```sh
cf deploy ./public --profile YOUR_PROFILE --dry-run
cf deploy ./public --profile YOUR_PROFILE
```
