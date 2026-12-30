using System.Text;

namespace LRN.CashForecast;

/// <summary>
/// Minimal RFC 4180 CSV reader (quoted fields, doubled quotes, embedded newlines) returning one
/// dictionary per data row keyed by the header, like Python's csv.DictReader. A leading UTF-8 BOM is
/// skipped; short rows yield null for the missing columns; blank lines are skipped.
/// </summary>
public static class CsvTable
{
    public static List<Dictionary<string, string?>> ReadFile(string path) =>
        Parse(File.ReadAllText(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)));

    public static List<Dictionary<string, string?>> Parse(string text)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var records = ParseRecords(text);
        var result = new List<Dictionary<string, string?>>();
        if (records.Count == 0) return result;
        var header = records[0];
        for (int i = 1; i < records.Count; i++)
        {
            var rec = records[i];
            var row = new Dictionary<string, string?>(header.Count, StringComparer.Ordinal);
            for (int c = 0; c < header.Count; c++) row[header[c]] = c < rec.Count ? rec[c] : null;
            result.Add(row);
        }
        return result;
    }

    private static List<List<string>> ParseRecords(string text)
    {
        var records = new List<List<string>>();
        var field = new StringBuilder();
        var rec = new List<string>();
        bool inQuotes = false, any = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"': inQuotes = true; any = true; break;
                case ',': rec.Add(field.ToString()); field.Clear(); any = true; break;
                case '\r': break;
                case '\n':
                    if (any || field.Length > 0) { rec.Add(field.ToString()); records.Add(rec); }
                    rec = new List<string>(); field.Clear(); any = false;
                    break;
                default: field.Append(ch); any = true; break;
            }
        }
        if (any || field.Length > 0) { rec.Add(field.ToString()); records.Add(rec); }
        return records;
    }
}
