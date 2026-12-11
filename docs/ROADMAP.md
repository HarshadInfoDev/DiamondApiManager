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
- [ ] Solution + 4 source projects + test projects + mock server
- [ ] MVVM (CommunityToolkit.Mvvm) + DI (Microsoft.Extensions.Hosting)
- [ ] Local storage root `%LOCALAPPDATA%\DiamondApiManager\Data`, first-run initialization
- [ ] Main window, navigation, light/dark theme
- [ ] Dashboard

### Phase 2: Company and API management
- [ ] Company CRUD, activate/deactivate, favorites, search, delete confirmation
- [ ] GET and POST configuration (independent, optional)
- [ ] Auth providers: None, API Key (header/query), Bearer, Basic, OAuth2 client credentials
- [ ] DPAPI secret store, masked inputs
- [ ] Test Connection / Test Authentication / Test GET / Test POST (explicit test mode only)

### Phase 3: Mapping engine
- [ ] Canonical diamond model and field registry
- [ ] Source JSON to canonical and canonical to destination JSON
- [ ] Nested paths, arrays, type conversion, defaults, nulls, required, value maps
- [ ] Validation rules
- [ ] Visual mapping screen with live preview
- [ ] Mapping import/export

### Phase 4: GET and margin
- [ ] Download screen: company, filters (only supported filters sent), count, fetch/cancel
- [ ] Pagination: page number, offset/limit, next-link/cursor
- [ ] Grid: search, sort, paging, export Excel/CSV
- [ ] Margin engine: common %, per diamond, company default, fixed amount, manual override, reset, preview

### Phase 5: Excel and CSV
- [ ] XLSX/CSV import and export, header and type validation, duplicate detection, error highlighting
- [ ] Generic and company-specific templates

### Phase 6: POST and upload
- [ ] Upload screen: file, column mapping, validation, JSON preview, confirmation
- [ ] Single object / array / envelope payloads, batch size
- [ ] Record-wise results, partial failures, idempotency keys, safe retry, duplicate ledger
- [ ] Result report export

### Phase 7: Logs and reliability
- [ ] API history with filters, sanitized request/response viewer
- [ ] Serilog rolling file logs with secret masking
- [ ] Backup/restore (secrets only with password-based encryption)
- [ ] Atomic writes, `.bak` backups, corrupt-file recovery

### Phase 8: Full testing
- [ ] Unit tests for all areas listed in section 7 of the brief
- [ ] Integration tests against the mock server (Company A bearer, Company B API key)
- [ ] Scenarios 1 to 5 as automated tests
- [ ] UI automation (FlaUI) with screenshots as CI artifacts

### Phase 9: Delivery
- [ ] Self-contained win-x64 publish, icon, version
- [ ] Clean-runtime verification (system .NET hidden on runner)
- [ ] ZIP package (+ mock server tool + sample mock configuration)
- [ ] Docs: README, ARCHITECTURE, USER_GUIDE, API_CONFIGURATION_GUIDE, COMPANY_MAPPING_GUIDE, BUILD_AND_DEPLOYMENT, TEST_REPORT
- [ ] PR merged, main build verified

## Items that need real company documentation
Real endpoints, auth details, payload schemas and the meaning of each company's response codes. The app is built so that these are entered as configuration and not code. See `docs/API_CONFIGURATION_GUIDE.md`.
