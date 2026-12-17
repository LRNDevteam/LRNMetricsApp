using System.Text.Json.Nodes;
using LRN.SnapshotGenerator.RevenueAnalysis;
using Xunit;
using static LRN.SnapshotGenerator.Tests.RevenueInsightFixtures;

namespace LRN.SnapshotGenerator.Tests;

public class RevenueInsightValidatorTests
{
    private static RevenueInsightCheck Check(JsonObject entry, string pageId = "payer")
        => RevenueInsightValidator.ValidatePage(PageAnswer(entry), pageId, PageSnapshot(pageId), FilterContext);

    private static JsonObject WithInsight(string text)
    {
        var e = PageEntry("payer");
        e["sections"]![0]!["insight"] = text;
        return e;
    }

    [Fact]
    public void A_grounded_answer_passes()
    {
        var check = Check(PageEntry("payer"));
        Assert.True(check.Ok, string.Join("\n", check.Problems));
        Assert.Empty(check.Codes);
        Assert.Equal("payer", (string?)check.Result!["page_id"]);
    }

    [Theory]
    [InlineData("$7,799,208")]      // as written on a tile
    [InlineData("$1,234,567")]      // raw chart value, formatted
    [InlineData("$1.2M")]           // raw chart value, abbreviated
    [InlineData("$7.80M")]          // tile value, abbreviated at two decimals
    [InlineData("$98,766")]         // raw 98765.5, rounded half up
    [InlineData("55.2%")]           // raw 0.5521 shown as a percentage
    [InlineData("61.3%")]           // raw 61.25
    [InlineData("61%")]             // fewer decimals than the source
    [InlineData("$2,500,001")]      // "$2,500,000.75" rounded to whole dollars
    [InlineData("4,610")]
    [InlineData("41.9K")]           // 41,863 abbreviated
    [InlineData("-$7,799,208")]     // sign ignored
    public void Figures_on_the_page_pass_as_displayed_or_formatted(string figure)
    {
        var check = Check(WithInsight($"The page shows {figure} here."));
        Assert.True(check.Ok, string.Join("\n", check.Problems));
    }

    [Theory]
    [InlineData("$7,800,000")]      // the tile shows $7,799,208: rounding a written figure to a new one is not allowed
    [InlineData("$1,234,567.41")]   // raw 1234567.4 cannot show as .41
    [InlineData("$2,500,000.80")]
    [InlineData("$5,000")]          // not on the page
    [InlineData("58.3%")]
    [InlineData("12.5%")]
    [InlineData("4,611")]
    [InlineData("$8.1M")]
    [InlineData("1,500 claims")]
    public void Figures_not_on_the_page_are_rejected(string figure)
    {
        var check = Check(WithInsight($"The page shows {figure} here."));
        Assert.False(check.Ok);
        var token = figure.Split(' ')[0];   // "1,500 claims": the figure is "1,500"
        Assert.Contains(check.Problems, p => p.Contains($"\"{token}\"") && p.Contains("sections[0].insight"));
        Assert.Equal(new[] { "figures" }, check.Codes);
    }

    [Fact]
    public void Codes_carry_no_figures_or_text()
    {
        var e = WithInsight("Aetna doubled to $5,000 and 9,999 claims.");
        e["actions"]![0]!["blocker_id"] = "payer-B9";
        var check = Check(e);

        Assert.Equal(new[] { "blocker_id", "figures:2", "wording" }, check.Codes.OrderBy(c => c));
        Assert.DoesNotContain("$", check.CodeText);
        Assert.DoesNotContain("Aetna", check.CodeText);
        Assert.DoesNotContain("5,000", check.CodeText);
    }

    [Fact]
    public void Sources_and_keys_are_not_figure_checked()
    {
        var e = PageEntry("payer");
        e["sections"]![0]!["source"] = "payer › $9,999,999 › chart";
        Assert.True(Check(e).Ok);
    }

    [Theory]
    [InlineData("Aetna pays three times more than Cigna.")]
    [InlineData("Payments doubled.")]
    [InlineData("Denials tripled.")]
    [InlineData("Cigna is about half of Aetna.")]
    [InlineData("Half of the balance sits with Aetna.")]
    [InlineData("Aetna pays twice as much.")]
    [InlineData("Aetna is 3x Cigna.")]
    [InlineData("Aetna is 2.5 x Cigna.")]
    public void Multipliers_and_fractions_are_rejected(string text)
    {
        var check = Check(WithInsight(text));
        Assert.False(check.Ok);
        Assert.Contains("wording", check.Codes);
    }

    [Theory]
    [InlineData("Timely filing denials appear on the page.")]
    [InlineData("The 0-30 day bucket leads.")]
    [InlineData("Payer × Denial Category shows Aetna first.")]
    public void Ordinary_wording_passes(string text)
    {
        var check = Check(WithInsight(text));
        Assert.True(check.Ok, string.Join("\n", check.Problems));
    }

    [Fact]
    public void An_action_must_name_a_blocker_of_the_page()
    {
        var e = PageEntry("payer");
        e["actions"]![0]!["blocker_id"] = "denial-B1";
        var check = Check(e);
        Assert.False(check.Ok);
        Assert.Contains(check.Problems, p => p.Contains("actions[0].blocker_id \"denial-B1\""));
    }

