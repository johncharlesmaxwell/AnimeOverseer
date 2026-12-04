# AnimeOverseer

AnimeOverseer is a self-hosted anime catalogue and discovery app. It collects metadata from public anime data sources, gives you flexible search, filtering, sorting, and collections, and can connect to your media stack so you can see what you already own or send new titles to Sonarr and Radarr.

> [!IMPORTANT]
> AnimeOverseer is still under active development. Not all planned features are finished, and existing behaviour, configuration, or stored data may change between releases. Expect occasional bugs and review release notes before upgrading an important installation.

## Features

- Browse a locally cached anime catalogue with paging, full-text search, quick filters, and multi-level sorting.
- Build nested filters across titles, formats, seasons, dates, scores, genres, themes, demographics, and library status.
- Create manual watchlists or automatic collections driven by saved filters.
- Sync catalogue data from AniList, MyAnimeList, and AnimeSchedule.
- Schedule catalogue syncs, ranking refreshes, recommendations, and related-anime imports.
- Review uncertain catalogue matches and choose preferred English titles and poster artwork.
- Detect titles already held in Sonarr or Radarr.
- Add series and movies to Sonarr or Radarr from an anime detail page.
- Keep data in a local SQLite database and cache artwork locally.

## Quick start with Docker

Requirements:

- Docker with Docker Compose

The latest published image is available from GitHub Container Registry for `linux/amd64`:

```sh
docker pull ghcr.io/johncharlesmaxwell/animeoverseer:latest
docker run -d \
  --name animeoverseer \
  --restart unless-stopped \
  -p 7272:7272 \
  -e ASPNETCORE_ENVIRONMENT=Production \
  -e ASPNETCORE_URLS=http://+:7272 \
  -e "ConnectionStrings__DefaultConnection=Data Source=/app/data/animeoverseer.db" \
  -v animeoverseer_db:/app/data \
  -v animeoverseer_image_cache:/app/wwwroot/images/cache \
  ghcr.io/johncharlesmaxwell/animeoverseer:latest
```

Alternatively, build the image from source with Docker Compose. From the repository root, run:

```sh
docker compose up --build -d
```

Open [http://localhost:7272](http://localhost:7272), then go to **Settings → Data sources** and run a catalogue sync.

Both examples store the database and image cache in named volumes:

- `animeoverseer_db`
- `animeoverseer_image_cache`

To stop the Compose deployment without deleting its data:

```sh
docker compose down
```

> [!CAUTION]
> `docker compose down -v` also deletes the database and image-cache volumes.

## Run locally

Requirements:

- .NET 10 SDK

Restore and start the server:

```sh
dotnet restore AnimeOverseer.sln
dotnet run --project AnimeOverseer.Server
```

Open [http://localhost:5000](http://localhost:5000). The app creates and migrates `AnimeOverseer.Server/animeoverseer.db` on startup and creates its image cache under `AnimeOverseer.Server/wwwroot/images/cache`.

To use another SQLite location, override the connection string:

```powershell
$env:ConnectionStrings__DefaultConnection = "Data Source=C:\data\animeoverseer.db"
dotnet run --project AnimeOverseer.Server
```

## Configure the catalogue

AniList works without credentials. The other optional catalogue sources require:

| Source | Credential |
| --- | --- |
| MyAnimeList | Client ID |
| AnimeSchedule | Application API token |

Enter credentials under **Settings → Data sources**, validate the connection, select the years and seasons you want, and choose **Sync Now**. You can also create independent one-time or recurring schedules for catalogue syncs and AniList enrichment jobs.

The initial import may take a while because providers enforce request limits. Progress and failures are available under **Settings → Job history**.

## Connect media services

Open **Settings → Media servers** to configure any of the following:

| Service | What AnimeOverseer uses it for |
| --- | --- |
| Sonarr | Library matching and series requests |
| Radarr | Library matching and movie requests |
| Plex | Store and validate a server connection |
| Jellyfin | Store and validate a server connection |

For Sonarr and Radarr, you can also select default quality profiles, root folders, monitoring behaviour, and whether a request should immediately start a search.

Settings and integration credentials are stored in the SQLite database. Treat the database and its backups as sensitive data.

## Development

Build the solution:

```sh
dotnet build AnimeOverseer.sln
```

Run the test suite:

```sh
dotnet test AnimeOverseer.sln
```

The solution contains:

```text
AnimeOverseer.Server/        Blazor Server application, services, and EF Core migrations
AnimeOverseer.Server.Tests/  xUnit unit and SQLite integration tests
Dockerfile                   Multi-stage Linux container build
docker-compose.yml           Local container deployment and persistent volumes
```

Database migrations are applied automatically when the application starts. To add a migration during development, install the EF Core CLI and run:

```sh
dotnet ef migrations add <MigrationName> --project AnimeOverseer.Server
```

## Deployment notes

The container listens on port `7272` and runs as a non-root user. Mount persistent storage at `/app/data` and `/app/wwwroot/images/cache`; the included Compose file already does this.

### Signing in

AnimeOverseer has a single administrator account. On first start, open the app from your local network (directly, not through a reverse proxy) and create the account on the setup page. On a server you can only reach remotely, set `Auth__Username` and `Auth__Password` as environment variables instead; they are used only when no account exists yet.

Under **Settings → Security** you can change the password and choose to skip sign-in for requests from your local network (private addresses such as `192.168.x.x`), plus any extra IP ranges you list, such as a VPN or Tailscale range. Requests that carry proxy headers (`X-Forwarded-For` and similar) always need a sign-in, because their source address is the proxy's. If your reverse proxy does not add those headers, its visitors will look local, so leave the bypass off in that case.

#### Resetting the account

If you forget the password, set `Auth__Reset=true` (for example under `environment:` in `docker-compose.yml`) and restart. On startup the account is deleted and every session is signed out; your Security settings are kept. Open the app from your local network and create a new account on the setup page, or also set `Auth__Username` and `Auth__Password` to create it straight away. Then remove `Auth__Reset` and restart.

Until the new account is created, anyone who can reach the setup page from your local network could create it, so finish setup straight after restarting. The reset runs only once: if `Auth__Reset` is left set, later restarts ignore it and log a warning. To reset again, start once without it and then with it.

Sign-in cookies are encrypted with keys stored in a `dataprotection-keys` folder next to the database (`/app/data` in the container), so updating the container does not sign you out.

### Encryption

- **Saved API keys and tokens** (Sonarr, Radarr, Plex, Jellyfin, AnimeSchedule, OAuth client secrets and tokens) are encrypted with the same keys before they are written to the database, so a copy of the database alone does not reveal them. Keys saved by older versions are encrypted on the next start. Back up `dataprotection-keys` together with the database: if the keys are lost, the saved API keys and tokens cannot be decrypted and must be entered again in Settings (the startup log says so).
- **HTTPS** is not served by the app itself; put it behind a reverse proxy that terminates TLS. When the proxy sends `X-Forwarded-Proto: https` (Caddy, Traefik, nginx and Nginx Proxy Manager do by default), the sign-in cookie is marked `Secure`. For protection against future quantum attacks on recorded traffic, use a proxy whose TLS offers the hybrid `X25519MLKEM768` key exchange (for example Caddy 2.10+, or nginx built with OpenSSL 3.5+).
- **Outbound calls** to AniList, MyAnimeList, Jikan and the others use the container's OpenSSL 3.5 (Ubuntu 26.04 base image), which negotiates `X25519MLKEM768` with servers that support it.

## License

AnimeOverseer is licensed under the [GNU Affero General Public License v3.0](LICENSE).
