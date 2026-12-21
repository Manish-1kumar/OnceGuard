using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Leonix.OnceGuard.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Leonix.OnceGuard.PostgreSql;

/// <summary>PostgreSQL store and schema manager. Thread-safe.</summary>
internal sealed class NpgsqlOnceGuardStore : IOnceGuardStore, IOnceGuardLeaseStore, IOnceGuardSchemaManager
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly int _commandTimeoutSeconds;
    private readonly string _table;
    private readonly string _leaseTable;
    private readonly string _claimSql;
    private readonly string _readExistingSql;
    private readonly string _purgeSql;
    private readonly string _leaseAcquireSql;
    private readonly string _leaseReadSql;
    private readonly string _leaseCompleteSql;
    private readonly string _leaseReleaseSql;
    private readonly string _leasePurgeSql;
    private readonly string _createScript;

    public NpgsqlOnceGuardStore(NpgsqlDataSource dataSource, OnceGuardPostgreSqlOptions options)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(options);

        _dataSource = dataSource;
        _commandTimeoutSeconds = (int)options.CommandTimeout.TotalSeconds;

        var schemaQuoted = QuoteIdentifier(options.Schema);
        var tableQuoted = QuoteIdentifier(options.TableName);
        _table = $"{schemaQuoted}.{tableQuoted}";

        var leaseTableName = BuildObjectName(string.Empty, options.TableName, "_leases");
        _leaseTable = $"{schemaQuoted}.{QuoteIdentifier(leaseTableName)}";

        var primaryKey = BuildObjectName("pk_", options.TableName, string.Empty);
        var expiresIndex = BuildObjectName("ix_", options.TableName, "_expires");
        var leasePrimaryKey = BuildObjectName("pk_", leaseTableName, string.Empty);
        var leaseExpiresIndex = BuildObjectName("ix_", leaseTableName, "_expires");

        _claimSql = $"""
            INSERT INTO {_table} AS t (scope, key, claim_token, fingerprint, claimed_at, expires_at)
            VALUES (@scope, @key, @token, @fingerprint, statement_timestamp(), statement_timestamp() + @retention)
            ON CONFLICT (scope, key) DO UPDATE
               SET claim_token = EXCLUDED.claim_token,
                   fingerprint = EXCLUDED.fingerprint,
                   claimed_at = EXCLUDED.claimed_at,
                   expires_at = EXCLUDED.expires_at
             WHERE t.expires_at <= statement_timestamp()
            RETURNING claim_token;
            """;

        _readExistingSql = $"""
            SELECT fingerprint, claimed_at
            FROM {_table}
            WHERE scope = @scope AND key = @key
            FOR SHARE;
            """;

        _purgeSql = $"""
            WITH doomed AS (
                SELECT scope, key
                FROM {_table}
                WHERE expires_at <= statement_timestamp()
                ORDER BY expires_at
                LIMIT @maxCount
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {_table} AS k
            USING doomed AS d
            WHERE k.scope = d.scope AND k.key = d.key;
            """;

        _leaseAcquireSql = $"""
            INSERT INTO {_leaseTable} AS t (scope, key, lock_token, state, fingerprint, result, locked_until, started_at, completed_at, expires_at)
            VALUES (@scope, @key, @token, 0, @fingerprint, NULL, statement_timestamp() + @lease, statement_timestamp(), NULL, statement_timestamp() + @retention)
            ON CONFLICT (scope, key) DO UPDATE
               SET lock_token = EXCLUDED.lock_token,
                   state = 0,
                   fingerprint = EXCLUDED.fingerprint,
                   result = NULL,
                   locked_until = EXCLUDED.locked_until,
                   started_at = EXCLUDED.started_at,
                   completed_at = NULL,
                   expires_at = EXCLUDED.expires_at
             WHERE t.expires_at <= statement_timestamp()
                OR (t.state = 0 AND t.locked_until <= statement_timestamp())
            RETURNING lock_token, locked_until;
            """;

        _leaseReadSql = $"""
            SELECT state, locked_until, fingerprint, result
            FROM {_leaseTable}
            WHERE scope = @scope AND key = @key
            FOR SHARE;
            """;

        _leaseCompleteSql = $"""
            UPDATE {_leaseTable}
               SET state = 1,
                   result = @result,
                   completed_at = statement_timestamp(),
                   expires_at = statement_timestamp() + (expires_at - started_at)
             WHERE scope = @scope AND key = @key AND lock_token = @token AND state = 0
               AND locked_until > statement_timestamp();
            """;

        _leaseReleaseSql = $"""
            DELETE FROM {_leaseTable}
            WHERE scope = @scope AND key = @key AND lock_token = @token AND state = 0;
            """;

        _leasePurgeSql = $"""
            WITH doomed AS (
                SELECT scope, key
                FROM {_leaseTable}
                WHERE expires_at <= statement_timestamp()
                ORDER BY expires_at
                LIMIT @maxCount
                FOR UPDATE SKIP LOCKED
            )
            DELETE FROM {_leaseTable} AS l
            USING doomed AS d
            WHERE l.scope = d.scope AND l.key = d.key;
            """;

        // Indexes are created only when the catalog shows they are missing, so a re-run takes no table lock (DbRelay KO-03).
        _createScript = $"""
            CREATE SCHEMA IF NOT EXISTS {schemaQuoted};
            CREATE TABLE IF NOT EXISTS {_table} (
                scope        text        NOT NULL,
                key          text        NOT NULL,
                claim_token  uuid        NOT NULL,
                fingerprint  bytea       NULL,
                claimed_at   timestamptz NOT NULL,
                expires_at   timestamptz NOT NULL,
                CONSTRAINT {QuoteIdentifier(primaryKey)} PRIMARY KEY (scope, key)
            );
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_index i
                    JOIN pg_class c ON c.oid = i.indexrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = '{options.Schema}' AND c.relname = '{expiresIndex}'
                ) THEN
                    CREATE INDEX {QuoteIdentifier(expiresIndex)} ON {_table} (expires_at);
                END IF;
            END
            $$;
            CREATE TABLE IF NOT EXISTS {_leaseTable} (
                scope        text        NOT NULL,
                key          text        NOT NULL,
                lock_token   uuid        NOT NULL,
                state        smallint    NOT NULL,
                fingerprint  bytea       NULL,
                result       bytea       NULL,
                locked_until timestamptz NOT NULL,
                started_at   timestamptz NOT NULL,
                completed_at timestamptz NULL,
                expires_at   timestamptz NOT NULL,
                CONSTRAINT {QuoteIdentifier(leasePrimaryKey)} PRIMARY KEY (scope, key)
            );
            DO $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_index i
                    JOIN pg_class c ON c.oid = i.indexrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname = '{options.Schema}' AND c.relname = '{leaseExpiresIndex}'
                ) THEN
                    CREATE INDEX {QuoteIdentifier(leaseExpiresIndex)} ON {_leaseTable} (expires_at);
                END IF;
            END
            $$;
            """;
    }

    public void ValidateCallerResources(DbConnection connection, DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        if (connection is not NpgsqlConnection || transaction is not NpgsqlTransaction)
        {
            throw new NotSupportedException(
                "The PostgreSQL provider requires an NpgsqlConnection and an NpgsqlTransaction. Wrapped or profiled " +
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
        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        using (var claimCommand = CreateCommand(npgsqlConnection, npgsqlTransaction, _claimSql))
        {
            claimCommand.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = claim.Scope });
            claimCommand.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = claim.Value });
            claimCommand.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = claim.ClaimToken });
            claimCommand.Parameters.Add(new NpgsqlParameter("fingerprint", NpgsqlDbType.Bytea)
            {
                Value = claim.Fingerprint.IsEmpty ? DBNull.Value : claim.Fingerprint.ToArray(),
            });
            claimCommand.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = claim.Retention });

            var returned = await claimCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (returned is Guid token && token == claim.ClaimToken)
            {
                return new StoreClaimOutcome(true, null, default);
            }
        }

        using var readCommand = CreateCommand(npgsqlConnection, npgsqlTransaction, _readExistingSql);
        readCommand.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = claim.Scope });
        readCommand.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = claim.Value });

        using var reader = await readCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The key row disappeared while the claim was evaluated.");
        }

        var existingFingerprint = reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0);
        var claimedAt = reader.GetFieldValue<DateTimeOffset>(1);
        return new StoreClaimOutcome(false, existingFingerprint, claimedAt);
    }

    public async ValueTask<StoreLeaseOutcome> TryAcquireLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreLease lease,
        CancellationToken cancellationToken)
    {
        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        using (var acquireCommand = CreateCommand(npgsqlConnection, npgsqlTransaction, _leaseAcquireSql))
        {
            acquireCommand.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = lease.Scope });
            acquireCommand.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = lease.Value });
            acquireCommand.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = lease.LockToken });
            acquireCommand.Parameters.Add(new NpgsqlParameter("fingerprint", NpgsqlDbType.Bytea)
            {
                Value = lease.Fingerprint.IsEmpty ? DBNull.Value : lease.Fingerprint.ToArray(),
            });
            acquireCommand.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.Interval) { Value = lease.LeaseDuration });
            acquireCommand.Parameters.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = lease.Retention });

            using var acquireReader = await acquireCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await acquireReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var token = acquireReader.GetFieldValue<Guid>(0);
                if (token == lease.LockToken)
                {
                    return new StoreLeaseOutcome(true, false, null, acquireReader.GetFieldValue<DateTimeOffset>(1), null);
                }
            }
        }

        using var readCommand = CreateCommand(npgsqlConnection, npgsqlTransaction, _leaseReadSql);
        readCommand.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = lease.Scope });
        readCommand.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = lease.Value });

        using var reader = await readCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The lease row disappeared while the lease was evaluated.");
        }

        var state = reader.GetFieldValue<short>(0);
        var lockedUntil = reader.GetFieldValue<DateTimeOffset>(1);
        var existingFingerprint = reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2);
        var result = reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3);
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
        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        using var command = CreateCommand(npgsqlConnection, npgsqlTransaction, _leaseCompleteSql);
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = scope });
        command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = value });
        command.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = lockToken });
        command.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Bytea)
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
        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;

        using var command = CreateCommand(npgsqlConnection, npgsqlTransaction, _leaseReleaseSql);
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = scope });
        command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = value });
        command.Parameters.Add(new NpgsqlParameter("token", NpgsqlDbType.Uuid) { Value = lockToken });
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
        using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, _createScript);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public string GetCreateScript() => _createScript;

    private async Task<int> PurgeTableAsync(string sql, int maxCount, CancellationToken cancellationToken)
    {
        using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var command = CreateCommand(connection, null, sql);
        command.Parameters.Add(new NpgsqlParameter("maxCount", NpgsqlDbType.Integer) { Value = maxCount });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private NpgsqlCommand CreateCommand(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = _commandTimeoutSeconds;
        return command;
    }

    private static string QuoteIdentifier(string identifier) => $"\"{identifier}\"";

    /// <summary>Builds an object name that fits PostgreSQL's 63-character limit; long names get a hash suffix.</summary>
    private static string BuildObjectName(string prefix, string tableName, string suffix)
    {
        var full = prefix + tableName + suffix;
        if (full.Length <= OnceGuardPostgreSqlOptions.MaxIdentifierLength)
        {
            return full;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..8];
        var keep = OnceGuardPostgreSqlOptions.MaxIdentifierLength - hash.Length - 1;
        return $"{full[..keep]}_{hash}";
    }
}
