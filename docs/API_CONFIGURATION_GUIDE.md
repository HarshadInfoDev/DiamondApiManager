# API Configuration Guide

This guide explains how to connect a new company using its API documentation. Normally this is done once per company, by the person who receives the documentation from the company (owner, office manager or IT supplier). No programming is needed.

You need from the company:

| Item | Example |
|---|---|
| Download (GET) URL | `https://api.company.com/v1/inventory` |
| Upload (POST) URL | `https://api.company.com/v1/inventory/bulk` |
| Authentication method and credentials | API key, access token, username/password, or OAuth client ID + secret |
| An example of their response / request JSON | from the documentation |
| How they page through large results | page number, offset/limit, or a "next" link |
| Whether they have a test mode / sandbox | header, query parameter, or separate URL |

---

## 1. Download (GET) tab

### Endpoint
- **This company provides this API**: tick it.
- **Endpoint URL**: the full address.
- **HTTP method**: almost always `GET`.
- **Timeout**: how long to wait for an answer (default 60 s).

### Authentication

| Documentation says | Choose | Fill in |
|---|---|---|
| "Send header `X-API-KEY: <key>`" | API key | Key name `X-API-KEY`, Sent as *Header*, API key |
| "Add `?apikey=<key>` to the URL" | API key | Key name `apikey`, Sent as *Query parameter* |
| "Authorization: Bearer `<token>`" | Bearer token | Access token |
| "HTTP Basic authentication" | Username and password (Basic) | Username, Password |
| "OAuth 2.0 client credentials", "token endpoint" | OAuth 2.0 client credentials | Token URL, Client ID, Client secret, Scope (if mentioned) |
| nothing | No authentication | – |

Credentials are stored encrypted (Windows DPAPI, current user). With OAuth, the application fetches and refreshes tokens automatically. If a token expires early, it gets a new one and repeats the request once.

> Do not put credentials in *Custom headers*. The application refuses headers that look like credentials, so they are always encrypted.

### Custom headers / fixed query parameters
For anything the company always wants, e.g. header `Accept-Version: 2` or parameter `format=json`.

### Response and pagination
- **Records path**: where the list of diamonds is in the response. Look at the example:
  ```json
  { "success": true, "data": { "diamonds": [ { ... }, { ... } ] } }
  ```
  Here the records path is `data.diamonds`. If the response *is* the list (`[ {...}, {...} ]`), leave it empty. A single object (not a list) is also accepted.
- **Pagination**:

| Documentation | Choose | Settings |
|---|---|---|
| `?page=2&pageSize=50` | Page number + page size | Page parameter `page`, page-size parameter `pageSize`, first page `1` (or `0`), optionally *Total pages path* (e.g. `totalPages`) |
| `?offset=100&limit=50` | Offset + limit | Offset parameter, limit parameter, optionally *Total count path* (e.g. `meta.total`) |
| response contains `"next": "https://…"` | Next link / cursor | *Next link path* (e.g. `meta.next`). If it is a cursor value rather than a URL, also the *Cursor parameter* |
| returns everything at once | No pagination | – |

The application stops when it has the number of diamonds you asked for, when a page is not full, when the total is reached, or when the safety limit of pages is reached.

### Search filters
For each filter the company supports, enter its parameter name (e.g. *Carat from* → `min_carat`, *Shape* → `shape`). Filters left empty are **never sent**; they are applied on your computer after downloading. If the company uses codes (e.g. `RD` for Round), the value translation in the field mapping is used automatically when sending the filter.

---

## 2. Upload (POST) tab

### Endpoint and authentication
Same as above. **Use the same authentication as the download API** copies the settings and credentials.

### What the company expects (request format)

| Documentation example | Choose |
|---|---|
| one diamond per request: `{ "stock_no": "...", ... }` | One diamond per request |
| a list: `[ {...}, {...} ]` | List of diamonds (JSON array) + *Diamonds per request* |
| a list inside an object: `{ "source": "x", "items": [ ... ] }` | List inside an object (envelope): *Path of the list* = `items`, *Fixed fields* = `source` → `x` |

