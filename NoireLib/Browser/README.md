# NoireBrowser

A web page on a screen in the world. The screen is a Draw3D node; the page is Chromium, running in its own process
and painting into a texture the game's device shares. The player points at the screen with the game cursor, clicks
it, scrolls it and types into it. No ImGui window is involved.

This is the core: rendering a page in the world and driving it. A browser with tabs, an address bar, ad blocking and
its own pages is an app built on it; `NoireDraw3DDemoPlugin/Browser/` is one, and the worked example of a custom host.

```csharp
NoireBrowser.KeepWarm = true;            // optional, at plugin start: Chromium is up before the first screen

var tv = NoireBrowser.Create(new BrowserOptions
{
    Url = "https://www.youtube.com",
    PixelWidth = 1920, PixelHeight = 1080,   // the page's layout size
    Width = 3f,                              // metres; the height follows the aspect
    Position = playerPosition + forward * 3f + new Vector3(0f, 1.2f, 0f),
    Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-forward.X, -forward.Z)),   // the page faces +Z
});

tv.Navigate("big buck bunny");           // a phrase searches, a host opens the site
tv.Muted = true;
tv.Zoom = 1.25f;
tv.AboveEverything = true;               // the screen and its children draw over the world and everyone in it
tv.Node.Follow(player, new FollowOptions { Offset = new Vector3(0f, 2.5f, 0f) });   // any node feature applies
tv.Dispose();                            // removes the screen and closes the page
```

## The screen

`BrowserSurface.Node` carries an opaque quad that writes depth, so nameplates and effects behind it stay behind it.
`Size` is its size in metres; `Resized` fires after `Resize` changed the page size and so the height. While the host
starts or a page loads, the screen says so. Nodes parented to `Node` ride along (a frame, a title bar, buttons) and
follow `AboveEverything` as it is set.

## Input

| Action in the world | On the page |
|---|---|
| Pointing at the screen | The page's cursor (link hand, text beam, resize arrows) on the game cursor; the game's own mouse handling pauses while pointing |
| Click, double click, right click | The same, at that pixel |
| Wheel | Scroll |
| Drag | A held button: text selection, scrollbars, sliders |
| Click on the screen | The page has the keyboard: characters, arrows, shortcuts, until Escape or a click elsewhere |

A drag on an unfocused screen moves the camera, as anywhere else; the first click only focuses. A Draw3D node in
front of the screen takes the cursor first. `BrowserSurface.Focus()` and `Blur()` do what a click and Escape do;
`FocusChanged` follows every change. While
a page has the keyboard the game receives no keys; Dalamud's text-input rule does the blocking, so nothing is hooked.

## Sync

Every page reports what the viewer does as JSON events (`BrowserSurface.SyncEvent`): a navigation, a scroll, a click
(by element path), typed text, Enter/Escape, media play/pause/seek/rate/volume, a periodic media time, a hash change.
`ApplySync(json)` replays one on another screen; applied events are not reported back. The library carries no
transport: a plugin forwards the strings however it likes and calls `ApplySync` on the other side. `SyncEnabled`
stops the reports.

## Host process

`NoireLib.BrowserHost.exe` (project `NoireLib.BrowserHost`, CefSharp offscreen) draws one page per surface. It starts
with the first surface, or as `NoireBrowser.KeepWarm` is set, and stops a minute after the last surface closes unless
`KeepWarm` holds it (`KeepHostAlive` off stops it at once). A launch waits up to 10 s for the game's D3D11 device, whose
adapter the host must share, so `KeepWarm` may be set from a plugin's constructor. It exits by itself when the game does. `NoireBrowser.HostState` and
`HostStateChanged` tell where it stands; a crash restarts it up to five times and recreates every surface on its last
address.

