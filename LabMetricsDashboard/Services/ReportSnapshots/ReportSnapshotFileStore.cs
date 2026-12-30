using Azure.Identity;
using Azure.Storage.Blobs;

namespace LabMetricsDashboard.Services.ReportSnapshots;

/// <summary>
/// Read-only access to the weekly snapshot files (LRNMaster.dbo.ReportSnapshotFile.BlobPath), for the
/// snapshot viewer. The master file processor and LRN.SnapshotGenerator write them; this never writes.
/// </summary>
public interface IReportSnapshotFileStore
{
    /// <summary>The whole file in memory, up to <c>MasterDataSnapshot:MaxReadMB</c> (default 200 MB); throws when it is missing or larger.</summary>
    Task<byte[]> ReadAsync(string snapshotPath, CancellationToken ct);
}

/// <summary>
/// Same settings as the two services, section <c>MasterDataSnapshot</c>: <c>Storage</c> "Blob" (default) or
/// "LocalFolder" with <c>LocalFolder</c>; for Blob the Key Vault secrets <c>MasterDataSnapshot--BlobServiceUri</c>
/// and <c>MasterDataSnapshot--ContainerName</c>. Authenticates as the site's managed identity, which needs
/// Storage Blob Data Reader on the container - never a key or SAS.
/// </summary>
public sealed class ReportSnapshotFileStore : IReportSnapshotFileStore
{
    /// <summary>
    /// Default limit: larger files are refused rather than loaded into the web server's memory. A host that
    /// must read the big weekly files (LRN.SnapshotGenerator: a large lab's LINELEVEL.parquet) raises it with
    /// <c>MasterDataSnapshot:MaxReadMB</c>.
    /// </summary>
    public const long MaxFileBytes = 200L * 1024 * 1024;

    /// <summary>A file is read into one byte array, which .NET caps just under 2 GB.</summary>
    private const long HardMaxFileBytes = 2000L * 1024 * 1024;

    private readonly IConfiguration _configuration;
    private readonly Lazy<BlobContainerClient?> _container;

    public ReportSnapshotFileStore(IConfiguration configuration)
    {
        _configuration = configuration;
        _container = new Lazy<BlobContainerClient?>(CreateContainer, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The read limit in bytes: <c>MasterDataSnapshot:MaxReadMB</c>, else 200 MB; never over ~2 GB.</summary>
    public long MaxReadBytes
    {
        get
        {
            var mb = Section.GetValue<long?>("MaxReadMB");
            return mb is > 0 ? Math.Min(mb.Value * 1024 * 1024, HardMaxFileBytes) : MaxFileBytes;
        }
    }

    private IConfigurationSection Section => _configuration.GetSection("MasterDataSnapshot");

    private bool IsLocalFolder =>
        string.Equals(Section["Storage"], "LocalFolder", StringComparison.OrdinalIgnoreCase);

    public async Task<byte[]> ReadAsync(string snapshotPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(snapshotPath))
            throw new ArgumentException("No snapshot path.", nameof(snapshotPath));

        var max = MaxReadBytes;
        if (IsLocalFolder)
        {
            var file = ResolveLocal(snapshotPath);
            if (new FileInfo(file).Length > max)
                throw TooLarge(snapshotPath, max);
            return await File.ReadAllBytesAsync(file, ct);
        }

        var blob = _container.Value!.GetBlobClient(snapshotPath);
        var properties = await blob.GetPropertiesAsync(cancellationToken: ct);
        var length = properties.Value.ContentLength;
        if (length > max)
            throw TooLarge(snapshotPath, max);

        // Download straight into one array of the blob's size: DownloadContentAsync + ToArray would hold
        // the file twice, which matters for the big LINELEVEL files.
        var buffer = new byte[length];
        using (var target = new MemoryStream(buffer, writable: true))
            await blob.DownloadToAsync(target, ct);
        return buffer;
    }

    private static InvalidOperationException TooLarge(string snapshotPath, long max) =>
        new($"{snapshotPath} is larger than {max / 1024 / 1024} MB (MasterDataSnapshot:MaxReadMB).");

    private BlobContainerClient? CreateContainer()
    {
        if (IsLocalFolder) return null;

        var container = Section["ContainerName"]?.Trim();
        if (string.IsNullOrWhiteSpace(container))
            throw new InvalidOperationException(
                "MasterDataSnapshot:ContainerName is not set. Add the Key Vault secret MasterDataSnapshot--ContainerName " +
                "(the snapshot container the master file processor writes to).");
        if (!Uri.TryCreate(Section["BlobServiceUri"]?.Trim(), UriKind.Absolute, out var serviceUri) || serviceUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(
                "MasterDataSnapshot:BlobServiceUri is not set or not an https URI. Add the Key Vault secret " +
                "MasterDataSnapshot--BlobServiceUri (e.g. https://<account>.blob.core.windows.net).");

        return new BlobServiceClient(serviceUri, new DefaultAzureCredential()).GetBlobContainerClient(container);
    }

    private string ResolveLocal(string snapshotPath)
    {
        var root = Section["LocalFolder"];
        if (string.IsNullOrWhiteSpace(root)) root = "Snapshots";
        if (!Path.IsPathRooted(root)) root = Path.Combine(AppContext.BaseDirectory, root);

        var full = Path.GetFullPath(Path.Combine(root, snapshotPath.Replace('/', Path.DirectorySeparatorChar)));
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        // The path comes from the index; never let it walk out of the snapshot folder.
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Snapshot path '{snapshotPath}' resolves outside {rootFull}.");
        return full;
    }
}
