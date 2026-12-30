using System.Text.Json;
using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Loads the developer package's sample data and golden results once for all golden tests.</summary>
public sealed class GoldenFixture
{
    public LabForecastConfig Config { get; }
    public ForecastParams Params { get; }
    public DateOnly AsOf { get; }
    public StandardiseResult Std { get; }
    public LineStandardiseResult Lines { get; }
    public JsonElement Expected { get; }

    public GoldenFixture()
    {
        Config = LabForecastConfig.Parse(File.ReadAllText(Golden.Path("client_config_example.json")));
        Params = Config.ResolveParams();
        AsOf = Config.AsOfDate()!.Value;
        Std = Standardiser.Standardise(CsvTable.ReadFile(Golden.Path("sample_claims.csv")), Config);
        Lines = Standardiser.StandardiseLines(CsvTable.ReadFile(Golden.Path("sample_lines.csv")), Std.Claims);
        Expected = JsonDocument.Parse(File.ReadAllText(Golden.Path("expected_output_sample.json"))).RootElement;
    }
}

[CollectionDefinition("golden")]
public sealed class GoldenCollection : ICollectionFixture<GoldenFixture>;

/// <summary>Collects every mismatch so one failing test reports them all (like test_golden.py).</summary>
internal sealed class Diffs
{
    private readonly List<string> _items = new();

    /// <summary>Money / 2-dp values: within 0.006, as the reference golden test.</summary>
    public void Money(double actual, JsonElement expected, string path) => Near(actual, expected.GetDouble(), 0.006, path);

    /// <summary>Values stored to 6 decimals: within 1e-6 × max(1, |v|), as the reference performance check.</summary>
    public void Six(double? actual, JsonElement expected, string path)
    {
        if (expected.ValueKind == JsonValueKind.Null) { if (actual is not null) _items.Add($"{path}: {actual} vs null"); return; }
        var v = expected.GetDouble();
        if (actual is null) { _items.Add($"{path}: null vs {v}"); return; }
        Near(actual.Value, v, 1e-6 * Math.Max(1, Math.Abs(v)), path);
    }

    public void Near(double actual, double expected, double tol, string path)
    {
        if (Math.Abs(actual - expected) > tol) _items.Add($"{path}: {actual} vs {expected}");
    }

    public void Eq<T>(T actual, T expected, string path)
    {
        if (!EqualityComparer<T>.Default.Equals(actual, expected)) _items.Add($"{path}: '{actual}' vs '{expected}'");
    }

    public void AssertNone()
    {
        if (_items.Count > 0)
            Assert.Fail($"{_items.Count} difference(s):\n" + string.Join("\n", _items.Take(60)));
    }
}
