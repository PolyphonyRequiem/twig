using System.Text.Json;
using Microsoft.Data.Sqlite;
using Twig.Core;

namespace Twig.Server.Definitions;

internal sealed class BenchDefinitionStore
{
    private const int ApplicationId = 0x54424446;
    private const string Readable = """
        WHERE id=$id AND (owner=$actor OR EXISTS (
            SELECT 1 FROM grants WHERE definition=$id AND actor=$actor AND can_edit >= $edit
        ));
        """;
    private readonly string connectionString;

    internal BenchDefinitionStore(string path, Guid authority)
    {
        if (!Path.IsPathFullyQualified(path) || authority == Guid.Empty)
            throw new ArgumentException("Supply an absolute definition database path and an issuing authority UUID.");
        Authority = authority;
        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5,
            ForeignKeys = true
        };
        using var db = new SqliteConnection(settings.ToString());
        db.Open();
        using (var transaction = db.BeginTransaction(deferred: false))
        {
            using var inspect = Command(db, transaction, """
                SELECT (SELECT application_id FROM pragma_application_id),
                       (SELECT count(*) FROM sqlite_schema);
                """);
            using var rows = inspect.ExecuteReader();
            if (!rows.Read()) throw new InvalidDataException("Definition store metadata is unavailable.");
            var isNew = rows.GetInt32(0) == 0 && rows.GetInt32(1) == 0;
            rows.Close();
            if (isNew)
            {
                using var initialize = Command(db, transaction, $"""
                    PRAGMA application_id={ApplicationId};
                    PRAGMA user_version=1;
                    CREATE TABLE authority (id TEXT PRIMARY KEY NOT NULL) STRICT;
                    INSERT INTO authority VALUES($authority);
                    CREATE TABLE definitions (
                        id TEXT PRIMARY KEY NOT NULL, owner TEXT NOT NULL, revision TEXT NOT NULL,
                        name TEXT NOT NULL, rules TEXT NOT NULL
                    ) STRICT;
                    CREATE TABLE grants (
                        definition TEXT NOT NULL REFERENCES definitions(id), actor TEXT NOT NULL,
                        can_edit INTEGER NOT NULL CHECK(can_edit IN (0, 1)),
                        PRIMARY KEY(definition, actor)
                    ) STRICT;
                    """, ("$authority", Authority));
                initialize.ExecuteNonQuery();
            }
            CheckAuthority(db, transaction);
            transaction.Commit();
        }
        using var wal = Command(db, null, "PRAGMA journal_mode=WAL;");
        if (wal.ExecuteScalar() is not "wal")
            throw new InvalidDataException("The definition store could not enable WAL.");
        settings.Mode = SqliteOpenMode.ReadWrite;
        connectionString = settings.ToString();
    }

    internal Guid Authority { get; }

    internal BenchDefinition Create(Guid actor, BenchContent content, IReadOnlyList<BenchGrant> grants)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        CheckAuthority(db, transaction);
        var definition = Insert(db, transaction, actor, content);
        foreach (var grant in grants)
        {
            using var insert = Command(db, transaction, """
                INSERT INTO grants(definition, actor, can_edit) VALUES($id, $actor, $canEdit);
                """, ("$id", definition.Id), ("$actor", grant.Actor), ("$canEdit", grant.CanEdit));
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return definition;
    }

    internal BenchDefinition? Read(Guid actor, Guid id)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        CheckAuthority(db, transaction);
        return Find(db, transaction, actor, id, edit: false);
    }

    internal string? ReadReleaseRevision(Guid actor, Guid id)
    {
        using var db = Open(timeout: 1);
        using var transaction = db.BeginTransaction(deferred: true);
        CheckAuthority(db, transaction);
        using var read = Command(db, transaction, "SELECT revision FROM definitions " + Readable,
            ("$id", id), ("$actor", actor), ("$edit", 0));
        return read.ExecuteScalar() switch
        {
            string revision => revision,
            null => null,
            _ => throw new InvalidDataException("A stored Bench release revision did not match its contract.")
        };
    }

    internal Result<BenchDefinition> Edit(Guid actor, Guid id, string expectedRevision, BenchContent content)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        CheckAuthority(db, transaction);
        var current = Find(db, transaction, actor, id, edit: true);
        if (current is null) return Missing();
        if (current.Revision != expectedRevision) return Conflict();
        var revision = NewRevision();
        using var update = Command(db, transaction, """
            UPDATE definitions SET revision=$newRevision, name=$name, rules=$rules
            WHERE id=$id AND revision=$expectedRevision;
            """, ("$id", id), ("$expectedRevision", expectedRevision), ("$newRevision", revision),
            ("$name", content.Name), ("$rules", SerializeRules(content)));
        if (update.ExecuteNonQuery() != 1) return Conflict();
        transaction.Commit();
        return Result<BenchDefinition>.Ok(current with { Revision = revision, Content = content });
    }

    internal Result<BenchDefinition> Copy(Guid actor, Guid id, string expectedRevision, string name)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        CheckAuthority(db, transaction);
        var current = Find(db, transaction, actor, id, edit: false);
        if (current is null) return Missing();
        if (current.Revision != expectedRevision) return Conflict();
        var copied = Insert(db, transaction, actor, current.Content with { Name = name });
        transaction.Commit();
        return Result<BenchDefinition>.Ok(copied);
    }

    private BenchDefinition Insert(SqliteConnection db, SqliteTransaction transaction, Guid actor, BenchContent content)
    {
        var definition = new BenchDefinition(Authority, Guid.NewGuid(), actor, NewRevision(), content);
        using var insert = Command(db, transaction, """
            INSERT INTO definitions(id, owner, revision, name, rules) VALUES ($id, $actor, $revision, $name, $rules);
            """, ("$id", definition.Id), ("$actor", actor), ("$revision", definition.Revision), ("$name", content.Name),
            ("$rules", SerializeRules(content)));
        insert.ExecuteNonQuery();
        return definition;
    }

    private BenchDefinition? Find(SqliteConnection db, SqliteTransaction transaction, Guid actor, Guid id, bool edit)
    {
        using var read = Command(db, transaction, "SELECT owner, revision, name, rules FROM definitions " + Readable,
            ("$id", id), ("$actor", actor), ("$edit", edit ? 1 : 0));
        using var row = read.ExecuteReader();
        if (!row.Read()) return null;
        try
        {
            var content = BenchContent.Parse(row.GetString(2),
                JsonSerializer.Deserialize(row.GetString(3), BenchDefinitionJson.Default.BenchRuleDocumentArray));
            return new(Authority, id, row.GetGuid(0), row.GetString(1), content);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException)
        {
            throw new InvalidDataException("A stored Bench definition did not match its contract.", error);
        }
    }

    private void CheckAuthority(SqliteConnection db, SqliteTransaction transaction)
    {
        using var metadata = Command(db, transaction, "SELECT application_id, user_version FROM pragma_application_id, pragma_user_version;");
        using (var rows = metadata.ExecuteReader())
            if (!rows.Read() || rows.GetInt32(0) != ApplicationId || rows.GetInt32(1) != 1)
                throw new InvalidDataException("Not a supported Bench definition store.");
        using var authority = Command(db, transaction, "SELECT id FROM authority;");
        using var identifiers = authority.ExecuteReader();
        if (!identifiers.Read() || identifiers.GetGuid(0) != Authority || identifiers.Read())
            throw new InvalidDataException("The definition store belongs to a different authority.");
    }

    private SqliteConnection Open(int? timeout = null)
    {
        var db = new SqliteConnection(connectionString);
        if (timeout is { } seconds) db.DefaultTimeout = seconds;
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static string NewRevision() => Guid.NewGuid().ToString("N");
    private static Result<BenchDefinition> Missing() =>
        Result<BenchDefinition>.Fail(ErrorCode.NotFound, "No accessible Bench matches the key.");
    private static Result<BenchDefinition> Conflict() =>
        Result<BenchDefinition>.Fail(ErrorCode.Conflict, "The Bench revision changed; the request was not applied.");
    private static string SerializeRules(BenchContent content) =>
        JsonSerializer.Serialize(content.ToRules(), BenchDefinitionJson.Default.BenchRuleDocumentArray);

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value is Guid id ? id.ToString("D") : value);
        return command;
    }
}
