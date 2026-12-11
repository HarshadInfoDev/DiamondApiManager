# Company Field Mapping Guide

Every company names its fields differently. Field mapping translates each company's JSON into **our standard diamond** (and back for uploads), so the rest of the application works the same for every company.

```
Company A                Our field            Company B
stock_no        ─┐                        ┌─ diamond_code
carat            ├──►  StockNumber, Carat ◄┤  weight
price           ─┘     Price …            └─ asking_price.amount
```

## Our standard fields

| Field | Type | Notes |
|---|---|---|
| DiamondCode | text | |
| StockNumber | text | main identifier for uploads and duplicates |
| Carat | number | |
| Shape, Color, Clarity, Cut, Polish, Symmetry, Fluorescence | text | |
| Lab, CertificateNumber | text | leading zeros are kept |
| Length, Width, Depth | number (mm) | |
| Table, DepthPercentage | number (%) | |
| Price | number | the **original** price from the supplier, never changed by markup |
| Currency | text (ISO code) | default: company's currency |
| Availability | text | |
| FinalPrice | number | uploads only: your price after markup |
| Extra:*Name* | text | any additional attribute, e.g. `Extra:Girdle` |

Fields a company sends that are not mapped are kept as *additional attributes* (they appear as extra columns in Excel exports), so no information is lost.

## The mapping screen

Open **Field Mapping**, choose the company and **Download (GET)** or **Upload (POST)**.

| Column | Meaning |
|---|---|
| Our field | one of the fields above |
| Company field / path | the company's name for it. Dots for nested values: `specs.carat`. `[0]` for the first item of a list: `prices[0].amount`. Quoted names for names containing dots: `['odd.name']` |
| Required | the record is reported as a problem if the value is missing |
| Default | used when the value is missing or empty (e.g. `USD`) |
| Transform | *As is*, *Trim*, *Uppercase*, *Lowercase*, or *Translate values* |
| Translate values | pairs separated by `;`, e.g. `RD=Round; PR=Princess`. For downloads: company value = our value. For uploads: our value = company value |
| Send as text | uploads only: send a number as text (`"1.01"` instead of `1.01`) when the company requires it |
| Preview / Problem | live result for the example data |

### Live preview
- **Download**: paste an example response from the company's documentation into *Example JSON*, set the *Records path*, and click **Refresh preview**. The table on the right shows the first diamond exactly as the application will read it.
- **Upload**: the right side shows the JSON that will be sent for one diamond (your last downloaded diamond or a sample).

### Auto-detect
**Auto-detect from example** reads the example JSON and proposes a mapping for every field it recognises (e.g. `stock_no`, `weight`, `colour`, `cert_no`, `asking_price`). Always review the proposal.

### Number formats
Numbers are understood in common formats: `1050`, `1,050.25`, `1.050,25`, `4,150.00`, `$ 4,150`, `1.01 ct`, `61.8%`. Text like `6.45x6.48` is not treated as one number. Use the `MeasurementText` adapter for measurement strings.

### Import / export
**Export…** saves a mapping as a JSON file, and **Import…** loads one, for example to reuse a mapping for a similar company. Imported mappings are only applied after you click **Save mapping**.

## Worked examples (the two mock companies)

**Company A** (download):
```json
{ "data": { "diamonds": [ { "stock_no": "A1001", "carat": 1.01, "shape": "RD",
  "measurements": { "length": 6.45 }, "price": 5230.0 } ] } }
```
Records path `data.diamonds`. Mappings: StockNumber ← `stock_no` (required), Carat ← `carat`, Shape ← `shape` with *Translate values* `RD=Round; PR=Princess; OV=Oval`, Length ← `measurements.length`, Price ← `price`.

**Company B** (upload):
```json
{ "diamond_code": "SD-0001", "weight": "1.23", "price": { "amount": 4150.0, "currency": "USD" } }
```
Mappings: StockNumber → `diamond_code` (required), Carat → `weight` (*Send as text*), FinalPrice → `price.amount` (required), Currency → `price.currency` (default `USD`).

## Safety
Mappings contain only names, paths and value lists. They are never executed as code, and there are no formulas or scripts. Complex conversions use the built-in, reviewed adapters only.
