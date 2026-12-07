namespace SyncLab;

internal sealed class LabScope : IAsyncDisposable
{
    public const string DealId = "DEAL-042";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("invoice-sync-");
    private string Database => Path.Combine(directory.FullName, "simulation.db");
    private SimulationHost? host;
    private HttpClient? client;

    public Fixture Fixture { get; } = new();
    public Store Store { get; private set; } = null!;
    public HttpClient Client => client ?? throw new InvalidOperationException("Simulation is stopped.");
    public InvoiceSync Sync { get; private set; } = null!;

    public static async Task<LabScope> StartAsync()
    {
        var scope = new LabScope();
        try
        {
            await scope.StartHostAsync();
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    public async Task RestartAsync()
    {
        await StopHostAsync();
        await StartHostAsync();
    }

    private async Task StartHostAsync()
    {
        Store = new Store(Database);
        Store.Initialize();
        host = await SimulationHost.StartAsync(Store, Fixture);
        client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = host.Address,
            Timeout = TimeSpan.FromSeconds(10)
        };
        Sync = new InvoiceSync(Store, client);
    }

    private async Task StopHostAsync()
    {
        client?.Dispose();
        client = null;
        if (host is not null)
        {
            var running = host;
            host = null;
            await running.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopHostAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
