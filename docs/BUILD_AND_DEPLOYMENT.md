# Build and Deployment

## Requirements
- Windows 10/11 or Windows Server 2019+ (x64) to run the application and the UI tests.
- .NET SDK 10.0 to build. Not needed on computers that only run the published application.

## Build and test
```powershell
dotnet restore DiamondApiManager.sln
dotnet build   DiamondApiManager.sln -c Release
dotnet test    tests/DiamondApiManager.UnitTests        -c Release
dotnet test    tests/DiamondApiManager.IntegrationTests -c Release   # starts the mock APIs in-process
```

The UI tests drive the **published** EXE and need a seeded data folder. They are skipped automatically without these environment variables:
```powershell
$env:DAM_APP_EXE  = "<path>\DiamondApiManager.exe"
$env:DAM_SEED_DIR = "<seeded Data folder>"      # see the CI workflow for how it is seeded
dotnet test tests/DiamondApiManager.UiTests -c Release
```

## Publish (self-contained, no .NET needed on the target)
```powershell
dotnet publish src/DiamondApiManager.Desktop/DiamondApiManager.Desktop.csproj -c Release -r win-x64 --self-contained true -o publish/DiamondApiManager
```
Settings in `DiamondApiManager.Desktop.csproj` for `win-x64`: `SelfContained`, `PublishSingleFile`, `IncludeNativeLibrariesForSelfExtract`, `EnableCompressionInSingleFile`.

The result is a single **`DiamondApiManager.exe`**, which contains the .NET runtime, WPF and all libraries. Native WPF libraries are extracted automatically to a temporary folder on first start. Always distribute the complete publish folder (or the ZIP), never only parts of it.

Mock server (testing tool, separate from the app):
```powershell
dotnet publish src/DiamondApiManager.MockServer/DiamondApiManager.MockServer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/MockServer
publish/MockServer/DiamondApiManager.MockServer.exe --write-sample-config publish/MockServer/mock-companies.json
```

## Continuous integration
`.github/workflows/ci.yml` runs on `windows-latest` for pushes to `main` and `feature/**`, for pull requests to `main`, for version tags (`v*`), and when started by hand:
1. restore, build (Release), unit tests, integration tests;
2. publish the app and the mock server (self-contained win-x64);
3. start the mock server and seed a realistic data folder;
4. UI-automation tests (FlaUI) against the published EXE;
5. **clean-runtime check**: `C:\Program Files\dotnet` is renamed, `dotnet` is removed from `PATH` and `DOTNET_ROOT` points nowhere, then the EXE is started with `--smoke-test`. It opens every page (light and dark theme), saves screenshots and must exit with code 0. This runs once with an empty data folder (first run) and once with realistic data;
6. the ZIP package (app + mock server + docs) is uploaded as the `DiamondApiManager-win-x64` artifact;
7. for pushes to a branch, screenshots, smoke results and a test summary are committed to the `ci-evidence` branch;
8. for version tags only, the files are added to the GitHub release (see below).

## Releasing a version
1. Set the version in `Directory.Build.props` (three values) and `src/DiamondApiManager.Desktop/app.manifest`. The workflow takes the ZIP name from `<Version>`. Update the file name in `README.md` and in this document, and write `docs/RELEASE_NOTES.md`.
2. Merge to `main` and wait for a green run.
3. On GitHub's web page, publish a release without files, with the new tag `v<version>` on `main`. The workflow builds and tests again, then adds the ZIP, the EXE and `SHA256SUMS.txt`. Pushing only the tag also works: the workflow then creates the release itself.

The run stops when the tag does not match `<Version>`, or when the release already has any file. Existing files are never replaced. For a correction, use a new version number.

**Do not run the workflow again for the tag `v1.0.0`.** That tag contains the old workflow, which rebuilds the files and overwrites those of the 1.0.0 release.

## Installation on a user's computer
1. Extract `DiamondApiManager-1.0.1-win-x64.zip` to any folder (no administrator rights needed).
2. Start `DiamondApiManager.exe`. Optionally create a desktop shortcut (right-click → *Send to → Desktop*).
3. On first start the data folder `%LOCALAPPDATA%\DiamondApiManager\Data` is created.

**Updating:** replace the program files with the new version. Data stays in `%LOCALAPPDATA%` and is kept.
**Uninstalling:** delete the program folder. To also remove all data, delete `%LOCALAPPDATA%\DiamondApiManager` (make a backup first).

Windows SmartScreen may warn about an unsigned program. For distribution to clients, sign the EXE with a code-signing certificate (`signtool sign /fd SHA256 /a /tr http://timestamp.digicert.com /td SHA256 DiamondApiManager.exe`). No certificate was available during development.

## Data folder
```
%LOCALAPPDATA%\DiamondApiManager\Data\
  Companies\     one JSON file per company (API settings + mappings), .bak of the previous save, Deleted\
  Settings\      settings.json, secrets.dat (DPAPI-encrypted credentials)
  History\       api-history-YYYYMM.jsonl, upload-ledger.json, Uploads\ (one file per upload run)
  Logs\          app-YYYYMMDD.log (30 days)
  Templates\  Exports\  Backups\
```
Every JSON file is written atomically (temporary file, then swapped in). If a file is damaged, it is set aside as `*.corrupt-<time>` and the previous version (`.bak`) is used.

## Backup and restore
- In the app: **Backup & Restore → Create backup…** creates a `.zip` with companies, settings, history and templates. Credentials are included only with a backup password (AES-256-GCM, PBKDF2-SHA256 600,000 iterations).
- **Restore** validates the backup, makes an automatic safety backup of the current data, then restores.
- Manual alternative: copy the whole `Data` folder while the app is closed. Note: `secrets.dat` can only be decrypted by the same Windows user on the same computer.

## Command-line switches (support / automation)
| Switch | Purpose |
|---|---|
| `--data <folder>` | use another data folder (also via environment variable `DIAMONDAPIMANAGER_DATA`) |
| `--smoke-test <result.json>` | open every page, save screenshots next to the result file, then exit (0 = OK) |
