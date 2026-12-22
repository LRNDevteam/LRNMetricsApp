using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LRN.Foundry.Shared;

/// <summary>
/// Azure OpenAI chat completions (the Foundry deployment), as LRN.AzBlobSync's FoundryInsightClient calls it, plus:
/// structured output (json_schema, strict), token usage returned to the caller, and retries on 429 / 5xx.
/// <para>
/// Retries: an empty answer or one cut off at the token limit is asked again once with a larger budget
/// (gpt-5-mini spends part of max_completion_tokens on reasoning); 429 / 500 / 502 / 503 / 504 wait as
/// Retry-After says and retry up to <see cref="FoundryClientOptions.MaxTransientRetries"/> times. A refusal,
/// a content-filter stop, a timeout and any other HTTP status fail at once.
/// </para>
/// <para>Nothing the prompt or the model wrote is logged or put in an exception message.</para>
/// </summary>
public sealed class FoundryChatClient : IFoundryChatClient
{
    private static readonly HttpStatusCode[] Transient =
    {
        HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout,
    };

    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);

    private readonly FoundryClientOptions _options;
    private readonly Func<CancellationToken, ValueTask<string>> _apiKey;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    /// <param name="apiKey">Returns the resource key (Key Vault secret <see cref="FoundryClientOptions.ApiKeySecretName"/>).</param>
    /// <param name="http">Optional; its own Timeout is not used (the client applies <see cref="FoundryClientOptions.TimeoutSeconds"/>).</param>
    public FoundryChatClient(
        FoundryClientOptions options,
        Func<CancellationToken, ValueTask<string>> apiKey,
        HttpClient? http = null,
        ILogger? logger = null)
    {
        _options = options;
        _apiKey = apiKey;
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Waits between transient retries; replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public string Deployment => _options.DeploymentName;

    /// <summary>
    /// The key from configuration: FOUNDRY_API_KEY / AZURE_OPENAI_API_KEY environment variables first, then the
    /// configuration value named <see cref="FoundryClientOptions.ApiKeySecretName"/> (Key Vault loaded into
    /// configuration maps secret "lrn-foundry-api-key" to that key).
    /// </summary>
    public static Func<CancellationToken, ValueTask<string>> KeyFrom(Func<string, string?> config, FoundryClientOptions options)
        => _ =>
        {
            var key = Environment.GetEnvironmentVariable("FOUNDRY_API_KEY")
                      ?? Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY")
                      ?? (string.IsNullOrWhiteSpace(options.ApiKeySecretName) ? null : config(options.ApiKeySecretName));
            if (string.IsNullOrWhiteSpace(key))
                throw new FoundryException(FoundryFailure.Configuration,
                    $"No Foundry key: set FOUNDRY_API_KEY, or put Key Vault secret '{options.ApiKeySecretName}' in the configured vault.");
            return ValueTask.FromResult(key.Trim());
        };

    public async Task<FoundryChatResult> CompleteAsync(FoundryChatRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var endpoint = (_options.AzureOpenAiEndpoint ?? "").Trim().TrimEnd('/');
        if (endpoint.Length == 0)
            throw new FoundryException(FoundryFailure.Configuration, "Foundry:AzureOpenAiEndpoint is empty.");
        if (string.IsNullOrWhiteSpace(_options.DeploymentName))
            throw new FoundryException(FoundryFailure.Configuration, "Foundry:DeploymentName is empty.");

        var url = $"{endpoint}/openai/deployments/{Uri.EscapeDataString(_options.DeploymentName)}/chat/completions"
                  + $"?api-version={Uri.EscapeDataString(_options.ApiVersion)}";
        var key = await _apiKey(ct);

        var budget = Math.Max(1000, request.MaxCompletionTokens ?? _options.MaxCompletionTokens);
        var budgets = new[] { budget, Math.Max(budget * 2, 16_000) };
        var tag = string.IsNullOrWhiteSpace(request.Tag) ? "" : $" [{request.Tag}]";

        var usage = FoundryUsage.None;
        var calls = 0;
        var transientLeft = Math.Max(0, _options.MaxTransientRetries);
        var watch = Stopwatch.StartNew();

        for (var attempt = 0; ; )
        {
            calls++;
            var body = Body(request, budgets[attempt]);
            HttpResponseMessage resp;
            string raw;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, _options.TimeoutSeconds)));
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.TryAddWithoutValidation("api-key", key);

                _logger.LogInformation("[Foundry]{Tag} Calling '{Deployment}' (call {Call}, max_completion_tokens={Tokens}, schema={Schema})",
                    tag, _options.DeploymentName, calls, budgets[attempt], request.Schema?.Name ?? "json_object");
                try
                {
                    resp = await _http.SendAsync(req, timeout.Token);
                    raw = await resp.Content.ReadAsStringAsync(timeout.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new FoundryException(FoundryFailure.Timeout,
                        $"Foundry did not answer within {Math.Max(30, _options.TimeoutSeconds)} s.", null, usage, ex);
                }
                catch (HttpRequestException ex)
                {
                    // Connection-level failure: transient (DNS, reset), same budget as 429 / 5xx.
                    if (transientLeft-- > 0)
                    {
                        var wait = TimeSpan.FromSeconds(Math.Pow(2, _options.MaxTransientRetries - transientLeft));
                        _logger.LogWarning("[Foundry]{Tag} Connection failed ({Error}); retrying in {Wait:N0} s.", tag, ex.Message, wait.TotalSeconds);
                        await Delay(wait, ct);
                        continue;
                    }
                    throw new FoundryException(FoundryFailure.Http, $"Foundry could not be reached: {ex.Message}", null, usage, ex);
                }
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var status = (int)resp.StatusCode;
                    if (Transient.Contains(resp.StatusCode) && transientLeft-- > 0)
                    {
                        var wait = RetryWait(resp, _options.MaxTransientRetries - transientLeft);
                        _logger.LogWarning("[Foundry]{Tag} HTTP {Status}; retrying in {Wait:N0} s ({Left} retries left).",
                            tag, status, wait.TotalSeconds, transientLeft);
                        await Delay(wait, ct);
                        continue;
                    }

                    throw new FoundryException(FoundryFailure.Http, $"Foundry HTTP {status}: {ErrorText(raw)}", status, usage);
                }

                JsonNode? root;
                try { root = JsonNode.Parse(raw); }
                catch (JsonException ex)
                {
                    throw new FoundryException(FoundryFailure.BadResponse, "Foundry answered with something other than JSON.", (int)resp.StatusCode, usage, ex);
                }

                var callUsage = ReadUsage(root?["usage"]);
                usage = usage.Add(callUsage);
                var choice = (root?["choices"] as JsonArray)?.FirstOrDefault();
                if (choice is null)
                    throw new FoundryException(FoundryFailure.BadResponse, "Foundry response has no choices.", (int)resp.StatusCode, usage);

                var finish = Str(choice["finish_reason"]) ?? "";
                var content = Str(choice["message"]?["content"]);
                var refusal = Str(choice["message"]?["refusal"]);
                var model = Str(root?["model"]) ?? _options.DeploymentName;

                _logger.LogInformation("[Foundry]{Tag} Answer: finish={Finish}, {Usage}, {Ms:N0} ms so far.",
                    tag, finish, callUsage, watch.ElapsedMilliseconds);

                if (!string.IsNullOrEmpty(refusal))
                    throw new FoundryException(FoundryFailure.Refused, "The model refused the request (message.refusal).", 200, usage);
                if (finish.Equals("content_filter", StringComparison.OrdinalIgnoreCase))
                    throw new FoundryException(FoundryFailure.Refused, "The content filter stopped the answer (finish_reason=content_filter).", 200, usage);

                // Cut off: with a schema the JSON is incomplete, so a "length" finish is never used even when non-empty.
                var cutOff = finish.Equals("length", StringComparison.OrdinalIgnoreCase)
                             || (finish.Length == 0 && string.IsNullOrWhiteSpace(content));
                if (!string.IsNullOrWhiteSpace(content) && !cutOff)
                {
                    return new FoundryChatResult
                    {
                        Content = StripFence(content),
                        FinishReason = finish,
                        Model = model,
                        Usage = usage,
                        Calls = calls,
                        Duration = watch.Elapsed,
                    };
                }

                if (cutOff && attempt + 1 < budgets.Length)
                {
                    _logger.LogWarning("[Foundry]{Tag} {What} at max_completion_tokens={Tokens} (finish={Finish}); asking again with {Next}.",
                        tag, string.IsNullOrWhiteSpace(content) ? "Empty answer" : "Answer cut off", budgets[attempt],
                        finish.Length == 0 ? "(none)" : finish, budgets[attempt + 1]);
                    attempt++;
                    continue;
                }

                throw new FoundryException(FoundryFailure.Truncated,
                    $"Foundry gave no complete answer (finish_reason={(finish.Length == 0 ? "(none)" : finish)}, "
                    + $"max_completion_tokens={budgets[attempt]}, {callUsage.ReasoningTokens:N0} reasoning tokens).", 200, usage);
            }
        }
    }

    internal static string Body(FoundryChatRequest request, int maxCompletionTokens)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = request.UserPrompt },
            },
            ["max_completion_tokens"] = maxCompletionTokens,
            ["response_format"] = request.Schema?.ToResponseFormat() ?? new JsonObject { ["type"] = "json_object" },
        };
        return body.ToJsonString();
    }

    internal static FoundryUsage ReadUsage(JsonNode? u)
    {
        if (u is not JsonObject)
            return FoundryUsage.None;
        return new FoundryUsage(
            Int(u["prompt_tokens"]),
            Int(u["completion_tokens"]),
            Int(u["completion_tokens_details"]?["reasoning_tokens"]),
            Int(u["prompt_tokens_details"]?["cached_tokens"]));
    }

    /// <summary>retry-after-ms, then Retry-After (seconds or a date), else 2, 4, 8 ... s; at most 60 s.</summary>
    internal static TimeSpan RetryWait(HttpResponseMessage resp, int retryNumber)
    {
        TimeSpan? wait = null;
        if (resp.Headers.TryGetValues("retry-after-ms", out var ms)
            && double.TryParse(ms.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var msValue))
            wait = TimeSpan.FromMilliseconds(msValue);
        else if (resp.Headers.RetryAfter?.Delta is { } delta)
            wait = delta;
        else if (resp.Headers.RetryAfter?.Date is { } date)
            wait = date - DateTimeOffset.UtcNow;

        var w = wait ?? TimeSpan.FromSeconds(Math.Pow(2, Math.Max(1, retryNumber)));
        if (w < TimeSpan.FromSeconds(1)) w = TimeSpan.FromSeconds(1);
        return w > MaxRetryWait ? MaxRetryWait : w;
    }

    /// <summary>The service's error code and message (for example an invalid schema); never the request.</summary>
    internal static string ErrorText(string raw)
    {
        try
        {
            var err = JsonNode.Parse(raw)?["error"];
            if (err is not null)
            {
                var code = Str(err["code"]);
                var message = Str(err["message"]);
                var text = string.Join(": ", new[] { code, message }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (text.Length > 0)
                    return Trim(text, 500);
            }
        }
        catch (JsonException) { }
        return "(no error details)";
    }

    private static string StripFence(string text)
    {
        var t = text.Trim();
        if (!t.StartsWith("```", StringComparison.Ordinal))
            return t;
        var firstNl = t.IndexOf('\n');
        if (firstNl < 0)
            return t;
        t = t[(firstNl + 1)..];
        var end = t.LastIndexOf("```", StringComparison.Ordinal);
        return end >= 0 ? t[..end].Trim() : t.Trim();
    }

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static int Int(JsonNode? n)
        => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var i) ? i : 0;

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
