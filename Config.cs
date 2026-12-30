namespace IarServ;

public sealed class IarServOptions
{
    /// <summary>Kestrel listen URL(s), semicolon separated.</summary>
    public string Listen { get; set; } = "http://127.0.0.1:6020";

    /// <summary>If set, every request must carry X-Api-Key: &lt;key&gt; or Authorization: Bearer &lt;key&gt;.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Where finished .iar files and job records are kept.</summary>
    public string WorkDir { get; set; } = "./iar-jobs";

    /// <summary>Finished jobs (and their files) are deleted after this many hours. 0 = keep forever.</summary>
    public double JobRetentionHours { get; set; } = 24;

    /// <summary>How many archive jobs may run at once. Extra jobs wait (reported as "running").</summary>
    public int MaxConcurrentJobs { get; set; } = 2;

    /// <summary>Parallel asset fetches per job.</summary>
    public int AssetFetchConcurrency { get; set; } = 8;

    public DbOptions Inventory { get; set; } = new();
    public AssetOptions Assets { get; set; } = new();
    public KittycatOptions Kittycat { get; set; } = new();
    public SnapshotOptions Snapshots { get; set; } = new();
}

public sealed class DbOptions
{
    /// <summary>mysql | pgsql | kittycat</summary>
    public string Provider { get; set; } = "mysql";
    public string ConnectionString { get; set; } = "";
}

public sealed class AssetOptions
{
    /// <summary>db | fsassets | http | kittycat</summary>
    public string Source { get; set; } = "db";

    /// <summary>For db / fsassets. Empty = same provider/connection as Inventory.</summary>
    public string Provider { get; set; } = "";
    public string ConnectionString { get; set; } = "";

    /// <summary>fsassets: FSAssets BaseDirectory and SpoolDirectory.</summary>
    public string FsBaseDir { get; set; } = "";
    public string FsSpoolDir { get; set; } = "";

    /// <summary>http: Robust asset service base URL, e.g. http://robust.example:8003</summary>
    public string Url { get; set; } = "";
    public int HttpTimeoutSeconds { get; set; } = 60;
}

public sealed class KittycatOptions
{
    /// <summary>HTTPS URL of the installed kittycat.php file, without a query string.</summary>
    public string Url { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 180;
}

public sealed class SnapshotOptions
{
    // A stable UUID for the originating grid; never reuse it for a different grid.
    public string GridId { get; set; } = "";
    public string ConnectionString { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
}
