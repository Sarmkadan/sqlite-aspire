namespace SqliteAspire.Tests;

public sealed class SqliteBackupServicePruneTests : IDisposable
{
    private static readonly DateTime BaseTimeUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sqlite-aspire-prune-{Guid.NewGuid():N}");
    private readonly string _backupDirectory;

    public SqliteBackupServicePruneTests()
    {
        _backupDirectory = Path.Combine(_root, "backups");
        Directory.CreateDirectory(_backupDirectory);

        // backup-4.db is the newest (BaseTimeUtc + 4 minutes), backup-0.db the oldest.
        for (var i = 0; i < 5; i++)
        {
            var path = Path.Combine(_backupDirectory, $"backup-{i}.db");
            File.WriteAllText(path, "dummy");
            File.SetLastWriteTimeUtc(path, BaseTimeUtc.AddMinutes(i));
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ListBackupsAsync_ReturnsAllBackupsNewestFirst()
    {
        var service = CreateService(_backupDirectory, retentionCount: 24);

        var backups = await service.ListBackupsAsync();

        Assert.Equal(
            ["backup-4.db", "backup-3.db", "backup-2.db", "backup-1.db", "backup-0.db"],
            backups.Select(b => Path.GetFileName(b.Path)));
        Assert.Equal(backups.OrderByDescending(b => b.CreatedAtUtc), backups);
    }

    [Fact]
    public async Task ListBackupsAsync_NameTimestampsDisagreeWithFileTimes_OrderedByName()
    {
        var directory = Path.Combine(_root, "named");
        Directory.CreateDirectory(directory);

        // File times run opposite to the names, so only the name can give the right order.
        CreateBackupFile(directory, "orders-20260101-000000.db", creationTimeUtc: BaseTimeUtc.AddDays(2), lastWriteTimeUtc: BaseTimeUtc.AddDays(2));
        CreateBackupFile(directory, "orders-20260103-000000.db", creationTimeUtc: BaseTimeUtc, lastWriteTimeUtc: BaseTimeUtc);
        CreateBackupFile(directory, "orders-20260102-000000.db", creationTimeUtc: BaseTimeUtc.AddDays(1), lastWriteTimeUtc: BaseTimeUtc.AddDays(1));
        var service = CreateService(directory, retentionCount: 24);

        var backups = await service.ListBackupsAsync();

        Assert.Equal(
            ["orders-20260103-000000.db", "orders-20260102-000000.db", "orders-20260101-000000.db"],
            backups.Select(b => Path.GetFileName(b.Path)));
        Assert.Equal(new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), backups[0].CreatedAtUtc);
    }

    [Fact]
    public async Task ListBackupsAsync_NonMatchingNames_FallBackToLastWriteTime()
    {
        var directory = Path.Combine(_root, "fallback");
        Directory.CreateDirectory(directory);

        // The name-matched file's last write is ignored; the others' creation times are ignored.
        CreateBackupFile(directory, "orders-20260101-000000.db", creationTimeUtc: BaseTimeUtc.AddYears(-1), lastWriteTimeUtc: BaseTimeUtc.AddMonths(3));
        CreateBackupFile(directory, "copy.db", creationTimeUtc: BaseTimeUtc.AddYears(-1), lastWriteTimeUtc: BaseTimeUtc.AddMonths(1));
        CreateBackupFile(directory, "archive.bak", creationTimeUtc: BaseTimeUtc.AddYears(1), lastWriteTimeUtc: BaseTimeUtc.AddMonths(-1));
        var service = CreateService(directory, retentionCount: 24);

        var backups = await service.ListBackupsAsync();

        Assert.Equal(
            ["copy.db", "orders-20260101-000000.db", "archive.bak"],
            backups.Select(b => Path.GetFileName(b.Path)));
        Assert.Equal(
            [BaseTimeUtc.AddMonths(1), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), BaseTimeUtc.AddMonths(-1)],
            backups.Select(b => b.CreatedAtUtc.UtcDateTime));
    }

