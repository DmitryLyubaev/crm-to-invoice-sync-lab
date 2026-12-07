using System.Collections.Concurrent;

namespace SyncLab;

internal sealed class Fixture
{
    public const string Customer = "CRM-101";
    public const string AccountingCustomer = "CUST-701";
    public const string BoxItem = "ITEM-201";
    public const string WrapItem = "ITEM-202";
    public const string PageTwo = "?$skiptoken=page%2B2%2F%3D";
    public const string PageSize = "odata.maxpagesize=1";

    private int quantity = 2;
    private int dropResponse;
    private int misstateTotal;
    private readonly ConcurrentQueue<AccountingRequest> requests = new();
    private readonly ConcurrentQueue<string> pageQueries = new();

    public Deal Deal => new(LabScope.DealId, "won", Customer);
    public DealLine Box => new("LINE-1", "BOX-12", Volatile.Read(ref quantity), 12.50m);
    public DealLine Wrap => new("LINE-2", "WRAP-4", 3, 4.25m);
    public IReadOnlyList<AccountingRequest> Requests => requests.ToArray();
    public IReadOnlyList<string> PageQueries => pageQueries.ToArray();

    public void DropNextCreateResponse() => Interlocked.Exchange(ref dropResponse, 1);
    public bool TakeDropResponse() => Interlocked.Exchange(ref dropResponse, 0) == 1;
    public void ChangeQuantity() => Interlocked.Exchange(ref quantity, 4);
    public void MisstateNextReadTotal() => Interlocked.Exchange(ref misstateTotal, 1);
    public bool TakeMisstateTotal() => Interlocked.Exchange(ref misstateTotal, 0) == 1;
    public void RecordRequest(string id, string payload) => requests.Enqueue(new AccountingRequest(id, payload));
    public void RecordPage(string query) => pageQueries.Enqueue(query);
}
