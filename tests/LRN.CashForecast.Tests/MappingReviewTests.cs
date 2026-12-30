using LRN.CashForecast;
using LRN.CashForecast.Source;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 8: the config screen's review and its suggestions.</summary>
public class MappingReviewTests
{
    private static readonly IReadOnlyDictionary<string, decimal> Fees = new Dictionary<string, decimal> { ["87798"] = 35.09m };

    private static SourceClaim Claim(string id, string status = "No Response", string? payerType = "", string? queue = null,
        string? denial = null, string? panelType = "Molecular", string? panel = "UTI Panel", string payer = "Medicare") => new()
    {
        ClaimId = id, PayerName = payer, PayerType = payerType, DateOfService = "2026-10-02", FirstBilledDate = "2026-10-06",
        ClaimStatus = status, InsurancePayment = "0", PanelType = panelType, PanelName = panel, DenialCode = denial, ArwbQueue = queue,
    };

    private static MappingReviewResult Review(LabForecastConfig cfg, params SourceClaim[] claims) =>
        MappingReview.Build(SourceMapper.Map(claims, claims.Select(c => new SourceLine { ClaimId = c.ClaimId, CptCode = "87798", Units = "1" }), Fees, cfg, true), cfg);

    private static MappingSection S(MappingReviewResult r, string key) => r.Sections.Single(s => s.Key == key);
    private static MappingRow Row(MappingReviewResult r, string key, string raw) => S(r, key).Rows.Single(x => x.RawValue == raw);

    [Fact]
    public void Status_rows_follow_the_standardiser()
    {
        var cfg = LabForecastConfig.Parse("""{ "status_map": { "fully paid": "PAID", "Old Status": "ADJUSTED" } }""");
        var r = Review(cfg, Claim("1", "Fully Paid"), Claim("2", "Fully Paid"), Claim("3", "OPEN"), Claim("4", "Weird"), Claim("5", ""));
        Assert.Equal((MappingState.Mapped, "PAID"), (Row(r, "status_map", "Fully Paid").State, Row(r, "status_map", "Fully Paid").Effective));
        Assert.Equal(2, Row(r, "status_map", "Fully Paid").Claims);
        Assert.Contains("fully paid", Row(r, "status_map", "Fully Paid").Note);
        Assert.Equal(MappingState.Standard, Row(r, "status_map", "OPEN").State);
        Assert.Equal((MappingState.Unmapped, "OPEN"), (Row(r, "status_map", "Weird").State, Row(r, "status_map", "Weird").Effective));
        Assert.Null(Row(r, "status_map", CashForecastConstants.NotSet).MapKey);                    // blank cannot be mapped
        Assert.Equal(MappingState.NotInData, Row(r, "status_map", "Old Status").State);
        // The screen's unmapped count is the engine's.
        Assert.Equal(2, S(r, "status_map").UnmappedClaims);
        Assert.Equal(2, r.ClaimIssues[Standardiser.IssueUnmappedStatus]);
    }

