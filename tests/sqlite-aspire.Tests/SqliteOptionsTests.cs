using Microsoft.Data.Sqlite;

namespace SqliteAspire.Tests;

public class SqliteOptionsTests
{
    [Fact]
    public void ToConnectionString_Defaults_ParseToExpectedValues()
    {
        var connectionString = new SqliteOptions().ToConnectionString();

        var builder = new SqliteConnectionStringBuilder(connectionString);

        Assert.Equal("app.db", builder.DataSource);
        Assert.True(builder.Pooling);
        Assert.Equal(5, builder.DefaultTimeout);
    }

    [Fact]
    public void ToConnectionString_PoolingDisabled_WritesPoolingFalse()
    {
        var options = new SqliteOptions { Pooling = false };

        var connectionString = options.ToConnectionString();

        Assert.Contains("Pooling=False", connectionString);
        Assert.False(new SqliteConnectionStringBuilder(connectionString).Pooling);
    }

    [Fact]
    public void ToConnectionString_BusyTimeout30Seconds_SetsDefaultTimeout()
    {
        var options = new SqliteOptions { BusyTimeout = TimeSpan.FromSeconds(30) };

        var builder = new SqliteConnectionStringBuilder(options.ToConnectionString());

        Assert.Equal(30, builder.DefaultTimeout);
    }

    public static TheoryData<TimeSpan, int> BusyTimeoutToDefaultTimeout => new()
    {
        { TimeSpan.FromMilliseconds(500), 1 },
        { TimeSpan.FromSeconds(1.9), 2 },
        { TimeSpan.Zero, 0 },
        { TimeSpan.MaxValue, int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(BusyTimeoutToDefaultTimeout))]
    public void ToConnectionString_BusyTimeout_RoundsUpToWholeSeconds(TimeSpan busyTimeout, int expectedSeconds)
    {
        var options = new SqliteOptions { BusyTimeout = busyTimeout };

        var builder = new SqliteConnectionStringBuilder(options.ToConnectionString());

        Assert.Equal(expectedSeconds, builder.DefaultTimeout);
    }

    [Fact]
    public void ToConnectionString_InMemoryPath_SetsMemoryMode()
    {
        var options = new SqliteOptions { DatabasePath = ":memory:", WalMode = false };

        var builder = new SqliteConnectionStringBuilder(options.ToConnectionString());

        Assert.Equal(SqliteOpenMode.Memory, builder.Mode);
        Assert.Equal(":memory:", builder.DataSource);
    }

    [Fact]
    public void Validate_UndefinedSynchronous_ThrowsArgumentOutOfRange()
    {
        var options = new SqliteOptions { Synchronous = (SqliteSynchronous)99 };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);

        Assert.Equal(nameof(SqliteOptions.Synchronous), ex.ParamName);
    }

    [Fact]
    public void ToConnectionString_UndefinedSynchronous_Throws()
    {
        var options = new SqliteOptions { Synchronous = (SqliteSynchronous)99 };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.ToConnectionString());
    }

    [Fact]
    public void Validate_WalOnInMemory_ThrowsArgumentNamingWalMode()
    {
        var options = new SqliteOptions { DatabasePath = ":memory:", WalMode = true };

        var ex = Assert.Throws<ArgumentException>(options.Validate);

        Assert.Equal(nameof(SqliteOptions.WalMode), ex.ParamName);
    }

    [Fact]
    public void ToConnectionString_WalOnInMemory_Throws()
    {
        var options = new SqliteOptions { DatabasePath = ":memory:", WalMode = true };

        Assert.Throws<ArgumentException>(() => options.ToConnectionString());
    }

    [Fact]
    public void ToConnectionString_PathWithSpaces_RoundTrips()
    {
        const string path = "/var/lib/my app/order data.db";
        var options = new SqliteOptions { DatabasePath = path };

        var builder = new SqliteConnectionStringBuilder(options.ToConnectionString());

        Assert.Equal(path, builder.DataSource);
    }
}
