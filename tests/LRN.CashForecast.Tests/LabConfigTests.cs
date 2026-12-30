using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 6: the LRN config keys and the validation run before a config is saved.</summary>
public class LabConfigTests
{
    [Fact]
    public void SampleConfigIsValid()
    {
        var cfg = LabForecastConfig.Parse(File.ReadAllText(Golden.Path("client_config_example.json")));
        Assert.Empty(cfg.Validate());
    }

    [Fact]
    public void EmptyAndSeedConfigsAreValid()
    {
        Assert.Empty(new LabForecastConfig().Validate());
        Assert.Empty(LabForecastConfig.Parse("""
            { "client": "PCRLabsofAmerica", "as_of": "", "status_map": {}, "work_status_map": {}, "payer_type_map": {},
              "payer_alias": {}, "params": {}, "test_category_map": {}, "denial_code_work_status": {} }
            """).Validate());
    }

    [Fact]
    public void LrnKeysRoundTrip()
    {
        var cfg = LabForecastConfig.Parse("""
            { "test_category_map": { "Wound Panel": "Wound" }, "denial_code_work_status": { "CO-29": "HARD_DENIAL", "PR-1": "PATIENT_RESP" } }
            """);
        var back = LabForecastConfig.Parse(cfg.ToJson());
        Assert.Equal("Wound", back.TestCategoryMap["Wound Panel"]);
        Assert.Equal("HARD_DENIAL", back.DenialCodeWorkStatus["CO-29"]);
        Assert.Equal("PATIENT_RESP", back.DenialCodeWorkStatus["PR-1"]);
        Assert.Contains("\"test_category_map\"", cfg.ToJson());
        Assert.Contains("\"denial_code_work_status\"", cfg.ToJson());
    }

    [Fact]
    public void NullMapsBecomeEmpty()
    {
        var cfg = LabForecastConfig.Parse("""{ "status_map": null, "params": null, "denial_code_work_status": null }""");
        Assert.NotNull(cfg.StatusMap);
        Assert.NotNull(cfg.Params);
        Assert.NotNull(cfg.DenialCodeWorkStatus);
        Assert.Empty(cfg.Validate());
    }

    [Fact]
    public void ExtraKeysDoNotChangeTheForecast()
    {
        // The engine must read a config with the LRN keys exactly as it reads the same config without them.
        var plain = LabForecastConfig.Parse(File.ReadAllText(Golden.Path("client_config_example.json")));
        var withLrn = LabForecastConfig.Parse(plain.ToJson());
        withLrn.TestCategoryMap["Anything"] = "X";
        withLrn.DenialCodeWorkStatus["CO-29"] = "HARD_DENIAL";
        var rows = CsvTable.ReadFile(Golden.Path("sample_claims.csv"));
        var a = Standardiser.Standardise(rows, plain);
        var b = Standardiser.Standardise(rows, withLrn);
        Assert.Equal(a.Claims.Count, b.Claims.Count);
        Assert.Equal(a.Issues, b.Issues);
        Assert.Equal(plain.ResolveParams(), withLrn.ResolveParams());
    }

    [Theory]
    [InlineData("""{ "as_of": "not a date" }""", "as_of")]
    [InlineData("""{ "status_map": { "Paid": "paid" } }""", "status_map: 'Paid' → 'paid'")]
    [InlineData("""{ "status_map": { "Paid": "SETTLED" } }""", "status_map: 'Paid' → 'SETTLED'")]
    [InlineData("""{ "work_status_map": { "Appeal": "APPEALING" } }""", "work_status_map")]
    [InlineData("""{ "payer_type_map": { "Aetna": "INSURANCE" } }""", "payer_type_map")]
    [InlineData("""{ "denial_code_work_status": { "CO-29": "DENIED" } }""", "denial_code_work_status")]
    [InlineData("""{ "status_map": { "Paid": "PAID", "PAID": "PAID" } }""", "more than once")]
    [InlineData("""{ "status_map": { " Paid": "PAID" } }""", "leading or trailing spaces")]
    [InlineData("""{ "status_map": { "": "PAID" } }""", "blank key")]
    [InlineData("""{ "payer_alias": { "BCBS": "" } }""", "has no value")]
    [InlineData("""{ "params": { "horizon_weks": 13 } }""", "unknown parameter 'horizon_weks'")]
    [InlineData("""{ "params": { "horizon_weeks": "thirteen" } }""", "params:")]
    [InlineData("""{ "params": { "history_start": "2024-13-45" } }""", "params:")]
    public void InvalidConfigsAreReported(string json, string expected)
    {
        var errors = LabForecastConfig.Parse(json).Validate();
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void ValidMappingsPass()
    {
        var cfg = LabForecastConfig.Parse("""
            {
              "as_of": "2026-12-01",
              "status_map": { "Paid": "PAID", "Partially Paid": "PARTIAL_PAID", "Written Off": "ADJUSTED" },
              "work_status_map": { "ARWB:Appeals": "DENIAL_WORKING", "DENIAL:Non-Collectible": "HARD_DENIAL" },
              "payer_type_map": { "Self Pay": "self_pay", "Client": "client_bill" },
              "payer_alias": { "BCBS TX": "Blue Cross Blue Shield of Texas" },
              "params": { "horizon_weeks": 13, "history_start": "2025-01-01", "denial_working_share": 0.4 },
              "test_category_map": { "Wound Panel": "Wound" },
              "denial_code_work_status": { "PR-1": "PATIENT_RESP", "CO-29": "HARD_DENIAL" }
            }
            """);
        Assert.Empty(cfg.Validate());
    }
}
