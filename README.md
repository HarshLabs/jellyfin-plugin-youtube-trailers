# YouTube Trailers for Jellyfin

Resolves YouTube trailers **server-side** and serves them as AVPlayer-native
fMP4 HLS, so tvOS / AVKit clients (Apple TV) play one clean URL with **zero
on-device extraction** — for both in-app trailers and the Top Shelf.

## Why

Client-side YouTube extraction (descrambling the player JS on the device) is
slow, CPU-heavy, uncancellable, and breaks whenever YouTube changes. It also
hits googlevideo's IP-binding and ~6-hour URL expiry. Moving resolution to the
server fixes all of that:

- **`yt-dlp`** resolves the best adaptive streams (far more robust than any
  on-device extractor, updated within hours of YouTube changes).
- **`ffmpeg`** stream-copies them into an AVPlayer-native fMP4 **HLS** bundle
  (no re-encode), downloading in byte ranges so YouTube's per-connection
  throttling doesn't hold builds to playback speed. A live event playlist means
  fast time-to-first-frame; a
  full-screen request is held only until the trailer can play from its first
  frame to its end without pausing (from its length and the measured build
  speed), and players always start it at the beginning.
- The client only ever talks to your Jellyfin server, so there's no
  IP-binding / expiry — and the Apple TV pays no extraction CPU.

## How it works

The plugin exposes a small set of endpoints under `/Trailers/`:

- `GET /Trailers/{videoId}/main.m3u8` — resolves + remuxes on a cache miss and
  serves the HLS playlist (built incrementally; first segment is ready in a few
  seconds).
- `GET /Trailers/{videoId}/{init.mp4|segN.m4s}` — fMP4 init/media segments
  (HTTP range supported).
- `POST /Trailers/{videoId}/prewarm` — fire-and-forget warm-up.
- `GET /Trailers/health` — capability probe for clients.

Bundles are cached on disk and self-heal: a pruned/cleared bundle is simply
rebuilt on the next request, and a finished bundle with files missing is noticed
and rebuilt too.

`GET /Trailers/health` always answers 200 while the plugin is enabled. Its JSON
carries `state`: `ready`, `paused` (YouTube is challenging or rate-limiting this
server; trailers that are not cached answer 404 at once until `retryAfter`, so
clients fall back immediately) or `degraded` (`reason`: `no_ytdlp`, `disk_full`,
`builds_failing`). A trailer the plugin can't deliver is always a plain 404.

Admin-only endpoints under `/Trailers/admin/` back the dashboard page (live
jobs, cache browser, library coverage, failure log, diagnose).

## Automatic trailers for new media

Your metadata providers already store trailer links on every item (TMDb writes
them to **Remote Trailers**), and they're almost always YouTube. The plugin uses
that as its work-list, so nothing has to be scraped or guessed:

- **On library add** — turn on *Cache trailers for newly added media* and every
  newly added or refreshed movie/series gets its trailer built in the
  background, ready before anyone opens it. The lookup is deliberately delayed
  (default 2 minutes): Jellyfin announces a new file *before* the metadata
  provider attaches the trailer link, so resolving immediately would find
  nothing on a fresh import.
- **Daily sweep** — an opt-in scheduled task at 3 AM caches any linked trailer
  that isn't on disk yet. Backstop for items imported while the listener was
  off, whose metadata landed late, or whose bundle was evicted by the pruner.
- **On demand** — the config page lists every item with a trailer link, filtered
  by library and cache state, with per-row and bulk *Cache* actions.

Automatic caching can be **scoped to chosen libraries**, so a Home Videos or
Music Videos library doesn't burn build slots on links nobody will play.

Both paths feed one background queue that respects **max concurrent builds**, so
a first-time sweep of a large library can't swamp the server. A build slot covers
the yt-dlp lookup as well as the ffmpeg remux. Someone opening a trailer never
waits behind background work: viewers have their own lane, and a queued trailer a
viewer asks for moves to the front. So "max concurrent builds" bounds background
work; trailers being opened run beside it, up to the same number again (at least
2). The library sweep stops when the cache is within a tenth of its size limit,
and the limit is enforced as the cache grows (least recently used first), not
only by the nightly prune.

## Limits and self-protection