    [Fact]
    public void Queues_payer_types_denials_and_panels()
    {
        var cfg = LabForecastConfig.Parse("""
            { "status_map": { "No Response": "OPEN" },
              "work_status_map": { "ARWB:denied_collectible": "DENIAL_WORKING" },
              "payer_type_map": { "Self Pay": "self_pay", "Acme Lab Client": "client_bill" },
              "denial_code_work_status": { "204": "HARD_DENIAL", "PR-1": "PATIENT_RESP", "CO-50": "HARD_DENIAL" },
              "test_category_map": { "Wound Panel": "Wound" } }
            """);
        var r = Review(cfg,
            Claim("1", queue: "denied_collectible"), Claim("2", queue: "patientar"),
            Claim("3", payerType: "Self Pay"), Claim("4", payerType: "Commercial"), Claim("5", payerType: "client_bill"),
            Claim("6", payerType: "Commercial", payer: "Acme Lab Client"),
            Claim("7", denial: "CO 204"), Claim("8", denial: "PR1"), Claim("9", denial: "CO 97"),
            Claim("10", panelType: "", panel: "Wound Panel"), Claim("11", panelType: "", panel: "Allergy Panel"));

        Assert.Equal(MappingState.Mapped, Row(r, "work_status_map", "ARWB:denied_collectible").State);
        Assert.Equal((MappingState.Unmapped, "NONE"), (Row(r, "work_status_map", "ARWB:patientar").State, Row(r, "work_status_map", "ARWB:patientar").Effective));

        Assert.Equal(MappingState.Mapped, Row(r, "payer_type_map", "Self Pay").State);
        Assert.Equal(MappingState.Unmapped, Row(r, "payer_type_map", "Commercial").State);
        Assert.Equal(MappingState.Standard, Row(r, "payer_type_map", "client_bill").State);
        Assert.Equal(1, Row(r, "payer_type_map", "Acme Lab Client").Claims);                       // payer-name key
        Assert.Equal(MappingState.Standard, Row(r, "payer_type_map", CashForecastConstants.NotSet).State);

        Assert.Contains("any group", Row(r, "denial_code_work_status", "CO-204").Note);
        Assert.Equal("PATIENT_RESP", Row(r, "denial_code_work_status", "PR-1").Effective);
        Assert.Equal((MappingState.Unmapped, "DENIAL_WORKING"), (Row(r, "denial_code_work_status", "CO-97").State, Row(r, "denial_code_work_status", "CO-97").Effective));
        Assert.Equal(MappingState.NotInData, Row(r, "denial_code_work_status", "CO-50").State);

        Assert.Equal("Wound", Row(r, "test_category_map", "Wound Panel").Effective);
        Assert.Equal((MappingState.Unmapped, "All"), (Row(r, "test_category_map", "Allergy Panel").State, Row(r, "test_category_map", "Allergy Panel").Effective));
        Assert.Contains("Molecular", S(r, "test_category_map").Suggestions);

        // Onboarding gate = the engine's counts: ARWB:patientar + Commercial on claim 4 only (claim 6's payer name is mapped),
        // although the Commercial row lists both claims.
        Assert.Equal(2, Row(r, "payer_type_map", "Commercial").Claims);
        Assert.Equal(1, r.ClaimIssues[Standardiser.IssueUnknownPayerType]);
        Assert.Equal(2, r.UnmappedTotal);
    }

    [Fact]
    public void Preview_needs_a_valid_config()
    {
        var bad = Review(LabForecastConfig.Parse("""{ "status_map": { "x": "paid" } }"""), Claim("1"));
        Assert.Null(bad.Preview);
        Assert.NotNull(bad.PreviewError);
        Assert.NotEmpty(bad.ConfigErrors);

        var ok = Review(new LabForecastConfig(), Claim("1"));
        Assert.NotNull(ok.Preview);
        Assert.True(ok.Preview!.AsOfFromData);
        Assert.Equal(new DateOnly(2026, 10, 2), ok.Preview.AsOf);
    }

    [Fact]
    public void Suggestions_fill_only_unmapped_rows()
    {
        var cfg = LabForecastConfig.Parse("""{ "status_map": { "Fully Paid": "PAID" }, "work_status_map": { "ARWB:closed_paid": "ON_HOLD" } }""");
        var r = Review(cfg,
            Claim("1", "Fully Paid"), Claim("2", "Partially Paid"), Claim("3", "Fully Denied"), Claim("4", "Mystery"),
            Claim("5", queue: "closed_paid"), Claim("6", queue: "denied_noncollectible"), Claim("7", queue: "custom_queue"),
            Claim("8", payerType: "Self Pay"), Claim("9", payerType: "Commercial"),
            Claim("10", denial: "PR 2"), Claim("11", denial: "CO 204"), Claim("12", denial: "CO 97"));
        var s = MappingSuggestions.For(r, ["CO-204", "N/A"]);

        Assert.False(s["status_map"].ContainsKey("Fully Paid"));                 // already mapped: untouched
        Assert.Equal("PARTIAL_PAID", s["status_map"]["Partially Paid"]);
        Assert.Equal("OPEN", s["status_map"]["Fully Denied"]);
        Assert.False(s["status_map"].ContainsKey("Mystery"));
        Assert.False(s["work_status_map"].ContainsKey("ARWB:closed_paid"));      // mapped (even if oddly): untouched
        Assert.Equal("HARD_DENIAL", s["work_status_map"]["ARWB:denied_noncollectible"]);
        Assert.False(s["work_status_map"].ContainsKey("ARWB:custom_queue"));
        Assert.Equal("self_pay", s["payer_type_map"]["Self Pay"]);
        Assert.Equal("insurance", s["payer_type_map"]["Commercial"]);
        Assert.Equal("PATIENT_RESP", s["denial_code_work_status"]["PR-2"]);
        Assert.Equal("HARD_DENIAL", s["denial_code_work_status"]["CO-204"]);
        Assert.False(s["denial_code_work_status"].ContainsKey("CO-97"));
    }

