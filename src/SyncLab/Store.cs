using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SyncLab;

internal sealed class Store(string file)
{
    private SqliteConnection Open()
    {
        var options = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false };
        var db = new SqliteConnection(options.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Initialize()
    {
        using var db = Open();
        using var cmd = Command(db, """
            CREATE TABLE IF NOT EXISTS mapping (
                kind TEXT NOT NULL, source TEXT NOT NULL, target TEXT NOT NULL, PRIMARY KEY (kind, source)
            );
            CREATE TABLE IF NOT EXISTS approval (
                deal_id TEXT PRIMARY KEY, source_snapshot TEXT NOT NULL, request_id TEXT NOT NULL UNIQUE,
                payload TEXT NOT NULL, invoice_id TEXT, review_reason TEXT
            );
            CREATE TABLE IF NOT EXISTS invoice (
                id INTEGER PRIMARY KEY, request_id TEXT NOT NULL UNIQUE, payload TEXT NOT NULL
            );
            INSERT OR IGNORE INTO mapping VALUES
                ('customer', $customer, $accountingCustomer),
                ('sku', 'BOX-12', $box);
            """, ("$customer", Fixture.Customer), ("$accountingCustomer", Fixture.AccountingCustomer),
            ("$box", Fixture.BoxItem));
        cmd.ExecuteNonQuery();
    }

    public void AddWrapMapping()
    {
        using var db = Open();
        using var cmd = Command(db, "INSERT OR IGNORE INTO mapping VALUES ('sku', 'WRAP-4', $target);",
            ("$target", Fixture.WrapItem));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<(string Kind, string Key), string> ReadMappings()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT kind, source, target FROM mapping;");
        using var rows = cmd.ExecuteReader();
        var mappings = new Dictionary<(string, string), string>();
        while (rows.Read())
            mappings.Add((rows.GetString(0), rows.GetString(1)), rows.GetString(2));
        return mappings;
    }

    public Approval? FindApproval(string dealId)
    {
        using var db = Open();
        using var cmd = Command(db, """
            SELECT deal_id, source_snapshot, request_id, payload, invoice_id, review_reason
            FROM approval WHERE deal_id = $deal;
            """, ("$deal", dealId));
        using var row = cmd.ExecuteReader();
        if (!row.Read())
            return null;
        return new Approval(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));
    }

    public Approval SaveApproval(Preview preview, string payload)
    {
        using var db = Open();
        using var cmd = Command(db, """
            INSERT INTO approval (deal_id, source_snapshot, request_id, payload)
            VALUES ($deal, $snapshot, $request, $payload)
            ON CONFLICT(deal_id) DO NOTHING;
            """, ("$deal", preview.DealId), ("$snapshot", preview.SourceSnapshot),
            ("$request", Guid.NewGuid().ToString("N")), ("$payload", payload));
        cmd.ExecuteNonQuery();
        return FindApproval(preview.DealId)!;
    }

    public void RecordReadBack(string dealId, string invoiceId, string? reviewReason)
    {
        using var db = Open();
        using var cmd = Command(db, """
            UPDATE approval SET invoice_id = COALESCE(invoice_id, $invoice),
                review_reason = COALESCE(review_reason, $reason)
            WHERE deal_id = $deal;
            """, ("$deal", dealId), ("$invoice", invoiceId), ("$reason", (object?)reviewReason ?? DBNull.Value));
        cmd.ExecuteNonQuery();
    }

    public int InvoiceCount()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT count(*) FROM invoice;");
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public Invoice? FindInvoiceByRequest(string requestId)
    {
        using var db = Open();
        return FindInvoice(db, null, "request_id", requestId).Invoice;
    }

    public Invoice? FindInvoiceById(long id)
    {
        using var db = Open();
        return FindInvoice(db, null, "id", id).Invoice;
    }

    public (Invoice Invoice, bool Created) SaveInvoice(string requestId, string payload, InvoiceDraft draft)
    {
        using var db = Open();
        // An immediate transaction serializes duplicate request IDs, including simultaneous requests.
        using var transaction = db.BeginTransaction();
        var existing = FindInvoice(db, transaction, "request_id", requestId);
        if (existing.Invoice is not null)
        {
            if (!string.Equals(existing.Payload, payload, StringComparison.Ordinal))
                throw new RequestConflictException();
            transaction.Commit();
            return (existing.Invoice, false);
        }

        if (!ValidDraft(draft))
            throw new InvalidDataException("Invoice has an unknown customer or item, invalid amount, or unsupported currency.");

        using var cmd = Command(db, """
            INSERT INTO invoice (request_id, payload) VALUES ($request, $payload) RETURNING id;
            """, ("$request", requestId), ("$payload", payload));
        cmd.Transaction = transaction;
        var id = (long)cmd.ExecuteScalar()!;
        transaction.Commit();
        return (MakeInvoice(id, draft), true);
    }

    private static (Invoice? Invoice, string? Payload) FindInvoice(SqliteConnection db, SqliteTransaction? transaction,
        string column, object value)
    {
        using var cmd = Command(db, $"SELECT id, payload FROM invoice WHERE {column} = $key;", ("$key", value));
        cmd.Transaction = transaction;
        using var row = cmd.ExecuteReader();
        if (!row.Read())
            return (null, null);
        var body = row.GetString(1);
        return (MakeInvoice(row.GetInt64(0), JsonSerializer.Deserialize<InvoiceDraft>(body, Wire.Accounting)!), body);
    }

    private static bool ValidDraft(InvoiceDraft draft) =>
        draft.CustomerRef?.Value == Fixture.AccountingCustomer &&
        draft.CurrencyRef?.Value == "AUD" &&
        draft.Line is { Length: > 0 } &&
        draft.Line.All(line => line is { DetailType: "SalesItemLineDetail", SalesItemLineDetail: { } item }
            && item.ItemRef?.Value is Fixture.BoxItem or Fixture.WrapItem
            && item.Qty > 0 && item.UnitPrice >= 0 && item.UnitPrice <= 1_000_000m
            && decimal.Round(item.UnitPrice, 2) == item.UnitPrice && line.Amount == item.Qty * item.UnitPrice);

    private static Invoice MakeInvoice(long id, InvoiceDraft draft) =>
        new(id.ToString(CultureInfo.InvariantCulture), draft.CustomerRef, draft.CurrencyRef,
            draft.Line, draft.Line.Sum(line => line.SalesItemLineDetail.Qty * line.SalesItemLineDetail.UnitPrice));

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}

internal sealed class RequestConflictException : Exception;