Start-up: the host opens its pipe first, then starts Chromium, waits for the persistent profile to finish opening
(a page created on a profile still opening may never be created), then reports Ready. `host.log` times each step.
On a fast disk with the files cached that is well under a second; a cold start from a slow disk, or the first start
after an update while Windows scans the 430 MB of new files, takes seconds to tens of seconds: `KeepWarm` moves that
wait to plugin start.
One host runs per data directory: a relaunch ends the previous host before starting the next, a host left behind by
an earlier plugin instance is ended by the next one (`host.pid`), and a process that still finds the profile taken
opens nothing (Chromium's own answer would be a window with its arguments as pages). `host.log` in the data
directory keeps every host's lines, each start under a `----` header with its process id. A host told to stop is
gone within 15 s whatever Chromium does; `host.log` times its shutdown.

The host is 430 MB with Chromium. Two ways to have it:

- **Next to the plugin**, in `BrowserHost/`, or wherever `NoireBrowser.HostDirectory` points.
- **Downloaded on first use**: set `NoireBrowser.RuntimeSource` to a zip of the host's build output and a version;
  it lands in the plugin's config directory, one folder per version, `BrowserHostState.Downloading` meanwhile.

Cookies, local storage and cache persist in `<plugin config dir>/NoireBrowser/`; logins survive a restart.
`Incognito` keeps a surface out of the profile.

Chrome's extension system is off in NoireLib's host (`--disable-extensions`): left on, it imports the extensions
other software registered for Chrome, and the Web Store's own install prompt takes the host down (it needs a Chrome
window). The built-in PDF viewer still works. Component updates and background networking are off too: none of what
they fetch serves a page on a screen. An app can load unpacked extensions from `ConfigureCef` (`load-extension`); the
demo's browser does.

## A host of your own

A host that draws more than a page (a browser's chrome, tabs, request filtering) is an executable referencing
`NoireLib.BrowserHost` whose `Main` runs `BrowserHostRuntime.Run(args, new MyApp())`. Point the plugin at it with
`NoireBrowser.HostDirectory` and `NoireBrowser.HostExecutable`.

| Host type | Role |
|---|---|
| `BrowserHostApp` | `ConfigureCef` before Chromium starts, `Start` once it runs, `CreateSurface` per surface, `PrepareSelfTest` |
| `HostEnvironment` | Data directory, language, device, and `Profile`, the persistent context; scheme handlers registered on the CEF settings do not reach it, register them on it too |
| `HostSurface` | One screen: its `Renderer`, the plugin's commands and input as overridable methods, `ReportPage`, `SendAppMessage` |
| `PageSurface` | The default: one page filling the texture |
| `PageView` | One page in a region; its `Browser` takes any CefSharp handler before `Create` |
| `PageRequestHandler` | Base for request filters; keeps crash recovery |
| `SurfaceRenderer` | The shared texture: page regions, an overlay region composed over them, floating regions (`CreateFloatingRegion`, `Place`, `Hide`) over everything |

The plugin and the app talk through app messages: `BrowserSurface.SendAppMessage(name, payload)` reaches
`HostSurface.OnAppMessage`, `HostSurface.SendAppMessage` raises `BrowserSurface.AppMessageReceived`. The names and
payloads are the app's own; NoireLib's host ignores them.

`BrowserHostRuntime.RequestRestart(message)` ends the host and the plugin starts it again at once, every surface
recreated on its last address, without counting a crash: for what Chromium reads only at start, such as the
extensions to load. Each screen drops its frame and shows `message` until the new host sends its texture.

## Media

YouTube plays: VP9/AV1 and Opus decode. H.264/AAC are absent from the open Chromium build, as is Widevine (no
Netflix); both need a Chromium built with proprietary codecs. Audio plays from the host through the default device;
`Muted` per surface.

## Protocol

`Browser/Shared/` is compiled into both the library and the host: a named pipe carries length-prefixed frames
(`BrowserWire`, protocol 3), commands one way (`BrowserCommand`), events the other (`BrowserEvent`). The frame itself
never crosses the pipe: the host composes its regions into a `B8G8R8A8` texture created with a keyed mutex and sends
its shared handle once (`TextureEvent`), again after a resize. The library opens it with
`ExternalTexture.FromSharedHandle`, keeps a private copy refreshed under the mutex, and draws that.

## Verification

- `NoireLib.BrowserHost.exe --selftest <url> <out.png> [w h] --data <dir> [--profile] [--click x,y] [--wait s]`
  renders one surface of the host's app without the game and writes it; a custom host takes the same switches.
- `BrowserHostIntegrationTests` drives the built hosts over the pipe: NoireLib's (page, texture, loading, title,
  input, sync replayed on a second surface, resize, close, shutdown; a second host on the same data ending the
  first; a relaunch on a held profile opening no window) and the demo's browser (its pages in the persistent
  profile, app messages, a Web Store extension installed then loaded after the restart it asks for). Each is skipped
  when its host is not built.
- `BrowserWireTests` and `BrowserPointerTests` cover the protocol and the hit maths.

## Not in this version

Text selection handles, IME composition, DRM, uploads, printing, devtools, popups as separate screens (a
`target=_blank` link opens in the same page), page-to-plugin messaging beyond sync events and app messages.
