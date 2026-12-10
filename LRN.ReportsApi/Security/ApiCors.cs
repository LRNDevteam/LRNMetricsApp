namespace LRN.ReportsApi.Security;

/// <summary>
/// Browser origins allowed to call the API with credentials (HIPAA checklist API-10).
/// LRN Metrics and the AR Workbench are both served from www.lrnanalytics.com; never "*".
/// Localhost is for local Vite/React debugging only - allowing it in production with credentials
/// would let any process on a user's machine call the API as that user.
/// </summary>
public static class ApiCors
{
    public static readonly IReadOnlyList<string> ProductionOrigins = new[]
    {
        "https://www.lrnanalytics.com",
        "https://lrnanalytics.com"
    };

    public static readonly IReadOnlyList<string> DevelopmentOrigins = new[]
    {
        "http://localhost:5173",
        "https://localhost:5173",
        "http://localhost:5174",
        "https://localhost:5174",
        "http://localhost:3000",
        "https://localhost:3000"
    };

    public static IReadOnlyList<string> Origins(bool isDevelopment) =>
        isDevelopment ? ProductionOrigins.Concat(DevelopmentOrigins).ToList() : ProductionOrigins;
}
