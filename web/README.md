# G-Kit · GameDrop website

Static, dependency-free marketing site for **G-Kit · GameDrop 0.2.1** — **G-Kit** is the top-level name and **GameDrop** is its one tool. Portable ZIP only, Windows 7 SP1 through Windows 11, .NET Framework 4.8. Starting with 0.2.1, newer releases install from inside the app with **Update now** (download, size and SHA-256 verification, in-place swap and restart); copies of 0.2.0 need this ZIP once.

Everything is served from this folder: no build step, no bundler, no third-party requests. Fonts, styles, scripts, images and release files all come from here. The only external URLs are user-facing links to the GitHub repository (`https://github.com/cg409/GameDrop`) and its release page; nothing is loaded from GitHub unless a visitor clicks one of those links.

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
| `assets/img/` | Crimson G-Kit app icon tile + favicon (`gamedrop-tile.png`, `gamedrop.ico`), six real 0.2.1 screenshots (`shot-*.png`) and the social share card (`og-card.png`, 1200×630). |
| `assets/downloads/` | Release files served to visitors: the portable ZIP, `SHA256SUMS.txt`, the user guide (`README.txt`) and `THIRD-PARTY-NOTICES.txt`. |

## Brand and links

- **G-Kit** is the top-level name in the `<title>`, Open Graph tags, header brand and footer brand. **GameDrop** is presented as the one tool under G-Kit — there are no planned or imagined future tools anywhere on the page.
- The GitHub repository is linked in the header navigation, the download section, the FAQ ("Where can I find the source and releases?") and the footer. The `v0.2.1` release page is linked from the download section, FAQ and footer.
- The app icon and favicon use the generated crimson G-Kit tile (`gamedrop-tile.png` / `gamedrop.ico`, copied from `src\GameDrop.App\Assets\`), which keeps `GameDrop.exe` easy to spot next to pale DLL icons in File Explorer.

## What is interactive

- **Hero** — pointer-tilted screenshot stage, drifting ember canvas, mouse-parallax glow, floating live cards.
- **Workflow stepper** — four steps (Link intake → Review & choose → Download → Install & play) with mock screens; clicking, arrow keys, Home/End, auto-advance every 9 s, paused on hover, focus, tab-hidden or when scrolled out of view.
- **Feature bento (eight cards)** — one-click updates, magnet handler switch, resume animated bar, runtime-dependency check replay, schedule window builder, auto-installation steps, closing safety guard and local-data tree.
- **Schedule, magnet and dependency demos mirror the real app rules**, including overnight schedule windows wrapping midnight and equal start/stop meaning open all day.
- **Gallery** — six real screenshots in tabs (click + arrow keys; horizontal strip on small screens).
- **FAQ** — single-open accordion; the first answer is open on load.
- **Download** — copy-SHA-256 button with clipboard fallback, checksum/guide/notice links, local copy of the portable ZIP, and links to the GitHub release and source.
- **Chrome** — sticky header, scroll progress line, scrollspy, mobile drawer (Escape / outside click / link click / resize), back-to-top, toast.

Without JavaScript the page still reads normally; every animated control is already showing a complete static state and all download links work. `prefers-reduced-motion: reduce` disables reveals, count-ups, the ember animation, workflow auto-advance and step skipping.

## Honest-download checklist (keep in sync on the next release)

The download section is intentionally explicit. If you rebuild the app, update **all** of these together:

1. Replace `assets/downloads/GameDrop-0.2.1-portable.zip` and refresh `assets/downloads/SHA256SUMS.txt`, `README.txt` and `THIRD-PARTY-NOTICES.txt` from the build output.
2. Update every `data-hash` attribute (copy button) and every visible SHA-256 and file-size string in `index.html` (`4,916,479 bytes`, `4.69 MiB`, `27 files`, `10.73 MiB` unpacked, the hero and closing "Portable ZIP · 4.69 MiB" labels) and keep `SHA256SUMS.txt` in step.
3. Keep the release notes accurate: portable ZIP only in 0.2.1 (no setup EXE is published yet), unsigned binaries (SmartScreen may warn), requirements are Windows 7 SP1 – Windows 11 and .NET Framework 4.8, UAC consent is requested once per installation, no telemetry or background service. The in-app updater arrives in 0.2.1: **Update now** downloads the release's HTTPS portable ZIP, verifies the size and SHA-256 digest GitHub publishes for that asset, swaps only GameDrop's own program files in place, restarts and confirms the new version. It falls back to **Open release page** when the folder is not writable or the release has no portable ZIP with a published size and SHA-256 digest, and waits while a game installation is queued or running. Copies of 0.2.0 do not contain the updater and need this ZIP once. The same portable ZIP is attached to [release v0.2.1](https://github.com/cg409/GameDrop/releases/tag/v0.2.1). On a first portable launch GameDrop adds a desktop shortcut (`GameDrop.lnk`), which Settings › About & privacy can create or remove later; an installer build (when Inno Setup 6 is available) ticks the desktop-shortcut task by default.
4. Screenshots in `assets/img/shot-*.png` are captures of the rebuilt 0.2.1 build on a clean seeded test profile (1600×1025): the About & privacy capture shows Version 0.2.1 and "You are up to date on version 0.2.1." after the live GitHub check. Do not describe the seeded profile as a fresh profile — fresh installs enable Auto installation and the magnet handler by default and would create a desktop shortcut; the capture script seeds `settings.json` and overrides `GAMEDROP_DESKTOP_DIR`, and the user's GameDrop registry keys are restored after capture because a magnet-off profile removes GameDrop's own registration.
5. `og-card.png` is rendered at 1200×630 from the same crimson brand tile, fonts and `shot-auto-install.png`.

## Accessibility and performance notes

- Semantic landmarks, skip link, visible focus styles, labelled controls (`role="switch"`, `role="tab"`, `aria-expanded`, `aria-live` where needed).
- `inert` + `aria-hidden` keep collapsed FAQ answers and hidden mock panels out of the tab order.
- Images are PNG with explicit `width`/`height`; below-the-fold images use `loading="lazy"`; the hero poster loads eagerly; `og-card.png` and screenshots stay local.
- No analytics, no cookies, no third-party requests at runtime. GitHub links open in a new tab with `rel="noopener"`.

## Third-party material

- Fonts: Sora, Manrope and JetBrains Mono under the SIL Open Font License 1.1 — licence texts live next to the `.woff2` files in `assets/fonts/`.
- The app's own third-party components are listed in `THIRD-PARTY-NOTICES.txt`.