    [Theory]
    [InlineData("Fully Paid", "PAID")]
    [InlineData("Paid", "PAID")]
    [InlineData("Partially Paid", "PARTIAL_PAID")]
    [InlineData("Denied - Closed", "ADJUSTED")]
    [InlineData("Written Off", "ADJUSTED")]
    [InlineData("Patient Responsibility", "PATIENT_RESP")]
    [InlineData("No Response", "OPEN")]
    [InlineData("Fully Denied", "OPEN")]
    [InlineData("Unpaid", "OPEN")]
    [InlineData("Banana", null)]
    public void Status_keywords(string raw, string? expected) => Assert.Equal(expected, MappingSuggestions.Status(raw));

    [Fact]
    public void Every_suggested_value_is_valid()
    {
        foreach (var v in MappingSuggestions.ArwbQueues.Values) Assert.Contains(v, CashForecastConstants.WorkStatuses);
        foreach (var raw in new[] { "Fully Paid", "Partially Paid", "Written Off", "Patient", "No Response" })
            Assert.Contains(MappingSuggestions.Status(raw)!, CashForecastConstants.Statuses);
        foreach (var raw in new[] { "Self Pay", "Client Bill", "Medicare" })
            Assert.Contains(MappingSuggestions.PayerType(raw), CashForecastConstants.PayerTypes);
        Assert.Equal(ForecastParams.Names.OrderBy(n => n), ForecastParams.Descriptions.Keys.OrderBy(n => n));
    }

    [Fact]
    public void Golden_sample_review_has_no_unmapped_values_and_previews_the_spec_total()
    {
        // The golden config maps every status and worklist value of the sample: the onboarding gate is 0.
        var cfg = LabForecastConfig.Parse(File.ReadAllText(Golden.Path("client_config_example.json")));
        var claims = CsvTable.ReadFile(Golden.Path("sample_claims.csv")).Select(r => new SourceClaim
        {
            ClaimId = r["claim_id"], PayerName = r["payer"], PayerType = r["payer_type"], DateOfService = r["dos"],
            FirstBilledDate = r["submitted_date"], ClaimStatus = r["status"], InsurancePayment = r["ins_paid"], CheckDate = r["payment_date"],
            PanelType = r["test_category"], PanelName = r["panel"], ArwbQueue = string.IsNullOrEmpty(r["work_status"]) ? null : r["work_status"],
        }).ToList();
        foreach (var (k, v) in cfg.WorkStatusMap.ToList()) cfg.WorkStatusMap[SourceMapper.ArwbPrefix + k] = v;
        cfg.ExpectedAmountMethod = LabForecastConfig.ExpectedFeeSchedule;   // the sample's expected amounts are fee-schedule prices
        var fees = new Dictionary<string, decimal>();
        var lines = new List<SourceLine>();
        foreach (var l in CsvTable.ReadFile(Golden.Path("sample_lines.csv")))
        {
            double u = double.Parse(l["units"]!), e = double.Parse(l["expected_amount"]!);
            var cpt = e == 0 ? l["cpt"] + "-NOFEE" : l["cpt"]!;
            if (e != 0) fees[cpt] = decimal.Round((decimal)(e / u), 2);
            lines.Add(new SourceLine { ClaimId = l["claim_id"], CptCode = cpt, Units = l["units"], InsurancePayment = l["paid_amount"] });
        }

        var r = MappingReview.Build(SourceMapper.Map(claims, lines, fees, cfg, true), cfg);
        Assert.Equal(0, r.UnmappedTotal);
        Assert.Empty(r.ConfigErrors);
        Assert.Equal(128201.63, r.Preview!.Total13w, 2);
        Assert.Equal(1878, r.Preview.ClaimsInForecast);
        Assert.Equal(306, r.Preview.PaidWithoutPaymentDate);
        Assert.Equal("Medicaid Managed Care C", Assert.Single(r.Preview.NonPayingPayers).Payer);
    }
}
