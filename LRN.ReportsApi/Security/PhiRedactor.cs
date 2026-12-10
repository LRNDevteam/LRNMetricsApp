using System.Text.RegularExpressions;

namespace LRN.ReportsApi.Security;

/// <summary>
/// Strips row values out of text before it reaches a log file, an issue file or a Teams alert
/// (HIPAA checklist CC-18 / API-09: "log IDs only, never row values").
///
/// <para>
/// Same rules as LRN.MasterFileProcessorWorker's PhiRedactor. The API never logs a row on purpose;
/// the leak is exception text. SqlClient and the .NET parsers quote the offending value when it will
/// not convert or fit - <c>Conversion failed when converting the nvarchar value 'SMITH, JOHN'</c>,
/// <c>The duplicate key value is (A123, 01/02/1960)</c> - and that text went unchanged into the
/// Denial Workflow issue files and Teams.
/// </para>
/// <para>
/// Only values are removed. Column and table names, error numbers and stack frames stay, because
/// they are what someone fixing the fault needs and none of them identifies a patient.
/// </para>
/// </summary>
public static class PhiRedactor
{
    public const string Placeholder = "[REDACTED]";

    private const string Quoted = @"'.*?'(?=[\s.,;:)\]]|$)";
    private const string DoubleQuoted = "\".*?\"(?=[\\s.,;:)\\]]|$)";

    private static readonly (Regex Pattern, string Replacement)[] Rules =
    {
        (new Regex(@"(?i)\b(value|string)(\s*:)?\s*" + Quoted, RegexOptions.Compiled),
            "$1$2 '" + Placeholder + "'"),
        (new Regex(@"(?i)\b(value|string)(\s*:)?\s*" + DoubleQuoted, RegexOptions.Compiled),
            "$1$2 \"" + Placeholder + "\""),
        (new Regex(@"(?i)(duplicate key value is\s*)\(.*?\)(?=[\s.,;]|$)", RegexOptions.Compiled),
            "$1(" + Placeholder + ")"),
        (new Regex(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled), Placeholder)
    };

    /// <summary>The text with every quoted row value replaced. Null stays null.</summary>
    public static string? Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        foreach (var (pattern, replacement) in Rules)
            text = pattern.Replace(text, replacement);

        return text;
    }

    /// <summary><see cref="Exception.ToString"/> with every message scrubbed.</summary>
    public static string ScrubException(Exception ex) => Scrub(ex.ToString())!;

    /// <summary>
    /// The same exception for a sink that renders the exception object itself (ILogger): its
    /// <see cref="Exception.Message"/> and <see cref="Exception.ToString"/> are scrubbed.
    /// </summary>
    public static Exception? Wrap(Exception? ex) =>
        ex is null or RedactedException ? ex : new RedactedException(ex);

    /// <summary>
    /// A query string with every value replaced and the keys kept: <c>?labId=[REDACTED]&amp;claimId=[REDACTED]</c>.
    /// Search terms, claim ids and names reach the API in query strings; a log needs to know which
    /// parameters were sent, never their values.
    /// </summary>
    public static string RedactQueryValues(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return string.Empty;

        var trimmed = query.TrimStart('?');
        if (trimmed.Length == 0) return string.Empty;

        var parts = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                var eq = p.IndexOf('=');
                return eq < 0 ? p : p[..eq] + "=" + Placeholder;
            });

        return "?" + string.Join("&", parts);
    }

    /// <summary>A URL with its query values redacted (keys kept) and any fragment dropped.</summary>
    public static string RedactUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        var hash = url.IndexOf('#');
        if (hash >= 0) url = url[..hash];

        var q = url.IndexOf('?');
        return q < 0 ? url : url[..q] + RedactQueryValues(url[q..]);
    }

    private sealed class RedactedException : Exception
    {
        private readonly string _text;

        public RedactedException(Exception inner) : base(Scrub(inner.Message))
        {
            _text = ScrubException(inner);
            HResult = inner.HResult;
        }

        public override string ToString() => _text;
    }
}
