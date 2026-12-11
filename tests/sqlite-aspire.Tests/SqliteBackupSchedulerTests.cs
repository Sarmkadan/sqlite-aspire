using System.Globalization;
using Microsoft.Extensions.Logging;

namespace SqliteAspire.Tests;

public sealed class SqliteBackupSchedulerTests : IDisposable
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sqlite-aspire-scheduler-{Guid.NewGuid():N}");
    private readonly string _backupDirectory;
    private readonly string _databasePath;

    public SqliteBackupSchedulerTests()
    {
        _backupDirectory = Path.Combine(_root, "backups");
        _databasePath = Path.Combine(_root, "orders.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NoBackupDirectory_CompletesImmediatelyWithoutCallingService()
    {
        var fake = new FakeBackupService();
        var logger = new CapturingLogger();
        var options = CreateOptions(backupDirectory: null);
        using var scheduler = new SqliteBackupScheduler(fake, options, logger);

        await scheduler.StartAsync(CancellationToken.None);

        await scheduler.ExecuteTask!.WaitAsync(WaitTimeout);
        Assert.True(scheduler.ExecuteTask.IsCompletedSuccessfully);
        Assert.Empty(fake.Calls);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ExecuteAsync_EachTick_BacksUpIntoDirectoryWithTimestampedNameThenPrunes()
    {
        var fake = new FakeBackupService();
        var logger = new CapturingLogger();
        using var scheduler = new SqliteBackupScheduler(fake, CreateOptions(_backupDirectory), logger);

        var before = DateTime.UtcNow;
        await scheduler.StartAsync(CancellationToken.None);
        await fake.WaitUntilAsync(calls => calls.Any(c => c == "prune"));
        var after = DateTime.UtcNow;
        await StopAsync(scheduler);

        var destination = fake.BackupDestinations.First();
        Assert.Equal(_backupDirectory, Path.GetDirectoryName(destination));

        var fileName = Path.GetFileName(destination);
        Assert.Matches(@"^orders-\d{8}-\d{6}\.db$", fileName);
        var stamp = DateTime.ParseExact(
            fileName["orders-".Length..^3],
            "yyyyMMdd-HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        Assert.InRange(stamp, before.AddSeconds(-1), after);

        Assert.StartsWith("backup:", fake.Calls[0], StringComparison.Ordinal);
        Assert.Equal("prune", fake.Calls[1]);
    }

    [Fact]
    public async Task ExecuteAsync_BackupThrowsIOException_LogsErrorSkipsPruneAndNextTickRuns()
    {
        var attempts = 0;
        var fake = new FakeBackupService
        {
            OnBackup = (path, _) =>
            {
                if (attempts++ == 0)
                {
                    throw new IOException("disk full");
                }

                return Task.FromResult(new SqliteBackupInfo(path, DateTimeOffset.UtcNow, 1024));
            },
        };
        var logger = new CapturingLogger();
        using var scheduler = new SqliteBackupScheduler(fake, CreateOptions(_backupDirectory), logger);

        await scheduler.StartAsync(CancellationToken.None);
        await fake.WaitUntilAsync(calls => calls.Count(c => c == "prune") >= 1 && calls.Count(c => c.StartsWith("backup:", StringComparison.Ordinal)) >= 2);
        await StopAsync(scheduler);

        // The failing tick never reaches prune: the first prune follows the second (successful) backup.
        Assert.Equal(["backup", "backup", "prune"], fake.Calls.Take(3).Select(c => c.Split(':')[0]));

        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.IsType<IOException>(error.Exception);
        Assert.True(scheduler.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StopAsync_BackupInFlight_CancelsItWithoutLoggingError()
    {
        var fake = new FakeBackupService
        {
            OnBackup = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new SqliteBackupInfo("unreachable", DateTimeOffset.UtcNow, 0);
            },
        };
        var logger = new CapturingLogger();
        using var scheduler = new SqliteBackupScheduler(fake, CreateOptions(_backupDirectory), logger);

        await scheduler.StartAsync(CancellationToken.None);
        await fake.WaitUntilAsync(calls => calls.Any(c => c.StartsWith("backup:", StringComparison.Ordinal)));

        // If the in-flight backup ignored cancellation, StopAsync would hang until the timeout token fired.
        await StopAsync(scheduler);

        Assert.True(scheduler.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain("prune", fake.Calls);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task ExecuteAsync_OperationCanceledNotFromStoppingToken_LogsErrorAndKeepsRunning()
    {
        var attempts = 0;
        var fake = new FakeBackupService
        {
            OnBackup = (path, _) =>
            {
                if (attempts++ == 0)
                {
                    throw new OperationCanceledException("backup timed out internally");
                }

                return Task.FromResult(new SqliteBackupInfo(path, DateTimeOffset.UtcNow, 1024));
            },
        };
        var logger = new CapturingLogger();
        using var scheduler = new SqliteBackupScheduler(fake, CreateOptions(_backupDirectory), logger);

        await scheduler.StartAsync(CancellationToken.None);
        await fake.WaitUntilAsync(calls => calls.Count(c => c.StartsWith("backup:", StringComparison.Ordinal)) >= 2);
        await StopAsync(scheduler);

        var error = logger.Entries.First(e => e.Level == LogLevel.Error);
        Assert.IsType<OperationCanceledException>(error.Exception);

        // Rethrowing would have faulted the hosted service; it must finish cleanly on stop.
        Assert.True(scheduler.ExecuteTask!.IsCompletedSuccessfully);
    }

    private SqliteOptions CreateOptions(string? backupDirectory) => new()
    {
        DatabasePath = _databasePath,
        BackupDirectory = backupDirectory,
        BackupInterval = TickInterval,
    };

    private static async Task StopAsync(SqliteBackupScheduler scheduler)
    {
        using var stopCts = new CancellationTokenSource(WaitTimeout);
        await scheduler.StopAsync(stopCts.Token);
    }

    /// <summary>
    /// Records every call in order as <c>backup:&lt;path&gt;</c> or <c>prune</c>, and lets tests wait for a state.
    /// </summary>
    private sealed class FakeBackupService : ISqliteBackupService
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        private readonly List<string> _destinations = [];
        private readonly List<(Func<IReadOnlyList<string>, bool> Predicate, TaskCompletionSource Signal)> _waiters = [];

        /// <summary>Behaviour of <see cref="BackupAsync"/>. Defaults to a successful backup.</summary>
        public Func<string, CancellationToken, Task<SqliteBackupInfo>>? OnBackup { get; set; }

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls.ToArray();
                }
            }
        }

        public IReadOnlyList<string> BackupDestinations
        {
            get
            {
                lock (_gate)
                {
                    return _destinations.ToArray();
                }
            }
        }

        public async Task<SqliteBackupInfo> BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _destinations.Add(destinationPath);
            }

            Record("backup:" + destinationPath);

            if (OnBackup is not null)
            {
                return await OnBackup(destinationPath, cancellationToken);
            }

            return new SqliteBackupInfo(destinationPath, DateTimeOffset.UtcNow, 1024);
        }

        public Task<int> PruneAsync(CancellationToken cancellationToken = default)
        {
            Record("prune");
            return Task.FromResult(0);
        }

        public Task RestoreAsync(string sourcePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Not used by the scheduler.");

        public Task<IReadOnlyList<SqliteBackupInfo>> ListBackupsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Not used by the scheduler.");

        /// <summary>Completes when the recorded calls satisfy <paramref name="predicate"/>, or fails after a bounded wait.</summary>
        public Task WaitUntilAsync(Func<IReadOnlyList<string>, bool> predicate)
        {
            TaskCompletionSource signal;
            lock (_gate)
            {
                if (predicate(_calls.ToArray()))
                {
                    return Task.CompletedTask;
                }

                signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((predicate, signal));
            }

            return signal.Task.WaitAsync(WaitTimeout);
        }

        private void Record(string call)
        {
            lock (_gate)
            {
                _calls.Add(call);
                var snapshot = _calls.ToArray();

                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Predicate(snapshot))
                    {
                        _waiters[i].Signal.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);

    /// <summary>Keeps every log entry in memory so tests can assert on levels and exceptions.</summary>
    private sealed class CapturingLogger : ILogger<SqliteBackupScheduler>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, exception, formatter(state, exception)));
            }
        }
    }
}
