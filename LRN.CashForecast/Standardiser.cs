using System.Globalization;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast;

/// <summary>
/// Turns raw rows (standard column names, client words in status / work_status / payer_type) into
/// <see cref="StdClaim"/>s. Never stops on bad data: applies the fallback, counts it by reason.
/// Port of cf_engine.standardise and standardise_lines.
/// </summary>
public static class Standardiser
{
    public const string IssueMissingClaimId = "missing claim_id";
    public const string IssueDuplicate = "duplicate claim_id (later rows dropped)";
    public const string IssueBadDos = "missing or invalid dos";
    public const string IssueMissingPayer = "missing payer";
    public const string IssueUnknownPayerType = "unknown payer_type (treated as insurance)";
    public const string IssueUnmappedStatus = "unmapped status (treated as OPEN)";
    public const string IssueUnmappedWorkStatus = "unmapped work_status (treated as NONE)";
    public const string IssueBadExpected = "invalid expected_amount (treated as 0)";
    public const string IssueBadInsPaid = "invalid ins_paid (treated as 0)";
    public const string IssueBadPaymentDate = "invalid payment_date (treated as blank)";
    public const string IssuePaidNoDate = "paid without payment_date (timing imputed)";
    /// <summary>Added by PreparedLab, not the standardiser: the claims left out of the as-of default.</summary>
    public const string IssueFutureDated = "dos or payment date after today (ignored for the as-of date)";

    public const string LineIssueUnknownClaim = "line for unknown claim_id (dropped)";
    public const string LineIssueBadExpected = "line expected_amount missing or invalid (treated as 0)";
    public const string LineIssueBadPaid = "line paid_amount invalid (allocated from claim)";

    public static StandardiseResult Standardise(IEnumerable<IReadOnlyDictionary<string, string?>> rows, LabForecastConfig cfg)
    {
        var smap = Lower(cfg.StatusMap);
        var wmap = Lower(cfg.WorkStatusMap);
        var tmap = Lower(cfg.PayerTypeMap);
        var amap = Lower(cfg.PayerAlias);
        var notCredentialed = cfg.NotCredentialedKeys;
        var outList = new List<StdClaim>();
        var issues = new Issues();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var r in rows)
        {
            var cid = (Get(r, "claim_id") ?? "").Trim();
            if (cid.Length == 0) { issues.Add(IssueMissingClaimId); continue; }
            if (seen.Contains(cid)) { issues.Add(IssueDuplicate); continue; }
            if (!DateUtil.TryParse(Get(r, "dos"), out var dos) || dos is null) { issues.Add(IssueBadDos); continue; }

            var payer = DateUtil.CollapseSpaces(Get(r, "payer"));
            if (payer.Length == 0) { issues.Add(IssueMissingPayer); continue; }
            payer = amap.GetValueOrDefault(payer.ToLowerInvariant(), payer);

            var ptRaw = (Get(r, "payer_type") ?? "").Trim();
            var pt = tmap.TryGetValue(payer.ToLowerInvariant(), out var byPayer) ? byPayer
                   : tmap.TryGetValue(ptRaw.ToLowerInvariant(), out var byType) ? byType
                   : ptRaw.Length > 0 ? ptRaw.ToLowerInvariant() : "insurance";
            if (!PayerTypes.Contains(pt)) { issues.Add(IssueUnknownPayerType); pt = "insurance"; }

            // status_override: the source mapper's resolution of a written-off claim (PAID / ADJUSTED), used as is.
            var stOverride = (Get(r, "status_override") ?? "").Trim();
            string st;
            if (Statuses.Contains(stOverride)) st = stOverride;
            else
            {
                var stRaw = (Get(r, "status") ?? "").Trim();
                st = smap.GetValueOrDefault(stRaw.ToLowerInvariant(), stRaw.ToUpperInvariant());
                if (!Statuses.Contains(st)) { issues.Add(IssueUnmappedStatus); st = "OPEN"; }
            }

            var wsRaw = (Get(r, "work_status") ?? "").Trim();
            var ws = wmap.GetValueOrDefault(wsRaw.ToLowerInvariant(), wsRaw.Length > 0 ? wsRaw.ToUpperInvariant() : "NONE");
            if (!WorkStatuses.Contains(ws)) { issues.Add(IssueUnmappedWorkStatus); ws = "NONE"; }

            var ea = Num(Get(r, "expected_amount"), IssueBadExpected, issues);
            var ip = Num(Get(r, "ins_paid"), IssueBadInsPaid, issues);

            if (!DateUtil.TryParse(Get(r, "payment_date"), out var pdt)) { pdt = null; issues.Add(IssueBadPaymentDate); }
            if (!DateUtil.TryParse(Get(r, "submitted_date"), out var sdt)) sdt = null;

            var subRaw = (Get(r, "submitted") ?? "").Trim().ToUpperInvariant();
            var sub = subRaw is "Y" or "YES" or "TRUE" or "1" || (subRaw.Length == 0 && sdt is not null);

            if (ip > 0 && pdt is null) issues.Add(IssuePaidNoDate);
            seen.Add(cid);

            var tm = (Get(r, "test_category") ?? "").Trim();
            outList.Add(new StdClaim
            {
                Id = cid, Payer = payer, Type = pt, Dos = dos.Value, Submitted = sub, SubmittedDate = sdt, Status = st,
                ExpectedAmount = Math.Max(ea, 0.0), InsPaid = Math.Max(ip, 0.0), PaymentDate = pdt,
                TestCategory = tm.Length > 0 ? tm : DefaultTestCategory, WorkStatus = ws,
                SalesRep = OrNotSet(Get(r, "sales_rep")), Clinic = OrNotSet(Get(r, "clinic")),
                ReferringProvider = OrNotSet(Get(r, "referring_provider")), Panel = OrNotSet(Get(r, "panel")),
                ExpectedNote = (Get(r, "expected_note") ?? "").Trim(), WriteOffReason = DateUtil.CollapseSpaces(Get(r, "write_off_reason")),
                PayerGroup = DateUtil.CollapseSpaces(Get(r, "payer_group")),
                WrittenOff = (Get(r, "written_off") ?? "").Trim().Equals("Y", StringComparison.OrdinalIgnoreCase),
                NotCredentialed = notCredentialed.Contains(payer.ToLowerInvariant()),
            });
        }

