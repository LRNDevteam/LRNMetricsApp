namespace LRN.Foundry.Shared;

/// <summary>One chat completion: a system prompt and a user message, optionally held to a JSON schema.</summary>
public sealed class FoundryChatRequest
{
    public required string SystemPrompt { get; init; }

    public required string UserPrompt { get; init; }

    /// <summary>Structured output. Null asks only for a JSON object (json_object).</summary>
    public FoundryJsonSchema? Schema { get; init; }

    /// <summary>Overrides <see cref="FoundryClientOptions.MaxCompletionTokens"/> for this call.</summary>
    public int? MaxCompletionTokens { get; init; }

    /// <summary>Short label for the log line (for example "Cove 2026-W49 payer"). Never data.</summary>
    public string? Tag { get; init; }
}

/// <summary>Tokens used, summed over every HTTP call a completion took (retries included).</summary>
public sealed record FoundryUsage(int PromptTokens, int CompletionTokens, int ReasoningTokens, int CachedPromptTokens)
{
    public static readonly FoundryUsage None = new(0, 0, 0, 0);

    public int TotalTokens => PromptTokens + CompletionTokens;

    public FoundryUsage Add(FoundryUsage other) => new(
        PromptTokens + other.PromptTokens,
        CompletionTokens + other.CompletionTokens,
        ReasoningTokens + other.ReasoningTokens,
        CachedPromptTokens + other.CachedPromptTokens);

    public override string ToString()
        => $"prompt {PromptTokens:N0} (cached {CachedPromptTokens:N0}), completion {CompletionTokens:N0} (reasoning {ReasoningTokens:N0})";
}

public sealed class FoundryChatResult
{
    /// <summary>The message content: JSON text, never wrapped in a markdown fence.</summary>
    public required string Content { get; init; }

    public required string FinishReason { get; init; }

    /// <summary>The model the resource reports (for example gpt-5-mini-2025-08-07); the deployment name if absent.</summary>
    public required string Model { get; init; }

    public required FoundryUsage Usage { get; init; }

    /// <summary>HTTP calls made, retries included.</summary>
    public required int Calls { get; init; }

    public required TimeSpan Duration { get; init; }
}

public enum FoundryFailure
{
    /// <summary>Missing endpoint or key.</summary>
    Configuration,
    /// <summary>A non-success HTTP status that was not retried, or still failing after the retries.</summary>
    Http,
    /// <summary>No answer within <see cref="FoundryClientOptions.TimeoutSeconds"/>.</summary>
    Timeout,
    /// <summary>The model refused (message.refusal) or the content filter stopped it.</summary>
    Refused,
    /// <summary>Empty content, or cut off at the token limit, after the larger second budget too.</summary>
    Truncated,
    /// <summary>The response was not the chat completions shape.</summary>
    BadResponse,
}

/// <summary>
/// A failed completion. The message names the failure, HTTP status and the service's error code / message only:
/// never the prompt or the model's text, so it can be logged and stored (HIPAA, spec section 6).
/// </summary>
public sealed class FoundryException : Exception
{
    public FoundryException(FoundryFailure failure, string message, int? statusCode = null, FoundryUsage? usage = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        StatusCode = statusCode;
        Usage = usage ?? FoundryUsage.None;
    }

    public FoundryFailure Failure { get; }

    public int? StatusCode { get; }

    /// <summary>Tokens already spent before the failure (charged even though no result came back).</summary>
    public FoundryUsage Usage { get; }
}

public interface IFoundryChatClient
{
    /// <summary>The configured deployment name.</summary>
    string Deployment { get; }

    Task<FoundryChatResult> CompleteAsync(FoundryChatRequest request, CancellationToken ct);
}
