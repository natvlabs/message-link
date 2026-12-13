# Message Link website

The website for Message Link. Its pages are of two kinds. Pages about the app say what Message Link is: the overview,
Features, Windows, Android, Security and Downloads. Guides say how to set it up: Get started, one for each place
Message Link Server runs on Linux (Unraid, Proxmox, Docker, Linux), Tailscale, Notifications, Add a phone (`phone/`)
and Add a PC (`pc/`). The site also holds the page a server's "Add a phone" code opens, and the privacy policy.

The site is plain HTML with one stylesheet (`assets/site.css`). Its header, footer, colors, buttons and cards copy
natvlabs.com, so a change to those there is made here too. The overview follows that site's app pages, and each of its
features leads to its part of `features/`, so a feature added to one is added to the other. It uses
Inter (`assets/inter.woff2`, under the SIL Open Font License in `assets/inter-OFL.txt`). There is no build
step, no framework, nothing loaded from another site, no analytics and no cookies.

Every page carries the same bar under the header: the pages about the app, then Guides, which opens Get started. On a
phone the bar is one menu. Every guide carries the same side list of the guides, and its sections run in one column. On
a phone the side list is a menu that names the guide being read. A link that says "guide" leads to a guide, and a link
to a page about the app says "Learn more". A new page about the app is added to the bar on every page. A new guide is
added to the side list on every guide.

There are four scripts. `assets/menu.js` closes the menus on Escape or a click elsewhere; they open and close without
it. `assets/ribbons.js` moves light along the overview's ribbons, and nothing moves when the system asks for reduced
motion. `assets/viewer.js` opens the pictures on the Features, Windows, Android and Notifications pages full size in a
viewer; without it, a gallery picture's link opens the file. The join page's inline script reads the code
from the address's `#` fragment on the visitor's own device and sends it nowhere.

`assets/ribbons.webp`, and `natv.svg`, `notes.svg` and `forecast-center.svg` in `assets/logos`, are natv labs' own
artwork from natvlabs.com.

The Unraid, Proxmox, Docker, Linux and Tailscale logos in `assets/logos` are Simple Icons' drawings (CC0,
simple-icons 16.38.0), colored with each brand's color, or white where that color is near black. The marks belong to
their owners and only name the platform a guide is for. The Microsoft Store and Google Play badges in `assets/badges`
are the official store badges, hosted locally so the site loads nothing from other domains.

The pictures in `features/` show sample conversations (`tools/Run-DevBuild.ps1 -Preview -StoreShots`), at 1200 x 900.
For the gallery in `merged.png`, `shared-media.png` and `search.png`, the sample was given more of the repository's
sample photos. `assets/card-windows.jpg` and `assets/card-android.jpg`, on the overview's cards, are the tops of
`features/shared-media.png` and `android/merged-light.png`, made smaller. The overview pairs the Microsoft Store
screenshot in `assets/hero-windows.png` with `assets/phone-inbox.png`. The larger text in the Store screenshot
stays clearer at this size. CSS draws the phone frame and angles both screenshots.

## Published

`.github/workflows/website.yml` publishes this folder with GitHub Pages at https://messagelink.natvlabs.com/ on
each push to `main` that changes it, after the checks below.

Every page is a folder with an `index.html`, so `/unraid` works: Pages redirects it to
`/unraid/` and keeps any `#` fragment. Links between pages are relative, except in `404.html`. Pages
serves that file at any missing address, so its links start from `/`.

The apps link here by these addresses, so keep them:

- `/setup`, and `/windows`, `unraid`, `proxmox`, `docker` and `linux`.
- `/join#v=1&n=…&a=…&f=…&c=…&u=…`, the code a server shows under "Add a phone". A code for a server on a
  custom Tailscale port uses `v=2` with `p=<port>`. A code for the default port stays at version 1, so older phones
  can still read it.
- `/tailscale`, `/firebase` and `/privacy`.

## Working on it

```sh
node tools/serve.mjs        # http://localhost:8000/, served the way Pages serves it
node tools/check-links.mjs  # every internal link and #anchor leads somewhere
node tools/check-join.mjs   # versioned join fragments stay local and require an explicit app open
node tools/check-security.mjs  # each Security section's Learn more leads to its part of Security details, in order
```

## Still to fill in

- The Microsoft Store link (https://apps.microsoft.com/detail/9MZ2X0ZWHD9H), once the listing is live. Until then,
  `index.html`, `downloads/index.html` and `windows/index.html` say "coming soon".
- The Android download, once the app leaves invite-only testing, in `index.html`, `downloads/index.html`,
  `android/index.html` and `join/index.html`.
