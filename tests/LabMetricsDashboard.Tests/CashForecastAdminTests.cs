using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Services.CashForecast;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>Admin &gt; Forecasting Summary: the payer-group search, the snapshot the forecast prices with, the settings tab.</summary>
public class CashForecastAdminTests
{
    private static readonly DateTime T = new(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);

    private static PayerGroupSummary G(int id, string name, bool system = false, bool active = true, params string[] phrases) =>
        new(id, name, null, id * 10, system, active, 0, 0, 0, phrases);

    private static PayerGroupMemberRow M(string name, int group, string source = "Seed", bool confirmed = false, string? phrase = null) =>
        new(PayerGroupMap.Key(name), name, group, source, phrase, confirmed, null, T, T, null);

    private static PayerGroupSnapshot Snapshot(params PayerGroupMemberRow[] extra)
    {
        var groups = new[]
        {
            G(1, "Aetna", false, true, "AETNA", "MERITAIN", "COVENTRY"),
            G(2, "Blue Cross Blue Shield", false, true, "BLUE CROSS", "BLUE SHIELD", "BCBS", "ANTHEM"),
            G(3, "Medicare", false, true, "MEDICARE"),
            G(9, PayerGroupMap.OtherPayers, true),
        };
        var members = new List<PayerGroupMemberRow>
        {
            M("Aetna", 1, phrase: "AETNA"), M("Aetna FL", 1, phrase: "AETNA"), M("Aetna NY", 1, phrase: "AETNA"),
            M("Meritain Health", 1, phrase: "MERITAIN"),
            M("BCBS of Texas", 2, phrase: "BCBS"), M("Blue Cross Blue Shield of Texas", 2, phrase: "BLUE CROSS"),
            M("Anthem Blue Cross", 2, phrase: "BLUE CROSS"), M("Florida Blue", 2, "Admin", true),
            M("Blue Shield of Calif", 9),          // not yet in BCBS: the search still suggests it through the group's rule
            M("Medicare Part B", 3, phrase: "MEDICARE"), M("Acme Health Plan", 9),
        };
        members.AddRange(extra);
        return new PayerGroupSnapshot(groups, members);
    }

    // ------------------------------------------------------------------ search

    [Fact]
    public void Bcbs_suggests_every_blue_cross_spelling_through_the_groups_rules()
    {
        var found = PayerGroupSearch.Find(Snapshot(), "BCBS").Select(s => s.PayerName).ToList();
        Assert.Equal("BCBS of Texas", found[0]);                          // name matches come first
        Assert.Contains("Blue Cross Blue Shield of Texas", found);
        Assert.Contains("Anthem Blue Cross", found);
        Assert.Contains("Blue Shield of Calif", found);                    // in Other Payers, found by the rule "BLUE SHIELD"
        Assert.Contains("Florida Blue", found);                            // in the group (moved there by an admin)
        Assert.DoesNotContain("Aetna", found);
        Assert.DoesNotContain("Acme Health Plan", found);
    }

    [Fact]
    public void Aetna_suggests_every_aetna_variation()
    {
        var found = PayerGroupSearch.Find(Snapshot(), "aetna").ToList();
        Assert.Equal(new[] { "Aetna", "Aetna FL", "Aetna NY" }, found.Where(s => s.Reason == "name").Select(s => s.PayerName));
        Assert.Contains(found, s => s.PayerName == "Meritain Health" && s.Reason.Contains("MERITAIN"));
        Assert.DoesNotContain(found, s => s.PayerName.Contains("Blue"));
    }