    [Fact]
    public async Task ListBackupsAsync_EqualTimestamps_OrderedByPath()
    {
        var directory = Path.Combine(_root, "ties");
        Directory.CreateDirectory(directory);
        CreateBackupFile(directory, "b.db", creationTimeUtc: BaseTimeUtc, lastWriteTimeUtc: BaseTimeUtc);
        CreateBackupFile(directory, "a.db", creationTimeUtc: BaseTimeUtc, lastWriteTimeUtc: BaseTimeUtc);
        var service = CreateService(directory, retentionCount: 24);

        var backups = await service.ListBackupsAsync();

        Assert.Equal(["a.db", "b.db"], backups.Select(b => Path.GetFileName(b.Path)));
    }

    [Fact]
    public async Task ListBackupsAsync_EmptyDirectory_ReturnsEmptyList()
    {
        var emptyDirectory = Path.Combine(_root, "empty");
        Directory.CreateDirectory(emptyDirectory);
        var service = CreateService(emptyDirectory, retentionCount: 2);

        var backups = await service.ListBackupsAsync();

        Assert.Empty(backups);
    }

    [Fact]
    public async Task ListBackupsAsync_MissingDirectory_ReturnsEmptyList()
    {
        var missingDirectory = Path.Combine(_root, "does-not-exist");
        var service = CreateService(missingDirectory, retentionCount: 2);

        var backups = await service.ListBackupsAsync();

        Assert.Empty(backups);
    }

    [Fact]
    public async Task PruneAsync_RetentionTwo_DeletesThreeOldestAndKeepsTwoNewest()
    {
        var service = CreateService(_backupDirectory, retentionCount: 2);

        var deleted = await service.PruneAsync();

        Assert.Equal(3, deleted);
        Assert.Equal(
            ["backup-3.db", "backup-4.db"],
            Directory.GetFiles(_backupDirectory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task PruneAsync_RetentionAboveFileCount_DeletesNothing()
    {
        var service = CreateService(_backupDirectory, retentionCount: 10);

        var deleted = await service.PruneAsync();

        Assert.Equal(0, deleted);
        Assert.Equal(5, Directory.GetFiles(_backupDirectory).Length);
    }

    [Fact]
    public async Task PruneAsync_NullBackupDirectory_ListsNothingAndDeletesNothing()
    {
        var service = CreateService(backupDirectory: null, retentionCount: 2);

        var backups = await service.ListBackupsAsync();
        var deleted = await service.PruneAsync();

        Assert.Empty(backups);
        Assert.Equal(0, deleted);
        Assert.Equal(5, Directory.GetFiles(_backupDirectory).Length);
    }

    [Fact]
    public async Task PruneAsync_LiveDatabaseInBackupDirectory_OldestAndRetentionOne_SurvivesWithSidecars()
    {
        // The live database lives in the backup directory and is older than every backup.
        var livePath = Path.Combine(_backupDirectory, "live.db");
        File.WriteAllText(livePath, "live");
        File.SetLastWriteTimeUtc(livePath, BaseTimeUtc.AddMinutes(-1));
        File.WriteAllText(livePath + "-wal", "wal");
        File.WriteAllText(livePath + "-shm", "shm");
        File.WriteAllText(livePath + "-journal", "journal");

        var service = new SqliteBackupService(new SqliteOptions
        {
            DatabasePath = livePath,
            BackupDirectory = _backupDirectory,
            BackupRetentionCount = 1,
            Pooling = false,
        });

        var deleted = await service.PruneAsync();

        Assert.Equal(4, deleted);
        Assert.True(File.Exists(livePath));
        Assert.True(File.Exists(livePath + "-wal"));
        Assert.True(File.Exists(livePath + "-shm"));
        Assert.True(File.Exists(livePath + "-journal"));
        Assert.Equal("live", File.ReadAllText(livePath));
        Assert.True(File.Exists(Path.Combine(_backupDirectory, "backup-4.db")));
    }

    private static void CreateBackupFile(string directory, string name, DateTime creationTimeUtc, DateTime lastWriteTimeUtc)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "dummy");
        File.SetCreationTimeUtc(path, creationTimeUtc);
        File.SetLastWriteTimeUtc(path, lastWriteTimeUtc);
    }

    private SqliteBackupService CreateService(string? backupDirectory, int retentionCount)
        => new(new SqliteOptions
        {
            DatabasePath = Path.Combine(_root, "live.db"),
            BackupDirectory = backupDirectory,
            BackupRetentionCount = retentionCount,
            Pooling = false,
        });
}
