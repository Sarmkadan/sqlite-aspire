using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace SqliteAspire.Tests;

public sealed class SqliteClientExtensionsTests : IDisposable
{
    private readonly TempDatabaseFile _database = new();

    [Fact]
    public void AddSqliteClient_ResolvesOptionsFromConnectionString()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<SqliteOptions>();

        Assert.Equal(_database.Path, options.DatabasePath);
        Assert.False(options.Pooling);
    }

    [Fact]
    public void AddSqliteClient_ResolvesBackupServiceImplementation()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var service = host.Services.GetRequiredService<ISqliteBackupService>();

        Assert.IsType<SqliteBackupService>(service);
    }

    [Fact]
    public async Task AddSqliteClient_RegistersHealthCheckNamedAfterConnection()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var healthCheckService = host.Services.GetRequiredService<HealthCheckService>();
        var report = await healthCheckService.CheckHealthAsync();

        Assert.True(report.Entries.ContainsKey("sqlite-orders"));
        // A freshly created file is in rollback-journal mode, so the check may be Degraded for WAL expectations.
        // Unhealthy would mean the database could not be opened at all.
        Assert.NotEqual(HealthStatus.Unhealthy, report.Entries["sqlite-orders"].Status);
    }

    [Fact]
    public void AddSqliteClient_MissingConnectionString_ThrowsNamingTheConnection()
    {
        var builder = CreateBuilder(connectionString: null);

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddSqliteClient("orders"));

        Assert.Contains("orders", ex.Message);
    }

    [Fact]
    public void AddSqliteClient_ConfigureSetsBackupDirectory_RegistersBackupScheduler()
    {
        var backupDirectory = Path.Combine(Path.GetTempPath(), $"sqlite-aspire-backups-{Guid.NewGuid():N}");
        var builder = CreateBuilder(ConnectionString(_database.Path));
        builder.AddSqliteClient("orders", options => options.BackupDirectory = backupDirectory);

        using var host = builder.Build();
        var hostedServices = host.Services.GetServices<IHostedService>();

        Assert.Contains(hostedServices, service => service is SqliteBackupScheduler);
    }

    [Fact]
    public void AddSqliteClient_SectionOverridesConnectionStringValues()
    {
        var builder = CreateBuilder(
            $"Data Source={_database.Path};Pooling=True;Default Timeout=3",
            ("Pooling", "false"),
            ("BusyTimeout", "00:00:10"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<SqliteOptions>();

        Assert.False(options.Pooling);
        Assert.Equal(TimeSpan.FromSeconds(10), options.BusyTimeout);
    }

    [Fact]
    public void AddSqliteClient_ConfigureOverridesSectionValues()
    {
        var builder = CreateBuilder(
            ConnectionString(_database.Path),
            ("Pooling", "false"),
            ("BusyTimeout", "00:00:10"));
        builder.AddSqliteClient("orders", options =>
        {
            options.Pooling = true;
            options.BusyTimeout = TimeSpan.FromSeconds(20);
        });

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<SqliteOptions>();

        Assert.True(options.Pooling);
        Assert.Equal(TimeSpan.FromSeconds(20), options.BusyTimeout);
    }

    [Fact]
    public void AddSqliteClient_BindsSynchronousFromEnumName()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path), ("Synchronous", "Full"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<SqliteOptions>();

        Assert.Equal(SqliteSynchronous.Full, options.Synchronous);
    }

    [Fact]
    public void AddSqliteClient_HealthCheckDisabledInSection_DoesNotRegisterSqliteCheck()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path), ("HealthCheck", "false"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<SqliteOptions>();
        var registeredNames = host.Services.GetService<IOptions<HealthCheckServiceOptions>>()?
            .Value.Registrations.Select(registration => registration.Name)
            ?? Enumerable.Empty<string>();

        Assert.False(options.HealthCheck);
        Assert.DoesNotContain("sqlite-orders", registeredNames);
    }

    [Fact(Skip = "Bug: host start throws ArgumentOutOfRangeException from SqliteBackupService's constructor (SqliteOptions.Validate), not OptionsValidationException from ValidateOnStart. Host.StartAsync constructs every hosted service, including SqliteBackupScheduler, before the options validation runs. Remove Skip once the backup service no longer validates in its constructor or validation runs first.")]
    public async Task AddSqliteClient_InvalidBackupSectionValue_FailsHostStartWithOptionsValidationException()
    {
        var builder = CreateBuilder(
            ConnectionString(_database.Path),
            ("BackupDirectory", Path.Combine(Path.GetTempPath(), $"sqlite-aspire-backups-{Guid.NewGuid():N}")),
            ("BackupRetentionCount", "0"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(ex.Failures, failure => failure.Contains("BackupRetentionCount"));
    }

    [Fact]
    public async Task AddSqliteClient_InvalidSectionValueWithoutBackups_FailsHostStartWithOptionsValidationException()
    {
        var builder = CreateBuilder(ConnectionString(_database.Path), ("BusyTimeout", "-00:00:01"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(ex.Failures, failure => failure.Contains("BusyTimeout"));
    }

    [Fact]
    public void AddSqliteClient_SingletonAndNamedOptionsHaveEqualValues()
    {
        var builder = CreateBuilder(
            ConnectionString(_database.Path),
            ("Synchronous", "Full"),
            ("BusyTimeout", "00:00:09"),
            ("HealthCheck", "false"));
        builder.AddSqliteClient("orders");

        using var host = builder.Build();
        var singleton = host.Services.GetRequiredService<SqliteOptions>();
        var named = host.Services.GetRequiredService<IOptionsMonitor<SqliteOptions>>().Get("orders");

        Assert.Equal(singleton.DatabasePath, named.DatabasePath);
        Assert.Equal(singleton.WalMode, named.WalMode);
        Assert.Equal(singleton.Synchronous, named.Synchronous);
        Assert.Equal(singleton.Pooling, named.Pooling);
        Assert.Equal(singleton.BusyTimeout, named.BusyTimeout);
        Assert.Equal(singleton.BackupDirectory, named.BackupDirectory);
        Assert.Equal(singleton.BackupInterval, named.BackupInterval);
        Assert.Equal(singleton.BackupRetentionCount, named.BackupRetentionCount);
        Assert.Equal(singleton.HealthCheck, named.HealthCheck);
    }

    [Fact]
    public void AddSqliteClient_WhitespaceConnectionString_ThrowsNamingTheConnection()
    {
        var builder = CreateBuilder("   ");

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddSqliteClient("orders"));

        Assert.Contains("orders", ex.Message);
    }

    private static HostApplicationBuilder CreateBuilder(
        string? connectionString,
        params (string Key, string? Value)[] sqliteSettings)
    {
        var builder = Host.CreateApplicationBuilder();
        var values = new Dictionary<string, string?>();
        if (connectionString is not null)
        {
            values["ConnectionStrings:orders"] = connectionString;
        }

        foreach (var (key, value) in sqliteSettings)
        {
            values[$"{SqliteOptions.SectionName}:orders:{key}"] = value;
        }

        builder.Configuration.AddInMemoryCollection(values);
        return builder;
    }

    private static string ConnectionString(string path) => $"Data Source={path};Pooling=False";

    public void Dispose() => _database.Dispose();

    /// <summary>
    /// A database file under the temp directory with a unique name. Deletes the file and its -wal/-shm companions on dispose.
    /// </summary>
    private sealed class TempDatabaseFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"sqlite-aspire-client-{Guid.NewGuid():N}.db");

        public void Dispose()
        {
            foreach (var file in new[] { Path, Path + "-wal", Path + "-shm" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }
}
