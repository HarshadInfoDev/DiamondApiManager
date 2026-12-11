# Diamond API Manager 1.0.0

Windows 10/11 (64-bit). No .NET installation needed.

| File | What it is |
|---|---|
| `DiamondApiManager-1.0.0-win-x64.zip` | **Recommended.** The application, the user guide, all documentation and the mock companies for testing |
| `DiamondApiManager.exe` | The application on its own (the same file as inside the ZIP) |
| `SHA256SUMS.txt` | Checksums to verify the downloads |

Extract the ZIP and double-click `DiamondApiManager.exe`. The first steps are in `USER_GUIDE.md`, and testing with the mock companies is in its section 10.

## What's included
- Dashboard with totals, recent downloads/uploads/errors and company integration status
- Company management (add, edit, activate/deactivate, favourites, search, delete with confirmation)
- API configuration per company for download (GET) and upload (POST), with no-auth, API key, bearer token, Basic and OAuth 2.0 client credentials; credentials encrypted with Windows DPAPI
- Connection, authentication, GET and test-mode POST tests
- Configuration-driven field mapping with live preview, auto-detect, value translation, defaults, nested paths, import/export
- Download with filters (unsupported ones applied locally), pagination (page, offset, next link), search, sort, paging, Excel/CSV export, saved searches
- Markup engine: common %, per diamond, company default, fixed amount, manual price, reset, before/after totals, markup vs profit margin explained
- Upload wizard: Excel/CSV/drag-and-drop or last download, column matching, validation, duplicate detection, JSON preview, confirmation, batches, per-record results, safe retry, duplicate-upload protection, idempotency keys, test mode, Excel report
- API history with filters and sanitized request/response viewer, upload reports, rolling log files
- Backup & restore (credentials only with a password), configuration export/import
- Light and dark theme

## For testing without real credentials
The folder `MockServer-for-testing` contains two mock companies and an importable configuration (`mock-companies.json`). See *Trying it with the mock companies* in `USER_GUIDE.md`.

## Known limitations
- No real company has been connected yet: real API documentation and credentials were not available. Connecting one is a configuration task (see `Docs/API_CONFIGURATION_GUIDE.md`).
- The EXE is not code-signed, so Windows SmartScreen may show a warning on first start.
- No installer (MSI). The application runs from the extracted folder and needs no administrator rights.
- Stored credentials (`secrets.dat`) can only be decrypted by the same Windows user on the same computer. Use a password-protected backup to move them.
