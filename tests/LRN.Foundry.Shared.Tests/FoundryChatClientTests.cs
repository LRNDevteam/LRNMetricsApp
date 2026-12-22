using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using Xunit;

namespace LRN.Foundry.Shared.Tests;

public class FoundryChatClientTests
{
    private const string SecretPrompt = "PROMPT-MARKER-7731";
    private const string SecretAnswer = "ANSWER-MARKER-9917";

    private static readonly FoundryJsonSchema Ping = FoundryJsonSchema.Parse("lrn_ping", """
        { "type": "object", "properties": { "ok": { "type": "boolean" } }, "required": [ "ok" ], "additionalProperties": false }
        """);

    private static FoundryClientOptions Options(int maxTokens = 4000, int retries = 3) => new()
    {
        AzureOpenAiEndpoint = "https://example.openai.azure.com/",
        DeploymentName = "gpt-5-mini-labmetrics",
        ApiVersion = "2024-12-01-preview",
        MaxCompletionTokens = maxTokens,
        MaxTransientRetries = retries,
    };

    private static FoundryChatRequest Request(FoundryJsonSchema? schema = null) => new()
    {
        SystemPrompt = "system " + SecretPrompt,
        UserPrompt = "user " + SecretPrompt,
        Schema = schema ?? Ping,
        Tag = "test",
    };

    private static (FoundryChatClient Client, FakeHandler Handler, List<TimeSpan> Waits) Make(FoundryClientOptions options, params Func<HttpResponseMessage>[] answers)
    {
        var handler = new FakeHandler(answers);
        var waits = new List<TimeSpan>();
        var client = new FoundryChatClient(options, _ => ValueTask.FromResult("test-key"), new HttpClient(handler))
        {
            Delay = (w, _) => { waits.Add(w); return Task.CompletedTask; },
        };
        return (client, handler, waits);
    }