    [Theory]
    [InlineData("Blue Cross of Texas", "Blue Cross Blue Shield of Texas")]   // a phrase inside the text names the group
    [InlineData("tex", "BCBS of Texas")]                                     // a word starting with the text
    public void Search_by_part_of_a_name(string q, string expected) =>
        Assert.Contains(PayerGroupSearch.Find(Snapshot(), q), s => s.PayerName == expected);

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("  - ")]
    public void Search_needs_two_characters(string q) => Assert.Empty(PayerGroupSearch.Find(Snapshot(), q));

    [Fact]
    public void Search_does_not_name_other_payers_and_respects_the_limit()
    {
        Assert.Empty(PayerGroupSearch.Find(Snapshot(), "Other Payers").Where(s => s.Reason.StartsWith("in ")));
        Assert.Equal(2, PayerGroupSearch.Find(Snapshot(), "BCBS", limit: 2).Count);
    }

    // ------------------------------------------------------------------ snapshot

    [Fact]
    public void Snapshot_counts_new_and_unchecked_payers_per_group()
    {
        var s = Snapshot(M("Aetna Better Health of NJ", 1, "Auto", phrase: "AETNA"), M("Brand New Plan", 9, "Auto"));
        Assert.Equal(2, s.NewPayers);                                              // Auto and not confirmed; Seed rows are not "new"
        var aetna = s.Groups.Single(g => g.Name == "Aetna");
        Assert.Equal((5, 5, 1), (aetna.Payers, aetna.ToConfirm, aetna.NewPayers));
        Assert.Equal(1, s.Groups.Single(g => g.Name == "Blue Cross Blue Shield").Payers - s.Groups.Single(g => g.Name == "Blue Cross Blue Shield").ToConfirm);
    }

    [Fact]
    public void Map_version_changes_when_a_payer_moves_and_inactive_groups_fall_to_other_payers()
    {
        var a = Snapshot();
        var moved = Snapshot(M("Blue Shield of Calif", 2, "Admin", true));        // later row wins in the map
        Assert.Equal("Blue Cross Blue Shield", a.Map.GroupOf("BCBS OF TEXAS"));
        Assert.Equal(PayerGroupMap.OtherPayers, a.Map.GroupOf("Some Unknown Payer"));
        Assert.Equal(a.Version, Snapshot().Version);                              // same grouping, same version
        Assert.NotEqual(a.Version, moved.Version);

        var inactive = new PayerGroupSnapshot(a.Groups.Select(g => g.Name == "Medicare" ? g with { IsActive = false } : g).ToList(), a.Members);
        Assert.Equal(PayerGroupMap.OtherPayers, inactive.Map.GroupOf("Medicare Part B"));
        Assert.NotEqual(a.Version, inactive.Version);
    }

    [Fact]
    public void Payer_keys_are_checked_before_any_sql()
    {
        Assert.Equal(new[] { "AETNA" }, SqlCashForecastPayerGroupRepository.CheckKeys(new[] { " AETNA ", "AETNA", "", null! }));
        Assert.Throws<PayerGroupException>(() => SqlCashForecastPayerGroupRepository.CheckKeys(
            Enumerable.Range(0, SqlCashForecastPayerGroupRepository.MaxKeys + 1).Select(i => "P" + i).ToList()));
        Assert.Throws<PayerGroupException>(() => SqlCashForecastPayerGroupRepository.CheckKeys(new[] { new string('A', 401) }));
    }

    // ------------------------------------------------------------------ the forecast uses the groups

    private sealed class FakeGroups(PayerGroupSnapshot snapshot) : ICashForecastPayerGroupSource
    {
        public int Reads { get; private set; }
        public Task<PayerGroupSnapshot> GetAsync(CancellationToken ct) { Reads++; return Task.FromResult(snapshot); }
        public void Invalidate() { }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("historical_mode")]
    [InlineData("fee_schedule")]
    [InlineData("group_panel_mode")]
    public async Task Only_payer_group_mode_reads_the_groups(string? method)
    {
        var fake = new FakeGroups(Snapshot());
        Assert.Null(await CashForecastService.PayerGroupsForAsync(new LabForecastConfig { ExpectedAmountMethod = method }, fake, default));
        Assert.Equal(0, fake.Reads);
    }

    [Fact]
    public async Task Payer_group_mode_prices_with_the_saved_groups()
    {
        var cfg = new LabForecastConfig
        {
            AsOf = "2026-12-01", ExpectedAmountMethod = LabForecastConfig.ExpectedPayerGroupMode, MinPayments = 3,
            StatusMap = new() { ["Open"] = "OPEN", ["Paid"] = "PAID" },
        };
        var groups = await CashForecastService.PayerGroupsForAsync(cfg, new FakeGroups(Snapshot()), default);
        Assert.NotNull(groups);

        var claims = new List<SourceClaim>();
        var lines = new List<SourceLine>();
        void Add(string id, string payer, string status, string paid)
        {
            claims.Add(new SourceClaim { ClaimId = id, PayerName = payer, PayerType = "", DateOfService = "2026-11-01", FirstBilledDate = "2026-11-01",
                ClaimStatus = status, InsurancePayment = "0", PanelName = "UTI", PanelType = "Molecular" });
            lines.Add(new SourceLine { ClaimId = id, CptCode = "87798", Units = "1", InsurancePayment = paid, ChargeAmount = "200", PaymentPostedDate = "2026-11-20" });
        }
        Add("P1", "BCBS of Texas", "Paid", "80");
        Add("P2", "Anthem Blue Cross", "Paid", "80");
        Add("P3", "Blue Cross Blue Shield of Texas", "Paid", "80");
        Add("OPEN", "Florida Blue", "Open", "");
        var data = new CashForecastSourceData("TEST", claims, lines, new Dictionary<string, decimal>(), false, T, 0);

        var open = data.Map(cfg, groups).ClaimRows.Single(r => r["claim_id"] == "OPEN");
        Assert.Equal("Blue Cross Blue Shield", open["payer_group"]);
        Assert.Equal(80, double.Parse(open["expected_amount"]!, CultureInfo.InvariantCulture));

        // Without the groups every payer is Other Payers: still 3 payments, so the same amount, but under Other Payers.
        Assert.Equal(PayerGroupMap.OtherPayers, data.Map(cfg).ClaimRows.Single(r => r["claim_id"] == "OPEN")["payer_group"]);
        Assert.Equal(new[] { "Anthem Blue Cross", "BCBS of Texas", "Blue Cross Blue Shield of Texas", "Florida Blue" }, data.PayerNames().OrderBy(n => n));
    }

    // ------------------------------------------------------------------ settings tab

    private static LabForecastConfig Pnc() => LabForecastConfig.Parse("""
        { "client": "PNC", "status_map": { "Open": "OPEN" }, "payer_type_map": { "Self Pay": "self_pay" },
          "params": { "group_count": "history" }, "expected_amount_method": "group_panel_mode", "lookback_months": 9,
          "write_off_by_reason": true, "not_credentialed_payers": [ "Carelon Behavioral Health" ],
          "work_status_rules": [ { "field": "status", "match": "contains", "value": "Hold", "work_status": "ON_HOLD" } ] }
        """);

    [Fact]
    public void Settings_read_from_the_config()
    {
        var s = CashForecastSettings.From(Pnc());
        Assert.Equal(("group_panel_mode", 9, true, null as int?), (s.Method, s.LookbackMonths, s.WriteOffByReason, s.LookbackWeeks));
        Assert.Empty(s.WriteOffStatuses);
        Assert.Equal("historical_mode", CashForecastSettings.From(new LabForecastConfig()).Method);
    }

    [Fact]
    public void Saving_settings_changes_only_the_tabs_keys()
    {
        var before = Pnc();
        var after = CashForecastSettings.Apply(before, new CashForecastSettingsRequest
        {
            Method = " Payer_Group_Mode ", LookbackDate = "ingested", LookbackWeeks = 13, MinPayments = 25, LookbackMonths = null,
            WriteOffStatuses = ["Paid (Written Off)", " paid (written off) ", "", "Written Off"], WriteOffByReason = false,
        });

        Assert.Equal("payer_group_mode", after.ExpectedAmountMethod);
        Assert.Equal(("ingested", 13, 25, null as int?, null as bool?), (after.LookbackDate, after.LookbackWeeks, after.MinPayments, after.LookbackMonths, after.WriteOffByReason));
        Assert.Equal(new[] { "Paid (Written Off)", "Written Off" }, after.WriteOffStatuses);
        Assert.Empty(after.Validate());

        // Everything else is the stored config's, and the original is not changed.
        Assert.Equal(before.StatusMap, after.StatusMap);
        Assert.Equal(before.NotCredentialedPayers, after.NotCredentialedPayers);
        Assert.Single(after.WorkStatusRules!);
        Assert.Equal("history", after.Params["group_count"].GetString());
        Assert.Equal("group_panel_mode", before.ExpectedAmountMethod);
        Assert.Equal(9, before.LookbackMonths);
    }

    [Fact]
    public void Default_values_are_left_out_of_the_json()
    {
        var after = CashForecastSettings.Apply(Pnc(), new CashForecastSettingsRequest { Method = "group_panel_mode", LookbackDate = "dos" });
        var json = after.ToJson();
        Assert.DoesNotContain("lookback_date", json);
        Assert.DoesNotContain("write_off_statuses", json);
        Assert.DoesNotContain("write_off_by_reason", json);
        Assert.DoesNotContain("lookback_months", json);          // blank = the default 9
        Assert.Equal(9, after.LookbackMonthsOrDefault);
    }

    [Theory]
    [InlineData(0, null, null, "lookback_weeks")]
    [InlineData(null, 0, null, "min_payments")]
    [InlineData(null, null, "received", "received")]
    public void Invalid_settings_are_refused_by_the_configs_validation(int? weeks, int? min, string? date, string expected)
    {
        var after = CashForecastSettings.Apply(Pnc(), new CashForecastSettingsRequest { Method = "payer_group_mode", LookbackWeeks = weeks, MinPayments = min, LookbackDate = date });
        Assert.Contains(after.Validate(), e => e.Contains(expected));
    }

    [Fact]
    public void Status_values_are_counted_per_column()
    {
        var data = new CashForecastSourceData("TEST",
            [
                new SourceClaim { ClaimId = "1", Status = "Paid (Written Off)", ClaimStatus = "Paid", WriteOffReason = "Timely filing" },
                new SourceClaim { ClaimId = "2", Status = "paid (written off) ", ClaimStatus = "Paid" },
                new SourceClaim { ClaimId = "3", Status = "Open", ClaimStatus = "Denied" },
                new SourceClaim { ClaimId = "4", Status = " ", ClaimStatus = null },
            ],
            [new SourceLine { ClaimId = "1", Status = "Written Off" }, new SourceLine { ClaimId = "1", Status = "Written Off" }],
            new Dictionary<string, decimal>(), false, T, 0);
        var v = CashForecastSettings.StatusValues(data);
        Assert.Equal(new[] { "Status", "Status", "Claim status", "Claim status", "Line status" }, v.Select(x => x.Field));
        Assert.Equal(("Paid (Written Off)", 2, 1), (v[0].Value, v[0].Count, v[0].WithReason));
        Assert.Equal(("Written Off", 2), (v[4].Value, v[4].Count));
    }

    // ------------------------------------------------------------------ access

    [Fact]
    public void Screen_is_for_full_admins_only()
    {
        var attr = typeof(CashForecastAdminController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(MenuAccessFilter.FullAdminPolicy, attr!.Policy);
        Assert.DoesNotContain(typeof(CashForecastAdminController).GetMethods(), m => m.GetCustomAttribute<AllowAnonymousAttribute>() is not null);
    }

    [Theory]
    [InlineData("Admin", true)]
    [InlineData("Super Admin", true)]
    [InlineData("LRN Admin", true)]
    [InlineData("Lab Admin", false)]
    [InlineData("Lab User", false)]
    public void Only_admin_super_admin_and_lrn_admin_are_full_admins(string role, bool allowed)
    {
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role)], "test"));
        Assert.Equal(allowed, MenuAccessFilter.IsFullAdmin(user));
    }
}
