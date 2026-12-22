using Microsoft.Data.SqlClient;

namespace LRN.ReportsApi.Security;

/// <summary>One connection string that breaks the policy. Never carries the string itself.</summary>
public sealed record SqlConnectionFinding(string Key, string Target, string Problem, bool Corrected);

/// <summary>
/// HIPAA checklist CC-08 for LRN.ReportsApi: every SQL connection - LRNMaster and each lab database -
/// must be encrypted in transit, must validate the server certificate, and must not use <c>sa</c>.
/// Same policy as LRN.MasterFileProcessorWorker.
///
/// <list type="bullet">
///   <item><b>Encrypt</b> off is switched on in memory, before any connection opens.</item>
///   <item><b>TrustServerCertificate=True</b> and an <b>sa</b> login are reported, not changed - the
///         fix (a trusted certificate, a dedicated login) is outside this process. With
///         <c>Security:SqlConnectionPolicy = Enforce</c> the API refuses to start until the vault
///         secret is fixed; with <c>Warn</c> it starts and logs each finding.</item>
/// </list>
/// </summary>
public static class SqlConnectionPolicy
{
    public const string ModeKey = "Security:SqlConnectionPolicy";
    public const string Enforce = "Enforce";
    public const string Warn = "Warn";

    /// <summary>Enforce unless configuration explicitly says Warn.</summary>
    public static bool IsEnforced(IConfiguration configuration) =>
        !string.Equals(configuration[ModeKey]?.Trim(), Warn, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks every <c>ConnectionStrings:*</c> value, switches encryption on where it is off, and
    /// returns what it found. The corrected value is written back through the configuration root,
    /// which sets it on every provider - including the Key Vault provider that
    /// <c>LabConnectionResolver</c> reads directly.
    /// </summary>
    public static IReadOnlyList<SqlConnectionFinding> Apply(IConfiguration configuration)
    {
        var findings = new List<SqlConnectionFinding>();

        foreach (var entry in configuration.GetSection("ConnectionStrings").GetChildren())
        {
            if (string.IsNullOrWhiteSpace(entry.Value)) continue;

            var (hardened, problems) = Evaluate(entry.Path, entry.Value);
            findings.AddRange(problems);

            if (hardened is not null)
                configuration[entry.Path] = hardened;
        }

        return findings;
    }

    public static (string? Hardened, IReadOnlyList<SqlConnectionFinding> Findings) Evaluate(string key, string connectionString)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            return (null, Array.Empty<SqlConnectionFinding>());
        }

        var target = $"{builder.DataSource}/{builder.InitialCatalog}";
        var findings = new List<SqlConnectionFinding>();
        string? hardened = null;

        if (builder.Encrypt == SqlConnectionEncryptOption.Optional)
        {
            builder.Encrypt = SqlConnectionEncryptOption.Mandatory;
            hardened = builder.ConnectionString;
            findings.Add(new SqlConnectionFinding(key, target,
                "Encrypt was off; switched to Encrypt=True for this process. Set Encrypt=True in the vault secret.",
                Corrected: true));
        }

        if (builder.TrustServerCertificate)
        {
            findings.Add(new SqlConnectionFinding(key, target,
                "TrustServerCertificate=True: the server certificate is not validated. Set TrustServerCertificate=False " +
                "in the vault secret (the server needs a certificate this machine trusts).",
                Corrected: false));
        }

        if (string.Equals(builder.UserID?.Trim(), "sa", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new SqlConnectionFinding(key, target,
                "Connects as 'sa'. Use a dedicated least-privilege login or the service's managed identity.",
                Corrected: false));
        }

        return (hardened, findings);
    }
}
