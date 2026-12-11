# Diamond API Manager: Implementation Roadmap and Feature Checklist

This file is the living checklist for the project. It is updated at the end of every phase.

## Phase 0 findings (repository and environment inspection)

| Item | Finding |
|---|---|
| Repository | `HarshadInfoDev/DiamondApiManager`, a new repo with a single `README.md` commit on `main`. No other branches, no uncommitted changes. |
| Working branch | `feature/diamond-api-manager`, created from `main`. |
| Development workspace | A Linux cloud workspace. It has no .NET SDK, and its network policy blocks nuget.org and Microsoft download hosts, so it cannot compile .NET code. |
| Build environment | **GitHub Actions `windows-latest`** with `actions/setup-dotnet` (.NET 10). Every push compiles, runs all unit, integration and UI-automation tests, and publishes the self-contained EXE and ZIP on real Windows. |
| Windows build requirements | WPF needs Windows to run and the Windows Desktop targeting pack to build; both are present on the runner. DPAPI is Windows-only, so tests that use it run there too. |
| Consequence | Build and test evidence in this project comes from the CI runs linked in the PR, not from local builds. |

## Architecture decisions (summary; details in `docs/ARCHITECTURE.md`)

1. **Four source projects plus a separate mock server.** `Domain`, `Application`, `Infrastructure`, `Desktop` follow the suggested structure. The mock APIs live in their own executable, `DiamondApiManager.MockServer`, so no mock code ships inside the production app.
2. **Mapping profiles are stored inside each company's configuration file** (`Data/Companies/<id>.json`) and not in a separate `Mappings/` folder. A company and its mappings are then always saved together in one atomic write and can't drift apart. Mapping import/export is still available as separate JSON files.
3. **Secrets live in `Data/Settings/secrets.dat`.** Each value in it is encrypted with DPAPI (CurrentUser scope plus application entropy). Company JSON only holds a reference name, never the value.
4. **The mapping engine is configuration-driven.** It uses dotted JSON paths (`specs.carat`, `certificate.number`, `items[0].price`), a fixed set of safe transforms (trim/upper/lower/value-map/number-format), type conversion, defaults and required flags. It never runs scripts or expressions.
5. **Money uses `decimal` everywhere.** Margin is always recomputed from the stored original price, so applying it twice is impossible.
6. **Uploads are safe by default.** Failed records are retried only when the outcome is known to be "not accepted", or when the company supports idempotency keys. An upload ledger blocks re-sending a record that was already accepted, unless the user explicitly overrides it.

## Phase plan and checklist

### Phase 0: Inspection and planning
- [x] Inspect repository, branches, changes
- [x] Identify build environment (Windows CI)
- [x] Roadmap and checklist (this file)
- [x] Architecture document
- [x] CI pipeline proven on Windows runner

### Phase 1: Foundation
- [x] Solution + 4 source projects + test projects + mock server
- [x] MVVM (CommunityToolkit.Mvvm) + DI (Microsoft.Extensions.Hosting)
- [x] Local storage root `%LOCALAPPDATA%\DiamondApiManager\Data`, first-run initialization
- [x] Main window, navigation, light/dark theme
- [x] Dashboard

### Phase 2: Company and API management
- [x] Company CRUD, activate/deactivate, favorites, search, delete confirmation
- [x] GET and POST configuration (independent, optional)
- [x] Auth providers: None, API Key (header/query), Bearer, Basic, OAuth2 client credentials
- [x] DPAPI secret store, masked inputs
- [x] Test Connection / Test Authentication / Test GET / Test POST (explicit test mode only)

### Phase 3: Mapping engine
- [x] Canonical diamond model and field registry
- [x] Source JSON to canonical and canonical to destination JSON
- [x] Nested paths, arrays, type conversion, defaults, nulls, required, value maps
- [x] Validation rules
- [x] Visual mapping screen with live preview
- [x] Mapping import/export

### Phase 4: GET and margin
- [x] Download screen: company, filters (only supported filters sent), count, fetch/cancel
- [x] Pagination: page number, offset/limit, next-link/cursor
- [x] Grid: search, sort, paging, export Excel/CSV
- [x] Margin engine: common %, per diamond, company default, fixed amount, manual override, reset, preview

### Phase 5: Excel and CSV
- [x] XLSX/CSV import and export, header and type validation, duplicate detection, error highlighting
- [x] Generic and company-specific templates

### Phase 6: POST and upload
- [x] Upload screen: file, column mapping, validation, JSON preview, confirmation
- [x] Single object / array / envelope payloads, batch size
- [x] Record-wise results, partial failures, idempotency keys, safe retry, duplicate ledger
- [x] Result report export

### Phase 7: Logs and reliability
- [x] API history with filters, sanitized request/response viewer
- [x] Serilog rolling file logs with secret masking
- [x] Backup/restore (secrets only with password-based encryption)
- [x] Atomic writes, `.bak` backups, corrupt-file recovery

### Phase 8: Full testing
- [x] Unit tests for all areas listed in section 7 of the brief
- [x] Integration tests against the mock server (Company A bearer, Company B API key)
- [x] Scenarios 1 to 5 as automated tests
- [x] UI automation (FlaUI) with screenshots as CI artifacts

### Phase 9: Delivery
- [x] Self-contained win-x64 publish, icon, version
- [x] Clean-runtime verification (system .NET hidden on runner)
- [x] ZIP package (+ mock server tool + sample mock configuration)
- [x] Docs: README, ARCHITECTURE, USER_GUIDE, API_CONFIGURATION_GUIDE, COMPANY_MAPPING_GUIDE, BUILD_AND_DEPLOYMENT, TEST_REPORT
- [x] PR merged, main build verified

## Deviations and decisions (with reasons)
- **No separate `Mappings/` folder.** Mappings are stored inside each company file, so a company and its mapping are always saved together atomically. Mappings can still be exported and imported as separate files.
- **No MSI installer.** The app is a self-contained, xcopy-deployable folder (no admin rights needed). An installer was optional; the ZIP was chosen for simplicity and reliability.
- **UI tests use environment-variable hooks for file dialogs.** Native Windows file dialogs cannot be driven reliably by UI automation. The app reads `DIAMONDAPIMANAGER_TEST_*` variables only when they are set, and they are never set on user machines.
- **The mock server is a separate executable**, so no mock code or sample companies ship inside the application.

## Manual UI verification
Screenshots of every page (light and dark theme, empty and with data) and of each UI-test step are produced on every CI run and committed to the `ci-evidence` branch. Reviewing them found and fixed: invisible status pills, a window larger than small screens, overlapping toolbars, collapsed grid columns, and a dashboard list with zero-width columns.

## Items that need real company documentation
Real endpoints, auth details, payload schemas and the meaning of each company's response codes. The app is built so that these are entered as configuration and not code. See `docs/API_CONFIGURATION_GUIDE.md`.
