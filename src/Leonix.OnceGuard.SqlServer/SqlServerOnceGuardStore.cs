using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Leonix.OnceGuard.Storage;
using Microsoft.Data.SqlClient;

namespace Leonix.OnceGuard.SqlServer;

/// <summary>SQL Server store and schema manager. Thread-safe.</summary>
internal sealed class SqlServerOnceGuardStore : IOnceGuardStore, IOnceGuardLeaseStore, IOnceGuardSchemaManager
{
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;
    private readonly string _table;
    private readonly string _leaseTable;
    private readonly string _claimSql;
    private readonly string _purgeSql;
    private readonly string _leaseAcquireSql;
    private readonly string _leaseCompleteSql;
    private readonly string _leaseReleaseSql;
    private readonly string _leasePurgeSql;
    private readonly string _createScript;

    public SqlServerOnceGuardStore(string connectionString, OnceGuardSqlServerOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(options);

        _connectionString = connectionString;
        _commandTimeoutSeconds = (int)options.CommandTimeout.TotalSeconds;

        var schemaQuoted = QuoteIdentifier(options.Schema);
        var tableQuoted = QuoteIdentifier(options.TableName);
        _table = $"{schemaQuoted}.{tableQuoted}";

        var leaseTableName = BuildObjectName(string.Empty, options.TableName, "_leases");
        _leaseTable = $"{schemaQuoted}.{QuoteIdentifier(leaseTableName)}";

        var primaryKey = BuildObjectName("PK_", options.TableName, string.Empty);
        var expiresIndex = BuildObjectName("IX_", options.TableName, "_expires");
        var leasePrimaryKey = BuildObjectName("PK_", leaseTableName, string.Empty);
        var leaseExpiresIndex = BuildObjectName("IX_", leaseTableName, "_expires");

        // One batch and one round trip: take over an expired row, insert a new row (a duplicate insert is ignored by the
        // primary key's IGNORE_DUP_KEY = ON and never raises an error), then read the row back to see who owns it.
        _claimSql = $"""
            UPDATE {_table} WITH (ROWLOCK)
               SET claim_token = @token,
                   fingerprint = @fingerprint,
                   claimed_at = SYSDATETIMEOFFSET(),
                   expires_at = {AddDuration("@retentionSeconds", "@retentionMicros")}
             WHERE [scope] = @scope AND [key] = @key AND expires_at <= SYSDATETIMEOFFSET();

            INSERT INTO {_table} ([scope], [key], claim_token, fingerprint, claimed_at, expires_at)
            VALUES (@scope, @key, @token, @fingerprint, SYSDATETIMEOFFSET(),
                    {AddDuration("@retentionSeconds", "@retentionMicros")});

            SELECT claim_token, fingerprint, claimed_at
            FROM {_table}
            WHERE [scope] = @scope AND [key] = @key;
            """;

        _purgeSql = BuildPurgeSql(_table);

        _leaseAcquireSql = $"""
            UPDATE {_leaseTable} WITH (ROWLOCK)
               SET lock_token = @token,
                   state = 0,
                   fingerprint = @fingerprint,
                   result = NULL,
                   locked_until = {AddDuration("@leaseSeconds", "@leaseMicros")},
                   started_at = SYSDATETIMEOFFSET(),
                   completed_at = NULL,
                   expires_at = {AddDuration("@retentionSeconds", "@retentionMicros")}
             WHERE [scope] = @scope AND [key] = @key
               AND (expires_at <= SYSDATETIMEOFFSET()
                    OR (state = 0 AND locked_until <= SYSDATETIMEOFFSET()));

            INSERT INTO {_leaseTable} ([scope], [key], lock_token, state, fingerprint, result, locked_until, started_at, completed_at, expires_at)
            VALUES (@scope, @key, @token, 0, @fingerprint, NULL,
                    {AddDuration("@leaseSeconds", "@leaseMicros")}, SYSDATETIMEOFFSET(), NULL,
                    {AddDuration("@retentionSeconds", "@retentionMicros")});

            SELECT lock_token, state, locked_until, fingerprint, result
            FROM {_leaseTable}
            WHERE [scope] = @scope AND [key] = @key;
            """;

        _leaseCompleteSql = $"""
            UPDATE {_leaseTable}
               SET state = 1,
                   result = @result,
                   completed_at = SYSDATETIMEOFFSET(),
                   expires_at = DATEADD(
                       MICROSECOND,
                       DATEDIFF_BIG(MICROSECOND, started_at, expires_at) % 1000000,
                       DATEADD(SECOND, DATEDIFF_BIG(MICROSECOND, started_at, expires_at) / 1000000, SYSDATETIMEOFFSET()))
             WHERE [scope] = @scope AND [key] = @key AND lock_token = @token AND state = 0
               AND locked_until > SYSDATETIMEOFFSET();
            """;

        _leaseReleaseSql = $"""
            DELETE FROM {_leaseTable}
            WHERE [scope] = @scope AND [key] = @key AND lock_token = @token AND state = 0;
            """;

        _leasePurgeSql = BuildPurgeSql(_leaseTable);

        // The indexes are created only when the catalog shows they are missing, so a re-run takes no table lock.
        _createScript = $"""
            IF SCHEMA_ID(N'{options.Schema}') IS NULL EXEC(N'CREATE SCHEMA {schemaQuoted};');
            IF OBJECT_ID(N'{_table}', N'U') IS NULL
            BEGIN
                CREATE TABLE {_table} (
                    [scope]       nvarchar(100)    COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [key]         nvarchar(200)    COLLATE Latin1_General_100_BIN2 NOT NULL,
                    claim_token   uniqueidentifier NOT NULL,
                    fingerprint   varbinary(64)    NULL,
                    claimed_at    datetimeoffset(7) NOT NULL,
                    expires_at    datetimeoffset(7) NOT NULL,
                    CONSTRAINT {QuoteIdentifier(primaryKey)} PRIMARY KEY CLUSTERED ([scope], [key]) WITH (IGNORE_DUP_KEY = ON)
                );
            END
            IF NOT EXISTS (
                SELECT 1
                FROM sys.indexes
                WHERE name = N'{expiresIndex}' AND object_id = OBJECT_ID(N'{_table}')
            )
            BEGIN
                CREATE NONCLUSTERED INDEX {QuoteIdentifier(expiresIndex)} ON {_table} (expires_at);
            END
            IF OBJECT_ID(N'{_leaseTable}', N'U') IS NULL
            BEGIN
                CREATE TABLE {_leaseTable} (
                    [scope]       nvarchar(100)    COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [key]         nvarchar(200)    COLLATE Latin1_General_100_BIN2 NOT NULL,
                    lock_token    uniqueidentifier NOT NULL,
                    state         smallint         NOT NULL,
                    fingerprint   varbinary(64)    NULL,
                    result        varbinary(max)   NULL,
                    locked_until  datetimeoffset(7) NOT NULL,
                    started_at    datetimeoffset(7) NOT NULL,
                    completed_at  datetimeoffset(7) NULL,
                    expires_at    datetimeoffset(7) NOT NULL,
                    CONSTRAINT {QuoteIdentifier(leasePrimaryKey)} PRIMARY KEY CLUSTERED ([scope], [key]) WITH (IGNORE_DUP_KEY = ON)
                );
            END
            IF NOT EXISTS (
                SELECT 1
                FROM sys.indexes
                WHERE name = N'{leaseExpiresIndex}' AND object_id = OBJECT_ID(N'{_leaseTable}')
            )
            BEGIN
                CREATE NONCLUSTERED INDEX {QuoteIdentifier(leaseExpiresIndex)} ON {_leaseTable} (expires_at);
            END
            """;
    }

