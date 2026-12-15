using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace OpportunityTracker.Pipeline;

/// <summary>
/// Inserts notices from a full (no date cutoff) search pull into the already
/// published weekly reports whose 14-day window covers each notice's last
/// update, as if the current search filter had been in use when they ran.
/// Only adds rows: existing rows, dividers and file encoding are left as-is.
/// </summary>
public class ReportBackfiller
{
    // Matches the scraper's cutoff of (days + 1) before the report date.
    private const int WindowDays = 15;

    // Weekly reports run at noon local; notices modified later that day
    // were not visible to that run.
    private static readonly TimeSpan ReportRunTime = TimeSpan.FromHours(12);

    private static readonly Regex TbodyRe = new(
        @"<tbody>(.*?)</tbody>", RegexOptions.Singleline);

    private static readonly Regex RowRe = new(
        @"<tr(?:\s[^>]*)?>.*?</tr>", RegexOptions.Singleline);

    private static readonly Regex HeaderCellRe = new(
        @"<th[^>]*>(.*?)</th>", RegexOptions.Singleline);

    private static readonly Regex CellRe = new(
        @"<td[^>]*>(.*?)</td>", RegexOptions.Singleline);

    private static readonly Regex TitleLinkRe = new(
        @"<a\s[^>]*href=""[^""]*/opp/([^/""]+)[^""]*""[^>]*>(.*?)</a>", RegexOptions.Singleline);

    private static readonly Regex FriendlyDateRe = new(
        @"([A-Z][a-z]{2})\s+(\d{1,2}),\s+(\d{4})");

    private static readonly Regex DividerLabelRe = new(
        @"Week of ([^<]+)</td>");

    private readonly Action<string> _log;

    public ReportBackfiller(Action<string> log)
    {
        _log = log;
    }

    /// <summary>
    /// Adds missing notices to every weekly report in <paramref name="docsDir"/>.
    /// </summary>
    /// <param name="notices">Parsed notices from the full search pull.</param>
    /// <param name="modified">Exact last-modified times keyed by opportunity ID.</param>
    /// <param name="docsDir">The published docs/ folder.</param>
    /// <param name="enrich">Enriches a notice before its first insertion.</param>
    /// <returns>Number of rows added across all reports.</returns>
    public int Run(List<Opportunity> notices,
                   IReadOnlyDictionary<string, DateTimeOffset> modified,
                   string docsDir, Action<Opportunity> enrich)
    {
        var enriched = new HashSet<string>();
        int totalAdded = 0;

        var reports = Directory.GetFiles(docsDir, "opportunities_*_enriched.html")
            .Select(p => (Path: p, Date: PartialReportManager.ParseFilenameDate(Path.GetFileName(p)).date))
            .Where(r => r.Date != null)
            .OrderBy(r => r.Date);

        foreach (var (path, date) in reports)
        {
            DateTime reportDate = date!.Value;
            DateTime runTime = reportDate + ReportRunTime;
            DateTime windowStart = reportDate.AddDays(-WindowDays);

            byte[] bytes = File.ReadAllBytes(path);
            bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string html = new UTF8Encoding(false).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));

            // Dedupe against what the report held before this run, so two
            // distinct notices sharing a title can both be added.
            var (ids, titles) = ExistingKeys(html);

            var toAdd = notices.Where(n =>
            {
                if (!TryParseIsoDate(n.PostedDate, out DateTime updated))
                    return false;
                if (updated < windowStart || updated > reportDate)
                    return false;
                if (modified.TryGetValue(n.SolicitationNumber, out var mod) && mod.LocalDateTime > runTime)
                    return false;
                return !ids.Contains(n.SolicitationNumber) && !titles.Contains(NormalizeTitle(n.Title));
            }).ToList();

            if (toAdd.Count == 0)
                continue;

            foreach (var opp in toAdd)
            {
                if (enriched.Add(opp.SolicitationNumber))
                    enrich(opp);

                html = InsertRow(html, opp);
                _log($"  {Path.GetFileName(path)}: + {opp.PostedDate}  {opp.Title}");
            }

