using Microsoft.Data.Sqlite;

namespace SqliteAspire.Tests;

public sealed class SqliteBackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sqlite-aspire-backup-{Guid.NewGuid():N}");
    private readonly string _livePath;
    private readonly string _backupDirectory;
    private readonly SqliteOptions _options;
    private readonly SqliteBackupService _service;

    public SqliteBackupServiceTests()
    {
        _livePath = Path.Combine(_root, "live.db");
        _backupDirectory = Path.Combine(_root, "backups");
        Directory.CreateDirectory(_backupDirectory);

        _options = new SqliteOptions
        {
            DatabasePath = _livePath,
            BackupDirectory = _backupDirectory,
            Pooling = false,
        };
        _service = new SqliteBackupService(_options);

        using var connection = new SqliteConnection(_options.ToConnectionString());
        connection.Open();
        Execute(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        Execute(connection, "INSERT INTO t(v) VALUES ('a'), ('b'), ('c')");
    }

    [Fact]
    public async Task BackupAsync_CreatesNonEmptyFileWithAllRows()
    {
        var destination = Path.Combine(_backupDirectory, "snapshot.db");

        var info = await _service.BackupAsync(destination);

        Assert.True(info.SizeBytes > 0);
        Assert.Equal(destination, info.Path);
        Assert.Equal(3, CountRows(destination));
    }

    [Fact]
    public async Task BackupAsync_ExistingDestination_ThrowsIOException()
    {
        var destination = Path.Combine(_backupDirectory, "existing.db");
        await File.WriteAllBytesAsync(destination, [1, 2, 3]);

        await Assert.ThrowsAsync<IOException>(() => _service.BackupAsync(destination));
    }

    [Fact]
    public async Task BackupAsync_ExistingDestination_LeavesDestinationUntouchedAndNoTempFiles()
    {
        var destination = Path.Combine(_backupDirectory, "existing.db");
        await File.WriteAllBytesAsync(destination, [1, 2, 3]);

        await Assert.ThrowsAsync<IOException>(() => _service.BackupAsync(destination));

        Assert.Equal([1, 2, 3], await File.ReadAllBytesAsync(destination));
        Assert.Empty(Directory.GetFiles(_backupDirectory, "*.tmp"));
    }

    [Fact]
    public async Task BackupAsync_CancelledToken_LeavesNoFilesBehind()
    {
        var destination = Path.Combine(_backupDirectory, "cancelled.db");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.BackupAsync(destination, cts.Token));

        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(_backupDirectory));
    }

    [Fact]
    public async Task RestoreAsync_AfterExtraInserts_RestoresRowCount()
    {
        var backup = Path.Combine(_backupDirectory, "before.db");
        await _service.BackupAsync(backup);

        using (var connection = new SqliteConnection(_options.ToConnectionString()))
        {
            connection.Open();
            Execute(connection, "INSERT INTO t(v) VALUES ('d'), ('e')");
        }
        Assert.Equal(5, CountRows(_livePath));

        await _service.RestoreAsync(backup);

        Assert.Equal(3, CountRows(_livePath));
    }

    [Fact]
    public async Task RestoreAsync_WithPooling_RestoresRowCount()
    {
        var pooledOptions = new SqliteOptions { DatabasePath = _livePath, BackupDirectory = _backupDirectory, Pooling = true };
        var service = new SqliteBackupService(pooledOptions);
        var backup = Path.Combine(_backupDirectory, "pooled-before.db");
        await service.BackupAsync(backup);

        using (var connection = new SqliteConnection(pooledOptions.ToConnectionString()))
        {
            connection.Open();
            Execute(connection, "INSERT INTO t(v) VALUES ('d'), ('e')");
        }
        Assert.Equal(5, CountRows(_livePath));

        await service.RestoreAsync(backup);

        Assert.Equal(3, CountRows(_livePath));
    }

    [Fact]
    public async Task RestoreAsync_WithUnrelatedPooledDatabase_SucceedsAndKeepsOtherDatabaseUsable()
    {
        var pooledOptions = new SqliteOptions { DatabasePath = _livePath, BackupDirectory = _backupDirectory, Pooling = true };
        var service = new SqliteBackupService(pooledOptions);
        var backup = Path.Combine(_backupDirectory, "unrelated-before.db");
        await service.BackupAsync(backup);

        var unrelatedConnectionString = new SqliteOptions
        {
            DatabasePath = Path.Combine(_root, "unrelated.db"),
            Pooling = true,
        }.ToConnectionString();
        using (var unrelated = new SqliteConnection(unrelatedConnectionString))
        {
            unrelated.Open();
            Execute(unrelated, "CREATE TABLE u(id INTEGER PRIMARY KEY)");
            Execute(unrelated, "INSERT INTO u(id) VALUES (1)");
        }

        using (var connection = new SqliteConnection(pooledOptions.ToConnectionString()))
        {
            connection.Open();
            Execute(connection, "INSERT INTO t(v) VALUES ('d'), ('e')");
        }
        Assert.Equal(5, CountRows(_livePath));

        await service.RestoreAsync(backup);

        Assert.Equal(3, CountRows(_livePath));
        using var reopened = new SqliteConnection(unrelatedConnectionString);
        reopened.Open();
        using var command = reopened.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM u";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public async Task RestoreAsync_MissingSource_ThrowsFileNotFoundException()
    {
        var missing = Path.Combine(_backupDirectory, "does-not-exist.db");

        await Assert.ThrowsAsync<FileNotFoundException>(() => _service.RestoreAsync(missing));
    }

    [Fact]
    public async Task BackupAsync_WhileAnotherConnectionHoldsReadTransaction_Succeeds()
    {
        var destination = Path.Combine(_backupDirectory, "during-read.db");

        using var reader = new SqliteConnection(_options.ToConnectionString());
        reader.Open();
        using var transaction = reader.BeginTransaction();
        using (var select = reader.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT COUNT(*) FROM t";
            Assert.Equal(3L, select.ExecuteScalar());
        }

        var info = await _service.BackupAsync(destination);

        Assert.True(info.SizeBytes > 0);
        Assert.Equal(3, CountRows(destination));
    }

    [Fact]
    public void BackupAsync_PathIsLiveDatabase_ThrowsArgumentExceptionSynchronously()
    {
        Assert.Throws<ArgumentException>(() => { _ = _service.BackupAsync(_livePath); });
    }

    [Fact]
    public void RestoreAsync_PathIsLiveDatabase_ThrowsArgumentExceptionSynchronously()
    {
        Assert.Throws<ArgumentException>(() => { _ = _service.RestoreAsync(_livePath); });
    }

    [Fact]
    public void BackupAsync_RelativePathResolvingToLiveDatabase_ThrowsArgumentExceptionSynchronously()
    {
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), _livePath);
        Assert.Equal(_livePath, Path.GetFullPath(relative));

        Assert.Throws<ArgumentException>(() => { _ = _service.BackupAsync(relative); });
    }

    [Fact]
    public void RestoreAsync_RelativePathResolvingToLiveDatabase_ThrowsArgumentExceptionSynchronously()
    {
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), _livePath);
        Assert.Equal(_livePath, Path.GetFullPath(relative));

        Assert.Throws<ArgumentException>(() => { _ = _service.RestoreAsync(relative); });
    }

    [Fact]
    public void BackupAsync_NullPath_ThrowsArgumentNullExceptionSynchronously()
    {
        Assert.Throws<ArgumentNullException>(() => { _ = _service.BackupAsync(null!); });
    }

    [Fact]
    public void RestoreAsync_NullPath_ThrowsArgumentNullExceptionSynchronously()
    {
        Assert.Throws<ArgumentNullException>(() => { _ = _service.RestoreAsync(null!); });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BackupAsync_EmptyOrWhiteSpacePath_ThrowsArgumentExceptionSynchronously(string path)
    {
        var exception = Assert.Throws<ArgumentException>(() => { _ = _service.BackupAsync(path); });

        Assert.Equal("destinationPath", exception.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void RestoreAsync_EmptyOrWhiteSpacePath_ThrowsArgumentExceptionSynchronously(string path)
    {
        var exception = Assert.Throws<ArgumentException>(() => { _ = _service.RestoreAsync(path); });

        Assert.Equal("sourcePath", exception.ParamName);
    }

    [Fact]
    public async Task RestoreAsync_BackupTakenInDeleteMode_ReappliesWalModeToLiveDatabase()
    {
        var backup = Path.Combine(_backupDirectory, "delete-mode.db");
        await _service.BackupAsync(backup);
        Assert.Equal("delete", ReadJournalMode(backup));
        Assert.Equal("delete", ReadJournalMode(_livePath));

        await _service.RestoreAsync(backup);

        Assert.Equal("wal", ReadJournalMode(_livePath));
        Assert.Equal(3, CountRows(_livePath));
    }

    [Fact]
    public async Task BackupAsync_AlreadyCancelledToken_ReturnsCanceledTaskAndCreatesNoFile()
    {
        var destination = Path.Combine(_backupDirectory, "pre-cancelled.db");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var task = _service.BackupAsync(destination, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(task.IsCanceled);
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.GetFiles(_backupDirectory));
    }

    [Fact]
    public async Task RestoreAsync_AlreadyCancelledToken_ReturnsCanceledTaskAndLeavesLiveDatabaseUnchanged()
    {
        var backup = Path.Combine(_backupDirectory, "pre-cancelled-restore.db");
        await _service.BackupAsync(backup);

        using (var connection = new SqliteConnection(_options.ToConnectionString()))
        {
            connection.Open();
            Execute(connection, "INSERT INTO t(v) VALUES ('d'), ('e')");
        }
        Assert.Equal(5, CountRows(_livePath));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var task = _service.RestoreAsync(backup, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(task.IsCanceled);
        Assert.Equal(5, CountRows(_livePath));
    }

    [Fact]
    public async Task BackupAsync_MissingNestedDirectories_CreatesThemAndWritesBackup()
    {
        var destination = Path.Combine(_backupDirectory, "2026", "12", "nested", "snapshot.db");
        Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));

        var info = await _service.BackupAsync(destination);

        Assert.True(Directory.Exists(Path.GetDirectoryName(destination)));
        Assert.Equal(destination, info.Path);
        Assert.Equal(3, CountRows(destination));
    }

    [Fact]
    public async Task BackupAsync_RelativeDestination_ReturnsAbsolutePathAndExactSizeBytes()
    {
        var expected = Path.Combine(_backupDirectory, "sized.db");
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), expected);

        var info = await _service.BackupAsync(relative);

        Assert.True(Path.IsPathFullyQualified(info.Path));
        Assert.Equal(expected, info.Path);
        Assert.Equal(new FileInfo(expected).Length, info.SizeBytes);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string ReadJournalMode(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        return (string)command.ExecuteScalar()!;
    }

    private static int CountRows(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM t";
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
