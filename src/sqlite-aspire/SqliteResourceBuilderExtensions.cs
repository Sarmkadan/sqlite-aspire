using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace SqliteAspire;

/// <summary>
/// Fluent extensions for adding and configuring a <see cref="SqliteResource"/> in an Aspire app host.
/// </summary>
public static class SqliteResourceBuilderExtensions
{
    /// <summary>
    /// Adds a SQLite database resource to the distributed application.
    /// </summary>
    /// <param name="builder">The app host builder.</param>
    /// <param name="name">Resource name; also the connection string key for dependents.</param>
    /// <param name="databasePath">Path to the database file. Defaults to <c>{name}.db</c> in the app host directory.</param>
    /// <returns>A resource builder for further configuration.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/>, empty, or white space.</exception>
    public static IResourceBuilder<SqliteResource> AddSqlite(
        this IDistributedApplicationBuilder builder,
        string name,
        string? databasePath = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var path = databasePath ?? Path.Combine(builder.AppHostDirectory, $"{name}.db");

        if (path != ":memory:")
        {
            path = Path.GetFullPath(path, builder.AppHostDirectory);

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        // WAL cannot be used on an in-memory database, so it is turned off for ":memory:" (otherwise validation fails).
        var options = new SqliteOptions { DatabasePath = path, WalMode = path != ":memory:" };
        var resource = new SqliteResource(name, options);

        return builder.AddResource(resource);
    }

    /// <summary>
    /// Enables or disables WAL journal mode.
    /// <para>
    /// WAL with <c>synchronous=NORMAL</c> is the recommended pairing, but it is not enforced:
    /// the <see cref="SqliteOptions.Synchronous"/> setting is left as configured.
    /// </para>
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="enabled">Whether WAL is enabled. Default: <see langword="true"/>.</param>
    /// <returns>The same resource builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IResourceBuilder<SqliteResource> WithWalMode(
        this IResourceBuilder<SqliteResource> builder,
        bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Resource.Options.WalMode = enabled;

        return builder;
    }

    /// <summary>Configures ADO.NET connection pooling and busy timeout.</summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="enabled">Whether pooling is enabled.</param>
    /// <param name="busyTimeout">Writer wait time on a locked database. <see langword="null"/> keeps the default.</param>
    /// <returns>The same resource builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="busyTimeout"/> is less than or equal to <see cref="TimeSpan.Zero"/>.</exception>
    public static IResourceBuilder<SqliteResource> WithConnectionPooling(
        this IResourceBuilder<SqliteResource> builder,
        bool enabled = true,
        TimeSpan? busyTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (busyTimeout.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(busyTimeout.Value, TimeSpan.Zero, nameof(busyTimeout));
        }

        builder.Resource.Options.Pooling = enabled;

        if (busyTimeout.HasValue)
        {
            builder.Resource.Options.BusyTimeout = busyTimeout.Value;
        }

        return builder;
    }

    /// <summary>Schedules periodic online backups via the SQLite backup API.</summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="backupDirectory">Directory to write backup files to.</param>
    /// <param name="interval">Interval between backups. Default: 1 hour.</param>
    /// <param name="retentionCount">Number of most recent backups to keep. Default: 24.</param>
    /// <returns>The same resource builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="backupDirectory"/> is <see langword="null"/>, empty, or white space.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="interval"/> is less than or equal to <see cref="TimeSpan.Zero"/>, or
    /// <paramref name="retentionCount"/> is less than or equal to zero.
    /// </exception>
    public static IResourceBuilder<SqliteResource> WithBackup(
        this IResourceBuilder<SqliteResource> builder,
        string backupDirectory,
        TimeSpan? interval = null,
        int retentionCount = 24)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retentionCount);

        if (interval.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval.Value, TimeSpan.Zero, nameof(interval));
        }

        var options = builder.Resource.Options;
        options.BackupDirectory = Path.GetFullPath(backupDirectory, builder.ApplicationBuilder.AppHostDirectory);
        options.BackupInterval = interval ?? TimeSpan.FromHours(1);
        options.BackupRetentionCount = retentionCount;

        return builder;
    }

    /// <summary>
    /// Registers a health check that opens a connection and runs <c>PRAGMA quick_check</c>.
    /// Calling it more than once for the same resource does not register the check again.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="enabled">Whether the health check is registered. Default: <see langword="true"/>.</param>
    /// <returns>The same resource builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IResourceBuilder<SqliteResource> WithHealthCheck(
        this IResourceBuilder<SqliteResource> builder,
        bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var resource = builder.Resource;
        resource.Options.HealthCheck = enabled;

        var checkName = $"sqlite-{resource.Name}";

        if (!enabled)
        {
            // The DI registration cannot be removed once added, so it stays. SqliteHealthCheck reads
            // Options.HealthCheck and returns Healthy without touching the file while it is false.
            foreach (var annotation in resource.Annotations.OfType<HealthCheckAnnotation>().Where(a => a.Key == checkName).ToList())
            {
                resource.Annotations.Remove(annotation);
            }

            return builder;
        }

        if (!resource.Annotations.OfType<SqliteHealthCheckRegisteredAnnotation>().Any())
        {
            builder.ApplicationBuilder.Services
                .AddHealthChecks()
                .AddCheck(checkName, new SqliteHealthCheck(resource.Options));

            resource.Annotations.Add(new SqliteHealthCheckRegisteredAnnotation());
        }

        if (!resource.Annotations.OfType<HealthCheckAnnotation>().Any(a => a.Key == checkName))
        {
            builder.WithHealthCheck(checkName);
        }

        return builder;
    }

    /// <summary>
    /// Marks a resource whose health check has already been added to DI, so the registration is not repeated
    /// when <see cref="WithHealthCheck"/> is called again after being disabled.
    /// </summary>
    private sealed class SqliteHealthCheckRegisteredAnnotation : IResourceAnnotation;
}