    public void ValidateCallerResources(DbConnection connection, DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        if (connection is not SqlConnection || transaction is not SqlTransaction)
        {
            throw new NotSupportedException(
                "The SQL Server provider requires a SqlConnection and a SqlTransaction. Wrapped or profiled " +
                "connections are not supported (see the troubleshooting guide).");
        }

        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new InvalidOperationException("The transaction does not belong to the given connection.");
        }
    }

    public async ValueTask<StoreClaimOutcome> TryClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreClaim claim,
        CancellationToken cancellationToken)
    {
        var sqlConnection = (SqlConnection)connection;
        var sqlTransaction = (SqlTransaction)transaction;

        using var command = CreateCommand(sqlConnection, sqlTransaction, _claimSql);
        AddClaimParameters(command, claim);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The key row disappeared while the claim was evaluated.");
        }

        var token = reader.GetGuid(0);
        if (token == claim.ClaimToken)
        {
            return new StoreClaimOutcome(true, null, default);
        }

        var existingFingerprint = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
        var claimedAt = reader.GetFieldValue<DateTimeOffset>(2);
        return new StoreClaimOutcome(false, existingFingerprint, claimedAt);
    }

    public async ValueTask<StoreLeaseOutcome> TryAcquireLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreLease lease,
        CancellationToken cancellationToken)
    {
        var sqlConnection = (SqlConnection)connection;
        var sqlTransaction = (SqlTransaction)transaction;

        using var command = CreateCommand(sqlConnection, sqlTransaction, _leaseAcquireSql);
        command.Parameters.Add(new SqlParameter("@scope", System.Data.SqlDbType.NVarChar, 100) { Value = lease.Scope });
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 200) { Value = lease.Value });
        command.Parameters.Add(new SqlParameter("@token", System.Data.SqlDbType.UniqueIdentifier) { Value = lease.LockToken });
        command.Parameters.Add(new SqlParameter("@fingerprint", System.Data.SqlDbType.VarBinary, 64)
        {
            Value = lease.Fingerprint.IsEmpty ? DBNull.Value : lease.Fingerprint.ToArray(),
        });
        AddDurationParameters(command, "lease", lease.LeaseDuration);
        AddDurationParameters(command, "retention", lease.Retention);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The lease row disappeared while the lease was evaluated.");
        }

        var token = reader.GetGuid(0);
        if (token == lease.LockToken)
        {
            return new StoreLeaseOutcome(true, false, null, reader.GetFieldValue<DateTimeOffset>(2), null);
        }

        var state = reader.GetFieldValue<short>(1);
        var lockedUntil = reader.GetFieldValue<DateTimeOffset>(2);
        var existingFingerprint = reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3);
        var result = reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4);
        return new StoreLeaseOutcome(false, state == 1, existingFingerprint, lockedUntil, result);
    }

    public async ValueTask<bool> CompleteLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken)
    {
        var sqlConnection = (SqlConnection)connection;
        var sqlTransaction = (SqlTransaction)transaction;

        using var command = CreateCommand(sqlConnection, sqlTransaction, _leaseCompleteSql);
        command.Parameters.Add(new SqlParameter("@scope", System.Data.SqlDbType.NVarChar, 100) { Value = scope });
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 200) { Value = value });
        command.Parameters.Add(new SqlParameter("@token", System.Data.SqlDbType.UniqueIdentifier) { Value = lockToken });
        command.Parameters.Add(new SqlParameter("@result", System.Data.SqlDbType.VarBinary, -1)
        {
            Value = result.IsEmpty ? DBNull.Value : result.ToArray(),
        });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async ValueTask<bool> ReleaseLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        var sqlConnection = (SqlConnection)connection;
        var sqlTransaction = (SqlTransaction)transaction;

        using var command = CreateCommand(sqlConnection, sqlTransaction, _leaseReleaseSql);
        command.Parameters.Add(new SqlParameter("@scope", System.Data.SqlDbType.NVarChar, 100) { Value = scope });
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 200) { Value = value });
        command.Parameters.Add(new SqlParameter("@token", System.Data.SqlDbType.UniqueIdentifier) { Value = lockToken });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken)
    {
        var deleted = await PurgeTableAsync(_purgeSql, maxCount, cancellationToken).ConfigureAwait(false);
        if (deleted < maxCount)
        {
            deleted += await PurgeTableAsync(_leasePurgeSql, maxCount - deleted, cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }

    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, _createScript);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public string GetCreateScript() => _createScript;

    private async Task<int> PurgeTableAsync(string sql, int maxCount, CancellationToken cancellationToken)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, sql);
        command.Parameters.Add(new SqlParameter("@maxCount", System.Data.SqlDbType.Int) { Value = maxCount });
        var deleted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(deleted, System.Globalization.CultureInfo.InvariantCulture);
    }

    // Deletes up to @maxCount expired rows and skips rows locked by another transaction. The candidate query uses the
    // expires_at index. The DELETE joins to the primary key with READPAST, so a locked candidate is skipped without a
    // wait under both READ COMMITTED modes. Locked candidates are remembered so the loop can still reach @maxCount.
    private static string BuildPurgeSql(string table) => $"""
        SET NOCOUNT ON;
        DECLARE @done int = 0;
        DECLARE @seen TABLE (
            [scope] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
            [key] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
            PRIMARY KEY ([scope], [key]));
        DECLARE @picked TABLE (
            [scope] nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
            [key] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
            PRIMARY KEY ([scope], [key]));
        WHILE @done < @maxCount
        BEGIN
            DELETE FROM @picked;
            INSERT INTO @picked ([scope], [key])
            SELECT TOP (@maxCount - @done) f.[scope], f.[key]
            FROM {table} AS f WITH (ROWLOCK, READPAST)
            WHERE f.expires_at <= SYSDATETIMEOFFSET()
              AND NOT EXISTS (SELECT 1 FROM @seen AS s WHERE s.[scope] = f.[scope] AND s.[key] = f.[key])
            ORDER BY f.expires_at;
            IF NOT EXISTS (SELECT 1 FROM @picked)
            BEGIN
                BREAK;
            END
            DELETE t
            FROM {table} AS t WITH (ROWLOCK, READPAST)
            INNER JOIN @picked AS p ON t.[scope] = p.[scope] AND t.[key] = p.[key];
            SET @done += @@ROWCOUNT;
            INSERT INTO @seen ([scope], [key]) SELECT [scope], [key] FROM @picked;
        END
        SELECT @done;
        """;

    private static void AddClaimParameters(SqlCommand command, StoreClaim claim)
    {
        command.Parameters.Add(new SqlParameter("@scope", System.Data.SqlDbType.NVarChar, 100) { Value = claim.Scope });
        command.Parameters.Add(new SqlParameter("@key", System.Data.SqlDbType.NVarChar, 200) { Value = claim.Value });
        command.Parameters.Add(new SqlParameter("@token", System.Data.SqlDbType.UniqueIdentifier) { Value = claim.ClaimToken });
        command.Parameters.Add(new SqlParameter("@fingerprint", System.Data.SqlDbType.VarBinary, 64)
        {
            Value = claim.Fingerprint.IsEmpty ? DBNull.Value : claim.Fingerprint.ToArray(),
        });
        AddDurationParameters(command, "retention", claim.Retention);
    }

    // SQL Server DATEADD takes an int, so a duration is split into whole seconds and remaining microseconds.
    private static string AddDuration(string secondsParameter, string microsParameter) =>
        $"DATEADD(MICROSECOND, {microsParameter}, DATEADD(SECOND, {secondsParameter}, SYSDATETIMEOFFSET()))";

    private static void AddDurationParameters(SqlCommand command, string prefix, TimeSpan duration)
    {
        var ticks = duration.Ticks;
        command.Parameters.Add(new SqlParameter($"@{prefix}Seconds", System.Data.SqlDbType.Int)
        {
            Value = (int)(ticks / TimeSpan.TicksPerSecond),
        });
        command.Parameters.Add(new SqlParameter($"@{prefix}Micros", System.Data.SqlDbType.Int)
        {
            Value = (int)((ticks % TimeSpan.TicksPerSecond) / TimeSpan.TicksPerMicrosecond),
        });
    }

    private SqlCommand CreateCommand(SqlConnection connection, SqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = _commandTimeoutSeconds;
        return command;
    }

    private static string QuoteIdentifier(string identifier) => $"[{identifier}]";

    /// <summary>Builds an object name that fits SQL Server's 128-character limit; long names get a hash suffix.</summary>
    private static string BuildObjectName(string prefix, string tableName, string suffix)
    {
        var full = prefix + tableName + suffix;
        if (full.Length <= OnceGuardSqlServerOptions.MaxIdentifierLength)
        {
            return full;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..8];
        var keep = OnceGuardSqlServerOptions.MaxIdentifierLength - hash.Length - 1;
        return $"{full[..keep]}_{hash}";
    }
}
