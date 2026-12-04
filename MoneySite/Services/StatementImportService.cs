using Microsoft.EntityFrameworkCore;
using MoneySite.Data;

namespace MoneySite.Services;

/// One statement row and whether the app already has it.
public record ImportRow(DateTime Date, decimal Amount, string Description, bool AlreadyInApp);

public record ImportedStatement(string Label, int AccountId, string AccountName, int Count, DateTime First, DateTime Last);

/// Adds transactions from a parsed bank statement to an account, skipping ones the app
/// already has (from Plaid or an earlier import), and can undo an import.
public class StatementImportService
{
    /// Plaid's date and the statement's posting date can differ by a few days (e.g. "EARLY PAY"
    /// deposits), so a match is the same amount within this many days.
    private const int MatchDays = 4;

    private readonly IDbContextFactory<MoneyContext> _dbf;
    private readonly Categorizer _categorizer;

    public StatementImportService(IDbContextFactory<MoneyContext> dbf, Categorizer categorizer)
    {
        _dbf = dbf;
        _categorizer = categorizer;
    }

    public static string LabelFor(ParsedStatement s) => $"Fifth Third statement {s.PeriodEnd:yyyy-MM-dd}";

    /// The statement's rows, each marked new or already in the app. Matching is one-to-one, so
    /// two identical payments on the statement need two matching transactions to both be skipped.
    public async Task<List<ImportRow>> PreviewAsync(ParsedStatement s, int accountId)
    {
        await using var db = await _dbf.CreateDbContextAsync();
        var from = s.PeriodStart.AddDays(-MatchDays - 1);
        var to = s.PeriodEnd.AddDays(MatchDays + 1);
        // Loaded first and compared in memory: SQLite can't compare decimals.
        var existing = await db.Transactions.AsNoTracking()
            .Where(t => t.AccountId == accountId && t.Date >= from && t.Date <= to)
            .Select(t => new { t.Id, t.Date, t.Amount })
            .ToListAsync();
        var used = new HashSet<int>();
        var rows = new List<ImportRow>();
        foreach (var line in s.Lines)
        {
            var match = existing
                .Where(e => !used.Contains(e.Id) && e.Amount == line.Amount && Math.Abs((e.Date - line.Date).TotalDays) <= MatchDays)
                .OrderBy(e => Math.Abs((e.Date - line.Date).TotalDays))
                .FirstOrDefault();
            if (match is not null) used.Add(match.Id);
            rows.Add(new ImportRow(line.Date, line.Amount, line.Description, match is not null));
        }
        return rows;
    }

    /// Adds the rows that aren't in the app yet, then re-runs categories and transfer matching.
    /// Returns how many were added.
    public async Task<int> ImportAsync(ParsedStatement s, int accountId)
    {
        var rows = (await PreviewAsync(s, accountId)).Where(r => !r.AlreadyInApp).ToList();
        if (rows.Count == 0) return 0;
        await using (var db = await _dbf.CreateDbContextAsync())
        {
            var aliases = await db.MerchantAliases.AsNoTracking().ToDictionaryAsync(a => a.Raw, a => a.Name);
            var label = LabelFor(s);
            foreach (var r in rows)
            {
                var raw = MerchantNames.Clean(r.Description);
                db.Transactions.Add(new Transaction
                {
                    AccountId = accountId,
                    Date = r.Date,
                    Description = r.Description,
                    Type = r.Amount < 0 ? "Debit" : "Credit",
                    Amount = r.Amount,
                    MerchantRaw = raw,
                    Merchant = MerchantService.Resolve(raw, aliases),
                    ImportedFrom = label,
                });
            }
            await db.SaveChangesAsync();
        }
        await _categorizer.CategorizeAsync(reapplyAll: true);
        return rows.Count;
    }

    public async Task<List<ImportedStatement>> ListAsync()
    {
        await using var db = await _dbf.CreateDbContextAsync();
        var rows = await db.Transactions.AsNoTracking().Where(t => t.ImportedFrom != null)
            .Select(t => new { t.ImportedFrom, t.AccountId, AccountName = t.Account!.Name, t.Date })
            .ToListAsync();
        return rows.GroupBy(r => (r.ImportedFrom!, r.AccountId))
            .Select(g => new ImportedStatement(g.Key.Item1, g.Key.AccountId, g.First().AccountName, g.Count(),
                g.Min(r => r.Date), g.Max(r => r.Date)))
            .OrderByDescending(i => i.Last)
            .ToList();
    }

    /// Removes everything one import added. Returns how many transactions were removed.
    public async Task<int> UndoAsync(string label, int accountId)
    {
        int removed;
        await using (var db = await _dbf.CreateDbContextAsync())
        {
            var ids = await db.Transactions.Where(t => t.ImportedFrom == label && t.AccountId == accountId)
                .Select(t => t.Id).ToListAsync();
            // Unlink the other half of any transfer that pointed at these.
            await db.Transactions.Where(t => t.TransferPeerId != null && ids.Contains(t.TransferPeerId.Value))
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.TransferPeerId, (int?)null));
            removed = await db.Transactions.Where(t => ids.Contains(t.Id)).ExecuteDeleteAsync();
        }
        await _categorizer.CategorizeAsync(reapplyAll: true);
        return removed;
    }
}
