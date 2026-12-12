using Npgsql;
using RecipeSearch.Infrastructure.AI;

namespace RecipeSearch.Api.Data;

public sealed class PostgresAiAttemptQuota(NpgsqlDataSource dataSource, int dailyLimit) : IAiAttemptQuota
{
    public async Task<bool> TryAcquireAsync(CancellationToken cancellationToken)
    {
        const string lockRow = """
            INSERT INTO "AiAttemptQuotas" ("Id", "UtcDay", "Attempts")
            VALUES (1, (statement_timestamp() AT TIME ZONE 'UTC')::date, 0)
            ON CONFLICT ("Id") DO NOTHING;
            SELECT 1 FROM "AiAttemptQuotas" WHERE "Id" = 1 FOR UPDATE;
            """;
        // Determine the day after acquiring the lock, including when a waiter crosses midnight.
        const string reserve = """
            WITH current_day AS (
                SELECT (statement_timestamp() AT TIME ZONE 'UTC')::date AS utc_day
            )
            UPDATE "AiAttemptQuotas"
            SET "UtcDay" = GREATEST("AiAttemptQuotas"."UtcDay", current_day.utc_day),
                "Attempts" = CASE
                    WHEN "AiAttemptQuotas"."UtcDay" < current_day.utc_day THEN 1
                    ELSE "AiAttemptQuotas"."Attempts" + 1
                END
            FROM current_day
            WHERE "Id" = 1
              AND ("AiAttemptQuotas"."UtcDay" < current_day.utc_day
                   OR "AiAttemptQuotas"."Attempts" < @limit)
            RETURNING "AiAttemptQuotas"."Attempts";
            """;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var lockCommand = new NpgsqlCommand(lockRow, connection, transaction);
        await lockCommand.ExecuteNonQueryAsync(cancellationToken);

        await using var command = new NpgsqlCommand(reserve, connection, transaction);
        command.Parameters.AddWithValue("limit", dailyLimit);
        var granted = await command.ExecuteScalarAsync(cancellationToken) is not null;
        await transaction.CommitAsync(cancellationToken);
        return granted;
    }
}
