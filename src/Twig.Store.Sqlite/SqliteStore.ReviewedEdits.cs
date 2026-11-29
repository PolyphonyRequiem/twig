using Microsoft.Data.Sqlite;
using Twig.Core;

namespace Twig.Store.Sqlite;

internal sealed record ReviewedEditRow(string Review, bool Admitted, string? Plan, string? Dispatch, bool ReviewRequired, bool Settled);

public sealed partial class SqliteStore
{
    private const string ReviewedEditsSchema = """
        CREATE TABLE IF NOT EXISTS reviewed_field_edits (
            handle TEXT PRIMARY KEY NOT NULL,
            review TEXT NOT NULL,
            admitted INTEGER NOT NULL DEFAULT 0 CHECK(admitted IN (0,1)),
            plan TEXT,
            dispatch TEXT,
            review_required INTEGER NOT NULL DEFAULT 0 CHECK(review_required IN (0,1)),
            settled INTEGER NOT NULL DEFAULT 0 CHECK(settled IN (0,1)),
            CHECK(plan IS NULL OR admitted=1),
            CHECK(dispatch IS NULL OR plan IS NOT NULL),
            CHECK(review_required=0 OR (admitted=1 AND dispatch IS NULL)),
            CHECK(settled=0 OR dispatch IS NOT NULL)
        ) STRICT;
        """;

    internal Task<Result<bool>> SaveFieldReviewAsync(Guid handle, string review, CancellationToken ct)
        => ChangeReviewedEditAsync(handle, "INSERT INTO reviewed_field_edits(handle, review) VALUES($handle,$value);", review, ct);

    internal Task<Result<bool>> AdmitFieldEditAsync(Guid handle, CancellationToken ct)
        => ChangeReviewedEditAsync(handle,
            "UPDATE reviewed_field_edits SET admitted=1 WHERE handle=$handle AND admitted=0;", null, ct);

    internal Task<Result<bool>> BindFieldPlanAsync(Guid handle, string plan, CancellationToken ct)
        => ChangeReviewedEditAsync(handle, """
            UPDATE reviewed_field_edits SET plan=$value
            WHERE handle=$handle AND admitted=1 AND plan IS NULL AND review_required=0;
            """, plan, ct);

    internal Task<Result<bool>> OpenFieldDispatchAsync(Connection connection, Guid handle, ItemKey key,
        Func<RetainedItem?, bool> matches, string dispatch, CancellationToken ct)
        => WithReviewedEditAsync(handle, async (command, db, transaction) =>
        {
            var snapshot = await Read(db, transaction, connection, ct);
            var exact = matches(snapshot.RetainedItems.SingleOrDefault(value => value.Key == key));
            command.CommandText = """
                UPDATE reviewed_field_edits SET dispatch=$dispatch, review_required=$refused
                WHERE handle=$handle AND plan IS NOT NULL AND dispatch IS NULL AND review_required=0;
                """;
            command.Parameters.AddWithValue("$dispatch", exact ? dispatch : DBNull.Value);
            command.Parameters.AddWithValue("$refused", exact ? 0 : 1);
            var recorded = await command.ExecuteNonQueryAsync(ct);
            return Result<bool>.Ok(exact && recorded == 1);
        }, write: true, ct);

    internal Task<Result<bool>> RefuseFieldReviewAsync(Guid handle, CancellationToken ct)
        => ChangeReviewedEditAsync(handle, """
            UPDATE reviewed_field_edits SET review_required=1
            WHERE handle=$handle AND admitted=1 AND dispatch IS NULL;
            """, null, ct);

