# User Guide – Diamond API Manager

This guide is for office staff. You do not need to know anything about APIs or JSON for daily work. A colleague (or your IT supplier) sets up each company once, and after that you only choose a company and click buttons.

---

## 1. Starting the application

1. Open the folder where the application was extracted.
2. Double-click **DiamondApiManager.exe**.
   Windows may show "Windows protected your PC" the first time, because the program is new to your computer. Click **More info → Run anyway**.
3. The **Dashboard** opens. The menu on the left takes you to every part of the application.

All your data stays on this computer, in `%LOCALAPPDATA%\DiamondApiManager\Data` (Settings shows the exact folder).

---

## 2. Adding a company

1. Click **Companies** in the menu.
2. Click **Add company**.
3. Fill in:
   - **Company name**: for example *Brilliance Gems*.
   - **Company code**: a short unique code, for example *BRILL* (letters, digits, `-` and `_`).
   - **Description / Contact**: optional.
   - **Default markup %**: optional. It is added automatically to diamonds you download from this company (you can still change it later).
4. Click **Save**.

Other actions on the Companies page:
- **Search**: type in the search box.
- **☆ star**: marks a favourite company, which is shown first everywhere.
- **Activate / deactivate**: an inactive company is hidden on the Download and Upload pages but keeps its settings.
- **Delete…**: asks for confirmation, then removes the company and its stored passwords. A copy of the configuration (without passwords) is kept in the `Companies\Deleted` folder.
- **History**: shows everything that was sent to or received from that company.

---

## 3. Setting up the company's API (done once per company)

Open **API Configuration**, choose the company, and fill in the **Download (GET)** and/or **Upload (POST)** tabs with the details from the company's API documentation. The detailed instructions are in `API_CONFIGURATION_GUIDE.md`.

A company does not need both: untick **"This company provides this API"** on a tab the company does not offer.

### Testing the connection

On the right you find the test buttons. Each test saves first.

| Button | What it checks |
|---|---|
| **1. Test connection** | Can the company's server be reached? |
| **2. Test authentication** | Are the key, token or password accepted? |
| **3. Test GET** | Fetches 5 diamonds and checks they are read correctly. |
| **3. Test upload** | Sends one sample diamond in the company's **test mode**. It refuses if the company has no test mode, so a test can never create real inventory. |

A green box means OK. A red box explains what is wrong in plain words.

### Credentials

Keys, tokens and passwords are typed into masked boxes. After saving, the box shows **✔ Stored (encrypted)**. The value itself is never shown again, never written to logs, and can only be decrypted by your Windows user account on this computer. To change a credential, type the new value and Save. To remove it, click **Remove** and Save.

---

## 4. Downloading diamonds

1. Click **Download Diamonds**.
2. Choose the **Company** and **How many** diamonds you want.
3. Optionally fill in filters (carat from/to, shape, colour, clarity, cut, polish, price, certificate, availability).
   The line under the button tells you which filters the company understands. The others are applied by the application after downloading, so you always get what you asked for.
4. Click **Fetch diamonds**. A progress line shows the pages being received. Click **Cancel** to stop.
5. The diamonds appear in the table:
   - **Search** box: find a stock number, certificate, shape and so on.
   - **Only rows with problems**: shows diamonds with data problems. These rows are highlighted red and the *Problems* column explains why.
   - Click a column header to **sort** (all results are sorted, not just the current page).
   - Use **Previous / Next** and **Rows per page** to page through large results.
6. To save a filter combination, type a name and click **Save search**. Choose it later from the list.

---

## 5. Applying your markup

The right-hand **Pricing** panel on the Download page:

| You want | Do this |
|---|---|
| Same markup on all diamonds | Type e.g. `5` in *Markup %* → **Apply markup** |
| Markup only on some diamonds | Select rows (Ctrl/Shift + click), tick *Only the rows I selected*, then Apply |
| A different markup for one diamond | Double-click its **Markup %** cell and type the value |
| An exact selling price for one diamond | Double-click its **Final price** cell and type the price |
| Add or subtract a fixed amount | *Fixed amount* → **Apply amount** (e.g. `25` or `-10`) |
| A specific profit margin | Type it under *Want a profit margin instead?* → **Calculate markup** → **Apply markup** |
| The company's default | **Use company default** |
| Undo everything | **Reset to original prices** |

**Markup vs. profit margin.** Markup is added on top of the supplier's price: 1,000 + 5 % = **1,050**. Profit margin is the profit as a share of *your selling price*: 50 ÷ 1,050 = **4.76 %**. The table shows both (*Markup %* and *Profit %*).

The **original price is never changed**. Markup is always calculated from it, so clicking *Apply markup* twice does **not** add it twice. The summary box shows the totals before and after.

---

## 6. Exporting to Excel or CSV

