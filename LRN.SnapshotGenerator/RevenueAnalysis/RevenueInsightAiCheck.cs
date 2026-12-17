using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Identity;
using LRN.Foundry.Shared;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// --ai-check: three small calls to the Foundry deployment with no lab data, to confirm before any weekly run
/// that the deployment answers with structured output (json_schema, strict) and accepts both Revenue Analysis
/// schemas with the real prompt. Prints model, finish reason, time and tokens; never writes the answers to disk.
/// Key: FOUNDRY_API_KEY, or Key Vault secret Foundry:ApiKeySecretName in KeyVault:VaultUri (the service's vault).
/// </summary>
public static class RevenueInsightAiCheck
{
    /// <summary>
    /// appsettings.json (+ the DOTNET_ENVIRONMENT file) and environment variables, plus the service's Key Vault
    /// unless FOUNDRY_API_KEY is set. Null (with the reason printed) when the vault cannot be read.
    /// </summary>
    internal static IConfiguration? OfflineConfiguration()
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production"}.json", optional: true)
            .AddEnvironmentVariables();
        var vaultUri = builder.Build()["KeyVault:VaultUri"];
        if (!string.IsNullOrWhiteSpace(vaultUri) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FOUNDRY_API_KEY")))
            builder.AddAzureKeyVault(new Uri(vaultUri), new DefaultAzureCredential());

        try { return builder.Build(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not read Key Vault {vaultUri}: {ex.Message}");
            return null;
        }
    }

    public static async Task<int> RunAsync(CancellationToken ct = default)
    {
        if (OfflineConfiguration() is not { } config)
            return 1;

        var options = config.GetSection(FoundryClientOptions.Section).Get<FoundryClientOptions>() ?? new FoundryClientOptions();
        Console.WriteLine($"Endpoint   {options.AzureOpenAiEndpoint}");
        Console.WriteLine($"Deployment {options.DeploymentName} (api-version {options.ApiVersion})");

        RevenueInsightPrompt prompt;
        try
        {
            prompt = RevenueInsightPrompt.Load();
            _ = RevenueInsightSchemas.Page;
            _ = RevenueInsightSchemas.Summary;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        Console.WriteLine($"Prompt     {prompt.Version} ({prompt.Text.Length:N0} chars)");
        Console.WriteLine();

        var client = new FoundryChatClient(options, FoundryChatClient.KeyFrom(k => config[k], options));
        var ping = FoundryJsonSchema.Parse("lrn_ping", """
            { "type": "object", "properties": { "ok": { "type": "boolean" }, "word": { "type": "string" } },
              "required": [ "ok", "word" ], "additionalProperties": false }
            """);

        var filter = new JsonObject { ["date_filter"] = "Schema check", ["dimension_filters"] = "None" };
        var pageInput = new JsonObject
        {
            ["dashboard"] = "Schema check · LRN",
            ["filter_context"] = filter.DeepClone(),
            ["pages"] = new JsonArray
            {
                new JsonObject
                {
                    ["page_id"] = "trends",
                    ["page_title"] = "Trends",
                    ["tab"] = null,
                    ["page_description"] = "Schema check only: this page has no data.",
                    ["blocks"] = new JsonArray(),
                },
            },
        };
        var summaryInput = new JsonObject
        {
            ["mode"] = "account_summary",
            ["dashboard"] = "Schema check · LRN",
            ["filter_context"] = filter.DeepClone(),
            ["page_results"] = new JsonArray(),
            ["pages_missing"] = new JsonArray(RevenueAnalysisSnapshotExtractor.PageIds.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
        };

        var checks = new (string Name, FoundryChatRequest Request, Func<JsonNode, string?> Verify)[]
        {
            ("json_schema", new FoundryChatRequest
            {
                SystemPrompt = "Reply with JSON only.",
                UserPrompt = "Return ok = true and word = \"ready\".",
                Schema = ping,
                MaxCompletionTokens = 2000,
                Tag = "ai-check ping",
            }, n => n["ok"]?.GetValue<bool>() == true ? null : "ok was not true"),
            ("page schema", new FoundryChatRequest
            {
                SystemPrompt = prompt.Text,
                UserPrompt = pageInput.ToJsonString(),
                Schema = RevenueInsightSchemas.Page,
                Tag = "ai-check page",
            }, n => (n["pages"] as JsonArray)?.Count == 1 && (string?)n["pages"]![0]!["page_id"] == "trends"
                ? null : "pages is not one entry with page_id \"trends\""),
            ("summary schema", new FoundryChatRequest
            {
                SystemPrompt = prompt.Text,
                UserPrompt = summaryInput.ToJsonString(),
                Schema = RevenueInsightSchemas.Summary,
                Tag = "ai-check summary",
            }, n => n["account_summary"] is JsonObject ? null : "no account_summary object"),
        };

        var failed = 0;
        var total = FoundryUsage.None;
        foreach (var (name, request, verify) in checks)
        {
            try
            {
                var result = await client.CompleteAsync(request, ct);
                total = total.Add(result.Usage);
                string? problem;
                try { problem = verify(JsonNode.Parse(result.Content)!); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException) { problem = "answer is not the expected JSON"; }

                Console.WriteLine($"{(problem is null ? "OK  " : "FAIL")} {name,-15} {result.Model}, finish={result.FinishReason}, {result.Duration.TotalSeconds:N1} s, {result.Calls} call(s)");
                Console.WriteLine($"     {result.Usage}");
                if (problem is not null)
                {
                    Console.WriteLine($"     {problem}");
                    failed++;
                }
            }
            catch (FoundryException ex)
            {
                total = total.Add(ex.Usage);
                Console.WriteLine($"FAIL {name,-15} {ex.Failure}: {ex.Message}");
                failed++;
                if (ex.Failure == FoundryFailure.Configuration)
                    break;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Tokens used: {total}, {total.TotalTokens:N0} in all.");
        Console.WriteLine(failed == 0 ? "The deployment accepts json_schema and both Revenue Analysis schemas." : $"{failed} check(s) failed.");
        return failed == 0 ? 0 : 1;
    }
}
