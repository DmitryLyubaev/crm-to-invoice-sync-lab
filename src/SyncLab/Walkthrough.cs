namespace SyncLab;

internal static class Walkthrough
{
    public static async Task<int> RunAsync(TextReader input, TextWriter output)
    {
        await using var lab = await LabScope.StartAsync();
        return await RunAsync(lab, input, output);
    }

    public static async Task<int> RunAsync(LabScope lab, TextReader input, TextWriter output)
    {
        await output.WriteLineAsync("Dataverse-style CRM simulation | QuickBooks-style accounting simulation");
        var blocked = await lab.Sync.PreviewAsync(LabScope.DealId);
        if (blocked.Draft is not null || lab.Store.InvoiceCount() != 0)
            throw new InvalidOperationException("Expected a missing mapping and zero invoices.");
        await output.WriteLineAsync($"Blocked | {string.Join(", ", blocked.Issues)} | invoices=0");

        lab.Store.AddWrapMapping();
        await output.WriteLineAsync("Mapping corrected | WRAP-4 -> ITEM-202");
        var preview = await lab.Sync.PreviewAsync(LabScope.DealId);
        var draft = preview.Draft ?? throw new InvalidOperationException("The corrected mapping did not produce a draft.");
        await output.WriteLineAsync($"Invoice preview | deal={preview.DealId} | customer={draft.CustomerRef.Value} | AUD");
        foreach (var line in draft.Line)
        {
            var item = line.SalesItemLineDetail;
            await output.WriteLineAsync(FormattableString.Invariant(
                $"  {item.ItemRef.Value} | {item.Qty} x {item.UnitPrice:F2} = {line.Amount:F2}"));
        }
        await output.WriteLineAsync(FormattableString.Invariant($"  Total AUD {draft.Line.Sum(line => line.Amount):F2}"));
        await output.WriteLineAsync("Type approve to create the invoice.");
        if (!string.Equals((await input.ReadLineAsync())?.Trim(), "approve", StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync($"Approval declined | invoices={lab.Store.InvoiceCount()}");
            return 0;
        }

        lab.Fixture.DropNextCreateResponse();
        try
        {
            await lab.Sync.ApproveAsync(preview);
            throw new InvalidOperationException("Expected the accounting response to drop.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            await output.WriteLineAsync("Accounting committed the invoice and dropped the HTTP response.");
        }

        var pending = lab.Store.FindApproval(preview.DealId)
            ?? throw new InvalidOperationException("Missing saved approval.");
        var saved = lab.Store.FindInvoiceByRequest(pending.RequestId)
            ?? throw new InvalidOperationException("Missing committed invoice.");
        await output.WriteLineAsync($"Saved requestid={pending.RequestId} | restart the simulation host and sync client");
        await lab.RestartAsync();

        var resumed = await lab.Sync.ResumeAsync(preview.DealId);
        var attempts = lab.Fixture.Requests;
        if (resumed.Status != SyncStatus.Reconciled || resumed.Invoice?.Id != saved.Id ||
            lab.Store.InvoiceCount() != 1 || attempts.Count != 2 || attempts[0] != attempts[1])
            throw new InvalidOperationException("The retry did not reconcile to the original invoice.");
        await output.WriteLineAsync(FormattableString.Invariant(
            $"Reconciled | invoice={saved.Id} | same request ID and payload | total AUD {resumed.Invoice.TotalAmt:F2} | invoices=1"));

        lab.Fixture.ChangeQuantity();
        var changed = await lab.Sync.ResumeAsync(preview.DealId);
        if (changed.Status != SyncStatus.NeedsReview || changed.Invoice?.Id != saved.Id ||
            lab.Store.InvoiceCount() != 1 || lab.Fixture.Requests.Count != 2)
            throw new InvalidOperationException("The edited deal was not held for review.");
        await output.WriteLineAsync($"Needs review | {changed.Reason} | invoice={saved.Id} | invoices=1");
        return 0;
    }
}
