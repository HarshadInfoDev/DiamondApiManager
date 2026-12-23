# Diamond API Manager 1.0.1

This version makes uploads safer. We recommend it to everyone who uploads diamonds to companies.
It runs on Windows 10/11 (64-bit) and needs no .NET installation.

## Two things that work differently
1. **Addresses with `http://` need your permission once.** If a company's address starts with `http://` and uses login details, downloads and uploads stop until you allow it. Open **API Configuration**, choose the company, click **Save** and answer **Yes**. First ask the company whether it has an `https://` address, because `http://` is not encrypted. You are asked again after importing a configuration or restoring a backup.0.0.
2. **Unclear answers show "Not confirmed".** Before, a diamond could show *Uploaded* or *Rejected* although the company's answer did not clearly say so. Examples are an answer that reports success but contains an error or a web page, a diamond without a status or with one like "queued", or a success code that is not in your settings. *Not confirmed* means the company may or may not have it. Ask the company before you send it again. If you see this often, ask the person who set up the company to check its results path in API Configuration.

## What is better
- **Fewer double uploads:** every diamond is noted before it is sent. After a crash, a lost connection or **Stop**, importing the same file again skips the unconfirmed diamonds and tells you. You can still choose to send them again.
- **Changed prices:** if a company never confirmed a change, such as a new price, the earlier data is held back too, because it is not clear which version the company has. A price that goes back to an earlier value is sent as a new upload. Before, a company that uses idempotency keys could take it for a repeat and ignore it.
- **Login details:** they are no longer passed on when a company's server redirects to another server. If a company repeats your key, password or access token (4 characters or more) in its answer, it is hidden in messages, API History, reports and log files.
- **Imported files and backups:** if a file moves a company to a different server, the login details saved on your computer are not sent there. They are removed, and you are asked to enter them again.
- **Companies without a confirmation rule:** if API Configuration does not say how a company confirms an upload, you are told before each live upload. The app can then only judge the wording of the answer, so ask the person who set up the company to fill in the success flag or the per-diamond results.
- **Busy companies:** when a company says "too many requests" and gives a time to try again, the application waits until then, at most 30 seconds, and tries once more.
- **Restoring a backup:** it works completely, or your data is put back as it was. If another program has a file open, the restore does not start and tells you so.
- **Files in use:** if another program has a data file open, you see a message. An older copy is no longer used without telling you.
- **Downloads:** they continue when a company sends fewer diamonds per page than requested and also reports the total.
- **Download pages on another server:** a download stops with a message when a company's "next page" link leads to a different server, so that your login details stay with the company.
- **Numbers and files:** `.90 ct`, `0,900 ct` and `1,05,000` are read correctly, and so are CSV files saved by Excel in the Windows format.
- **Small windows and larger display scaling:** every page stays usable. Where there is little room, parts of a page move below each other or the page scrolls. The window also adjusts when you change the scaling while the application is open.
- **Companies page:** in small windows, use the new **Sort by** box where the column headings are hidden.

## How to update
**First settle diamonds that show "Not confirmed" in 1.0.0.** Ask the company whether they arrived. Version 1.0.0 did not remember them, so 1.0.1 cannot warn you when you choose the same file again, and they could be sent twice.

1. Open the old version, choose **Backup & Restore → Create backup…** and set a password. Without a password, login details are not in the backup.
2. Close the application.
3. Download `DiamondApiManager-1.0.1-win-x64.zip` and extract it to a new folder.
4. Start `DiamondApiManager.exe` from the new folder. Change your desktop shortcut if you have one.

Your companies, settings, login details and history stay. They are not in the program folder but in `%LOCALAPPDATA%\DiamondApiManager\Data` (**Settings** shows the exact folder). Use the same Windows user as before, and do not delete that folder.

## Known limits
- **No real company has been connected yet.** Everything was tested with the mock companies. Start with one or two diamonds per company, and ask the company whether they arrived once.
- Display scaling was checked at 125%, 150% and 175% on a full HD screen. 200% and more has not been checked.
- The application is not code-signed, so Windows may show "Windows protected your PC". If you downloaded it from the official release page, click **More info → Run anyway**. `SHA256SUMS.txt` lets you check the download.
- Login details can only be read by the same Windows user on the same computer. To move to another computer, use a backup with a password.

---

# Earlier version: 1.0.0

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
