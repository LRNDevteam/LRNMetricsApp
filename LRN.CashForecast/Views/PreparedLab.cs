using LRN.CashForecast.Source;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Views;

/// <summary>
/// A lab's data standardised under one configuration (design §7 "load cache"): what every forecast,
/// back-test and performance request on the lab starts from. Built once per (lab, data read, config version).
/// </summary>
public sealed class PreparedLab
{
    public required string Lab { get; init; }
    public required LabForecastConfig Config { get; init; }
    /// <summary>Config defaults with the lab's <c>params</c> applied (what-ifs start from these).</summary>
    public required ForecastParams BaseParams { get; init; }
    public required IReadOnlyList<StdClaim> Claims { get; init; }
    public required IReadOnlyDictionary<string, List<StdLine>> Lines { get; init; }
    public required IReadOnlyDictionary<string, int> ClaimIssues { get; init; }
    public required IReadOnlyDictionary<string, int> LineIssues { get; init; }
    public required IReadOnlyList<SourceCheck> Checks { get; init; }
    /// <summary>Configured as_of, else the latest DOS or payment date in the data that is not after today.</summary>
    public required DateOnly DefaultAsOf { get; init; }
    /// <summary>Claims with a DOS or payment date after today: typos, left out of the as-of default.</summary>
    public int FutureDatedClaims { get; init; }
    public required bool AsOfFromData { get; init; }
    public required DateOnly LastDataDate { get; init; }
    public required DateOnly FirstDos { get; init; }
    /// <summary>Performance dimensions the data has values for (reference availableDimensions).</summary>
    public required IReadOnlyList<string> Dimensions { get; init; }

    /// <summary>Standardises raw rows (from <see cref="SourceMapper"/> or a CSV) under <paramref name="cfg"/>.</summary>
    /// <exception cref="InvalidOperationException">The configuration is invalid or no claim could be read.</exception>
    /// <param name="today">Dates after it are ignored for the as-of default (blank = the server's date).</param>
    public static PreparedLab Create(string lab, IEnumerable<IReadOnlyDictionary<string, string?>> claimRows,
        IEnumerable<IReadOnlyDictionary<string, string?>> lineRows, LabForecastConfig cfg, IReadOnlyList<SourceCheck>? checks = null,
        DateOnly? today = null)
    {
        var errors = cfg.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException("The lab's Cash Forecast configuration is not valid: " + string.Join(" ", errors));
        var std = Standardiser.Standardise(claimRows, cfg);
        if (std.Claims.Count == 0) throw new InvalidOperationException("No claims could be read from the lab's data.");
        var lines = Standardiser.StandardiseLines(lineRows, std.Claims);
        var notAfter = today ?? DateOnly.FromDateTime(DateTime.Today);
        var last = ForecastEngine.LastDataDate(std.Claims, notAfter);
        var configured = cfg.AsOfDate();
        var future = ForecastEngine.FutureDated(std.Claims, notAfter);
        var issues = std.Issues;
        if (future > 0 && configured is null)
            issues = new Dictionary<string, int>(std.Issues) { [Standardiser.IssueFutureDated] = future };
        return new PreparedLab
        {
            Lab = lab, Config = cfg, BaseParams = cfg.ResolveParams(), Claims = std.Claims, Lines = lines.Lines,
            ClaimIssues = issues, LineIssues = lines.Issues, Checks = checks ?? [],
            FutureDatedClaims = future,
            DefaultAsOf = configured ?? last, AsOfFromData = configured is null, LastDataDate = last,
            FirstDos = std.Claims.Min(c => c.Dos), Dimensions = AvailableDimensions(std.Claims, lines.Lines),
        };
    }

    public static PreparedLab Create(string lab, SourceLoad load, LabForecastConfig cfg, DateOnly? today = null) =>
        Create(lab, load.ClaimRows, load.LineRows, cfg, load.Checks, today);

    /// <summary>
    /// Reference availableDimensions: a claim dimension is offered when at least one claim has a value
    /// other than "(not set)" and "All"; CPT when there are lines.
    /// </summary>
    public static IReadOnlyList<string> AvailableDimensions(IReadOnlyList<StdClaim> claims, IReadOnlyDictionary<string, List<StdLine>>? lines)
    {
        var get = new (string Dim, Func<StdClaim, string> Value)[]
        {
            ("sales_rep", c => c.SalesRep), ("clinic", c => c.Clinic), ("referring_provider", c => c.ReferringProvider),
            ("payer", c => c.Payer), ("panel", c => c.Panel), ("test_category", c => c.TestCategory),
        };
        var outList = new List<string>();
        foreach (var (dim, value) in get)
            if (claims.Any(c => value(c) is var v && v != NotSet && v != DefaultTestCategory)) outList.Add(dim);
        if (lines is { Count: > 0 }) outList.Add("cpt");
        return outList;
    }
}
