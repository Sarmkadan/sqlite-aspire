using Microsoft.Data.Sqlite;

namespace SqliteAspire;

/// <summary>
/// Configuration for a <see cref="SqliteResource"/>: journal mode, pooling, busy timeout and backup policy.
/// </summary>
/// <remarks>
/// At runtime, <c>AddSqliteClient</c> binds per-connection overrides from <c>Sqlite:{connectionName}</c>.
/// The appsettings shape is:
/// <code language="json">
/// {
///   "Sqlite": {
///     "orders": {
///       "WalMode": true,
///       "Synchronous": "Normal",
///       "Pooling": true,
///       "BusyTimeout": "00:00:05",
///       "BackupDirectory": "/var/backups/orders",
///       "BackupInterval": "01:00:00",
///       "BackupRetentionCount": 24,
///       "HealthCheck": true
///     }
///   }
/// }
/// </code>
/// Keys are optional and match the property names. <c>DatabasePath</c> and <c>Pooling</c> may also be set here, but they
/// are normally taken from <c>ConnectionStrings:{connectionName}</c>; values in this section override the connection string.
/// </remarks>
public sealed class SqliteOptions
{
    /// <summary>Configuration section name. Per-connection overrides live under <c>Sqlite:{connectionName}</c>.</summary>
    public const string SectionName = "Sqlite";

    /// <summary>Absolute or app-relative path to the database file. <c>":memory:"</c> for an in-memory database.</summary>
    public string DatabasePath { get; set; } = "app.db";

    /// <summary>Enables <c>PRAGMA journal_mode=WAL</c> on first open. Default: <see langword="true"/>.</summary>
    public bool WalMode { get; set; } = true;

    /// <summary><c>PRAGMA synchronous</c> level. <c>NORMAL</c> is the recommended pairing with WAL.</summary>
    public SqliteSynchronous Synchronous { get; set; } = SqliteSynchronous.Normal;

    /// <summary>Enables ADO.NET connection pooling (<c>Pooling=True</c> in the connection string). Default: <see langword="true"/>.</summary>
    public bool Pooling { get; set; } = true;

    /// <summary>Time a writer waits on a locked database before failing with SQLITE_BUSY.</summary>
    public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Directory for periodic backups. <see langword="null"/> disables scheduled backups.</summary>
    public string? BackupDirectory { get; set; }

    /// <summary>Interval between scheduled backups. Ignored when <see cref="BackupDirectory"/> is <see langword="null"/>.</summary>
    public TimeSpan BackupInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Number of most recent backup files to keep. Older files are deleted after each successful backup.</summary>
    public int BackupRetentionCount { get; set; } = 24;

    /// <summary>Registers a health check that opens a connection and runs <c>PRAGMA quick_check</c>.</summary>
    public bool HealthCheck { get; set; } = true;

    /// <summary>
    /// Checks that the options describe a usable configuration. Backup settings are only checked when
    /// <see cref="BackupDirectory"/> is set.
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="DatabasePath"/> is <see langword="null"/>, empty or white space; or <see cref="WalMode"/> is <see langword="true"/> for <c>":memory:"</c>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="BusyTimeout"/> is negative; or <see cref="BackupDirectory"/> is set and <see cref="BackupInterval"/> is
    /// zero or negative, or <see cref="BackupRetentionCount"/> is less than 1; or <see cref="Synchronous"/> is not a defined value.
    /// </exception>
    public void Validate()
    {
        var violation = CollectViolations().FirstOrDefault();
        if (violation is null)
        {
            return;
        }

        throw violation.OutOfRange
            ? new ArgumentOutOfRangeException(violation.ParamName, violation.Message)
            : new ArgumentException(violation.Message, violation.ParamName);
    }

    /// <summary>
    /// Lists every rule the options break, using the same checks as <see cref="Validate"/>.
    /// </summary>
    /// <returns>Human-readable messages in check order, or an empty list when the options are valid. The first message is the one <see cref="Validate"/> throws.</returns>
    internal IReadOnlyList<string> GetValidationErrors() =>
        CollectViolations().Select(violation => violation.Message).ToList();

    private List<Violation> CollectViolations()
    {
        var violations = new List<Violation>();

        if (string.IsNullOrWhiteSpace(DatabasePath))
        {
            violations.Add(new Violation(nameof(DatabasePath), $"{nameof(DatabasePath)} must not be empty.", OutOfRange: false));
        }

        if (BusyTimeout < TimeSpan.Zero)
        {
            violations.Add(new Violation(nameof(BusyTimeout), $"{nameof(BusyTimeout)} must not be negative.", OutOfRange: true));
        }

        if (BackupDirectory is not null)
        {
            if (BackupInterval <= TimeSpan.Zero)
            {
                violations.Add(new Violation(
                    nameof(BackupInterval),
                    $"{nameof(BackupInterval)} must be greater than zero when {nameof(BackupDirectory)} is set.",
                    OutOfRange: true));
            }

            if (BackupRetentionCount < 1)
            {
                violations.Add(new Violation(
                    nameof(BackupRetentionCount),
                    $"{nameof(BackupRetentionCount)} must be at least 1 when {nameof(BackupDirectory)} is set.",
                    OutOfRange: true));
            }
        }

        if (!Enum.IsDefined(Synchronous))
        {
            violations.Add(new Violation(
                nameof(Synchronous),
                $"{nameof(Synchronous)} must be a defined {nameof(SqliteSynchronous)} value; got {(int)Synchronous}.",
                OutOfRange: true));
        }

        if (WalMode && DatabasePath == ":memory:")
        {
            violations.Add(new Violation(
                nameof(WalMode),
                $"{nameof(WalMode)} is not supported for an in-memory database; set {nameof(WalMode)} to false.",
                OutOfRange: false));
        }

        return violations;
    }

    private sealed record Violation(string ParamName, string Message, bool OutOfRange);

    /// <summary>
    /// Builds a Microsoft.Data.Sqlite connection string from the current options.
    /// </summary>
    /// <returns>A connection string suitable for <c>SqliteConnection</c>.</returns>
    /// <exception cref="ArgumentException">The options are invalid. See <see cref="Validate"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The options are invalid. See <see cref="Validate"/>.</exception>
    public string ToConnectionString()
    {
        Validate();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = Pooling,
            DefaultTimeout = ToWholeSeconds(BusyTimeout),
            Mode = DatabasePath == ":memory:" ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
        };

        return builder.ToString();
    }

    /// <summary>
    /// Converts a busy timeout to the whole seconds used by the connection string. Fractional seconds round up so a
    /// positive timeout never becomes 0, which Microsoft.Data.Sqlite treats as no timeout.
    /// </summary>
    private static int ToWholeSeconds(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return 0;
        }

        return (int)Math.Min(Math.Ceiling(timeout.TotalSeconds), int.MaxValue);
    }
}

/// <summary>Values for <c>PRAGMA synchronous</c>.</summary>
public enum SqliteSynchronous
{
    /// <summary>No fsync. Fastest, unsafe on power loss.</summary>
    Off = 0,

    /// <summary>Fsync at WAL checkpoints. Safe with WAL, may lose last transactions on power loss.</summary>
    Normal = 1,

    /// <summary>Fsync on every commit. Slowest, durable.</summary>
    Full = 2,
}
