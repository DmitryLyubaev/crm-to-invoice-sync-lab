using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace SyncLab;

internal sealed class SimulationHost(WebApplication app, Uri address) : IAsyncDisposable
{
    public const string CrmPath = "dataverse/api/data/v9.2/opportunities";
    public const string InvoicePath = "quickbooks/v3/company/demo/invoice";
    public Uri Address => address;

    public static async Task<SimulationHost> StartAsync(Store store, Fixture fixture)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/", () => Results.Text("Dataverse-style CRM simulation and QuickBooks-style accounting simulation"));
        app.MapGet($"/{CrmPath}/{{id}}", (string id) => id == fixture.Deal.Id
            ? Results.Json(fixture.Deal, Wire.Crm)
            : Results.NotFound());
        app.MapGet($"/{CrmPath}/{{id}}/opportunityproducts", (HttpContext context, string id) =>
        {
            if (id != fixture.Deal.Id)
                return Results.NotFound();
            if (context.Request.Headers["Prefer"].ToString() != Fixture.PageSize)
                return Results.BadRequest("The simulation expects the page-size preference on each page.");

            var query = context.Request.QueryString.Value ?? "";
            fixture.RecordPage(query);
            var request = context.Request;
            if (query == "")
            {
                var nextLink = $"{request.Scheme}://{request.Host}{request.Path}{Fixture.PageTwo}";
                return Results.Json(new ODataPage([fixture.Box], nextLink), Wire.Crm);
            }
            return query == Fixture.PageTwo
                ? Results.Json(new ODataPage([fixture.Wrap], null), Wire.Crm)
                : Results.BadRequest("Unknown OData paging link.");
        });
        app.MapPost($"/{InvoicePath}", (HttpContext context) => CreateInvoiceAsync(context, store, fixture));
        app.MapGet($"/{InvoicePath}/{{id:long}}", (long id) =>
        {
            var invoice = store.FindInvoiceById(id);
            if (invoice is null)
                return Results.NotFound();
            if (fixture.TakeMisstateTotal())
                invoice = invoice with { TotalAmt = invoice.TotalAmt + 0.01m };
            return Results.Json(new InvoiceEnvelope(invoice), Wire.Accounting);
        });

        try
        {
            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            return new SimulationHost(app, new Uri(addresses.Addresses.Single()));
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static async Task CreateInvoiceAsync(HttpContext context, Store store, Fixture fixture)
    {
        var id = context.Request.Query["requestid"].ToString();
        if (!Guid.TryParseExact(id, "N", out _))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var payload = await reader.ReadToEndAsync(context.RequestAborted);
        fixture.RecordRequest(id, payload);
        try
        {
            var draft = JsonSerializer.Deserialize<InvoiceDraft>(payload, Wire.Accounting)
                ?? throw new InvalidDataException("Expected an invoice body.");
            var (invoice, created) = store.SaveInvoice(id, payload, draft);
            var result = new InvoiceEnvelope(invoice);
            if (created && fixture.TakeDropResponse())
            {
                // Send part of the HTTP response only after SQLite commits. The caller sees a real transport error.
                var bytes = JsonSerializer.SerializeToUtf8Bytes(result, Wire.Accounting);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes.AsMemory(0, 1));
                await context.Response.Body.FlushAsync();
                context.Abort();
                return;
            }
            await context.Response.WriteAsJsonAsync(result, Wire.Accounting);
        }
        catch (RequestConflictException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await app.StopAsync();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
