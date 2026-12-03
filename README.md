# NL Address Search

A small but production-shaped .NET 10 service for searching **Dutch addresses** (the BAG register,
via the public [PDOK Locatieserver](https://api.pdok.nl/bzk/locatieserver/search/v3_1/ui/) API).

PDOK addresses are imported by **Azure Functions** into **Azure SQL** (the system of record), bulk-indexed into
**Elasticsearch**, and served by an **ASP.NET Core** API with a **React** UI on **Azure App Service**.
Everything is provisioned with **Bicep** and shipped by **Azure DevOps Pipelines**, including an ephemeral
environment per feature branch.

```mermaid
flowchart LR
    PDOK[("PDOK Locatieserver<br/>BAG addresses")]
    FUNC["Azure Functions<br/>importer"]
    SQL[("Azure SQL<br/>source of truth")]
    ES[("Elasticsearch<br/>search index")]
    WEB["Web App<br/>API + React UI"]
    USER(["Browser"])

    PDOK --> FUNC
    FUNC -->|upsert| SQL
    FUNC -.->|bulk index| ES
    SQL -->|reads| WEB
    ES -.->|search| WEB
    WEB --> USER
```

Dashed lines exist only locally and in CI: Azure runs without Elasticsearch (a cost decision), so the API searches
SQL instead. Supporting services: Storage (queues + raw blobs), Key Vault, App Configuration, Application Insights,
and one managed identity per trust level.

## What it demonstrates

| Feature | Where to look |
|---|---|
| **Elasticsearch: mappings** | [`address-index.json`](src/NlAddress.Infrastructure/Elasticsearch/address-index.json): strict mapping, `search_as_you_type`, custom analyzers (ASCII folding, edge n-grams, Dutch street-abbreviation synonyms), a postcode **normalizer**, `geo_point` |
| **Elasticsearch: indexing / bulk indexing** | [`ElasticAddressIndexer`](src/NlAddress.Infrastructure/Elasticsearch/ElasticAddressIndexer.cs): versioned indices behind an alias, `_bulk` with per-item error handling, **zero-downtime rebuild** (refresh disabled during load, then an atomic alias swap) |
| **Elasticsearch: queries** | [`ElasticAddressSearchService`](src/NlAddress.Infrastructure/Elasticsearch/ElasticAddressSearchService.cs): `bool_prefix` multi-match with fuzziness, house-number boosting, postcode prefix on a normalized keyword, terms aggregations (facets), highlighting, `geo_distance` filter + sort |
| **Azure Functions** | [`NlAddress.Functions`](src/NlAddress.Functions): isolated worker, timer → queue fan-out → queue-triggered import (retries, poison queue), HTTP admin triggers, Flex Consumption |
| **Azure Web Apps** | [`webapp.bicep`](infra/modules/webapp.bicep): Linux .NET 10, health check, basic-auth publishing disabled |
| **Key Vault** | RBAC-mode vault; secret consumed as an **App Configuration Key Vault reference** ([`appconfig.bicep`](infra/modules/appconfig.bicep)) |
| **Storage Accounts** | Shared-key access **disabled**; blobs (raw landing zone + lifecycle policy), queues, Functions host storage, all through managed identity |
| **Azure SQL / T-SQL** | [DbUp migrations](src/NlAddress.DbMigrator/Scripts): `MERGE` with a NULL-safe `EXCEPT` change check, `OUTPUT $action`, table-valued parameters, a persisted computed column, `GROUPING SETS` facets, `geography` distance queries; Entra-only server; transient-fault retries (Polly) |
| **Managed Identities** | One user-assigned identity per trust level (web, func, feature) with least-privilege RBAC on each resource and contained DB users (writer vs. read-only) created by the migrator (`CREATE USER … FROM EXTERNAL PROVIDER`) |
| **App Configuration** | Shared keys plus per-branch **labels**, feature flags (`NearbySearch`, `ShowRelevanceScore`), sentinel-based refresh sized for the Free tier quota, no access keys (Entra only), optional at startup |
| **Application Insights** | API: Azure Monitor OpenTelemetry distro (incl. Elasticsearch spans and import metrics). Functions: worker App Insights integration. Trace context travels through the import queue. Optional alert rules ([`alerts.bicep`](infra/modules/alerts.bicep)) |
| **REST APIs** | Minimal APIs with validation, ProblemDetails, per-client rate limiting, output caching, security headers (CSP, HSTS), OpenAPI in Development, API-key-protected admin endpoints |
| **Unit + integration tests** | xUnit + NSubstitute; **Testcontainers** with real Elasticsearch 9.5 and SQL Server 2022; `WebApplicationFactory` API tests |
| **Azure DevOps CI/CD** | [`azure-pipelines.yml`](pipelines/azure-pipelines.yml): PR validation, Bicep deploy, DB migrations, Web App + Function App deploy, smoke tests, **feature-branch environments**, and [nightly cleanup](pipelines/cleanup-feature-envs.yml) |
| Full-stack (nice to have) | [`web/`](web): React 19 + Vite + TypeScript, search-as-you-type, facets, Leaflet map, nearby search |
| Address / geodata (nice to have) | The whole domain: BAG, PC4 areas, WGS84 coordinates |

## Repository layout

```
src/
  NlAddress.Core            domain, PDOK client (resilient HttpClient), import orchestration
  NlAddress.Infrastructure  Elasticsearch, Azure SQL (Dapper), Blob/Queue, DI, health checks
  NlAddress.Api             ASP.NET Core minimal API; hosts the React build from wwwroot
  NlAddress.Functions       Azure Functions (isolated worker): scheduled/queued imports, reindex
  NlAddress.DbMigrator      DbUp console app + T-SQL migrations
tests/
  NlAddress.UnitTests        no external dependencies
  NlAddress.IntegrationTests Testcontainers (Elasticsearch + SQL Server) + WebApplicationFactory
web/                         React + Vite + TypeScript
infra/                       Bicep (main = shared env, feature-app = per-branch env), bootstrap script
pipelines/                   Azure DevOps YAML
```

## Design notes

- **SQL is the source of truth; Elasticsearch is a derived read model.** You can rebuild the index at any time
  (`POST /api/admin/reindex`, which runs in the background, poll `GET /api/admin/reindex`; or the `reindex` function,
  which queues the rebuild) without downtime, because the alias swap is atomic. Rows that change in SQL while the
  rebuild loads are re-indexed right after the swap; a lock index keeps rebuilds single-flight; a failed rebuild
  deletes its partial index.
- **Search provider switch.** `Search:Provider` (`Auto` | `Elasticsearch` | `Sql`). When no Elasticsearch endpoint
  is configured, as in the Azure dev environment, the API falls back to an Azure SQL implementation. The UI shows which provider answered.
- **Idempotent imports.** Every step can be retried: the raw blob is written per run, the SQL `MERGE` only touches
  changed rows, and Elasticsearch indexes by BAG id. A queue message per postcode area gives retries and a poison queue.
- **No secrets in config.** Apps authenticate to SQL, Storage, Key Vault and App Configuration with managed
  identities. The only secret (the admin API key) lives in Key Vault, readable only by the dev Web App's identity.
- **Feature environments share the dev database, read-only.** They run in their own resource group with an identity
  that can only read SQL and App Configuration, and their admin endpoints are disabled. Migrations run only from
  `main`, so schema changes in a branch must be backward compatible (expand/contract).

## How it works

The diagrams below show the **runtime data flow**, which is the same locally (Docker + Azurite) and in Azure
(except that Azure has no Elasticsearch, so the API uses the SQL search).

### Components and data flow

```mermaid
flowchart LR
    PDOK[(PDOK Locatieserver)]

    subgraph Ingest["Write side: NlAddress.Functions"]
        direction TB
        T1["ScheduledImport<br/>TimerTrigger (03:00)"]
        T2["TriggerImport<br/>HttpTrigger POST /api/import"]
        Q1[[queue: import-requests<br/>1 msg per PC4 area]]
        IMP["ImportPostcodeArea<br/>QueueTrigger"]
        P1[[queue: import-requests-poison<br/>after 5 failures]]
        T3["TriggerReindex<br/>HttpTrigger POST /api/reindex"]
        Q2[[queue: reindex-requests]]
        RB["RebuildSearchIndex<br/>QueueTrigger"]
        T1 & T2 --> Q1 --> IMP
        IMP -. fails 5x .-> P1
        T3 --> Q2 --> RB
    end

    subgraph Core["NlAddress.Core: AddressImportService"]
        SVC["fetch → dedupe by BAG id<br/>→ blob → SQL MERGE → ES bulk"]
    end

    BLOB[(Blob raw-addresses<br/>gzipped NDJSON)]
    SQL[(SQL Server / Azure SQL<br/>system of record)]
    ES[("Elasticsearch<br/>alias addresses → addresses-{timestamp}")]

    subgraph Read["Read side: NlAddress.Api + React"]
        UI["React UI<br/>search-as-you-type, facets, map"]
        API["Minimal API<br/>/api/addresses/search · suggest · nearby · {id}"]
        SW{"Search:Provider<br/>Auto · Elasticsearch · Sql"}
        UI --> API --> SW
    end

    IMP --> SVC
    PDOK --> SVC
    SVC --> BLOB
    SVC --> SQL
    SVC -- "_bulk by id" --> ES
    RB -- "stream all rows" --> SQL
    RB -- "new index + alias swap" --> ES

    SW -- "ES configured" --> ES
    SW -- "no ES (Azure)" --> SQL
    API -- "GET /{id}: always SQL" --> SQL
    API -- "admin import:<br/>enqueue" --> Q1
    API -. "inline when no<br/>queue (local)" .-> SVC
```

### Import of one postcode area

```mermaid
sequenceDiagram
    autonumber
    participant Q as Queue import-requests
    participant F as ImportPostcodeArea (Function)
    participant S as AddressImportService
    participant P as PDOK
    participant B as Blob
    participant DB as SQL
    participant E as Elasticsearch

    Q->>F: message {postcodeArea: "3511", traceParent}
    F->>S: ImportPostcodeAreaAsync("3511")
    S->>DB: StartImportRun (status Running)
    S->>P: GET free?fq=type:adres&fq=postcode:3511* (paged)
    P-->>S: addresses (JSON)
    S->>B: write raw NDJSON.gz (landing zone, per run)
    S->>E: EnsureIndexAsync (create index + alias if missing)
    loop batches
        S->>DB: usp_UpsertAddresses (TVP, MERGE, only changed rows)
        S->>E: _bulk index by BAG id (retry 429/5xx per item)
    end
    S->>DB: CompleteImportRun (counts, Succeeded / CompletedWithErrors)
    alt exception or retryable ES rejections
        S->>DB: CompleteImportRun (Failed, error text)
        F--xQ: exception rethrown → message retried (max 5), then poison queue
    end
```

### Zero-downtime index rebuild

```mermaid
sequenceDiagram
    autonumber
    participant J as RebuildSearchIndex / API ReindexJob
    participant E as Elasticsearch
    participant DB as SQL

    J->>E: create addresses_rebuild_lock (fails if another rebuild runs)
    J->>E: create addresses-{timestamp} from address-index.json<br/>(refresh_interval=-1, replicas=0)
    J->>DB: stream all addresses
    J->>E: _bulk in batches of 2,000
    J->>E: restore refresh_interval=1s + replicas, refresh
    J->>E: POST /_aliases: remove old, add new (atomic)
    J->>DB: rows with UpdatedAt >= rebuild start
    J->>E: re-index them (catch-up for writes that hit the old index)
    J->>E: delete old index, delete lock
    Note over J,E: On failure: delete the half-built index, the alias still points at the old one
```

## Run locally

Prerequisites: .NET 10 SDK, Node 24, Docker (your user must be able to run `docker` without sudo).

```bash
docker compose up -d --wait                             # Elasticsearch 9.5, Kibana, SQL Server 2022, Azurite (127.0.0.1 only)
dotnet run --project src/NlAddress.DbMigrator -- --ensure-database \
  --connection-string "Server=localhost,14333;Database=NlAddress;User Id=sa;Password=Local_Dev_Passw0rd!;TrustServerCertificate=True"
dotnet run --project src/NlAddress.Api                  # http://localhost:5080

# import a few postcode areas (runs inline locally, because no storage queue is configured for the API)
curl -X POST localhost:5080/api/admin/import -H 'X-Admin-Key: local-dev-admin-key' \
  -H 'Content-Type: application/json' -d '{"postcodeAreas":["3511","3512","1012"]}'

cd web && npm install && npm run dev                    # http://localhost:5173 (proxies /api to :5080)
```

To run the Function App locally (queue-based imports through Azurite), install Azure Functions Core Tools v4, then:

```bash
cp src/NlAddress.Functions/local.settings.example.json src/NlAddress.Functions/local.settings.json
cd src/NlAddress.Functions && func start                # POST http://localhost:7071/api/import
```

Kibana runs at http://localhost:5601 if you want to inspect the `addresses` alias and the analyzers
(`GET addresses/_analyze`).

Tests:

```bash
dotnet test tests/NlAddress.UnitTests
dotnet test tests/NlAddress.IntegrationTests   # needs Docker
cd web && npm test
```
