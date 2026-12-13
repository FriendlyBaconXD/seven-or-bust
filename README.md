# Seven or Bust!

The press-your-luck card game: flip cards, dodge the duplicate, and race to the
target score. Seven different numbers in one round is a **SEVEN SWEEP** (+15,
round over) — if you survive that long.

Play solo against bots in 9 deck variants (House Deck, Payback, Secret Leader,
Power Surge, Color Clash, Custom Lab, Nightfall, Lost the Plot, Random Deck),
or online at a roundtable of up to 12 with friends.

## Play

### Web / PWA (installable app)

Open the game in a browser served by the dedicated server (below). On
Chrome/Edge (desktop or Android) and iOS Safari you can **install it as an
app** — it registers a service worker, works offline against bots, and gets
its own icon/home-screen entry.

### Desktop app (Electron)

Requires Node.js 20+.

```bash
npm run app:install   # installs Electron into apps/desktop
npm run app           # launches the desktop app
npm run app:dist      # builds a Windows installer/portable (apps/desktop/dist)
```

The desktop app loads the same `index.html`; online play defaults to
`ws://localhost:8787/ws`, so run the server (next section) for multiplayer.

## Downloads

Prebuilt downloads are on the
[Releases page](https://github.com/FriendlyBaconXD/seven-or-bust/releases):

- **`SevenOrBust-Portable-<version>.exe`** — just double-click to play (no install).
- **`SevenOrBust-Setup-<version>.exe`** — Windows installer.
- **`SevenOrBust-Server.zip`** — dedicated online server: unzip, then run
  `dotnet server/flip7-server.dll` from the unzipped folder and open
  http://localhost:8787/.

The exes are unsigned, so SmartScreen may warn on first run (More info → Run anyway).
Cutting a new release is just `git tag vX.Y.Z && git push origin vX.Y.Z` — CI
builds and attaches everything automatically.

## Dedicated server (online play + official servers)

Zero-dependency .NET 10 server: static hosting, accounts, room codes,
matchmaking queue, lobby, server browser, spectating, and host-authoritative
game relay.

```bash
dotnet run --project server/Server.csproj
# then open http://localhost:8787/
```

Friends on the same network point their browsers at your machine's LAN
address. For a public/"official" server:

```bash
# Environment variables:
#   PORT              listen port (default 8787)
#   PUBLIC_BASE_URL   advertised public origin, e.g. https://play.example.com
#                     (clients discover it via GET /api/servers)
PORT=8787 PUBLIC_BASE_URL=https://play.example.com dotnet server/bin/Debug/net10.0/flip7-server.dll
```

Or with Docker (put a TLS reverse proxy in front for `wss://`):

```bash
docker build -t seven-or-bust .
docker run -p 8787:8787 -e PUBLIC_BASE_URL=https://play.example.com seven-or-bust
```

Useful endpoints:

| Endpoint | Description |
| --- | --- |
| `GET /health` | `{ ok, version, uptimeSec, rooms, clients, queued, official }` |
| `GET /api/servers` | Official-server discovery (http/ws URLs, version, load) |
| `GET /api/rooms` | Open tables (code, mode, brutal, players, spectators, joinable) |
| `POST /api/signup` / `/api/signin` | Passwordless accounts (display name = account) |
| `POST /api/profile`, `/api/record`, `/api/signout`, `GET /api/me` | Account APIs |

Matching notes (server v1.1+):

- **Room codes** are 5 characters from an unambiguous alphabet (no I/L/O/0/1),
  unique across active rooms; the server normalises typed codes (case,
  spaces/dashes, and common confusables).
- **Quick Match** matches on mode + table size + Brutal preferences:
  open lobby → paired with the oldest queued player → queue with a live
  position (`queued` messages, `cancel_queue`). Stale queue entries and
  empty/stale rooms are pruned automatically.

## Project structure

```
index.html            the game (single-file web app / PWA shell)
sw.js                 service worker (offline app shell)
manifest.webmanifest  PWA manifest
icons/                app icons (svg + png)
apps/desktop/         Electron desktop app (main.js + packaging config)
server/               dedicated .NET server (Program.cs, zero dependencies)
Dockerfile            official-server image
host-domain.ps1       (Windows) map sevenor.bust to localhost + start server
.github/workflows/    CI (server build, app-shell validation, optional desktop build)
```

## Development

```bash
dotnet build server/Server.csproj   # build the server
npm run check                       # validate JS/manifest syntax (needs Node)
```

The game is a single `index.html` by design — open it directly for offline
bot games, or serve it through the dedicated server for accounts/online.
