using Microsoft.Extensions.Options;

namespace SqliteAspire;

/// <summary>
/// Validates <see cref="SqliteOptions"/> when the host starts, so a misconfigured database fails fast
/// instead of on the first connection.
/// </summary>
/// <remarks>
/// Checks that <see cref="SqliteOptions.DatabasePath"/> is set, <see cref="SqliteOptions.BusyTimeout"/> is not negative,
/// backup settings are sane when <see cref="SqliteOptions.BackupDirectory"/> is set, <see cref="SqliteOptions.Synchronous"/>
/// is a defined value, and WAL is not requested for an in-memory database. These are the same rules
/// <see cref="SqliteOptions.Validate"/> enforces. Registered by <c>AddSqliteClient</c> and enforced with <c>ValidateOnStart</c>.
/// </remarks>
public sealed class SqliteOptionsValidator : IValidateOptions<SqliteOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, SqliteOptions options)
    {
        var failures = options.GetValidationErrors();

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
