# Build and Test Report – Diamond API Manager

## Version 1.0.1
The files of 1.0.1 are built and tested in the [workflow run of the tag `v1.0.1`](https://github.com/HarshadInfoDev/DiamondApiManager/actions/workflows/ci.yml?query=branch%3Av1.0.1). It shows the test counts. The files are added to the release only if every test passes.

New automated tests since 1.0.0 cover:
- uploads with unclear answers, lost connections and crashes, stopping an upload midway, and protection against sending twice
- redirects, `http://` addresses and hidden login details
- restoring a backup, and data files that are in use
- the Companies page at different window sizes, and every page in small windows, in the dark theme and with display scaling of 125%, 150% and 175% (200% and more is not covered)

No real company has been connected yet, and the EXE is not code-signed.

## Version 1.0.0
Everything below is the report for 1.0.0.

All results come from GitHub Actions on **Windows Server 2025 (`windows-latest`)**, .NET SDK 10.0.405. Every push runs the full pipeline (`.github/workflows/ci.yml`). Screenshots, smoke-test results and a test summary for each run are committed to the [`ci-evidence`](https://github.com/HarshadInfoDev/DiamondApiManager/tree/ci-evidence/runs) branch.

Reference run for this report: **[48757588357](https://github.com/HarshadInfoDev/DiamondApiManager/actions/runs/48757588357)** (commit `3a49716`). The PR merge and `main` runs are linked from the pull request.

## Summary

| Suite | Tests | Passed | Failed |
|---|---|---|---|
| Unit (`DiamondApiManager.UnitTests`) | 119 | 119 | 0 |
| Integration against mock company APIs (`DiamondApiManager.IntegrationTests`) | 21 | 21 | 0 |
| UI automation of the published EXE (`DiamondApiManager.UiTests`, FlaUI/UIA3) | 2 | 2 | 0 |
| Clean-runtime smoke test of the published EXE (first run and with data) | 2 runs × 11 pages + dark theme | OK | 0 |
| **Total automated tests** | **142** | **142** | **0** |

Release build: **succeeded** (0 errors). Self-contained publish: **succeeded**.

## Coverage of the required test areas

| Area | Where |
|---|---|
| Company configuration | `CompanyConfigurationTests`, `StorageTests`, UI workflow (add company, duplicate code refused) |
| Authentication providers | `ReliabilityTests` (API key, bearer, OAuth fetch/cache/refresh, wrong secret, missing credentials), `ScenarioTests.Connection_auth_and_get_tests_report_success` |
| JSON mapping, nested JSON, canonical conversion | `JsonPathTests`, `MappingEngineTests` (nested paths, arrays, value maps, defaults, extras, adapters, round trip) |
| Margin calculations, decimal precision | `MarginTests` (1000 + 5 % = 1050, no compounding, individual vs common, fixed, manual, reset, currency rounding, no float drift, target margin) |
| Excel / CSV import and export | `CsvTests`, `TableFileRoundTripTests` (incl. 20,000 rows), `DiamondFileServiceTests` (export → import round trip, templates, duplicates, bad types) |
| Validation | `ValidationTests`, import and upload validation tests |
| Pagination | `DownloadServiceTests` (page, offset, next link, stop at count), Company A (page) and B (offset) integration tests |
| GET integration | Scenario 1, Company B integration, unsupported filter applied locally |
| POST integration: single, bulk, partial failures | `UploadServiceTests` (single/array/envelope, batching, per-record), Scenarios 2 and 3, 422 per record |
| Retry safeguards | `UploadServiceTests` (timeout/5xx → not confirmed, never auto-resent; idempotency key stable), Scenario 3 (only rejected records resent), `Post_timeout_and_server_error_are_unconfirmed_and_not_resent` |
| Local persistence | `StorageTests`, Scenario 4, UI restart test |
| Credential encryption | `SecretStoreTests` (DPAPI on Windows: no plain text on disk, survives restart) |
| Backup and restore | `BackupTests` (no secrets without password, password round trip, wrong password changes nothing, non-backup refused, configuration export/import) |
| Logging and secret masking | `SanitizerTests`, `Secrets_never_reach_disk_in_plain_text` (scans every file incl. Serilog logs after OAuth, API key and failure calls) |

## End-to-end scenarios from the brief

| # | Scenario | Result | Test |
|---|---|---|---|
| 1 | Configure Company A → GET → 5 % margin → export Excel | ✅ 60 diamonds over ≥2 pages, prices ×1.05, Excel read back | `Scenario1_…`, UI workflow |
| 2 | Import Excel → Company B → map → generate JSON → POST → success | ✅ 12 records, JSON shape verified, all stored by mock B | `Scenario2_…`, UI workflow (60 records) |
| 3 | 100 records, some fail → individual results → error report → retry only safe | ✅ 90 accepted / 10 rejected in 4 bulk requests, report verified, retry sent exactly the 10 in 1 request, re-upload of the file skips all 100 | `Scenario3_…` |
| 4 | Close → restart → companies, mappings, settings preserved | ✅ incl. credentials, saved searches and theme | `Scenario4_…`, UI workflow restart |
| 5 | Invalid credentials, expired token, network failure, malformed responses | ✅ invalid key, wrong OAuth secret, expired token refreshed, unreachable host, invalid JSON, HTTP 500, dropped connection, GET/POST timeouts, cancel | `ReliabilityTests` |

## Deployment verification
- **Clean runtime:** before launching the published EXE, CI renames `C:\Program Files\dotnet`, removes `dotnet` from `PATH` and points `DOTNET_ROOT` at a missing folder (it verifies that `dotnet` is no longer found). The app started and reported runtime `.NET 10.0.15`, the runtime bundled in the EXE. It opened all 11 pages and the dark theme, and exited with code 0. This was done both with an empty data folder (first-run initialisation) and with a realistic data folder.
- **Package contents:** `DiamondApiManager.exe` (single self-contained file, no DLLs or PDBs beside it), `README.md`, `USER_GUIDE.md`, `Docs\`, `MockServer-for-testing\` (mock server EXE + `mock-companies.json`). CI fails the build if a `.dll` or `.pdb` appears next to the EXE.
- **Production safety:** the app contains no mock code and no sample companies. The mock companies are only added when a user imports `mock-companies.json`.

## Manual UI verification (screenshot review)
Each run produces screenshots of every page (light and dark, empty and with data, scrolled) and of each UI-test step. Reviewing them led to these fixes:

| Finding | Fix |
|---|---|
| "Pending" status pills unreadable (grey on grey) | neutral pill colours, clearer status text |
| Window larger than a 1024×768 screen | window sizes itself to the screen, maximises on small screens |
| Toolbars overlapping on narrow windows (Download, Upload, Mapping) | wrapping toolbars, header rows |
| Mapping grid "Company field" column collapsed | fixed column widths, preview moved below with a resizable splitter |
| Dashboard company status list unreadable (zero-width column) | vertical item layout |
| Dashboard status showed a per-record failure as "Failed" | uses the upload-run summary (Partial/Success) |
| PDB files in the package | publish without symbols, CI check added |

Defects found by automated tests during development: Excel export failed when saving to a temporary file name (ClosedXML infers the format from the extension). Fixed by saving through a stream.

## Known limitations
- Real company integrations are untested: no real documentation or credentials were available. Everything was verified against the two mock companies.
- UI automation drives file dialogs through test-only environment variables. The native Windows file dialogs were not automated.
- The runner's screen is 1024×768, so layouts were verified at that size and in code for larger sizes. Final visual sign-off on the client's own screens is recommended.
- The EXE is not code-signed.
