using System.Globalization;

namespace LRN.CashForecast;

/// <summary>Date and number helpers with the reference engine's exact semantics.</summary>
public static class DateUtil
{
    /// <summary>
    /// Parses a date like cf_engine.d(): null or "" → null (valid); "MM/DD/YYYY[ time]" (US style) or
    /// "YYYY-MM-DD[...]" (first 10 characters). Returns false when the text is not a valid date.
    /// Note: a value of only spaces is invalid, as in the reference (the blank check runs before trimming).
    /// </summary>
    public static bool TryParse(string? raw, out DateOnly? value)
    {
        value = null;
        if (raw is null || raw.Length == 0) return true;
        var s = raw.Trim();
        if (s.Contains('/'))
        {
            var parts = s.Split(' ')[0].Split('/');
            if (parts.Length != 3) return false;
            const NumberStyles st = NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
            if (!int.TryParse(parts[0], st, CultureInfo.InvariantCulture, out var m) ||
                !int.TryParse(parts[1], st, CultureInfo.InvariantCulture, out var d) ||
                !int.TryParse(parts[2], st, CultureInfo.InvariantCulture, out var y)) return false;
            if (y < 1 || y > 9999 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return false;
            value = new DateOnly(y, m, d);
            return true;
        }
        var head = s.Length > 10 ? s[..10] : s;
        if (DateOnly.TryParseExact(head, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
        {
            value = iso;
            return true;
        }
        return false;
    }

    /// <summary>Calendar months added, day clipped to the month's last day (cf_engine.add_months).</summary>
    public static DateOnly AddMonths(DateOnly x, int months) => x.AddMonths(months);

    /// <summary>Days from <paramref name="b"/> to <paramref name="a"/> (a − b).</summary>
    public static int Days(DateOnly a, DateOnly b) => a.DayNumber - b.DayNumber;

    /// <summary>Python floor division for ints (rounds toward −∞).</summary>
    public static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    /// <summary>Median as in the reference: middle value, or the mean of the two middle values; null when empty.</summary>
    public static double? Median(IEnumerable<double> values)
    {
        var v = values.ToArray();
        if (v.Length == 0) return null;
        Array.Sort(v);
        int n = v.Length;
        return n % 2 == 1 ? v[n / 2] : (v[n / 2 - 1] + v[n / 2]) / 2;
    }

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Collapses runs of whitespace to one space and trims (Python ' '.join(s.split())).</summary>
    public static string CollapseSpaces(string? s) =>
        string.IsNullOrEmpty(s) ? string.Empty
        : string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
