using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace MoneySite.Services;

public record StatementLine(DateTime Date, decimal Amount, string Description);

/// A parsed Fifth Third checking/savings statement. Problem is set when the statement
/// couldn't be read reliably; nothing should be imported from it then.
public record ParsedStatement(
    string FileName, string? AccountType, string? AccountLast4,
    DateTime PeriodStart, DateTime PeriodEnd,
    decimal BeginningBalance, decimal EndingBalance,
    List<StatementLine> Lines, string? Problem);

/// Reads a Fifth Third account statement PDF: the period, beginning/ending balance and every
/// check, withdrawal and deposit. Each section's item count and total, and beginning +
/// items = ending, are checked, so a misread statement is refused instead of imported.
public static class FifthThirdStatement
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private static readonly Regex Period = new(@"Statement Period Date:\s*(\d{1,2}/\d{1,2}/\d{4})\s*-\s*(\d{1,2}/\d{1,2}/\d{4})");
    private static readonly Regex AccountType = new(@"Account Type:\s*(.+)$");
    private static readonly Regex AccountNumber = new(@"Account Number:\s*(\d{4,})");
    private static readonly Regex Balance = new(@"^(\d{2}/\d{2})\s+(Beginning|Ending) Balance\s+(\$?\(?-?\$?[\d,]+\.\d{2}\)?)");
    // e.g. "Withdrawals / Debits 7 items totaling $3,470.13", "Check 1 check totaling $7,000.00"
    private static readonly Regex SectionHeader = new(@"^([A-Za-z][A-Za-z /&-]*?)\s+(\d+)\s+(?:items?|checks?)\s+totaling\s+\$([\d,]+\.\d{2})");
    private static readonly Regex Item = new(@"^(\d{2}/\d{2})\s+([\d,]+\.\d{2})\s+(.+)$");
    // A check row; the check table can hold several per line. Flags: * = gap, i = image, s = substitute.
    private static readonly Regex CheckItem = new(@"(\d+)\s*(?:[*is]\s*)*(\d{2}/\d{2})\s+([\d,]+\.\d{2})");
    private static readonly Regex Ignorable = new(
        @"^(Date\s+Amount\s+Description|Number\s+Date Paid|\* Indicates gap|Page \d+ of \d+|For additional information|FTCSTMT|This page intentionally)",
        RegexOptions.IgnoreCase);

    public static ParsedStatement Parse(Stream pdf, string fileName)
    {
        var lines = new List<string>();
        try
        {
            using var doc = PdfDocument.Open(pdf);
            foreach (var page in doc.GetPages())
                lines.AddRange(PageLines(page));
        }
        catch (Exception ex)
        {
            return Failed(fileName, $"Couldn't open the PDF ({ex.Message}).");
        }
        return ParseLines(lines, fileName);
    }

    /// Rebuilds text lines from word positions: words whose baselines are within half a point
    /// of each other, left to right. (Fixed-size buckets merged a section heading into the row
    /// just above it.)
    private static IEnumerable<string> PageLines(UglyToad.PdfPig.Content.Page page)
    {
        var lines = new List<List<UglyToad.PdfPig.Content.Word>>();
        foreach (var w in page.GetWords().OrderByDescending(w => w.BoundingBox.Bottom))
        {
            var line = lines.LastOrDefault();
            if (line is not null && Math.Abs(line[0].BoundingBox.Bottom - w.BoundingBox.Bottom) <= 0.5) line.Add(w);
            else lines.Add(new() { w });
        }
        return lines
            .Select(l => string.Join(" ", l.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)).Trim())
            .Where(l => l.Length > 0);
    }

    public static ParsedStatement ParseLines(IReadOnlyList<string> lines, string fileName)
    {
        var all = string.Join("\n", lines);
        if (!all.Contains("FIFTH THIRD", StringComparison.OrdinalIgnoreCase) && !all.Contains("53.com", StringComparison.OrdinalIgnoreCase))
            return Failed(fileName, "This doesn't look like a Fifth Third statement.");

        var period = lines.Select(l => Period.Match(l)).FirstOrDefault(m => m.Success);
        if (period is null)
            return Failed(fileName, "Couldn't find the statement period.");
        var start = DateTime.ParseExact(period.Groups[1].Value, "M/d/yyyy", Us);
        var end = DateTime.ParseExact(period.Groups[2].Value, "M/d/yyyy", Us);

        var type = lines.Select(l => AccountType.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim();
        var number = lines.Select(l => AccountNumber.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        var last4 = number?[^4..];   // the full account number is never kept

        // Statement rows only say MM/DD: a December row on a January statement is last year's.
        DateTime Day(string mmdd)
        {
            var d = DateTime.ParseExact($"{mmdd}/{end.Year}", "MM/dd/yyyy", Us);
            return d > end.AddDays(1) ? d.AddYears(-1) : d;
        }

        decimal? begin = null, ending = null;
        var items = new List<StatementLine>();
        var sections = new List<(string Name, int Count, decimal Total, int FoundCount, decimal FoundTotal)>();
        int current = -1;          // index into sections, -1 = not in a list of items
        bool lastWasItem = false;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var bal = Balance.Match(line);
            if (bal.Success)
            {
                var v = Money(bal.Groups[3].Value);
                if (bal.Groups[2].Value == "Beginning") begin ??= v; else ending ??= v;
                continue;
            }
            if (line.StartsWith("Daily Balance Summary", StringComparison.OrdinalIgnoreCase))
            {
                current = -1; lastWasItem = false;
                continue;
            }
            var head = SectionHeader.Match(line);
            if (head.Success)
            {
                sections.Add((head.Groups[1].Value.Trim(), int.Parse(head.Groups[2].Value), Money(head.Groups[3].Value), 0, 0));
                current = sections.Count - 1; lastWasItem = false;
                continue;
            }
            if (current < 0 || Ignorable.IsMatch(line)) { lastWasItem = false; continue; }

            var s = sections[current];
            var isCheck = s.Name.StartsWith("Check", StringComparison.OrdinalIgnoreCase);
            var credit = s.Name.Contains("Deposit", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("Credit", StringComparison.OrdinalIgnoreCase);
            if (isCheck)
            {
                foreach (Match c in CheckItem.Matches(line))
                {
                    var amt = Money(c.Groups[3].Value);
                    items.Add(new StatementLine(Day(c.Groups[2].Value), -amt, $"CHECK #{c.Groups[1].Value}"));
                    s.FoundCount++; s.FoundTotal += amt;
                }
                sections[current] = s;
                continue;
            }
            var m = Item.Match(line);
            if (m.Success)
            {
                var amt = Money(m.Groups[2].Value);
                items.Add(new StatementLine(Day(m.Groups[1].Value), credit ? amt : -amt, Collapse(m.Groups[3].Value)));
                s.FoundCount++; s.FoundTotal += amt;
                sections[current] = s;
                lastWasItem = true;
            }
            else if (lastWasItem && items.Count > 0)
            {
                // A description that wrapped onto the next line.
                var prev = items[^1];
                items[^1] = prev with { Description = Collapse(prev.Description + " " + line) };
            }
        }

        string? problem = null;
        if (begin is null || ending is null)
            problem = "Couldn't find the beginning and ending balance.";
        else if (sections.Count == 0)
            problem = "Couldn't find any checks, withdrawals or deposits.";
        else if (sections.FirstOrDefault(x => x.Count != x.FoundCount || x.Total != x.FoundTotal) is { Name: not null } bad)
            problem = $"\"{bad.Name}\" lists {bad.Count} items totaling {bad.Total:C}, but {bad.FoundCount} items totaling {bad.FoundTotal:C} were read.";
        else if (begin + items.Sum(i => i.Amount) != ending)
            problem = $"Beginning balance plus the items read is {begin + items.Sum(i => i.Amount):C}, not the ending balance of {ending:C}.";

        return new ParsedStatement(fileName, type, last4, start, end, begin ?? 0, ending ?? 0,
            items.OrderBy(i => i.Date).ToList(), problem);
    }

    private static ParsedStatement Failed(string fileName, string problem) =>
        new(fileName, null, null, default, default, 0, 0, new(), problem);

    // "$1,234.56", "$(7,000.00)" or "-$5.00" → decimal; parentheses mean negative.
    private static decimal Money(string s)
    {
        var neg = s.Contains('(') || s.Contains('-');
        var v = decimal.Parse(Regex.Replace(s, @"[^\d.]", ""), Us);
        return neg ? -v : v;
    }

    private static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();
}
