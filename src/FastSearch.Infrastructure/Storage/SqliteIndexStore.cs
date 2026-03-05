using System.Diagnostics;
using FastSearch.Core.Abstractions;
using System.Globalization;
using System.Text;
using FastSearch.Core.Models;
using FastSearch.Core.Query;
using FastSearch.Infrastructure.Config;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace FastSearch.Infrastructure.Storage;

public sealed class SqliteIndexStore(AppDataPaths paths, ILogger<SqliteIndexStore> logger)
    : IIndexWriter, ISearchService
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _connectionString = $"Data Source={paths.DatabasePath};Mode=ReadWriteCreate;Cache=Shared";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        logger.LogInformation("Initializing SQLite index store at {DatabasePath}", paths.DatabasePath);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;

            CREATE TABLE IF NOT EXISTS files (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              path TEXT NOT NULL UNIQUE,
              name TEXT NOT NULL,
              name_lc TEXT NOT NULL DEFAULT '',
              path_hash TEXT NOT NULL DEFAULT '',
              volume_id TEXT,
              file_id TEXT,
              ext TEXT NOT NULL,
              dir TEXT NOT NULL,
              size INTEGER NOT NULL,
              mtime_utc TEXT NOT NULL,
              ctime_utc TEXT NOT NULL,
              attrs INTEGER NOT NULL,
              is_deleted INTEGER NOT NULL DEFAULT 0,
              last_seen_scan_id TEXT
            );

            CREATE INDEX IF NOT EXISTS ix_files_ext ON files(ext);
            CREATE INDEX IF NOT EXISTS ix_files_size ON files(size);
            CREATE INDEX IF NOT EXISTS ix_files_mtime ON files(mtime_utc);
            CREATE INDEX IF NOT EXISTS ix_files_deleted ON files(is_deleted);
            CREATE INDEX IF NOT EXISTS ix_files_name_lc ON files(name_lc);
            CREATE INDEX IF NOT EXISTS ix_files_path_hash ON files(path_hash);
            CREATE INDEX IF NOT EXISTS ix_files_dir_name ON files(dir, name_lc);
            CREATE INDEX IF NOT EXISTS ix_files_name_path ON files(name_lc, path);

            CREATE TABLE IF NOT EXISTS roots (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              path TEXT NOT NULL UNIQUE,
              enabled INTEGER NOT NULL DEFAULT 1,
              last_scan_utc TEXT,
              watcher_state TEXT
            );

            CREATE TABLE IF NOT EXISTS scan_state (
              key TEXT PRIMARY KEY,
              value TEXT
            );

            CREATE TABLE IF NOT EXISTS index_health (
              key TEXT PRIMARY KEY,
              value TEXT,
              updated_utc TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS files_fts
            USING fts5(name, path, content='files', content_rowid='id');

            CREATE TRIGGER IF NOT EXISTS files_ai AFTER INSERT ON files
            WHEN new.is_deleted = 0
            BEGIN
              INSERT INTO files_fts(rowid, name, path) VALUES (new.id, new.name, new.path);
            END;

            CREATE TRIGGER IF NOT EXISTS files_ad AFTER DELETE ON files
            BEGIN
              INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.id, old.name, old.path);
            END;

            CREATE TRIGGER IF NOT EXISTS files_au AFTER UPDATE ON files
            BEGIN
              INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.id, old.name, old.path);
              INSERT INTO files_fts(rowid, name, path)
                SELECT new.id, new.name, new.path
                WHERE new.is_deleted = 0;
            END;
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureColumnAsync(connection, "files", "name_lc", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "files", "path_hash", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnAsync(connection, "files", "volume_id", "TEXT", cancellationToken);
        await EnsureColumnAsync(connection, "files", "file_id", "TEXT", cancellationToken);

        await using var backfill = connection.CreateCommand();
        backfill.CommandText = """
            UPDATE files
            SET name_lc = LOWER(name)
            WHERE name_lc = '';

            UPDATE files
            SET path_hash = LOWER(HEX(path))
            WHERE path_hash = '';
            """;
        await backfill.ExecuteNonQueryAsync(cancellationToken);

        await UpsertScanStateAsync(connection, "schema_version", "2", cancellationToken);
        await UpsertHealthAsync(connection, "schema_version", "2", cancellationToken);
    }

    public async Task UpsertAsync(IReadOnlyList<FileEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            foreach (var entry in entries)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    INSERT INTO files(path, name, name_lc, path_hash, volume_id, file_id, ext, dir, size, mtime_utc, ctime_utc, attrs, is_deleted, last_seen_scan_id)
                    VALUES ($path, $name, $nameLc, $pathHash, $volumeId, $fileId, $ext, $dir, $size, $mtimeUtc, $ctimeUtc, $attrs, $isDeleted, $scanId)
                    ON CONFLICT(path) DO UPDATE SET
                        name = excluded.name,
                        name_lc = excluded.name_lc,
                        path_hash = excluded.path_hash,
                        volume_id = excluded.volume_id,
                        file_id = excluded.file_id,
                        ext = excluded.ext,
                        dir = excluded.dir,
                        size = excluded.size,
                        mtime_utc = excluded.mtime_utc,
                        ctime_utc = excluded.ctime_utc,
                        attrs = excluded.attrs,
                        is_deleted = excluded.is_deleted,
                        last_seen_scan_id = excluded.last_seen_scan_id;
                    """;

                command.Parameters.AddWithValue("$path", entry.Path);
                command.Parameters.AddWithValue("$name", entry.Name);
                command.Parameters.AddWithValue("$nameLc", entry.Name.ToLowerInvariant());
                command.Parameters.AddWithValue("$pathHash", ComputePathHash(entry.Path));
                command.Parameters.AddWithValue("$volumeId", (object?)ExtractVolumeId(entry.Path) ?? DBNull.Value);
                command.Parameters.AddWithValue("$fileId", DBNull.Value);
                command.Parameters.AddWithValue("$ext", entry.Extension);
                command.Parameters.AddWithValue("$dir", entry.DirectoryPath);
                command.Parameters.AddWithValue("$size", entry.SizeBytes);
                command.Parameters.AddWithValue("$mtimeUtc", entry.ModifiedUtc.UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue("$ctimeUtc", entry.CreatedUtc.UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue("$attrs", entry.Attributes);
                command.Parameters.AddWithValue("$isDeleted", entry.IsDeleted ? 1 : 0);
                command.Parameters.AddWithValue("$scanId", (object?)entry.LastSeenScanId ?? DBNull.Value);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task MarkDeletedAsync(IReadOnlyList<string> pathsToDelete, CancellationToken cancellationToken)
    {
        if (pathsToDelete.Count == 0)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            foreach (var path in pathsToDelete)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    UPDATE files
                    SET is_deleted = 1, last_seen_scan_id = NULL
                    WHERE path = $path;
                    """;
                command.Parameters.AddWithValue("$path", path);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task MarkMissingAsDeletedAsync(string scanId, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE files
                SET is_deleted = 1
                WHERE is_deleted = 0
                  AND last_seen_scan_id IS NOT NULL
                  AND last_seen_scan_id <> $scanId;
                """;
            command.Parameters.AddWithValue("$scanId", scanId);
            await command.ExecuteNonQueryAsync(cancellationToken);

            await UpsertScanStateAsync(connection, "last_full_scan_utc", DateTimeOffset.UtcNow.ToString("O"), cancellationToken);
            await UpsertHealthAsync(connection, "last_full_scan_scan_id", scanId, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IndexStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              SUM(CASE WHEN is_deleted = 0 THEN 1 ELSE 0 END) AS active_count,
              SUM(CASE WHEN is_deleted = 1 THEN 1 ELSE 0 END) AS deleted_count
            FROM files;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        var active = reader.IsDBNull(0) ? 0L : reader.GetInt64(0);
        var deleted = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
        var lastScan = await GetScanStateAsync(connection, "last_full_scan_utc", cancellationToken);
        DateTimeOffset? parsedLastScan = null;
        if (DateTimeOffset.TryParse(lastScan, out var dt))
        {
            parsedLastScan = dt;
        }

        return new IndexStats(active, deleted, parsedLastScan);
    }

    public async Task<string?> GetStateAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await GetScanStateAsync(connection, key, cancellationToken);
    }

    public async Task SetStateAsync(string key, string value, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await UpsertScanStateAsync(connection, key, value, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<SearchResultPage> SearchAsync(SearchQuery query, SearchMode mode, CancellationToken cancellationToken)
    {
        var normalized = SearchQueryNormalizer.Normalize(query);
        var tokens = SearchTermParser.ParseTokens(normalized.Text);

        if (ShouldUseFastTopN(normalized, tokens, mode))
        {
            return await SearchFastTopNAsync(normalized, tokens, cancellationToken);
        }

        return await SearchFullRankedAsync(normalized, tokens, cancellationToken);
    }

    private async Task<SearchResultPage> SearchFastTopNAsync(
        SearchQuery normalized,
        IReadOnlyList<string> tokens,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var whereClauses = new List<string> { "f.is_deleted = 0" };
        var parameters = new List<SqliteParameter>();

        if (tokens.Count > 0)
        {
            whereClauses.Add("f.name_lc LIKE $prefix");
            parameters.Add(new SqliteParameter("$prefix", tokens[0].ToLowerInvariant() + "%"));
        }

        if (TryDecodeSeekCursor(normalized.Cursor, out var cursorName, out var cursorPath))
        {
            whereClauses.Add("(f.name_lc > $cursorName OR (f.name_lc = $cursorName AND f.path > $cursorPath))");
            parameters.Add(new SqliteParameter("$cursorName", cursorName));
            parameters.Add(new SqliteParameter("$cursorPath", cursorPath));
        }

        AddCommonFilters(normalized, whereClauses, parameters);

        var whereSql = "WHERE " + string.Join(" AND ", whereClauses);
        var effectiveLimit = normalized.PageSize + 1;

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT
              f.path,
              f.name,
              f.ext,
              f.dir,
              f.size,
              f.mtime_utc,
              f.ctime_utc,
              f.attrs
            FROM files f
            {whereSql}
            ORDER BY f.name_lc, f.path
            LIMIT $limit;
            """;

        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new SqliteParameter(parameter.ParameterName, parameter.Value));
        }

        command.Parameters.AddWithValue("$limit", effectiveLimit);

        var items = await ReadEntriesAsync(command, cancellationToken, effectiveLimit);
        var hasMore = items.Count > normalized.PageSize;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var nextCursor = hasMore && items.Count > 0
            ? EncodeSeekCursor(items[^1].Name.ToLowerInvariant(), items[^1].Path)
            : null;

        stopwatch.Stop();
        return new SearchResultPage(items, hasMore, nextCursor, stopwatch.Elapsed);
    }

    private async Task<SearchResultPage> SearchFullRankedAsync(
        SearchQuery normalized,
        IReadOnlyList<string> tokens,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        var ftsExpression = SearchTermParser.BuildFtsPrefixMatchExpression(tokens);
        var hasMatch = !string.IsNullOrWhiteSpace(ftsExpression);

        var whereClauses = new List<string> { "f.is_deleted = 0" };
        var parameters = new List<SqliteParameter>();

        if (hasMatch)
        {
            whereClauses.Add("t.files_fts MATCH $match");
            parameters.Add(new SqliteParameter("$match", ftsExpression));
        }

        AddCommonFilters(normalized, whereClauses, parameters);

        var whereSql = "WHERE " + string.Join(" AND ", whereClauses);
        var fallbackOffset = (normalized.Page - 1) * normalized.PageSize;
        var offset = ParseOffsetCursor(normalized.Cursor, fallbackOffset);
        var effectiveLimit = normalized.PageSize + 1;

        await using var searchCommand = connection.CreateCommand();
        searchCommand.CommandText = $"""
            SELECT
              f.path,
              f.name,
              f.ext,
              f.dir,
              f.size,
              f.mtime_utc,
              f.ctime_utc,
              f.attrs
            FROM files f
            {(hasMatch ? "JOIN files_fts t ON t.rowid = f.id" : string.Empty)}
            {whereSql}
            ORDER BY {(hasMatch ? "bm25(t), " : string.Empty)} f.name_lc
            LIMIT $limit OFFSET $offset;
            """;

        foreach (var parameter in parameters)
        {
            searchCommand.Parameters.Add(new SqliteParameter(parameter.ParameterName, parameter.Value));
        }

        searchCommand.Parameters.AddWithValue("$limit", effectiveLimit);
        searchCommand.Parameters.AddWithValue("$offset", offset);

        var items = await ReadEntriesAsync(searchCommand, cancellationToken, effectiveLimit);
        var hasMore = items.Count > normalized.PageSize;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var nextCursor = hasMore
            ? (offset + items.Count).ToString(CultureInfo.InvariantCulture)
            : null;

        stopwatch.Stop();
        return new SearchResultPage(items, hasMore, nextCursor, stopwatch.Elapsed);
    }

    private static bool ShouldUseFastTopN(SearchQuery normalized, IReadOnlyList<string> tokens, SearchMode mode)
    {
        if (mode == SearchMode.FastTopN)
        {
            return true;
        }

        if (mode == SearchMode.FullRanked)
        {
            return false;
        }

        if (tokens.Count != 1)
        {
            return false;
        }

        var token = tokens[0];
        if (token.Length is < 1 or > 16)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(normalized.Extension) &&
               string.IsNullOrWhiteSpace(normalized.RootPath) &&
               !normalized.MinSizeBytes.HasValue &&
               !normalized.MaxSizeBytes.HasValue &&
               !normalized.ModifiedFromUtc.HasValue &&
               !normalized.ModifiedToUtc.HasValue;
    }

    private static void AddCommonFilters(SearchQuery normalized, List<string> whereClauses, List<SqliteParameter> parameters)
    {
        if (!string.IsNullOrWhiteSpace(normalized.Extension))
        {
            whereClauses.Add("f.ext = $ext");
            parameters.Add(new SqliteParameter("$ext", normalized.Extension));
        }

        if (!string.IsNullOrWhiteSpace(normalized.RootPath))
        {
            whereClauses.Add("f.path LIKE $rootLike");
            parameters.Add(new SqliteParameter("$rootLike", normalized.RootPath!.TrimEnd('\\') + "\\%"));
        }

        if (normalized.MinSizeBytes.HasValue)
        {
            whereClauses.Add("f.size >= $minSize");
            parameters.Add(new SqliteParameter("$minSize", normalized.MinSizeBytes.Value));
        }

        if (normalized.MaxSizeBytes.HasValue)
        {
            whereClauses.Add("f.size <= $maxSize");
            parameters.Add(new SqliteParameter("$maxSize", normalized.MaxSizeBytes.Value));
        }

        if (normalized.ModifiedFromUtc.HasValue)
        {
            whereClauses.Add("f.mtime_utc >= $modifiedFrom");
            parameters.Add(new SqliteParameter("$modifiedFrom", normalized.ModifiedFromUtc.Value.UtcDateTime.ToString("O")));
        }

        if (normalized.ModifiedToUtc.HasValue)
        {
            whereClauses.Add("f.mtime_utc <= $modifiedTo");
            parameters.Add(new SqliteParameter("$modifiedTo", normalized.ModifiedToUtc.Value.UtcDateTime.ToString("O")));
        }
    }

    private static async Task<List<FileEntry>> ReadEntriesAsync(
        SqliteCommand command,
        CancellationToken cancellationToken,
        int capacity)
    {
        var items = new List<FileEntry>(capacity);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var path = reader.GetString(0);
            var name = reader.GetString(1);
            var ext = reader.GetString(2);
            var dir = reader.GetString(3);
            var size = reader.GetInt64(4);
            var modified = DateTimeOffset.Parse(reader.GetString(5));
            var created = DateTimeOffset.Parse(reader.GetString(6));
            var attrs = reader.GetInt64(7);

            items.Add(new FileEntry(path, name, ext, dir, size, modified, created, attrs));
        }

        return items;
    }

    private static bool TryDecodeSeekCursor(string? cursor, out string nameLc, out string path)
    {
        nameLc = string.Empty;
        path = string.Empty;

        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        var separatorIndex = cursor.IndexOf('.');
        if (separatorIndex <= 0 || separatorIndex >= cursor.Length - 1)
        {
            return false;
        }

        try
        {
            var nameBase64 = cursor[..separatorIndex];
            var pathBase64 = cursor[(separatorIndex + 1)..];
            nameLc = Encoding.UTF8.GetString(Convert.FromBase64String(nameBase64));
            path = Encoding.UTF8.GetString(Convert.FromBase64String(pathBase64));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string EncodeSeekCursor(string nameLc, string path)
    {
        var nameBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(nameLc));
        var pathBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
        return $"{nameBase64}.{pathBase64}";
    }

    private static int ParseOffsetCursor(string? cursor, int fallbackOffset)
    {
        if (!string.IsNullOrWhiteSpace(cursor) &&
            int.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed >= 0)
        {
            return parsed;
        }

        return Math.Max(0, fallbackOffset);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task UpsertScanStateAsync(
        SqliteConnection connection,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO scan_state(key, value)
            VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> GetScanStateAsync(
        SqliteConnection connection,
        string key,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM scan_state WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task UpsertHealthAsync(
        SqliteConnection connection,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO index_health(key, value, updated_utc)
            VALUES ($key, $value, $updated)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_utc = excluded.updated_utc;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var checkCommand = connection.CreateCommand();
        checkCommand.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await checkCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync();
        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ComputePathHash(string path)
    {
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;

        ulong hash = offsetBasis;
        foreach (var c in path.ToLowerInvariant())
        {
            hash ^= c;
            hash *= prime;
        }

        return hash.ToString("x16");
    }

    private static string? ExtractVolumeId(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        return root.TrimEnd('\\').ToUpperInvariant();
    }
}
