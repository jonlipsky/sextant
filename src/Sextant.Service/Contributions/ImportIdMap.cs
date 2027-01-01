using Microsoft.Data.Sqlite;

namespace Sextant.Service.Contributions;

/// <summary>
/// Maps payload row ids to catalog row ids. Large catalogs can contain millions of
/// occurrences and symbols. Keep a bounded dictionary for small maps and spill the
/// rest to a private SQLite temporary database, deleted when the connection closes.
/// </summary>
internal sealed class ImportIdMap(int memoryLimit = 64 * 1024) : IDisposable
{
    private readonly Dictionary<long, long> _memory = new();
    private SqliteConnection? _spill;
    private SqliteCommand? _insert;
    private SqliteCommand? _lookup;

    public void Add(long source, long destination)
    {
        if (_memory.Count < memoryLimit)
        {
            _memory.Add(source, destination);
            return;
        }
        if (_spill == null) OpenSpill();
        _insert!.Parameters[0].Value = source;
        _insert.Parameters[1].Value = destination;
        _insert.ExecuteNonQuery();
    }

    public bool TryGetValue(long source, out long destination)
    {
        if (_memory.TryGetValue(source, out destination)) return true;
        if (_lookup == null) return false;
        _lookup.Parameters[0].Value = source;
        if (_lookup.ExecuteScalar() is not long result) return false;
        destination = result;
        return true;
    }

    public long GetValueOrDefault(long source) => TryGetValue(source, out var mapped) ? mapped : 0;

    private void OpenSpill()
    {
        // An empty filename asks SQLite for a temporary disk database. It has no
        // durability requirements and lives outside the service's writer transaction.
        _spill = new SqliteConnection("Data Source=;Pooling=False");
        _spill.Open();
        using var setup = _spill.CreateCommand();
        setup.CommandText = """
            PRAGMA journal_mode=OFF;
            BEGIN;
            CREATE TABLE ids (source INTEGER PRIMARY KEY, destination INTEGER NOT NULL);
            """;
        setup.ExecuteNonQuery();
        _insert = _spill.CreateCommand();
        _insert.CommandText = "INSERT INTO ids VALUES (@source, @destination)";
        _insert.Parameters.Add("@source", SqliteType.Integer);
        _insert.Parameters.Add("@destination", SqliteType.Integer);
        _lookup = _spill.CreateCommand();
        _lookup.CommandText = "SELECT destination FROM ids WHERE source = @source";
        _lookup.Parameters.Add("@source", SqliteType.Integer);
    }

    public void Dispose()
    {
        _lookup?.Dispose();
        _insert?.Dispose();
        _spill?.Dispose();
    }
}
