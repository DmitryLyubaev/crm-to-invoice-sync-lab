using System.Net;
using System.Net.Http.Json;
using System.Text;
using SyncLab;
using Xunit;

namespace SyncLab.Tests;

public sealed class SyncTests
{
    [Fact]
    public async Task MissingMappingOnSecondPageBlocksCreationUntilAnApprovedRerun()
    {
        await using var lab = await LabScope.StartAsync();
        var blocked = await lab.Sync.PreviewAsync(LabScope.DealId);
        Assert.Equal(["Unmapped SKU WRAP-4"], blocked.Issues);
        Assert.Equal(["", "?$skiptoken=page%2B2%2F%3D"], lab.Fixture.PageQueries);
        Assert.Null(blocked.Draft);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.Sync.ApproveAsync(blocked));
        Assert.Equal(0, lab.Store.InvoiceCount());
        Assert.Empty(lab.Fixture.Requests);

        lab.Store.AddWrapMapping();
        var preview = await lab.Sync.PreviewAsync(LabScope.DealId);
        var draft = Assert.IsType<InvoiceDraft>(preview.Draft);
        Assert.Equal("CUST-701", draft.CustomerRef.Value);
        Assert.Equal("AUD", draft.CurrencyRef.Value);
        Assert.Equal(["ITEM-201", "ITEM-202"], draft.Line.Select(line => line.SalesItemLineDetail.ItemRef.Value));
        Assert.Equal([2, 3], draft.Line.Select(line => line.SalesItemLineDetail.Qty));
        Assert.Equal([12.50m, 4.25m], draft.Line.Select(line => line.SalesItemLineDetail.UnitPrice));
        Assert.Equal([25.00m, 12.75m], draft.Line.Select(line => line.Amount));
        Assert.Equal(0, lab.Store.InvoiceCount());

