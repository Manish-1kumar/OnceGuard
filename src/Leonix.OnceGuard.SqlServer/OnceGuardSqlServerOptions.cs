using System.Text.RegularExpressions;

namespace Leonix.OnceGuard.SqlServer;

/// <summary>SQL Server provider options.</summary>
public sealed partial class OnceGuardSqlServerOptions
{
    /// <summary>The schema that holds the key table. Default: <c>onceguard</c>.</summary>
    /// <remarks>Must be 1 to 128 characters: a letter or underscore, then letters, digits or underscores.</remarks>
    public string Schema { get; set; } = "onceguard";

    /// <summary>The table that holds the keys. Default: <c>processed_keys</c>.</summary>
    /// <remarks>Must be 1 to 128 characters: a letter or underscore, then letters, digits or underscores.</remarks>
    public string TableName { get; set; } = "processed_keys";

    /// <summary>The command timeout for claim, purge and schema commands. Default: 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        ValidateIdentifier(Schema, nameof(Schema));
        ValidateIdentifier(TableName, nameof(TableName));

        if (CommandTimeout < TimeSpan.FromSeconds(1) || CommandTimeout > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(CommandTimeout),
                CommandTimeout,
                "CommandTimeout must be between 1 second and 1 hour.");
        }
    }

    internal const int MaxIdentifierLength = 128;

    private static void ValidateIdentifier(string? value, string paramName)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxIdentifierLength || !IdentifierPattern().IsMatch(value))
        {
            throw new ArgumentException(
                $"'{value}' is not a valid SQL Server identifier. Use 1 to {MaxIdentifierLength} characters: a letter or " +
                "underscore, then letters, digits or underscores.",
                paramName);
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}
