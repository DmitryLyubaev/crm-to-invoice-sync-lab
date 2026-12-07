# CRM-to-invoice sync lab

Move one synthetic won deal from a **Dataverse-style CRM simulation** to a **QuickBooks-style accounting simulation**. The demo shows why an approved invoice request needs to survive a lost response and why an edit to the source deal needs review after invoicing.

## Run the walkthrough

From the repo root with the .NET 10 SDK installed:

```sh
dotnet run --project src/SyncLab -- demo
```

The CLI reports the missing mapping for `WRAP-4`, adds the synthetic mapping and prints a two-line invoice preview. Type `approve` to send the invoice. Any other input leaves the invoice count at zero. For a scripted run, use `echo approve | dotnet run --project src/SyncLab -- demo`.

The accounting simulation commits the invoice then deliberately truncates its HTTP response. The CLI restarts the Kestrel host and sync client, reopens the same SQLite file, and resends the approved request. It reads back the original invoice and verifies the amounts. Finally, it changes a quantity on the CRM deal and prints **Needs review** with the original invoice ID and a count of one.

Each demo run starts its own loopback HTTP listener on a free port and creates a fresh temporary SQLite file. It removes the file on exit. Package restore may need NuGet the first time. The demo uses local services and synthetic fixtures and needs no credentials or subscriptions.

[Captured walkthrough](docs/walkthrough.txt)

## Field mapping

| CRM or sync field | Accounting simulation | Rule |
| --- | --- | --- |
| Deal ID `DEAL-042` | Invoice ID returned by the accounting API | SQLite links one approval and one invoice ID to the deal. |
| Customer `CRM-101` | `CustomerRef.value` | Resolve to seeded customer `CUST-701`. |
| SKU `BOX-12` or `WRAP-4` | `Line[].SalesItemLineDetail.ItemRef.value` | Map to seeded items `ITEM-201` and `ITEM-202`. An unmapped SKU blocks approval. |
| Deal quantity | `Line[].SalesItemLineDetail.Qty` | Copy the positive whole number from the deal. |
| Agreed deal unit price | `Line[].SalesItemLineDetail.UnitPrice` | Copy the deal's AUD price using decimal arithmetic. |
| Quantity × unit price | `Line[].Amount` | Calculate each line. The accounting simulation calculates the total independently. |
| Fixed currency | `CurrencyRef.value` | AUD throughout the demo. |
| Approved request ID | `requestid` query parameter | Generate once and save alongside the exact request body before the POST. |

## Behaviour exercised

The CRM fixture serves the deal lines in two pages. The client follows the supplied `@odata.nextLink` without rewriting its encoded token and repeats the same page-size preference. [Dataverse paging guidance](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/webapi/query/page-results)

The accounting simulation stores a create request under its request ID and returns the original invoice for an identical replay. It returns HTTP 409 if the same ID is used with different content. The 409 rule is specific to this lab. [QuickBooks request ID guidance](https://static.developer.intuit.com/output_html/qbo/docs/learn/learn-basic-field-definitions.html)

SQLite keeps the approved source snapshot and invoice body. After creation, the sync reads the invoice over HTTP and compares customer, currency, items, quantities, unit prices, line amounts and total. A mismatch or a later deal edit is recorded for review.

## Run the integration tests

```sh
dotnet restore SyncLab.slnx --locked-mode
dotnet test SyncLab.slnx --configuration Release --no-restore
```

The xUnit tests use real HTTP requests to Kestrel and inspect the resulting SQLite state. GitHub Actions runs the tests and the same scripted CLI flow. [Test results](docs/test-results.md)
