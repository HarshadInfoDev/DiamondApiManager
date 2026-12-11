# Architecture

## Solution layout

```
DiamondApiManager.sln
src/
  DiamondApiManager.Domain/          net10.0          Pure models and rules (no I/O)
  DiamondApiManager.Application/     net10.0          Workflows, mapping engine, abstractions
  DiamondApiManager.Infrastructure/  net10.0          HTTP, auth, storage, DPAPI, Excel/CSV, logging
  DiamondApiManager.Desktop/         net10.0-windows  WPF + MVVM shell (the shipped EXE)
  DiamondApiManager.MockServer/      net10.0          Local mock company APIs (dev/test tool, NOT shipped inside the app)
tests/
  DiamondApiManager.UnitTests/         xUnit
  DiamondApiManager.IntegrationTests/  xUnit, runs workflows against the in-process mock server
  DiamondApiManager.UiTests/           xUnit + FlaUI (UIA3), drives the real published EXE on Windows
docs/
Installer/
```

Dependencies point inwards: `Desktop → Application, Infrastructure → Application → Domain`. `Domain` has no package references.

## Layer responsibilities

| Layer | Contents |
|---|---|
| Domain | `Company`, `ApiEndpointConfig`, `AuthSettings`, `PaginationSettings`, `PostPayloadSettings`, `MappingProfile`/`FieldMapping`, `Diamond` (canonical), `CanonicalFields` registry, `MarginCalculator`, `DiamondValidator` |
| Application | `JsonPath`, `MappingEngine` (inbound/outbound), `DownloadService` (pagination, filters), `UploadService` (batching, payload shapes, per-record results, idempotency, duplicate ledger, safe retry), `ConnectionTestService`, `FileImportService` (column mapping, validation, duplicates), `BackupService`; interfaces for every I/O dependency |
| Infrastructure | `AppPaths`, `AtomicFileStore` (temp file + replace + `.bak`), JSON repositories, `DpapiSecretStore`, `AuthProviderFactory` and providers, `ApiHttpClient`, `Sanitizer`, JSONL `ApiHistoryStore`, `ClosedXmlSpreadsheetService`, `CsvService`, Serilog setup |
| Desktop | Views, ViewModels (CommunityToolkit.Mvvm), `NavigationService`, `DialogService`, themes |

## Key flows

**Download:** company GET config → auth provider applies credentials → request with only the filters the company has mapped → pagination loop (page/offset/next-link) until the requested count is reached → records path → `MappingEngine.ToCanonical` → `DiamondValidator` → grid.

**Upload:** file → `FileImportService` (header match + column mapping) → canonical diamonds → validation + duplicate check + ledger check → `MappingEngine.FromCanonical` → payload shape (single / array / envelope, batch size) → POST → per-record result parsing → history + ledger → report.

## Security

- Secrets never appear in company JSON, exports or logs. Company JSON keeps only `SecretRef` keys; values sit in `secrets.dat`, each one DPAPI-encrypted (CurrentUser scope with app-specific entropy).
- Logs and history pass through `Sanitizer`. It masks auth headers, secret-like JSON properties and query parameters, plus any literal secret value currently loaded.
- A backup includes secrets only if the user sets a backup password. They are then encrypted with AES-GCM using a PBKDF2-SHA256-derived key (600k iterations).
- The mapping engine has no expression or script evaluation. Transforms come from a fixed enum.

## Why a separate mock server
Mock APIs must be "clearly separated from production integrations" and "no development-only mock mode accidentally enabled for production". The mock server is therefore a separate executable. The desktop app contains no mock code and no sample companies. Sample mock company configurations ship as an importable JSON file inside the delivery ZIP's `MockServer` folder.