    private static Func<HttpResponseMessage> Ok(string? content, string finish = "stop", int prompt = 100, int completion = 50, int reasoning = 20, string? refusal = null)
        => () =>
        {
            var message = new JsonObject { ["role"] = "assistant", ["content"] = content };
            if (refusal is not null) message["refusal"] = refusal;
            var body = new JsonObject
            {
                ["model"] = "gpt-5-mini-2025-08-07",
                ["choices"] = new JsonArray { new JsonObject { ["index"] = 0, ["finish_reason"] = finish, ["message"] = message } },
                ["usage"] = new JsonObject
                {
                    ["prompt_tokens"] = prompt,
                    ["completion_tokens"] = completion,
                    ["total_tokens"] = prompt + completion,
                    ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 10 },
                    ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = reasoning },
                },
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        };

    private static Func<HttpResponseMessage> Status(HttpStatusCode code, string body = "", Action<HttpResponseMessage>? headers = null)
        => () =>
        {
            var r = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            headers?.Invoke(r);
            return r;
        };

    [Fact]
    public async Task Sends_the_schema_and_returns_content_model_and_usage()
    {
        var (client, handler, _) = Make(Options(), Ok("{\"ok\":true}"));

        var result = await client.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("{\"ok\":true}", result.Content);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal("gpt-5-mini-2025-08-07", result.Model);
        Assert.Equal(new FoundryUsage(100, 50, 20, 10), result.Usage);
        Assert.Equal(150, result.Usage.TotalTokens);
        Assert.Equal(1, result.Calls);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://example.openai.azure.com/openai/deployments/gpt-5-mini-labmetrics/chat/completions?api-version=2024-12-01-preview", sent.Url);
        Assert.Equal("test-key", sent.ApiKey);
        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal(4000, (int)body["max_completion_tokens"]!);
        Assert.Equal("system", (string?)body["messages"]![0]!["role"]);
        Assert.Equal("user " + SecretPrompt, (string?)body["messages"]![1]!["content"]);
        var format = body["response_format"]!;
        Assert.Equal("json_schema", (string?)format["type"]);
        Assert.Equal("lrn_ping", (string?)format["json_schema"]!["name"]);
        Assert.True((bool)format["json_schema"]!["strict"]!);
        Assert.Equal("object", (string?)format["json_schema"]!["schema"]!["type"]);
    }

    [Fact]
    public async Task Without_a_schema_asks_for_a_json_object()
    {
        var (client, handler, _) = Make(Options(), Ok("{}"));
        await client.CompleteAsync(new FoundryChatRequest { SystemPrompt = "s", UserPrompt = "u" }, CancellationToken.None);
        Assert.Equal("json_object", (string?)JsonNode.Parse(handler.Requests[0].Body)!["response_format"]!["type"]);
    }

    [Fact]
    public async Task A_markdown_fence_is_removed()
    {
        var (client, _, _) = Make(Options(), Ok("```json\n{\"ok\":true}\n```"));
        Assert.Equal("{\"ok\":true}", (await client.CompleteAsync(Request(), CancellationToken.None)).Content);
    }

    [Theory]
    [InlineData(null, "length")]
    [InlineData("", "length")]
    [InlineData("{\"ok\":tr", "length")]   // cut off mid-JSON: never used
    [InlineData(null, "")]
    public async Task An_empty_or_cut_off_answer_is_asked_again_with_a_larger_budget(string? first, string finish)
    {
        var (client, handler, _) = Make(Options(maxTokens: 4000), Ok(first, finish, reasoning: 4000), Ok("{\"ok\":true}"));

        var result = await client.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("{\"ok\":true}", result.Content);
        Assert.Equal(2, result.Calls);
        Assert.Equal(new FoundryUsage(200, 100, 4020, 20), result.Usage);   // both calls are charged
        Assert.Equal(4000, (int)JsonNode.Parse(handler.Requests[0].Body)!["max_completion_tokens"]!);
        Assert.Equal(16000, (int)JsonNode.Parse(handler.Requests[1].Body)!["max_completion_tokens"]!);
    }

    [Fact]
    public async Task Cut_off_twice_fails_as_truncated_with_the_tokens_spent()
    {
        var (client, handler, _) = Make(Options(), Ok(null, "length"), Ok(SecretAnswer, "length"));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => client.CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(FoundryFailure.Truncated, ex.Failure);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(300, ex.Usage.TotalTokens);
        Assert.DoesNotContain(SecretAnswer, ex.Message);
    }

    [Fact]
    public async Task Rate_limits_wait_as_told_and_retry()
    {
        var (client, handler, waits) = Make(Options(),
            Status(HttpStatusCode.TooManyRequests, headers: r => r.Headers.TryAddWithoutValidation("retry-after-ms", "2500")),
            Status(HttpStatusCode.ServiceUnavailable, headers: r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7))),
            Status(HttpStatusCode.TooManyRequests, headers: r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(10))),
            Ok("{\"ok\":true}"));

        var result = await client.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(4, result.Calls);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(2500), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(60) }, waits);
    }

    [Fact]
    public async Task Rate_limits_past_the_retry_limit_fail_with_the_status()
    {
        var (client, handler, _) = Make(Options(retries: 2),
            Status(HttpStatusCode.TooManyRequests), Status(HttpStatusCode.TooManyRequests), Status(HttpStatusCode.TooManyRequests));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => client.CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal(FoundryFailure.Http, ex.Failure);
        Assert.Equal(429, ex.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task A_bad_request_is_not_retried_and_reports_only_the_service_error()
    {
        var error = """{"error":{"code":"invalid_request_error","message":"Invalid schema for response_format 'lrn_ping'.","param":"PROMPT-MARKER-7731"}}""";
        var (client, handler, _) = Make(Options(), Status(HttpStatusCode.BadRequest, error));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => client.CompleteAsync(Request(), CancellationToken.None));

        Assert.Single(handler.Requests);
        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("invalid_request_error: Invalid schema for response_format 'lrn_ping'.", ex.Message);
        Assert.DoesNotContain(SecretPrompt, ex.Message);
    }

    [Fact]
    public async Task A_refusal_or_content_filter_fails_without_retry()
    {
        var (c1, h1, _) = Make(Options(), Ok(null, "stop", refusal: SecretAnswer));
        var refused = await Assert.ThrowsAsync<FoundryException>(() => c1.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(FoundryFailure.Refused, refused.Failure);
        Assert.DoesNotContain(SecretAnswer, refused.Message);
        Assert.Single(h1.Requests);

        var (c2, h2, _) = Make(Options(), Ok(SecretAnswer, "content_filter"));
        var filtered = await Assert.ThrowsAsync<FoundryException>(() => c2.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(FoundryFailure.Refused, filtered.Failure);
        Assert.Single(h2.Requests);
    }

    [Fact]
    public async Task A_timeout_is_reported_as_one()
    {
        var (client, _, _) = Make(Options(), () => throw new TaskCanceledException("timed out"));
        var ex = await Assert.ThrowsAsync<FoundryException>(() => client.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(FoundryFailure.Timeout, ex.Failure);
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_turned_into_a_timeout()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (client, _, _) = Make(Options(), Ok("{}"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CompleteAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task A_missing_endpoint_or_key_is_a_configuration_failure()
    {
        var noEndpoint = Options();
        noEndpoint.AzureOpenAiEndpoint = " ";
        var (client, handler, _) = Make(noEndpoint, Ok("{}"));
        var ex = await Assert.ThrowsAsync<FoundryException>(() => client.CompleteAsync(Request(), CancellationToken.None));
        Assert.Equal(FoundryFailure.Configuration, ex.Failure);
        Assert.Empty(handler.Requests);

        if (Environment.GetEnvironmentVariable("FOUNDRY_API_KEY") is null && Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY") is null)
        {
            var options = Options();
            var key = FoundryChatClient.KeyFrom(_ => null, options);
            var noKey = await Assert.ThrowsAsync<FoundryException>(async () => await key(CancellationToken.None));
            Assert.Equal(FoundryFailure.Configuration, noKey.Failure);
            Assert.Contains("lrn-foundry-api-key", noKey.Message);

            Assert.Equal("abc", await FoundryChatClient.KeyFrom(k => k == "lrn-foundry-api-key" ? " abc " : null, options)(CancellationToken.None));
        }
    }

    [Fact]
    public void Usage_reads_missing_details_as_zero()
    {
        Assert.Equal(FoundryUsage.None, FoundryChatClient.ReadUsage(null));
        Assert.Equal(new FoundryUsage(5, 7, 0, 0), FoundryChatClient.ReadUsage(JsonNode.Parse("""{"prompt_tokens":5,"completion_tokens":7}""")));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _answers;

        public FakeHandler(IEnumerable<Func<HttpResponseMessage>> answers) => _answers = new(answers);

        public List<(string Url, string? ApiKey, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.ToString(), request.Headers.TryGetValues("api-key", out var k) ? k.Single() : null, body));
            if (_answers.Count == 0)
                throw new InvalidOperationException("No more fake answers.");
            return _answers.Dequeue()();
        }
    }
}
