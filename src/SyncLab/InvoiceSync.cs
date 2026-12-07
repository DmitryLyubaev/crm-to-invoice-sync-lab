using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace SyncLab;

internal sealed class InvoiceSync(Store store, HttpClient http)
{
    public async Task<Preview> PreviewAsync(string dealId)
    {
        var (deal, lines, snapshot) = await ReadSourceAsync(dealId);
        var mappings = store.ReadMappings();
        var issues = new List<string>();
        if (deal.Status != "won")
            issues.Add($"Deal {deal.Id} is not won");
        if (!mappings.TryGetValue(("customer", deal.CustomerId), out var customer))
            issues.Add($"Unmapped customer {deal.CustomerId}");
        if (lines.Length == 0)
            issues.Add("The deal has no lines");

        var invoiceLines = new List<InvoiceLine>();
        foreach (var line in lines)
        {
            if (!mappings.TryGetValue(("sku", line.Sku), out var mapped))
            {
                issues.Add($"Unmapped SKU {line.Sku}");
                continue;
            }
            if (line.Quantity <= 0 || line.UnitPrice < 0 || line.UnitPrice > 1_000_000m ||
                decimal.Round(line.UnitPrice, 2) != line.UnitPrice)
            {
                issues.Add($"Invalid quantity or unit price on {line.Id}");
                continue;
            }
            invoiceLines.Add(new InvoiceLine(line.Quantity * line.UnitPrice, "SalesItemLineDetail",
                new SalesItem(new Reference(mapped), line.Quantity, line.UnitPrice)));
        }

        var draft = issues.Count == 0
            ? new InvoiceDraft(new Reference(customer!), new Reference("AUD"), invoiceLines.ToArray())
            : null;
        return new Preview(deal.Id, snapshot, draft, issues.Distinct().ToArray());
    }

    public async Task<SyncResult> ApproveAsync(Preview preview)
    {
        if (preview.Draft is null)
            throw new InvalidOperationException("Resolve the preview issues before approval.");

        var payload = JsonSerializer.Serialize(preview.Draft, Wire.Accounting);
        var current = await PreviewAsync(preview.DealId);
        if (current.Draft is null || current.SourceSnapshot != preview.SourceSnapshot ||
            JsonSerializer.Serialize(current.Draft, Wire.Accounting) != payload)
            throw new InvalidOperationException("Deal or mapping changed. Review a fresh preview before approval.");

        var approval = store.SaveApproval(preview, payload);
        if (approval.SourceSnapshot != preview.SourceSnapshot || approval.Payload != payload)
            return await ResumeAsync(preview.DealId);
        return await FulfillAsync(approval);
    }

    public async Task<SyncResult> ResumeAsync(string dealId)
    {
        var approval = store.FindApproval(dealId);
        return approval is null
            ? new SyncResult(SyncStatus.AwaitingApproval, null)
            : await FulfillAsync(approval);
    }

    private async Task<SyncResult> FulfillAsync(Approval approval)
    {
        var invoiceId = approval.InvoiceId;
        if (invoiceId is null)
        {
            using var body = new StringContent(approval.Payload, Encoding.UTF8, "application/json");
            using var response = await http.PostAsync($"{SimulationHost.InvoicePath}?requestid={approval.RequestId}", body);
            response.EnsureSuccessStatusCode();
            var created = await response.Content.ReadFromJsonAsync<InvoiceEnvelope>(Wire.Accounting)
                ?? throw new InvalidDataException("Accounting returned no invoice.");
            invoiceId = created.Invoice.Id;
        }

        var actual = (await ReadJsonAsync<InvoiceEnvelope>(
            $"{SimulationHost.InvoicePath}/{Uri.EscapeDataString(invoiceId)}", Wire.Accounting)).Invoice;
        var expected = JsonSerializer.Deserialize<InvoiceDraft>(approval.Payload, Wire.Accounting)!;
        var reason = CompareInvoice(invoiceId, expected, actual);

        // Record the known invoice even when the CRM recheck later fails. Future runs only read it.
        store.RecordReadBack(approval.DealId, invoiceId, reason);
        var (_, _, snapshot) = await ReadSourceAsync(approval.DealId);
        if (snapshot != approval.SourceSnapshot)
            store.RecordReadBack(approval.DealId, invoiceId, "The CRM deal changed after approval.");

        var stored = store.FindApproval(approval.DealId)!;
        return stored.ReviewReason is null
            ? new SyncResult(SyncStatus.Reconciled, actual)
            : new SyncResult(SyncStatus.NeedsReview, actual, stored.ReviewReason);
    }

    private async Task<(Deal Deal, DealLine[] Lines, string Snapshot)> ReadSourceAsync(string dealId)
    {
        var path = $"{SimulationHost.CrmPath}/{Uri.EscapeDataString(dealId)}";
        var deal = await ReadJsonAsync<Deal>(path, Wire.Crm);
        if (deal.Id != dealId)
            throw new InvalidDataException("The CRM returned a different deal ID.");

        var uri = new Uri(http.BaseAddress!, $"{path}/opportunityproducts");
        var visited = new HashSet<Uri>();
        var lines = new List<DealLine>();
        while (true)
        {
            if (!visited.Add(uri))
                throw new InvalidDataException("The CRM repeated a paging link.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Prefer", Fixture.PageSize);
            using var reply = await http.SendAsync(request);
            reply.EnsureSuccessStatusCode();
            var page = await reply.Content.ReadFromJsonAsync<ODataPage>(Wire.Crm)
                ?? throw new InvalidDataException("The CRM returned no page.");
            lines.AddRange(page.Value);
            if (page.NextLink is null)
                break;
            if (!Uri.TryCreate(page.NextLink, UriKind.Absolute, out var next) ||
                next.GetLeftPart(UriPartial.Authority) != http.BaseAddress!.GetLeftPart(UriPartial.Authority))
                throw new InvalidDataException("The CRM paging link must stay on the simulation host.");
            uri = next;
        }

        var ordered = lines.OrderBy(line => line.Id, StringComparer.Ordinal).ToArray();
        var snapshot = JsonSerializer.Serialize(new { Deal = deal, Lines = ordered }, Wire.Crm);
        return (deal, ordered, snapshot);
    }

    private async Task<T> ReadJsonAsync<T>(string path, JsonSerializerOptions options) where T : class =>
        await http.GetFromJsonAsync<T>(path, options) ?? throw new InvalidDataException($"Empty response for {path}.");

    private static string? CompareInvoice(string id, InvoiceDraft expected, Invoice actual)
    {
        if (actual.Id != id)
            return "Invoice ID differs from the create response.";
        if (actual.CustomerRef != expected.CustomerRef || actual.CurrencyRef != expected.CurrencyRef)
            return "Read-back customer or currency differs from the approved invoice.";
        if (!OrderedLines(actual.Line).SequenceEqual(OrderedLines(expected.Line)))
            return "Read-back items, quantities or prices differ from the approved invoice.";
        return actual.TotalAmt == expected.Line.Sum(line => line.Amount)
            ? null
            : "Read-back total differs from the approved invoice.";
    }

    private static IEnumerable<InvoiceLine> OrderedLines(InvoiceLine[] lines) =>
        lines.OrderBy(line => line.SalesItemLineDetail.ItemRef.Value, StringComparer.Ordinal)
            .ThenBy(line => line.SalesItemLineDetail.Qty)
            .ThenBy(line => line.SalesItemLineDetail.UnitPrice)
            .ThenBy(line => line.Amount);
}
