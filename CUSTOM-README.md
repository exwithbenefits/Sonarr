# Sonarr Custom Fork — Large Library Optimizations

> A performance-optimized fork of [Sonarr](https://github.com/Sonarr/Sonarr) designed for libraries with **tens of thousands of series** and **millions of episodes**.

Branch: `perf/large-library-optimizations` | Base: `v4.0.16.2944`

---

## The Problem

Stock Sonarr's `GET /api/v3/series` endpoint loads **every series, every statistic, and every enrichment** into memory before returning a single byte. For a library with 43,000+ series and 2.4 million episodes, this means:

- The web UI hangs or errors on the Series page
- The API endpoint times out or consumes excessive memory
- Statistics queries aggregate millions of episode rows in a single shot
- Every series object is deep-cloned via JSON round-trip (`JsonClone`)

## The Solution

This fork introduces **streaming JSON serialization** and **batched database queries** — the same approach used in the companion [Radarr fork](https://github.com/exwithbenefits/Radarr/tree/perf/large-library-optimizations) that reduced a 185,000-movie library from "never loads" to under 5 minutes.

### Changes at a Glance

```
 9 files changed, 399 insertions(+), 14 deletions(-)
```

| Change | File | Impact |
|--------|------|--------|
| Streaming `GET /api/v3/series` | `SeriesController.cs` | JSON streamed via `Utf8JsonWriter` in batches of 1,000 series instead of materializing the entire list |
| New `GET /api/v3/series/paged` | `SeriesController.cs` | Paginated endpoint with sort, filter, and pagination metadata |
| Bulk statistics lookup | `SeriesStatisticsRepository.cs`, `SeriesStatisticsService.cs` | `SeriesStatistics(List<int> seriesIds)` — query stats for a batch instead of all 2.4M episodes |
| Paginated series access | `SeriesService.cs` | `Paged()` method exposing `BasicRepository.GetPaged()` |
| JsonClone removal | `SeriesResource.cs` | Shallow copy replaces `Json.Serialize` + `Json.Deserialize` per series |
| Build tooling | `Dockerfile`, `rebuild.sh`, GitHub Actions | One-command build, deploy, and CI/CD |

---

## Performance

Tested against a live library: **43,487 series**, **2,456,039 episodes**, **14.9 GB SQLite database**.

| Endpoint | Stock Sonarr | This Fork |
|----------|-------------|-----------|
| `GET /api/v3/series` (all series) | Slow / timeout / OOM | **~56s streaming**, first byte at **1.5s** |
| `GET /api/v3/series/paged?page=1&pageSize=50` | N/A | **~0.46s** |
| `GET /api/v3/series/{id}` | ~30ms | ~30ms (unchanged) |
| Web UI — Series page | Error / never loads | **Loads and works** |

---

## How It Works

### Streaming Serialization

Instead of building a `List<SeriesResource>` of 43,000 objects and serializing it all at once, the endpoint:

1. Opens a `Utf8JsonWriter` directly on the HTTP response stream
2. Queries 1,000 series at a time via paginated SQL
3. For each batch, loads only that batch's statistics (not all 2.4M episodes)
4. Serializes each series immediately to the response stream
5. Flushes after each batch so the client receives data progressively

```
Client receives:  [series1, series2, ... series1000, ← flush
                   series1001, ...    series2000,    ← flush
                   ...
                   series43487]                      ← done
```

### Paginated Endpoint

The new `/api/v3/series/paged` endpoint supports:

```
GET /api/v3/series/paged?page=1&pageSize=50&sortKey=sortTitle&sortDirection=ascending&monitored=true
```

| Parameter | Default | Options |
|-----------|---------|---------|
| `page` | 1 | Any positive integer |
| `pageSize` | 10 | Any positive integer |
| `sortKey` | `sortTitle` | `sortTitle`, `status`, `network`, `added`, `Series.id` |
| `sortDirection` | `ascending` | `ascending`, `descending` |
| `monitored` | _(all)_ | `true`, `false` |

Returns pagination metadata alongside results:

```json
{
  "page": 1,
  "pageSize": 50,
  "sortKey": "sortTitle",
  "sortDirection": "ascending",
  "totalRecords": 43487,
  "records": [ ... ]
}
```

---

## Deployment

### Quick Start — Local Build

```bash
git clone https://github.com/exwithbenefits/Sonarr.git
cd Sonarr
git checkout perf/large-library-optimizations
./rebuild.sh
```

This will:
1. Publish Sonarr for `linux-musl-x64` (self-contained .NET 6)
2. Build a Docker image overlaying the hotio base
3. Stop the existing `sonarr` container and start the new one
4. Run a health check to verify the deployment

### Pull from GHCR

If you prefer the pre-built image from GitHub Actions:

```bash
./rebuild.sh --pull
```

### Update from Upstream

```bash
./rebuild.sh --update
```

This fetches the latest upstream Sonarr, rebases the optimizations on top, and rebuilds.

### Manual Docker Run

```bash
docker run -d \
  --name sonarr \
  --restart unless-stopped \
  -p 8989:8989 \
  -v /path/to/config:/config \
  -v /path/to/data:/data \
  -e PUID=1000 -e PGID=1000 \
  -e DOTNET_GCServer=1 \
  -e DOTNET_ThreadPool_MinThreads=200 \
  -e DOTNET_TieredPGO=1 \
  -e DOTNET_GCConcurrent=1 \
  ghcr.io/exwithbenefits/sonarr-custom:latest
```

---

## Architecture

```
Docker Image (sonarr-custom:latest)
├── Base: ghcr.io/hotio/sonarr:latest
│   ├── Alpine Linux + s6-overlay
│   ├── .NET 6.0 runtime (self-contained)
│   └── Stock Sonarr binaries
└── Overlay: _publish/
    ├── Sonarr.Api.V3.dll      ← streaming + paged endpoints
    ├── Sonarr.Core.dll         ← bulk stats, paged service
    ├── Sonarr.Mono.dll         ← platform patches (Linux)
    └── ... (all modified assemblies)
```

### CI/CD

Every push to `perf/large-library-optimizations` triggers a GitHub Actions build that:
1. Publishes Sonarr + Sonarr.Mono for `linux-musl-x64`
2. Builds the overlay Docker image
3. Pushes to `ghcr.io/exwithbenefits/sonarr-custom:latest`

---

## Modified Files

| File | Lines Changed | Purpose |
|------|--------------|---------|
| `src/Sonarr.Api.V3/Series/SeriesController.cs` | +145 -12 | Streaming all-series, paged endpoint |
| `src/Sonarr.Api.V3/Series/SeriesResource.cs` | +5 -2 | Replace JsonClone with shallow copy |
| `src/NzbDrone.Core/SeriesStats/SeriesStatisticsRepository.cs` | +9 | Bulk stats query by series IDs |
| `src/NzbDrone.Core/SeriesStats/SeriesStatisticsService.cs` | +8 | Bulk stats service method |
| `src/NzbDrone.Core/Tv/SeriesService.cs` | +7 | Expose paginated repository access |
| `global.json` | +1 | .NET SDK rollForward compatibility |
| `Dockerfile` | +3 | Overlay image definition |
| `rebuild.sh` | +157 | Build, deploy, and update script |
| `.github/workflows/build-custom-image.yml` | +73 | CI/CD pipeline |

---

## Related

- [Radarr Large Library Fork](https://github.com/exwithbenefits/Radarr/tree/perf/large-library-optimizations) — Same optimizations for Radarr (185k movies)
- [Sonarr Issue Tracker](https://github.com/Sonarr/Sonarr/issues) — Upstream project

---

## License

This fork maintains the same [GPL-3.0 license](LICENSE.md) as upstream Sonarr.