- **Only its own files.** Prune, clear and the statistics only touch folders the
  plugin created (named by a video ID, holding nothing but bundle files). A custom
  cache directory that holds other things is safe.
- **Builds are supervised.** A build is stopped when no first segment appears in
  time, when its source goes quiet for 30 seconds (never for being slow), or
  after a far ceiling. Builds stop with the server; anything a crash leaves behind
  is stopped and cleared at the next start.
- **Not everything is a trailer.** Live streams, videos longer than **Maximum
  trailer length** (30 minutes by default) and videos YouTube only offers in
  codecs Apple players can't take from a stream copy are refused with a reason.
- **Failures are remembered by kind**, across restarts: a removed or private
  video is retried after 1 hour, then 6, 24 hours and 7 days; a region- or
  age-restricted one likewise until the proxy or cookie settings change; anything
  else after the configured few minutes. A YouTube-side break gets one retry as a
  different YouTube client first.
- **A bot check pauses everything new**, for 15 minutes, then 1 hour, then 6, so
  the server stops knocking on a door that is closed. Cached trailers keep
  playing; *Retry blocked videos* ends the pause.
- **One user can't swamp it.** A user who starts builds faster than anyone
  browsing could keeps being served, only without priority.

## Monitoring and troubleshooting

The dashboard page shows what's happening and, when a trailer won't download,
why:

