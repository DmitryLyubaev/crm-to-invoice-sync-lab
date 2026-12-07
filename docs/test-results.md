# Integration test results

The release suite runs against ASP.NET Core Kestrel on loopback and a temporary SQLite database. Both APIs use synthetic fixtures.

| Check | Outcome |
| --- | --- |
| A page-two SKU has no mapping | The client followed the opaque OData link, showed the missing SKU and sent no create request. After the mapping was added, an approved run reconciled an invoice for AUD 37.75. |
| Approval is declined | The CLI displayed the preview and left zero invoices and no saved approval. |
| The create response drops after commit | A restarted host and client used the same SQLite file. Both requests had the same ID and body, the original invoice ID was recovered and exactly one invoice existed. |
| A synced deal is edited | The sync recorded **Needs review** and left the original invoice and create-request count unchanged. |
| The preview becomes stale before approval | Approval was rejected. The simulator received no invoice. |
| A request ID is reused with a different body | The accounting simulation returned HTTP 409 and preserved the original invoice. |
| Read-back reports a different total | The sync recorded **Needs review** and preserved the original invoice. |

**Local Release run:** 7 passed, 0 failed, 0 skipped.

[Captured CLI run](walkthrough.txt)