    [Fact]
    public void Blocker_ids_must_be_unique()
    {
        var e = PageEntry("payer");
        ((JsonArray)e["revenue_blockers"]!).Add(e["revenue_blockers"]![0]!.DeepClone());
        Assert.Contains("blocker_id", Check(e).Codes);
    }

    [Fact]
    public void The_page_id_must_be_the_page_asked_for()
    {
        var check = RevenueInsightValidator.ValidatePage(PageAnswer(PageEntry("payer")), "cpt", PageSnapshot("cpt"), FilterContext);
        Assert.False(check.Ok);
        Assert.Contains("page_id", check.Codes);
    }

    [Fact]
    public void Exactly_one_page_entry()
    {
        var answer = JsonNode.Parse(PageAnswer(PageEntry("payer")))!;
        ((JsonArray)answer["pages"]!).Add(PageEntry("payer"));
        var check = RevenueInsightValidator.ValidatePage(answer.ToJsonString(), "payer", PageSnapshot("payer"), FilterContext);
        Assert.Contains("pages", check.Codes);
    }

    [Fact]
    public void More_than_three_highest_items_is_rejected()
    {
        var e = PageEntry("payer");
        var highest = (JsonArray)e["sections"]![0]!["highest"]!;
        while (highest.Count < 4) highest.Add(highest[0]!.DeepClone());
        Assert.Contains("limits", Check(e).Codes);
    }

    [Fact]
    public void An_empty_headline_is_rejected()
    {
        var e = PageEntry("payer");
        e["headline"] = " ";
        Assert.Contains("headline", Check(e).Codes);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    public void Unreadable_answers_are_rejected(string answer)
    {
        var check = RevenueInsightValidator.ValidatePage(answer, "payer", PageSnapshot("payer"), FilterContext);
        Assert.False(check.Ok);
        Assert.Equal(new[] { "json" }, check.Codes);
    }

    [Fact]
    public void Schema_violations_are_rejected()
    {
        var e = PageEntry("payer");
        e.Remove("data_notes");
        e["sections"]![0]!["trend"]!["direction"] = "up";
        e["extra"] = "x";
        var check = Check(e);
        Assert.False(check.Ok);
        Assert.Equal(new[] { "schema:3" }, check.Codes);
        Assert.Contains(check.Problems, p => p.Contains("missing 'data_notes'"));
        Assert.Contains(check.Problems, p => p.Contains("trend.direction: is not one of the allowed values"));
        Assert.Contains(check.Problems, p => p.Contains("unexpected 'extra'"));
    }

    [Fact]
    public void The_retry_note_lists_the_problems()
    {
        var check = Check(WithInsight("Payments doubled to $5,000."));
        var note = RevenueInsightValidator.RetryNote(check.Problems);
        Assert.Contains("failed these checks", note);
        Assert.Contains("\"$5,000\"", note);
        Assert.Contains("doubled", note);
    }

    // ---- account summary ----

    private static IReadOnlyList<JsonObject> Results(params string[] pages) => pages.Select(PageEntry).ToList();

    [Fact]
    public void A_summary_from_the_page_results_passes()
    {
        var check = RevenueInsightValidator.ValidateSummary(SummaryAnswer("payer", "overview"), Results("overview", "payer"));
        Assert.True(check.Ok, string.Join("\n", check.Problems));
        Assert.NotNull(check.Result!["top_blockers"]);
    }

    [Fact]
    public void A_summary_figure_not_in_the_page_results_is_rejected()
    {
        var answer = JsonNode.Parse(SummaryAnswer("payer"))!;
        answer["account_summary"]!["top_blockers"]![0]!["amount"] = "$15,598,416";   // two pages' figure added up
        var check = RevenueInsightValidator.ValidateSummary(answer.ToJsonString(), Results("overview", "payer"));
        Assert.Equal(new[] { "figures" }, check.Codes);
    }

    [Fact]
    public void A_summary_may_name_only_pages_it_was_given()
    {
        var check = RevenueInsightValidator.ValidateSummary(SummaryAnswer("payer", "denial"), Results("overview", "payer"));
        Assert.Contains("pages", check.Codes);
        Assert.Contains(check.Problems, p => p.Contains("\"denial\""));
    }

    [Fact]
    public void A_summary_keeps_five_blockers_ranked_in_order()
    {
        var answer = JsonNode.Parse(SummaryAnswer("payer"))!;
        var top = (JsonArray)answer["account_summary"]!["top_blockers"]!;
        for (var i = 2; i <= 6; i++)
        {
            var b = top[0]!.DeepClone();
            b["rank"] = i == 4 ? 7 : i;
            top.Add(b);
        }
        var check = RevenueInsightValidator.ValidateSummary(answer.ToJsonString(), Results("payer"));
        Assert.Contains("limits", check.Codes);
        Assert.Contains("rank", check.Codes);
    }

    [Fact]
    public void A_page_answer_is_not_a_summary()
    {
        var check = RevenueInsightValidator.ValidateSummary(PageAnswer(PageEntry("payer")), Results("payer"));
        Assert.False(check.Ok);
        Assert.Null(check.Result);
    }
}