- **Active jobs** — every build live, from `queued` → `resolving` → `building`,
  with elapsed time, a real progress percentage and encode speed (parsed from
  ffmpeg's progress stream), bytes and segments written, and per-job **Cancel**.
  A speed well under 1x on a stream copy means googlevideo is throttling the
  read. Recent activity lists what just finished, succeeded or not.
- **Diagnose** — paste a YouTube URL or ID and the plugin walks the entire
  pipeline for that one video: yt-dlp and ffmpeg binaries, YouTube metadata
  (availability, age gate, live status), format selection against your selector,
  a range request to the resolved CDN URL, and finally a real 3-second ffmpeg
  stream-copy. It reports which stage breaks, with the raw tool output. Each
  stage has a completely different fix — update yt-dlp / supply cookies / set a
  proxy / open egress to `*.googlevideo.com` — which is why "no URLs" on its own
  is never enough to act on.
- **Failure log** — the last 100 failures with the stage, exit code, the exact
  command that ran, and the tail of the tool's stderr. Common yt-dlp errors are
  translated into the action that fixes them.
- **Retry blocked videos** — a failed trailer fast-fails for a few minutes so
  clients fall back quickly instead of stalling; this clears that block list
  after you've fixed the underlying cause.
- **Verbose logging** — logs every yt-dlp / ffmpeg command line at Info level.

Cache eviction is driven by **last play**, not build time: serving a playlist
records usage, so a trailer people actually watch survives the age limit while
one nobody has touched is trimmed first.

## Jellyfin version support

The plugin is built for **both** current Jellyfin majors and every release ships
two artifacts:

| Jellyfin | Target framework | `targetAbi` | Artifact |
|---|---|---|---|
| 10.11.x | `net9.0`  | `10.11.0.0` | `youtube-trailers_<ver>_jf10.11.zip` |
| 12.x    | `net10.0` | `12.0.0.0`  | `youtube-trailers_<ver>_jf12.zip` |

Both are listed in `manifest.json` under the same version. Jellyfin filters the
list to entries its own version can satisfy and then takes the newest, so each
server installs its own build automatically — a 10.11 server never sees the 12
entry, and a 12 server prefers the 12 one. Nothing to choose manually.

The source compiles unmodified against both SDKs; there are no `#if` branches
today. `scripts/update-manifest.py` writes the manifest entries (rather than
`jprm repo add`, which de-duplicates by version and would drop one build).

## Requirements

- Jellyfin **10.11+ or 12.x** (server).
- **`yt-dlp`** — **no manual install needed.** The plugin downloads and
  maintains its own official yt-dlp standalone binary for your server's OS/arch
  (Linux x64/arm64/armv7, macOS, Windows) on first start — no Python required.
  You can also pin a system yt-dlp by setting its path in the config.
- **`ffmpeg`** — the server's bundled ffmpeg is used by default.

### yt-dlp management

On a fresh install the plugin fetches the correct yt-dlp build from the
[official yt-dlp releases](https://github.com/yt-dlp/yt-dlp/releases) into its
data folder and uses it automatically. Because YouTube changes periodically
break older yt-dlp builds, the plugin also keeps it current on its own: it
checks for a newer release at server start and daily at 2 AM (the **Update
yt-dlp** scheduled task), and updates immediately when several builds fail in
a row the way a stale yt-dlp does (HTTP 403 from YouTube or resolve errors) —
at most once an hour, and only when a newer release exists.

A program fetched from the internet and run unattended is replaced with care:
the download must match the SHA-256 its release publishes; a routine update waits
until a release is two days old; and before it replaces a working copy it must
pass a test lookup of one well-known video. A release that fails where the
installed copy passes is refused. The replaced copy is kept, and put back if the
new one then fails the test and the old one still passes. A test that fails
because of the network or a bot check proves nothing and changes nothing. The config page shows the
detected version and has a **Download / update yt-dlp now** button. To use a system-managed
yt-dlp instead (e.g. installed via your package manager), set its absolute path
in **yt-dlp path** and it takes precedence over the managed copy. Auto-management
can be turned off with the **Manage yt-dlp automatically** toggle.

> Note: glibc and musl (Alpine) Linux on x64 and arm64, and 32-bit ARM, each get
> the yt-dlp build made for them.

**JavaScript runtime.** yt-dlp works for YouTube without one today, in a limited
mode it calls deprecated. If `deno` is installed where Jellyfin runs (inside the
container, for Docker), yt-dlp uses it by itself. Node.js 22+ is used for the
retry after a lookup fails the way a YouTube change does; with it, a lookup took
about twice as long in testing, so it is not used for every one. The plugin page
says which was found. The plugin does not download a runtime itself.

## Configuration

Dashboard → Plugins → **YouTube Trailers**:

- **General** — enable toggle, **Manage yt-dlp automatically** + an *Update
  yt-dlp* button, optional **yt-dlp / ffmpeg paths**, **cache directory**.
- **Automatic trailers** — cache on library add (with a metadata-settling
  delay), all-trailers-per-item, the daily library sweep and its per-run cap.
- **Playback & quality** — a **quality preset** (best / 1080p / 720p / 480p, or
  a custom yt-dlp selector). Every preset pins H.264 + AAC, which is both what
  Apple devices decode in hardware and what can be stream-copied into fMP4 —
  choosing VP9/AV1/Opus would silently turn a ~0-CPU remux into a transcode.
  Also: a **Proxy** for geo-blocked trailers (applied to *both* yt-dlp
  resolution and the ffmpeg fetch), **cookies** from a browser profile or a
  `cookies.txt` file, a **build speed limit**, **extra yt-dlp arguments**,
  **max concurrent builds** (with this server's core count shown), **resolve
  timeout**, the **VOD grace** window and the **safe start wait**.

> **Cookies matter.** "Sign in to confirm you're not a bot" is the single most
> common reason extraction fails, and cookies are always the fix. The browser
> option needs a real browser profile *on the server*; headless and Docker
> installs should export a `cookies.txt` and point the file setting at it.

> **Build speed limit** is applied to ffmpeg, not yt-dlp, because ffmpeg is what
> actually downloads the video here — yt-dlp only resolves the URL, so its own
> `--limit-rate` would do nothing.
- **Cache & diagnostics** — **max age (days)** / **max size (GB)**, how long
  ordinary failures are remembered, the **no-segment timeout** and the **stall
  timeout** that stop a build stuck on a dead CDN edge, the **maximum trailer
  length**, and **verbose logging**. The page also shows how many builds
  succeeded and failed, by kind, since the counters began.

> A SOCKS proxy is used by yt-dlp but not by ffmpeg, which only speaks HTTP
> proxies: the video itself is then downloaded without the proxy. Use an HTTP
> proxy to cover both. The plugin page says so when it applies.

Builds reconnect automatically on transient network errors, so a server with an
imperfect path to Google's CDN retries rather than failing the whole trailer.

## Install

Add the plugin repository to Jellyfin (Dashboard → Plugins → Repositories):

```
https://raw.githubusercontent.com/HarshLabs/jellyfin-plugin-youtube-trailers/main/manifest.json
```

Then install **YouTube Trailers** from the catalog and restart Jellyfin.

## License

MIT — see [LICENSE](LICENSE).