            File.WriteAllText(path, html, new UTF8Encoding(hasBom));
            totalAdded += toAdd.Count;
        }

        return totalAdded;
    }

    // ── Insertion ──────────────────────────────────────────────────────────

    /// <summary>
    /// Inserts a rendered row under its "Week of" divider, ordered by Updated
    /// Date descending, creating the divider if that week has no rows yet.
    /// </summary>
    private static string InsertRow(string html, Opportunity opp)
    {
        string nl = html.Contains("\r\n") ? "\r\n" : "\n";

        var tbody = TbodyRe.Match(html);
        if (!tbody.Success)
            throw new InvalidOperationException("No <tbody> found in report.");

        int bodyStart = tbody.Groups[1].Index;
        int bodyEnd = bodyStart + tbody.Groups[1].Length;
        int updatedCol = UpdatedColumnIndex(html);

        TryParseIsoDate(opp.PostedDate, out DateTime date);
        string label = OutputGenerator.GetWeekLabel(date);
        DateTime monday = PartialReportManager.SnapToMonday(date);

        string row = OutputGenerator.RenderRow(opp).ReplaceLineEndings(nl);
        string dividerAndRow = OutputGenerator.RenderWeekDivider(label) + nl + row;

        bool inWeek = false;
        foreach (Match seg in RowRe.Matches(tbody.Groups[1].Value))
        {
            int segStart = bodyStart + seg.Index;
            var divider = DividerLabelRe.Match(seg.Value);

            if (seg.Value.Contains("class=\"week-divider\"") && divider.Success)
            {
                // Reaching the next divider ends our week's group.
                if (inWeek)
                    return html.Insert(segStart, row);

                string segLabel = divider.Groups[1].Value.Trim();
                if (segLabel == label)
                {
                    inWeek = true;
                    continue;
                }

                // Weeks run newest first; an older week means ours is missing.
                if (WeekStart(segLabel) is DateTime segMonday && segMonday < monday)
                    return html.Insert(segStart, dividerAndRow);

                continue;
            }

            if (inWeek && RowDate(seg.Value, updatedCol) is DateTime rowDate && rowDate < date)
                return html.Insert(segStart, row);
        }

        return html.Insert(bodyEnd, inWeek ? row : dividerAndRow);
    }

    // ── Parsing helpers ────────────────────────────────────────────────────

    private static (HashSet<string> Ids, HashSet<string> Titles) ExistingKeys(string html)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var titles = new HashSet<string>();

        var tbody = TbodyRe.Match(html);
        if (!tbody.Success)
            return (ids, titles);

        foreach (Match m in TitleLinkRe.Matches(tbody.Groups[1].Value))
        {
            ids.Add(m.Groups[1].Value);
            titles.Add(NormalizeTitle(Regex.Replace(m.Groups[2].Value, "<[^>]+>", "")));
        }

        return (ids, titles);
    }

    private static string NormalizeTitle(string title) =>
        Regex.Replace(WebUtility.HtmlDecode(title), @"\s+", " ").Trim().ToLowerInvariant();

    private static int UpdatedColumnIndex(string html)
    {
        var headers = HeaderCellRe.Matches(html).Select(m => m.Groups[1].Value.Trim()).ToList();
        int idx = headers.FindIndex(h => h.Equals("Updated Date", StringComparison.OrdinalIgnoreCase));
        return idx >= 0 ? idx : 14;
    }

    private static DateTime? RowDate(string row, int updatedCol)
    {
        var cells = CellRe.Matches(row);
        if (updatedCol >= cells.Count)
            return null;

        var m = FriendlyDateRe.Match(cells[updatedCol].Groups[1].Value);
        return m.Success && DateTime.TryParseExact(
                   $"{m.Groups[1].Value} {m.Groups[2].Value} {m.Groups[3].Value}", "MMM d yyyy",
                   CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt)
            ? dt
            : null;
    }

    private static DateTime? WeekStart(string weekLabel)
    {
        string start = weekLabel.Split('—')[0].Trim();
        return DateTime.TryParseExact(start, "MMM d, yyyy", CultureInfo.InvariantCulture,
                   DateTimeStyles.None, out DateTime dt)
            ? dt
            : null;
    }

    private static bool TryParseIsoDate(string value, out DateTime date) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);
}
