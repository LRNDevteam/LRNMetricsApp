namespace LRN.Foundry.Shared;

/// <summary>
/// The "Foundry" settings section: the Azure OpenAI resource and deployment, as LRN.AzBlobSync uses them.
/// The key itself is not here: it is read from Key Vault (secret <see cref="ApiKeySecretName"/>) by the host.
/// </summary>
public sealed class FoundryClientOptions
{
    public const string Section = "Foundry";

    /// <summary>For example https://lrn-labmetrics-insights-resource.openai.azure.com</summary>
    public string AzureOpenAiEndpoint { get; set; } = string.Empty;

    public string DeploymentName { get; set; } = "gpt-5-mini-labmetrics";

    /// <summary>json_schema output needs 2024-08-01-preview or later.</summary>
    public string ApiVersion { get; set; } = "2024-12-01-preview";

    /// <summary>Key Vault secret that holds the resource key. FOUNDRY_API_KEY, when set, is used instead.</summary>
    public string ApiKeySecretName { get; set; } = "lrn-foundry-api-key";

    /// <summary>gpt-5-mini counts its reasoning tokens toward this limit.</summary>
    public int MaxCompletionTokens { get; set; } = 16000;

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Retries after HTTP 429 / 500 / 502 / 503 / 504, waiting as Retry-After says (at most 60 s each).</summary>
    public int MaxTransientRetries { get; set; } = 3;
}