### How to read the company's answer
- **Success HTTP codes**: e.g. `200, 201`. Leave empty to accept any 2xx. When the company answers another 2xx code (e.g. `202`), the records are shown as *Not confirmed*.
- **Success flag path / value**: if the company always answers 200 but says `"success": false` on failure, use path `success` and value `true`.
- **Error message path**: where the reason is, e.g. `error` or `errors[0].message`.
- **Per-diamond results** (bulk uploads where some can fail): results path (e.g. `results`), the diamond id path inside each result (e.g. `stock_no`), the status path (e.g. `status`), the value that means accepted (e.g. `accepted`), and the error path (e.g. `message`). A status that is neither the accepted value nor a clear refusal (e.g. `queued`) is shown as *Not confirmed*.
- **Our field used as diamond id**: `StockNumber` (default) or `DiamondCode`, whichever the company echoes back.

### Safety

- **Idempotency header**: if the company supports idempotency keys (e.g. `Idempotency-Key`), enter the header name. Each request then carries its own key. Repeating a request that was not confirmed uses the same key, so it cannot create duplicates. Sending the same data anew later (for example a price that goes back to its old value) gets a new key. Without it, records with an unclear outcome are marked *Not confirmed* and are never resent automatically.
- **Test mode**: enter the company's test header, test parameter or separate test URL. **Test upload** and the upload page's *Test upload* option are only available when one of these is configured.
- **Example success / error answers**: paste them from the documentation for reference.

- **https only**: when an address starts with `http://` and is not on this computer, saving asks for your permission, because credentials would travel unencrypted. Until you allow it, nothing is sent.
- **Redirects**: if the company has moved its upload address, the upload stops with the new address in the message. Enter that address here.
- **Per-diamond results**: when a results path is set but the answer contains no results, the records are shown as *Not confirmed*. The same happens to a diamond whose result has no status at the status path, or, when no accepted value is entered, has an error message.
- **No success flag and no results path**: the HTTP code alone decides. Only a web page or an answer that clearly reports a failure is shown as *Not confirmed*: an error at the error message path or in a field `error` or `errors`, `"success": false`, or a status such as `error` or `failed`. Values such as `null`, `0`, `"No error"` or a message like `"Created"` are not errors.

### Duplicate protection
The application remembers which record versions each company accepted, and which were sent without a clear answer. Sending identical data again is skipped unless you explicitly allow it. Changed data (for example a new price) is sent normally. If the company never confirmed such a change, going back to the earlier data is held back too, because it is not clear which version they have.

---

## 3. Field mapping

After saving the API settings, open **Field mapping…** to tell the application which company field holds each of our fields. See `COMPANY_MAPPING_GUIDE.md`.

---

## 4. Testing

Use the test buttons in order: **Test connection → Test authentication → Test GET / Test upload**. They use the saved configuration. *Test GET* also shows the first 5 diamonds as they will appear in the application, which is the quickest way to check the records path and mapping.

## 5. When something needs more than configuration

Some companies use formats that field mapping cannot express, for example measurements as one text `6.45x6.48x3.99`. These are handled by **adapters**: small, reviewed C# classes compiled into the application and selected by name in the mapping. One is included (`MeasurementText`). Adding a new adapter is a developer task (implement `IDiamondAdapter`, register it in `DependencyInjection.cs`). Configuration files can only *select* an adapter, never contain code.

## 6. Features that need the real company documentation

- The exact URLs, authentication and payload formats of each real company.
- Whether each company supports idempotency keys and a test mode.
- Company-specific code lists (shape, colour, fluorescence codes) for the value translations.
- Rate limits: the application already waits (at most 30 seconds) and retries once on HTTP 429.