        var result = await lab.Sync.ApproveAsync(preview);
        Assert.Equal(SyncStatus.Reconciled, result.Status);
        Assert.Equal(37.75m, result.Invoice!.TotalAmt);
        Assert.Equal(1, lab.Store.InvoiceCount());
    }

    [Fact]
    public async Task DecliningTheWalkthroughLeavesNoApprovalOrInvoice()
    {
        await using var lab = await LabScope.StartAsync();
        using var input = new StringReader("decline\n");
        using var output = new StringWriter();

        Assert.Equal(0, await Walkthrough.RunAsync(lab, input, output));
        Assert.Contains("Invoice preview", output.ToString());
        Assert.Contains("Approval declined", output.ToString());
        Assert.Null(lab.Store.FindApproval(LabScope.DealId));
        Assert.Empty(lab.Fixture.Requests);
        Assert.Equal(0, lab.Store.InvoiceCount());
        Assert.Equal(SyncStatus.AwaitingApproval, (await lab.Sync.ResumeAsync(LabScope.DealId)).Status);
    }

    [Fact]
    public async Task ACommittedInvoiceWithLostResponseReplaysTheExactRequestAfterRestart()
    {
        await using var lab = await LabScope.StartAsync();
        var preview = await MappedPreviewAsync(lab);
        lab.Fixture.DropNextCreateResponse();

        await Assert.ThrowsAsync<HttpRequestException>(() => lab.Sync.ApproveAsync(preview));
        var saved = Assert.IsType<Approval>(lab.Store.FindApproval(LabScope.DealId));
        Assert.Null(saved.InvoiceId);
        var original = Assert.IsType<Invoice>(lab.Store.FindInvoiceByRequest(saved.RequestId));
        Assert.Equal(1, lab.Store.InvoiceCount());

        await lab.RestartAsync();
        var recovered = await lab.Sync.ResumeAsync(LabScope.DealId);
        Assert.Equal(SyncStatus.Reconciled, recovered.Status);
        Assert.Equal(original.Id, recovered.Invoice!.Id);
        Assert.Equal(saved.RequestId, lab.Store.FindApproval(LabScope.DealId)!.RequestId);
        Assert.Equal(1, lab.Store.InvoiceCount());

        var attempts = lab.Fixture.Requests;
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, request => Assert.Equal(new AccountingRequest(saved.RequestId, saved.Payload), request));
        Assert.Equal(original.Id, (await ReadInvoiceAsync(lab, original.Id)).Id);
    }

    [Fact]
    public async Task ChangingASyncedDealFlagsReviewAndDoesNotResubmitOrChangeTheInvoice()
    {
        await using var lab = await LabScope.StartAsync();
        var result = await lab.Sync.ApproveAsync(await MappedPreviewAsync(lab));
        var invoiceId = result.Invoice!.Id;
        var original = await lab.Client.GetStringAsync(InvoicePath(invoiceId));

        lab.Fixture.ChangeQuantity();
        var rerun = await lab.Sync.ResumeAsync(LabScope.DealId);
        Assert.Equal(SyncStatus.NeedsReview, rerun.Status);
        Assert.Equal(invoiceId, rerun.Invoice!.Id);
        Assert.Single(lab.Fixture.Requests);
        Assert.Equal(1, lab.Store.InvoiceCount());
        Assert.Equal(original, await lab.Client.GetStringAsync(InvoicePath(invoiceId)));
    }

    [Fact]
    public async Task ApprovalOfAnOutdatedPreviewDoesNotCreateAnInvoice()
    {
        await using var lab = await LabScope.StartAsync();
        var preview = await MappedPreviewAsync(lab);
        lab.Fixture.ChangeQuantity();

        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.Sync.ApproveAsync(preview));
        Assert.Null(lab.Store.FindApproval(LabScope.DealId));
        Assert.Equal(0, lab.Store.InvoiceCount());
    }

    [Fact]
    public async Task SimulatorRefusesADifferentBodyForAnExistingRequestId()
    {
        await using var lab = await LabScope.StartAsync();
        var previous = await lab.Sync.ApproveAsync(await MappedPreviewAsync(lab));
        var saved = lab.Store.FindApproval(LabScope.DealId)!;
        var altered = saved.Payload.Replace("25.00", "35.00", StringComparison.Ordinal);
        Assert.NotEqual(saved.Payload, altered);
        using var changed = new StringContent(altered, Encoding.UTF8, "application/json");
        using var retry = await lab.Client.PostAsync($"quickbooks/v3/company/demo/invoice?requestid={saved.RequestId}", changed);

        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal(1, lab.Store.InvoiceCount());
        Assert.Equal(37.75m, (await ReadInvoiceAsync(lab, previous.Invoice!.Id)).TotalAmt);
    }

    [Fact]
    public async Task ReadBackMismatchKeepsTheOriginalInvoiceAndFlagsReview()
    {
        await using var lab = await LabScope.StartAsync();
        var preview = await MappedPreviewAsync(lab);
        lab.Fixture.MisstateNextReadTotal();
        var result = await lab.Sync.ApproveAsync(preview);

        Assert.Equal(SyncStatus.NeedsReview, result.Status);
        Assert.Contains("total", result.Reason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, lab.Store.InvoiceCount());
        Assert.Equal(37.75m, (await ReadInvoiceAsync(lab, result.Invoice!.Id)).TotalAmt);
        Assert.Equal(SyncStatus.NeedsReview, (await lab.Sync.ResumeAsync(LabScope.DealId)).Status);
        Assert.Single(lab.Fixture.Requests);
    }

    private static Task<Preview> MappedPreviewAsync(LabScope lab)
    {
        lab.Store.AddWrapMapping();
        return lab.Sync.PreviewAsync(LabScope.DealId);
    }

    private static string InvoicePath(string id) => $"quickbooks/v3/company/demo/invoice/{id}";

    private static async Task<Invoice> ReadInvoiceAsync(LabScope lab, string id) =>
        (await lab.Client.GetFromJsonAsync<InvoiceEnvelope>(InvoicePath(id), Wire.Accounting))!.Invoice;
}