    internal Task<Result<ReviewedEditRow>> ReadFieldEditAsync(Guid handle, CancellationToken ct)
        => WithReviewedEditAsync(handle, async (command, db, transaction) =>
        {
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='reviewed_field_edits' AND type='table';";
            if (await command.ExecuteScalarAsync(ct) is null)
                return Result<ReviewedEditRow>.Fail(ErrorCode.NotFound, "The reviewed action was not found.");
            command.CommandText = """
                SELECT review, admitted, plan, dispatch, review_required, settled
                FROM reviewed_field_edits WHERE handle=$handle;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? Result<ReviewedEditRow>.Ok(new(reader.GetString(0), reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetBoolean(4), reader.GetBoolean(5)))
                : Result<ReviewedEditRow>.Fail(ErrorCode.NotFound, "The reviewed action was not found.");
        }, write: false, ct);

    internal Task<Result<bool>> SettleFieldEditAsync(Connection connection, Guid handle, ItemKey key,
        Func<LocalEdits, bool> matches, CancellationToken ct)
        => WithReviewedEditAsync(handle, async (command, db, transaction) =>
        {
            command.CommandText = "SELECT settled FROM reviewed_field_edits WHERE handle=$handle AND dispatch IS NOT NULL;";
            if (await command.ExecuteScalarAsync(ct) is not long settled)
                return Result<bool>.Fail(ErrorCode.Conflict, "Settlement requires a durably dispatched original field edit.");
            if (settled == 1) return Result<bool>.Ok(true);
            var before = await Read(db, transaction, connection, ct);
            if (before.RetainedItems.SingleOrDefault(value => value.Key == key) is not LocalEdits draft || !matches(draft))
                return Result<bool>.Ok(false);
            var after = new StoreSnapshot(before.Version + 1, before.Items, before.Relationships,
                before.RetainedItems.Remove(draft), before.Plans, before.Journal, before.Mappings, before.Benches);
            var errors = Core.Core.ValidateCommit(before, after);
            if (!errors.IsEmpty) return Result<bool>.Fail(errors[0]);
            await WriteSnapshot(db, transaction, connection, after.Version, Persistence.Serialize(after), ct);
            command.CommandText = "UPDATE reviewed_field_edits SET settled=1 WHERE handle=$handle AND settled=0;";
            if (await command.ExecuteNonQueryAsync(ct) != 1)
                return Result<bool>.Fail(ErrorCode.Conflict, "Original settlement could not be recorded.");
            return Result<bool>.Ok(true);
        }, write: true, ct);

    private Task<Result<bool>> ChangeReviewedEditAsync(Guid handle, string sql, string? value, CancellationToken ct)
        => WithReviewedEditAsync(handle, async (command, db, transaction) =>
        {
            command.CommandText = sql;
            if (value is not null) command.Parameters.AddWithValue("$value", value);
            return Result<bool>.Ok(await command.ExecuteNonQueryAsync(ct) == 1);
        }, write: true, ct);

    private Task<Result<T>> WithReviewedEditAsync<T>(Guid handle,
        Func<SqliteCommand, SqliteConnection, SqliteTransaction, Task<Result<T>>> action, bool write, CancellationToken ct)
        => WithSubmissionAsync(handle, ReviewedEditsSchema,
            "The original reviewed field edit store could not be read or changed.", action, write, ct);

    private async Task<Result<T>> WithSubmissionAsync<T>(Guid handle, string schema, string storageError,
        Func<SqliteCommand, SqliteConnection, SqliteTransaction, Task<Result<T>>> action, bool write, CancellationToken ct)
    {
        try
        {
            await using var db = new SqliteConnection(_connectionString);
            await db.OpenAsync(ct);
            if (write) await Execute(db, null, "PRAGMA synchronous=FULL;", ct);
            using var transaction = db.BeginTransaction(deferred: !write);
            await CheckFormat(db, transaction, ct);
            if (write) await Execute(db, transaction, schema, ct);
            await using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$handle", handle.ToString("D"));
            var result = await action(command, db, transaction);
            ct.ThrowIfCancellationRequested();
            if (result.IsSuccess) transaction.Commit();
            return result;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return Result<T>.Fail(ErrorCode.StorageUnavailable, storageError);
        }
    }
}
