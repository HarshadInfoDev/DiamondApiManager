# Diamond API Manager

A Windows desktop application for diamond trading businesses. It exchanges diamond inventory with partner companies through their APIs:

- **Download** inventory from a company (GET), with search filters and automatic pagination.
- **Apply your markup** (common %, per diamond, company default, fixed amount or manual price). The original price is never changed.
- **Excel / CSV**: export results, import files, generate company-specific templates.
- **Upload** diamonds to a company (POST) as a single object, a list or an envelope, in batches, with per-record results, safe retry and duplicate protection.
- **Field mapping**: every company's JSON is translated to one standard diamond format by configuration, not code.
- **History, reports, backup & restore**: all stored locally, with credentials encrypted (Windows DPAPI) and never logged.

Built with C# / .NET 10 / WPF (MVVM). It ships as a self-contained Windows x64 application, so no .NET installation is needed on the target computer.

## Quick start (users)

1. Download `DiamondApiManager-1.0.0-win-x64.zip` and extract it to a folder (for example `C:\Program Files\DiamondApiManager` or your Desktop).
2. Double-click **`DiamondApiManager.exe`**.
3. Follow `USER_GUIDE.md`. The first step is adding a company and its API settings.

To try everything **without real company credentials**, use the mock company APIs in `MockServer-for-testing` (see *Trying it with the mock companies* in `USER_GUIDE.md`).

## Documentation

| Document | For |
|---|---|
| [docs/USER_GUIDE.md](docs/USER_GUIDE.md) | Office staff: daily use, step by step |
| [docs/API_CONFIGURATION_GUIDE.md](docs/API_CONFIGURATION_GUIDE.md) | Setting up a new company's API from its documentation |
| [docs/COMPANY_MAPPING_GUIDE.md](docs/COMPANY_MAPPING_GUIDE.md) | Field mapping: how company fields map to ours |
| [docs/BUILD_AND_DEPLOYMENT.md](docs/BUILD_AND_DEPLOYMENT.md) | Building, testing, publishing, backup/restore |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Developers |
| [docs/TEST_REPORT.md](docs/TEST_REPORT.md) | Build and test evidence |
| [docs/ROADMAP.md](docs/ROADMAP.md) | Feature checklist and status |

## Repository layout

```
src/DiamondApiManager.Domain          models and business rules
src/DiamondApiManager.Application     workflows: mapping, download, upload, files, tests
src/DiamondApiManager.Infrastructure  HTTP + auth, DPAPI, JSON storage, Excel/CSV, logging, backup
src/DiamondApiManager.Desktop         WPF application (DiamondApiManager.exe)
src/DiamondApiManager.MockServer      local mock company APIs (testing only, not part of the app)
tests/                                unit, integration (against the mock APIs) and UI-automation tests
```

## Building

```
dotnet test DiamondApiManager.sln -c Release
dotnet publish src/DiamondApiManager.Desktop/DiamondApiManager.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish
```

Details are in [docs/BUILD_AND_DEPLOYMENT.md](docs/BUILD_AND_DEPLOYMENT.md). Every push is built, tested and packaged by GitHub Actions on Windows (`.github/workflows/ci.yml`).

## Status of real integrations

No real company API documentation or credentials were available during development. Real integrations are **not** claimed. The app was built and tested against two realistic mock companies with deliberately different APIs. Connecting a real company is a configuration task (see the API configuration guide), not a programming task, except for unusual formats that need an adapter.
