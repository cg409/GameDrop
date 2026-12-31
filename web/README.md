# GameDrop website

Static, dependency-free marketing site for **GameDrop 0.2.0** — portable ZIP only, Windows 7 SP1 through Windows 11, .NET Framework 4.8.

Everything is served from this folder: no build step, no bundler, no external requests at runtime.

## Preview locally

From this folder (`web\`):

```powershell
python -m http.server 8080 --bind 127.0.0.1
```

Then open `http://127.0.0.1:8080/`.

Any static file server works (for example `npx serve .`). Opening `index.html` straight from disk also renders the page, but a local server is recommended so self-hosted fonts and browser clipboard checks behave exactly as in production.

To publish, upload the whole `web\` folder to any static host. All URLs are relative, so it also works from a sub-folder.

## Folder map

| Path | Purpose |
| --- | --- |
| `index.html` | The whole page: markup, inline SVG icon sprite, copy, metadata. |
| `assets/css/styles.css` | Design tokens, layout, components, motion, responsive breakpoints, reduced-motion rules. |
| `assets/js/app.js` | All interactions (see below). Vanilla JavaScript, no libraries. |
| `assets/fonts/` | Self-hosted **Sora** (display), **Manrope** (body), **JetBrains Mono** (mono) latin variable WOFF2 subsets, `fonts.css`, and their SIL OFL 1.1 licence files. |
| `assets/img/` | App icon tile + favicon, six real 0.2.0 screenshots, and the social share card (`og-card.png`, 1200×630). |
| `assets/downloads/` | Release files served to visitors: the portable ZIP, `SHA256SUMS.txt`, the user guide (`README.txt`) and `THIRD-PARTY-NOTICES.txt`. |

## What is interactive

- **Hero** — pointer-tilted screenshot stage, drifting ember canvas, mouse-parallax glow, floating live cards.
- **Workflow stepper** — four steps (Link intake → Review & choose → Download → Install & play) with mock screens; clicking, arrow keys, Home/End, auto-advance every 9 s, paused on hover, focus, tab-hidden or when scrolled out of view.
- **Feature bento** — magnet handler switch, resume animated bar, runtime-dependency check replay, archive-engine bar, schedule window builder, ETA stall demo, close guard, auto-install, local data tree, update checks.
- **Schedule, ETA, magnet and dependency demos mirror the real app rules**, including overnight schedule windows wrapping midnight and equal start/stop meaning open all day.
- **Gallery** — six real screenshots in tabs (click + arrow keys; horizontal strip on small screens).
- **FAQ** — single-open accordion; the first answer is open on load.
- **Download** — copy-SHA-256 button with clipboard fallback, checksum/guide/notice links.
- **Chrome** — sticky header, scroll progress line, scrollspy, mobile drawer (Escape / outside click / link click / resize), back-to-top, toast.

Without JavaScript the page still reads normally; every animated control is already showing a complete static state and all download links work. `prefers-reduced-motion: reduce` disables reveals, count-ups, the ember animation, workflow auto-advance and step skipping.

## Honest-download checklist (keep in sync on the next release)

The download section is intentionally explicit. If you rebuild the app, update **all** of these together:

1. Replace `assets/downloads/GameDrop-0.2.0-portable.zip` and refresh `assets/downloads/SHA256SUMS.txt`, `README.txt` and `THIRD-PARTY-NOTICES.txt` from the build output.
2. Update every `data-hash` attribute (copy button) and every visible SHA-256 and file-size string in `index.html` (`4,800,304 bytes`, `4.58 MiB`, `27 files`).
3. Keep the release notes accurate: portable ZIP only in 0.2.0, unsigned binaries (SmartScreen may warn), requirements are Windows 7 SP1 – Windows 11 and .NET Framework 4.8, UAC consent is requested once per installation, no telemetry or background service.
4. Screenshots in `assets/img/shot-*.png` are captures of the rebuilt 0.2.0 build on a clean test profile (1600×1025). Do not describe the test profile as a fresh profile — fresh installs enable Auto installation and the magnet handler by default.
5. `og-card.png` was rendered from the same brand assets, fonts and `shot-auto-install.png`.

## Accessibility and performance notes

- Semantic landmarks, skip link, visible focus styles, labelled controls (`role="switch"`, `role="tab"`, `aria-expanded`, `aria-live` where needed).
- `inert` + `aria-hidden` keep collapsed FAQ answers and hidden mock panels out of the tab order.
- Images are PNG with explicit `width`/`height`; below-the-fold images use `loading="lazy"`; the hero poster loads eagerly.
- No analytics, no cookies, no third-party requests.

## Third-party material

- Fonts: Sora, Manrope and JetBrains Mono under the SIL Open Font License 1.1 — licence texts live next to the `.woff2` files in `assets/fonts/`.
- The app's own third-party components are listed in `THIRD-PARTY-NOTICES.txt`.
