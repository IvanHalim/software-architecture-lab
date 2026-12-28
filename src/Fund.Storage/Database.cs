using Microsoft.Data.Sqlite;

namespace Fund.Storage;

// One connection per operation. A writer takes the SQLite write lock BEFORE reading any balance.
public sealed class Database
{
    private readonly string connectionString;

    public Database(string path)
    {
        var file = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    public void Write(Action<Session> run) =>
        Transaction(s => { run(s); return 0; }, deferred: false);

    public T Read<T>(Func<Session, T> run) => Transaction(run, deferred: true);

    private T Transaction<T>(Func<Session, T> run, bool deferred)
    {
        using var db = new SqliteConnection(connectionString);
        db.Open();
        using var tx = db.BeginTransaction(deferred);
        var result = run(new Session(db, tx));
        tx.Commit();
        return result;
    }
}

public sealed class Session(SqliteConnection db, SqliteTransaction tx)
{
    private SqliteCommand Create(string sql, object?[] values)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            command.Parameters.AddWithValue($"@p{i}", values[i] ?? DBNull.Value);
        return command;
    }

    public int Execute(string sql, params object?[] values)
    {
        using var command = Create(sql, values);
        return command.ExecuteNonQuery();
    }

    public long Number(string sql, params object?[] values)
    {
        using var command = Create(sql, values);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] values)
    {
        using var command = Create(sql, values);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }
}
