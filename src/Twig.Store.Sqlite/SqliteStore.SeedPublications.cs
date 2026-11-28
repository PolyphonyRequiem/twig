using Microsoft.Data.Sqlite;
using Twig.Core;

namespace Twig.Store.Sqlite;

internal sealed record SeedPublicationRow(string Review, bool Admitted, string? Dispatch, string? ResponseHash);

public sealed partial class SqliteStore
{
    private const string SeedPublicationsSchema = """
        CREATE TABLE IF NOT EXISTS seed_publications (
            handle TEXT PRIMARY KEY NOT NULL,
            seed TEXT NOT NULL,
            review TEXT NOT NULL,
            admitted INTEGER NOT NULL DEFAULT 0 CHECK(admitted IN (0,1)),
            dispatch TEXT,
            response_hash TEXT,
            CHECK(dispatch IS NULL OR admitted=1),
            CHECK(response_hash IS NULL OR dispatch IS NOT NULL)
        ) STRICT;
        CREATE UNIQUE INDEX IF NOT EXISTS one_admitted_seed_publication
            ON seed_publications(seed) WHERE admitted=1;
        """;

    internal Task<Result<bool>> SaveSeedReviewAsync(Guid handle, Guid seed, string review, CancellationToken ct)
        => WithSeedPublicationAsync(handle, async (command, _, _) =>
        {
            command.CommandText = "INSERT INTO seed_publications(handle, seed, review) VALUES($handle,$seed,$review);";
            command.Parameters.AddWithValue("$seed", seed.ToString("D"));
            command.Parameters.AddWithValue("$review", review);
            return Result<bool>.Ok(await command.ExecuteNonQueryAsync(ct) == 1);
        }, write: true, ct);

    internal Task<Result<bool>> AdmitSeedPublicationAsync(Connection connection, Guid handle, ItemKey key,
        Func<Seed, bool> matches, CancellationToken ct)
        => WithSeedPublicationAsync(handle, async (command, db, transaction) =>
        {
            command.Parameters.AddWithValue("$seed", key.LocalId.ToString("D"));
            command.CommandText = "SELECT admitted FROM seed_publications WHERE handle=$handle AND seed=$seed;";
            if (await command.ExecuteScalarAsync(ct) is not long admitted)
                return Result<bool>.Fail(ErrorCode.NotFound, "The seed review was not found.");
            if (admitted == 1) return Result<bool>.Ok(false);
            var snapshot = await Read(db, transaction, connection, ct);
            if (!MatchesDraft(snapshot, key, matches))
                return Result<bool>.Fail(ErrorCode.Conflict, "The exact reviewed seed is no longer unpublished and unchanged.");
            command.CommandText = """
                UPDATE seed_publications SET admitted=1 WHERE handle=$handle AND seed=$seed AND NOT EXISTS
                    (SELECT 1 FROM seed_publications WHERE seed=$seed AND admitted=1);
                """;
            return await command.ExecuteNonQueryAsync(ct) == 1 ? Result<bool>.Ok(true)
                : Result<bool>.Fail(ErrorCode.Conflict, "This seed already has an original submission.");
        }, write: true, ct);

    internal Task<Result<bool>> OpenSeedDispatchAsync(Connection connection, Guid handle, ItemKey key,
        Func<Seed, bool> matches, string dispatch, CancellationToken ct)
        => WithSeedPublicationAsync(handle, async (command, db, transaction) =>
        {
            if (!MatchesDraft(await Read(db, transaction, connection, ct), key, matches))
                return Result<bool>.Fail(ErrorCode.Conflict, "The exact reviewed seed changed before dispatch.");
            command.CommandText = """
                UPDATE seed_publications SET dispatch=$dispatch
                WHERE handle=$handle AND seed=$seed AND admitted=1 AND dispatch IS NULL;
                """;
            command.Parameters.AddWithValue("$seed", key.LocalId.ToString("D"));
            command.Parameters.AddWithValue("$dispatch", dispatch);
            return Result<bool>.Ok(await command.ExecuteNonQueryAsync(ct) == 1);
        }, write: true, ct);

    internal Task<Result<bool>> WitnessSeedResponseAsync(Guid handle, string responseHash, CancellationToken ct)
        => WithSeedPublicationAsync(handle, async (command, _, _) =>
        {
            command.CommandText = """
                UPDATE seed_publications SET response_hash=$hash
                WHERE handle=$handle AND dispatch IS NOT NULL AND response_hash IS NULL;
                """;
            command.Parameters.AddWithValue("$hash", responseHash);
            return Result<bool>.Ok(await command.ExecuteNonQueryAsync(ct) == 1);
        }, write: true, ct);

    internal Task<Result<SeedPublicationRow>> ReadSeedPublicationAsync(Guid handle, CancellationToken ct)
        => WithSeedPublicationAsync(handle, async (command, _, _) =>
        {
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='seed_publications' AND type='table';";
            if (await command.ExecuteScalarAsync(ct) is null)
                return Result<SeedPublicationRow>.Fail(ErrorCode.NotFound, "The seed publication was not found.");
            command.CommandText = "SELECT review, admitted, dispatch, response_hash FROM seed_publications WHERE handle=$handle;";
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Result<SeedPublicationRow>.Ok(new(reader.GetString(0), reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)))
                : Result<SeedPublicationRow>.Fail(ErrorCode.NotFound, "The seed publication was not found.");
        }, write: false, ct);

    private Task<Result<T>> WithSeedPublicationAsync<T>(Guid handle,
        Func<SqliteCommand, SqliteConnection, SqliteTransaction, Task<Result<T>>> action, bool write, CancellationToken ct)
        => WithSubmissionAsync(handle, SeedPublicationsSchema,
            "The original seed publication store could not be read or changed.", action, write, ct);

    private static bool MatchesDraft(StoreSnapshot snapshot, ItemKey key, Func<Seed, bool> matches)
        => !snapshot.Mappings.Any(mapping => mapping.Local == key)
            && snapshot.RetainedItems.SingleOrDefault(value => value.Key == key) is Seed draft && matches(draft);
}
