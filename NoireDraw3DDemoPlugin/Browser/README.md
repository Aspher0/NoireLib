# NoireBrowser (demo)

A browser in the world, built on NoireLib's browser core (`NoireLib/Browser/`, `NoireLib.BrowserHost/`). Everything
that makes it a browser rather than a page on a screen lives here, in two halves:

| Folder | Runs in | Holds |
|---|---|---|
| `Browser/` | the plugin | `BrowserPage` (the demo's page; sets `NoireBrowser.KeepWarm` when the plugin starts, so a window opens at once), `BrowserWindow` (a screen with its title bar), `BrowserTitleBarArt`, `BrowserApp` (points NoireLib at this host) |
| `Browser/Host/` | `NoireBrowser.exe` | The host app: chrome, tabs, pages, shields, extensions, user scripts, downloads |

`Browser/Host/NoireBrowser.csproj` is its own executable project referencing `NoireLib.BrowserHost`. The demo's csproj
excludes the folder from the plugin, builds it, and copies its output (Chromium included, 430 MB) to `NoireBrowser/`
next to the plugin.

## The window

`BrowserWindow` puts a title bar above a `BrowserSurface`: a globe, the page title, a button that toggles
`AboveEverything`, and close. The bar is opaque like the screen, its rounded corners cut in the geometry, so it hides
the game's nameplates behind it: only opaque content writes the depth they are tested against. The windows live in a scene of their own (`BrowserApp.Scene`) with an editor: a click on
the bar selects the window and shows the move and rotate gizmo, a click on empty world drops it, and so does clicking
into the page. A drag on the bar moves the window across the plane it stands in. Its bitmaps are drawn from signed distances
at startup (`BrowserTitleBarArt`), so they stay sharp at any size.

## The host app

`NoireBrowserApp` (a `BrowserHostApp`) creates a `ChromeSurface` per window:

- **Chrome.** An HTML page (`noire://chrome/`, `Host/Chrome/chrome.html`) in its own transparent browser, composed over
  the tabs as the renderer's overlay region: tab strip, back, forward, reload, home, address bar with search, bookmark
  star, shields badge, extension buttons, downloads, menu, bookmarks bar; panels for shields, extensions, find
  (Ctrl+F), zoom and downloads that grow the overlay over the page. It talks back through `Bridge`, bound as
  `window.noire`.
- **Pages.** `noire://newtab/`, `history/`, `bookmarks/`, `settings/`, `extensions/`, served by `NoireScheme` from the
  embedded files, with JSON at `noire://data/` and `noire://api/`. The scheme is registered on the global context and
  on the profile, which does not inherit it.
- **Tabs.** Each a `PageView` with the shields' request handler, the downloads handler and find.
- **Shortcuts.** Ctrl+T/W/L/F/H, Ctrl+Tab, Ctrl+R, F5, Ctrl+plus/minus/0, Alt+arrows, Escape.

## Shields

Brave's blocking, reproduced: the `adblock-rust` engine (`Host/Native/adblock`, a Rust cdylib compiled from the crate
Brave ships, checked in as `Host/Native/noire_adblock.dll`) fed with Brave's list catalog, Brave's redirect resources
and uBlock Origin's scriptlets (GPLv3, fetched at runtime, never compiled in). Two engines as in Brave: the default
lists with first-party protections, the rest on third-party requests (or everything in aggressive mode). Lists refresh
every 12 hours; the compiled engines are cached and restore in about a second. Per site, as Brave's panel: shields up
or down, ads and trackers standard/aggressive/off, scripts, cookies all/cross-site/none, HTTPS upgrade with fallback.
Without the native engine the EasyList matcher in `Host/Shields/AdBlockFilter.cs` stands in.

Scriptlets, cosmetic styles and user scripts go into the document's head. A page whose Content-Security-Policy
carries a nonce (YouTube, the Web Store) gets it on them too, or its policy would block them.

Rebuild the DLL with `./Host/Native/adblock/Build.ps1` from this directory. The script uses the locked, locally cached Rust dependencies, builds without PDBs, checks the x64 artifact and updates its checksum. Normal browser builds verify the checksum without running Rust.

## Extensions

Chrome Web Store extensions run unpacked. `ChromeExtensions` fetches the CRX from Google's update service, checks
that a key in its header gives the id asked for, unpacks it to `<data>/extensions/<id>/` with that key added to the
manifest (the extension keeps its store id, and its storage), then the host restarts
(`BrowserHostRuntime.RequestRestart`): Chromium reads `load-extension` only at start. The screens show
`Loading <name>…` meanwhile, and every window reopens where it was.

- On a Web Store detail page, an "Add to NoireBrowser" button (`Host/Chrome/webstore.js`) installs it. The store's own
  button leads to Chrome's download page: the store offers installs to Google Chrome only.
- `noire://extensions/` takes a store link or an id, lists the installed extensions, opens a popup or options page in
  a tab, turns one on or off, removes it. Each of these changes restarts the host.
- Updates are checked at start against the same service, staged as `<id>.next`, and swapped in at the next start.

The toolbar holds the pinned extensions after the shields button, then a puzzle button listing every extension with
its pin (`Pinned` in `extensions.json`). A click opens the extension's popup under its button: its own browser
(`ExtensionPopup`) in a floating region over the page, sized to its content by CEF's auto-resize within Chrome's
bounds (25×25 to 800×600). A press outside, Escape or the popup's `window.close()` closes it; a link it opens becomes
a tab. An extension without a popup opens its options in a tab.

Content scripts, background workers and global settings work (Dark Reader verified). Extensions do not see the
browser's tabs: Chromium counts only its own windowed tabs, which offscreen pages are not. `chrome.tabs.query` answers
nothing (a popup shows `about:` as the current site) and `chrome.tabs.create` fails with "No current window", so what
a popup does to the current site, or a button that opens a tab, does nothing.

## User scripts

Files named `*.user.js` in `<data>/userscripts/` run on the pages their `@match`/`@include` name, at document start or
end; the extensions page lists and toggles them.

## App messages

| Name | Way | Payload |
|---|---|---|
| `newtab` | plugin to host | the address, or empty for the new tab page |
| `stats` | host to plugin | `{"tabs":n,"active":i,"blocked":n}`, blocked counting the active tab |

`Host/AppMessages.cs` and `BrowserApp` name the same strings.

## Checking it

`NoireBrowser.exe --selftest <url> <out.png> [w h] --data <dir> --profile --click 1210,54` waits for the shields,
logs a few requests they must block, renders a window in the persistent profile and opens the shields panel.
`BrowserHostIntegrationTests.TheBrowserApp_ServesItsPages_InTheProfile_AndAnswersAppMessages` drives it over the
pipe, and `TheBrowserApp_InstallsAStoreExtension_AndLoadsItWhenStartedAgain` installs Dark Reader by id and checks
the next host loads it. `AdBlockFilterTests` and `BrowserTitleBarArtTests` compile the two pure files from here into
the test project.

## Status (2026-10-03)

Open from the owner's in-game list: a small gap between the title bar and the screen. Not yet seen in game: YouTube
ads (the scriptlets ran on no page with a CSP nonce until the nonce fix). Fixed on 10-03: a window opened before the
host was Running never loading (the host reported Ready before its profile had opened; 8.4 s in game), the Web
Store's prompt taking the host down, the slow first window (the host warms up at plugin start), the title bar
(selection, gizmo and drag through the scene's editor; opaque, so it hides nameplates). The chrome showing Chromium's
error page and no address bar in the persistent profile was the scheme missing on the profile context; the profile
registration fixes it (reproduced and verified with `--profile`).