        // Merge payer spellings that differ only by case: most common spelling wins (ties: first seen).
        var counts = new Dictionary<string, List<(string Spelling, int N)>>(StringComparer.Ordinal);
        foreach (var c in outList)
        {
            var k = c.Payer.ToLowerInvariant();
            if (!counts.TryGetValue(k, out var list)) counts[k] = list = new();
            int i = list.FindIndex(x => x.Spelling == c.Payer);
            if (i < 0) list.Add((c.Payer, 1)); else list[i] = (c.Payer, list[i].N + 1);
        }
        var best = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, list) in counts)
        {
            var top = list[0];
            foreach (var x in list) if (x.N > top.N) top = x;
            best[k] = top.Spelling;
        }
        foreach (var c in outList) c.Payer = best[c.Payer.ToLowerInvariant()];

        return new StandardiseResult(outList, issues.Counts);
    }

    /// <summary>Optional CPT lines: claim_id, cpt, units, expected_amount, paid_amount. Lines of unknown claims are dropped.</summary>
    public static LineStandardiseResult StandardiseLines(IEnumerable<IReadOnlyDictionary<string, string?>> rows, IReadOnlyList<StdClaim> claims)
    {
        var ids = new HashSet<string>(claims.Select(c => c.Id), StringComparer.Ordinal);
        var outMap = new Dictionary<string, List<StdLine>>(StringComparer.Ordinal);
        var issues = new Issues();
        foreach (var r in rows)
        {
            var cid = (Get(r, "claim_id") ?? "").Trim();
            if (!ids.Contains(cid)) { issues.Add(LineIssueUnknownClaim); continue; }
            var cpt = DateUtil.CollapseSpaces(Get(r, "cpt")).ToUpperInvariant();
            if (cpt.Length == 0) cpt = NotSet;
            var (eaOk, ea) = LineNum(Get(r, "expected_amount"));
            var (paOk, pa) = LineNum(Get(r, "paid_amount"));
            var (unOk, un) = LineNum(Get(r, "units"));
            if (!eaOk || ea is null) { issues.Add(LineIssueBadExpected); ea = 0.0; }
            if (!paOk) { issues.Add(LineIssueBadPaid); pa = null; }
            if (!outMap.TryGetValue(cid, out var list)) outMap[cid] = list = new();
            list.Add(new StdLine
            {
                Cpt = cpt,
                Units = unOk && un is not null ? un.Value : 1.0,
                ExpectedAmount = Math.Max(ea.Value, 0.0),
                PaidAmount = pa is null ? null : Math.Max(pa.Value, 0.0),
            });
        }
        return new LineStandardiseResult(outMap, issues.Counts);
    }

    // ------------------------------------------------------------------ helpers

    private static string? Get(IReadOnlyDictionary<string, string?> r, string key) => r.TryGetValue(key, out var v) ? v : null;

    private static Dictionary<string, string> Lower(Dictionary<string, string> map)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in map) d[k.ToLowerInvariant()] = v;
        return d;
    }

    private static string OrNotSet(string? s)
    {
        var v = DateUtil.CollapseSpaces(s);
        return v.Length > 0 ? v : NotSet;
    }

    /// <summary>Strips $, commas and all whitespace; "" → 0; not a number → 0 and counted.</summary>
    private static double Num(string? raw, string issue, Issues issues)
    {
        var v = Clean(raw);
        if (v.Length == 0) return 0.0;
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        issues.Add(issue);
        return 0.0;
    }

    /// <summary>(ok, value): blank → (true, null); invalid → (false, null).</summary>
    private static (bool Ok, double? Value) LineNum(string? raw)
    {
        var v = Clean(raw);
        if (v.Length == 0) return (true, null);
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (true, d) : (false, null);
    }

    private static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw) if (ch != '$' && ch != ',' && !char.IsWhiteSpace(ch)) sb.Append(ch);
        return sb.ToString();
    }

    private sealed class Issues
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, int> Counts => _counts;
        public void Add(string k) => _counts[k] = _counts.GetValueOrDefault(k) + 1;
    }
}