On the Download page click **Export Excel** or **Export CSV**. The file contains every diamond field plus *Original Price*, *Markup %*, *Final Price* and *Profit Margin %*. Rows with problems are coloured red. Certificate numbers keep their leading zeros.

---

## 7. Uploading diamonds

1. Click **Upload Diamonds** and choose the company under **Send to**.
2. **Choose the data**:
   - drag an Excel (.xlsx) or CSV file onto the large box, or click **Choose file…**, or
   - click **Use the … diamonds downloaded from …** to send the diamonds you just downloaded, with your prices.
   Not sure about the columns? Click **Template for the selected company** for an Excel sheet with exactly the right columns.
3. **Match columns**: the application recognises most columns automatically (e.g. *Stock No*, *Weight*, *Colour*). Check the *Our field* column, change any wrong choices, choose *(ignore this column)* for columns you don't want to send, then click **Check the data**.
4. **Check & upload**:
   - **Ready to send**: these records are fine.
   - **With problems (not sent)**: the table shows each record's problem (missing value, wrong number, duplicate stock number…). Click **Save problem report** for an Excel list.
   - **Already sent (skipped)**: identical data was already accepted by this company before, or it (or a later change, such as a new price) was sent before and the company never confirmed it (see the Message column). Ask the company about unconfirmed records. Tick *Send again even if identical…* only if you really want to resend them.
   - The right side shows the **exact JSON** that will be sent.
   - Tick **Test upload** to use the company's test mode (if it has one).
5. Click **Upload now…** and confirm. A progress bar shows the batches being sent. **Stop** cancels the records not yet sent; the request that was on its way is shown as *Not confirmed*.
6. **Results**: every record shows *Uploaded*, *Rejected* (with the company's reason), *Not confirmed* or *Not sent*.
   - **Export result report (Excel)** saves the full report.
   - **Retry safely retryable** resends only records that cannot create duplicates: ones the company clearly rejected (fix the data in your file first), or ones protected by the company's idempotency keys.
   - **Resend 'not confirmed'…**: *Not confirmed* means the connection was lost, the company's server failed or its answer was unclear or contradictory after the data was sent, so the company **may** already have it. Only use this after checking with the company.

---

## 8. Viewing errors and history

- **Dashboard**: totals, recent downloads, uploads and errors, and the status of each company.
- **API History**: every request with filters (company, operation, status, dates, diamond code, text). Select a row to see the request and the response. Credentials are always replaced by `***`. **Export to Excel** saves the list.
- **Reports**: every upload you made. Select one to see each record, then **Export to Excel**.
- Technical log files: **Settings → Open logs folder**. Please send these to your IT supplier if something goes wrong.

---

## 9. Backup and restore

Open **Backup & Restore**.

- **Create backup…** saves companies, API settings, mappings, settings, history and templates to one `.zip` file.
  You are asked for a **backup password**. With a password, the credentials are included, encrypted with it, and you need the password to restore. Leave it empty to create a backup without credentials (you would then re-enter them after a restore).
- **Restore backup…** replaces the current data with a backup. A safety copy of the current data is created automatically first, in the Backups folder.
- **Export / Import configuration** copies company settings to another computer.

Recommendation: create a backup after setting up a new company, and keep it somewhere safe (for example a USB stick or company network drive).

---

## 10. Trying it with the mock companies (no real credentials needed)

The `MockServer-for-testing` folder contains a small program that pretends to be two diamond companies with different APIs. Use it for training and testing only.

1. Double-click `MockServer-for-testing\DiamondApiManager.MockServer.exe` and keep its window open. It listens on `http://127.0.0.1:5080`.
2. In Diamond API Manager open **Backup & Restore → Import configuration…** and choose `MockServer-for-testing\mock-companies.json` (no password, answer *No* when asked about replacing).
3. Open **API Configuration** and enter the mock credentials:
   - *Mock Company A*, both tabs: Access token `mock-a-static-token`
   - *Mock Company B*, both tabs: API key `mock-b-key-456`
4. Now try downloading, applying markup, exporting, and uploading (for example the downloaded Company A diamonds to Company B).

The mock companies are clearly labelled **MOCK** and are never added automatically. Delete them when you start working with real companies.

---

## 11. Common messages

| Message | What to do |
|---|---|
| *Could not connect to …* | Check the internet connection. Check the endpoint URL in API Configuration. |
| *… rejected the credentials* | The key, token or password is wrong or expired. Enter the new one in API Configuration. |
| *… did not respond in time* | Try again later, or increase the *Timeout* in API Configuration. |
| *… is not valid JSON* | The URL probably points to the wrong page. Check it against the company's documentation. |
| *Required column '…' is missing* | Add that column to your file or match a column to it. |
| *Duplicate: same stock number as row …* | Remove or correct the duplicated row. |
