using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncLab;

internal sealed record Deal(string Id, string Status, string CustomerId);
internal sealed record DealLine(string Id, string Sku, int Quantity, decimal UnitPrice);
internal sealed record ODataPage(DealLine[] Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);

internal sealed record Reference([property: JsonPropertyName("value")] string Value);
internal sealed record SalesItem(Reference ItemRef, int Qty, decimal UnitPrice);
internal sealed record InvoiceLine(decimal Amount, string DetailType, SalesItem SalesItemLineDetail);
internal sealed record InvoiceDraft(Reference CustomerRef, Reference CurrencyRef, InvoiceLine[] Line);
internal sealed record Invoice(string Id, Reference CustomerRef, Reference CurrencyRef, InvoiceLine[] Line, decimal TotalAmt);
internal sealed record InvoiceEnvelope(Invoice Invoice);

internal sealed record Preview(string DealId, string SourceSnapshot, InvoiceDraft? Draft, string[] Issues);
internal enum SyncStatus { AwaitingApproval, Reconciled, NeedsReview }
internal sealed record SyncResult(SyncStatus Status, Invoice? Invoice, string? Reason = null);
internal sealed record Approval(string DealId, string SourceSnapshot, string RequestId, string Payload,
    string? InvoiceId, string? ReviewReason);
internal sealed record AccountingRequest(string RequestId, string Payload);

internal static class Wire
{
    public static readonly JsonSerializerOptions Crm = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    public static readonly JsonSerializerOptions Accounting = new();
}
