using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace EverythingREA;

/// <summary>
/// Motore locale di ricerca nel contenuto basato su SQLite FTS5
/// (unicode61 remove_diacritics 2), separato dalla cache dei nomi.
/// Sola lettura sui documenti originali, indicizzazione incrementale verificata
/// tramite SHA-256 (rileva modifiche anche a parità di lunghezza e timestamp),
/// limiti configurabili, pausa/riprendi/annulla e riconciliazione watcher.
/// </summary>
public sealed class ContentIndexService : IDisposable
{
    private const int BatchSize = 250;

    private readonly string _dbPath;
    private readonly object _dbGate = new();
    private readonly object _statusGate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);

    private ContentPathFilter? _activeFilter;
    private EverythingSettings? _activeSettings;
    private ContentIndexStatus _status = ContentIndexStatus.Empty;
    private CancellationTokenSource? _reconcileCts;
    private bool _disposed;

    public event Action<ContentIndexStatus>? StatusChanged;

    public string DatabasePath => _dbPath;

    public bool IsPaused => !_pauseGate.IsSet;

    public ContentIndexStatus CurrentStatus
    {
        get { lock (_statusGate) return _status; }
    }

    public ContentIndexService(string? dbPathOverride = null)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPathOverride)
            ? EverythingSettings.ContentIndexPath
            : Path.GetFullPath(dbPathOverride);

        TryLoadExistingMetadata();
    }

    public void Pause()
    {
        _pauseGate.Reset();
        var s = CurrentStatus;
        if (s.State == ContentIndexState.Indexing)
            SetStatus(s with { State = ContentIndexState.Paused });
    }

    public void Resume()
    {
        _pauseGate.Set();
        var s = CurrentStatus;
        if (s.State == ContentIndexState.Paused)
            SetStatus(s with { State = ContentIndexState.Indexing });
    }

    public void ClearIndex()
    {
        _pauseGate.Set();
        SafeCancel(ref _reconcileCts);
        lock (_dbGate)
        {
            if (File.Exists(_dbPath))
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        DELETE FROM content_fts;
                        DELETE FROM content_docs;
                        DELETE FROM content_meta;
                        """;
                    cmd.ExecuteNonQuery();
                }
                using (var vac = conn.CreateCommand())
                {
                    vac.CommandText = "VACUUM;";
                    vac.ExecuteNonQuery();
                }
            }
        }

        SetStatus(new ContentIndexStatus(
            ContentIndexState.Idle,
            IndexedFiles: 0,
            SkippedTooLarge: 0,
            SkippedLocked: 0,
            SkippedLimitReached: 0,
            SkippedExcludedOrLink: 0,
            LastIndexedUtc: null,
            IndexSizeBytes: GetDatabaseSizeBytes(),
            IsIncomplete: false,
            IncompleteReason: null));
    }

    public async Task<ContentIndexStatus> RebuildOrUpdateAsync(
        EverythingSettings settings,
        IProgress<ContentIndexStatus>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _pauseGate.Set();

        var filter = new ContentPathFilter(settings);
        _activeFilter = filter;
        _activeSettings = settings;

        if (filter.CanonicalRoots.Count == 0)
        {
            DisposeWatchers();
            var idle = new ContentIndexStatus(
                ContentIndexState.Idle,
                IndexedFiles: GetIndexedCountSafe(),
                SkippedTooLarge: 0,
                SkippedLocked: 0,
                SkippedLimitReached: 0,
                SkippedExcludedOrLink: 0,
                LastIndexedUtc: CurrentStatus.LastIndexedUtc,
                IndexSizeBytes: GetDatabaseSizeBytes(),
                IsIncomplete: false,
                IncompleteReason: null);
            SetStatus(idle);
            progress?.Report(idle);
            return idle;
        }

        var initial = CurrentStatus with
        {
            State = ContentIndexState.Indexing,
            IsIncomplete = false,
            IncompleteReason = null,
            ErrorMessage = null
        };
        SetStatus(initial);
        progress?.Report(initial);

        int skippedTooLarge = 0;
        int skippedLocked = 0;
        int skippedLimit = 0;
        int skippedExcluded = 0;
        int indexedCount = 0;
        bool hitDiskLimit = false;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await Task.Run(() =>
            {
                lock (_dbGate)
                {
                    using var conn = OpenConnection();
                    EnsureSchema(conn);

                    var existing = LoadExistingDocMetadata(conn);
                    var pendingUpserts = new List<PendingDoc>(BatchSize);
                    long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
                    long maxIndexBytes = Math.Max(64L * 1024L, settings.ContentMaxIndexBytes);

                    foreach (string root in filter.CanonicalRoots)
                    {
                        foreach (var fi in filter.EnumerateEligibleFilesSafe(root, () => Interlocked.Increment(ref skippedExcluded), _pauseGate, ct))
                        {
                            ct.ThrowIfCancellationRequested();
                            _pauseGate.Wait(ct);

                            string fullPath = fi.FullName;
                            if (!seenPaths.Add(fullPath))
                                continue;

                            long fileLen;
                            long mtimeTicks;
                            try
                            {
                                fileLen = fi.Length;
                                mtimeTicks = fi.LastWriteTimeUtc.Ticks;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                skippedLocked++;
                                continue;
                            }

                            if (fileLen > maxFileBytes)
                            {
                                skippedTooLarge++;
                                // Se il file prima era indicizzato e ora è diventato troppo grande, rimuovilo.
                                if (existing.TryGetValue(fullPath, out var oldLarge))
                                    DeleteDocById(conn, oldLarge.DocId);
                                continue;
                            }

                            if (hitDiskLimit)
                            {
                                skippedLimit++;
                                continue;
                            }

                            byte[] rawBytes;
                            string sha256;
                            try
                            {
                                (rawBytes, sha256) = ReadFileBytesAndSha256(fullPath, maxFileBytes);
                            }
                            catch (FileTooLargeException)
                            {
                                skippedTooLarge++;
                                continue;
                            }
                            catch (FileNotFoundException)
                            {
                                continue;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                skippedLocked++;
                                continue;
                            }

                            // Verifica completa: size + mtime + SHA-256 (rileva modifiche anche a parità di lunghezza e timestamp!).
                            if (existing.TryGetValue(fullPath, out var exDoc) &&
                                exDoc.SizeBytes == rawBytes.LongLength &&
                                exDoc.ModifiedUtcTicks == mtimeTicks &&
                                string.Equals(exDoc.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            string text = DecodeTextPreservingUnicode(rawBytes);
                            pendingUpserts.Add(new PendingDoc(
                                fullPath,
                                fi.DirectoryName ?? "",
                                fi.Name,
                                fi.Extension,
                                rawBytes.LongLength,
                                mtimeTicks,
                                sha256,
                                text));

                            if (pendingUpserts.Count >= BatchSize)
                            {
                                FlushUpsertBatch(conn, pendingUpserts);
                                pendingUpserts.Clear();

                                if (GetDatabaseSizeBytes() >= maxIndexBytes)
                                    hitDiskLimit = true;

                                indexedCount = CountDocs(conn);
                                var mid = new ContentIndexStatus(
                                    IsPaused ? ContentIndexState.Paused : ContentIndexState.Indexing,
                                    indexedCount,
                                    skippedTooLarge,
                                    skippedLocked,
                                    skippedLimit,
                                    skippedExcluded,
                                    null,
                                    GetDatabaseSizeBytes(),
                                    hitDiskLimit || skippedLocked > 0,
                                    BuildIncompleteReason(false, hitDiskLimit, skippedLocked));
                                SetStatus(mid);
                                progress?.Report(mid);
                            }
                        }
                    }

                    if (pendingUpserts.Count > 0)
                    {
                        FlushUpsertBatch(conn, pendingUpserts);
                        pendingUpserts.Clear();
                    }

                    // Rimozione file eliminati, spostati o usciti dai filtri/root selezionate.
                    var staleIds = existing
                        .Where(kv => !seenPaths.Contains(kv.Key))
                        .Select(kv => kv.Value.DocId)
                        .ToList();
                    if (staleIds.Count > 0)
                    {
                        using var tx = conn.BeginTransaction();
                        foreach (long id in staleIds)
                            DeleteDocById(conn, id, tx);
                        tx.Commit();
                    }

                    if (GetDatabaseSizeBytes() >= maxIndexBytes)
                        hitDiskLimit = true;

                    indexedCount = CountDocs(conn);
                    bool incomplete = hitDiskLimit || skippedLocked > 0;
                    string? reason = BuildIncompleteReason(false, hitDiskLimit, skippedLocked);
                    SaveMetadata(conn, incomplete, reason, DateTime.UtcNow, skippedLocked, skippedTooLarge, skippedLimit);
                }
            }, ct).ConfigureAwait(false);

            ConfigureWatchers(settings, filter);

            bool isIncomplete = hitDiskLimit || skippedLocked > 0;
            string? incompleteReason = BuildIncompleteReason(false, hitDiskLimit, skippedLocked);
            var finalStatus = new ContentIndexStatus(
                isIncomplete ? ContentIndexState.Incomplete : ContentIndexState.Idle,
                indexedCount,
                skippedTooLarge,
                skippedLocked,
                skippedLimit,
                skippedExcluded,
                DateTime.UtcNow,
                GetDatabaseSizeBytes(),
                isIncomplete,
                incompleteReason);
            SetStatus(finalStatus);
            progress?.Report(finalStatus);
            return finalStatus;
        }
        catch (OperationCanceledException)
        {
            int countNow = 0;
            lock (_dbGate)
            {
                if (File.Exists(_dbPath))
                {
                    using var conn = OpenConnection();
                    EnsureSchema(conn);
                    countNow = CountDocs(conn);
                    SaveMetadata(conn, true, "Indicizzazione interrotta dall'utente (risultati parziali).", DateTime.UtcNow, skippedLocked, skippedTooLarge, skippedLimit);
                }
            }

            var cancelled = new ContentIndexStatus(
                ContentIndexState.Cancelled,
                countNow,
                skippedTooLarge,
                skippedLocked,
                skippedLimit,
                skippedExcluded,
                DateTime.UtcNow,
                GetDatabaseSizeBytes(),
                IsIncomplete: true,
                IncompleteReason: "Indicizzazione interrotta dall'utente (risultati parziali).");
            SetStatus(cancelled);
            progress?.Report(cancelled);
            return cancelled;
        }
        catch (Exception ex)
        {
            var err = CurrentStatus with
            {
                State = ContentIndexState.Error,
                IsIncomplete = true,
                IncompleteReason = $"Errore indicizzazione: {ex.Message}",
                ErrorMessage = ex.Message
            };
            SetStatus(err);
            progress?.Report(err);
            return err;
        }
    }

    public IReadOnlyList<ContentSearchResult> Search(
        string? query,
        ContentSearchOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new ContentSearchOptions();
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(_dbPath))
            return [];

        string ftsQuery = BuildSafeFtsQuery(query ?? "", out var terms);
        if (string.IsNullOrEmpty(ftsQuery))
            return [];

        var status = CurrentStatus;
        var results = new List<ContentSearchResult>();
        int maxResults = Math.Clamp(options.MaxResults, 1, 2000);

        lock (_dbGate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);

            using var cmd = conn.CreateCommand();
            var sql = new StringBuilder("""
                SELECT d.full_path, d.directory, d.name, d.extension, d.size_bytes, d.modified_utc_ticks,
                       snippet(content_fts, 1, '«', '»', '…', 20) AS snip,
                       bm25(content_fts, 2.0, 1.0) AS rank_score
                FROM content_fts
                JOIN content_docs d ON d.doc_id = content_fts.rowid
                WHERE content_fts MATCH $q
                """);
            cmd.Parameters.AddWithValue("$q", ftsQuery);

            if (!string.IsNullOrWhiteSpace(options.FolderFilter))
            {
                string folder = Path.GetFullPath(options.FolderFilter.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                sql.Append(" AND (d.directory = $folder OR d.directory LIKE $folderPrefix ESCAPE '\\')");
                cmd.Parameters.AddWithValue("$folder", folder);
                cmd.Parameters.AddWithValue("$folderPrefix", EscapeLike(folder + Path.DirectorySeparatorChar) + "%");
            }

            if (!string.IsNullOrWhiteSpace(options.ExtensionFilter))
            {
                string ext = options.ExtensionFilter.Trim().ToLowerInvariant();
                if (!ext.StartsWith('.')) ext = "." + ext;
                sql.Append(" AND d.extension = $ext");
                cmd.Parameters.AddWithValue("$ext", ext);
            }

            sql.Append(" ORDER BY rank_score, d.name ASC LIMIT $lim");
            cmd.Parameters.AddWithValue("$lim", maxResults);
            cmd.CommandText = sql.ToString();

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                string fullPath = reader.GetString(0);
                string dir = reader.GetString(1);
                string name = reader.GetString(2);
                string ext = reader.GetString(3);
                long size = reader.GetInt64(4);
                long mtimeTicks = reader.GetInt64(5);
                string snippet = reader.IsDBNull(6) ? "" : reader.GetString(6);
                double rank = reader.IsDBNull(7) ? 0d : reader.GetDouble(7);

                var entry = new FileIndexEntry(name, dir, fullPath, false, size, new DateTime(mtimeTicks, DateTimeKind.Utc), ext);
                results.Add(new ContentSearchResult(entry, snippet, terms, rank, status.IsIncomplete, status.IncompleteReason));
            }
        }

        return results;
    }

    /// <summary>
    /// Costruisce una query FTS5 sicura (nessuna injection di sintassi/operatori):
    /// supporta frasi esatte tra virgolette "..." e parole chiave con ricerca accent-insensitive.
    /// </summary>
    public static string BuildSafeFtsQuery(string rawQuery, out List<string> highlightTerms)
    {
        highlightTerms = [];
        if (string.IsNullOrWhiteSpace(rawQuery))
            return "";

        var clauses = new List<string>();
        int i = 0;
        while (i < rawQuery.Length)
        {
            while (i < rawQuery.Length && char.IsWhiteSpace(rawQuery[i])) i++;
            if (i >= rawQuery.Length) break;

            if (rawQuery[i] == '"')
            {
                i++;
                int start = i;
                while (i < rawQuery.Length && rawQuery[i] != '"') i++;
                string phrase = rawQuery[start..i].Trim();
                if (i < rawQuery.Length && rawQuery[i] == '"') i++;

                var phraseTokens = ExtractWordTokens(phrase);
                if (phraseTokens.Count > 0)
                {
                    string safePhrase = string.Join(' ', phraseTokens);
                    clauses.Add($"\"{safePhrase}\"");
                    highlightTerms.Add(safePhrase);
                }
            }
            else
            {
                int start = i;
                while (i < rawQuery.Length && !char.IsWhiteSpace(rawQuery[i]) && rawQuery[i] != '"') i++;
                string rawToken = rawQuery[start..i];
                foreach (string word in ExtractWordTokens(rawToken))
                {
                    clauses.Add($"\"{word}\"");
                    if (!highlightTerms.Contains(word, StringComparer.OrdinalIgnoreCase))
                        highlightTerms.Add(word);
                }
            }
        }

        return string.Join(" AND ", clauses);
    }

    private static List<string> ExtractWordTokens(string text)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
            else if (sb.Length > 0)
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length > 0)
            list.Add(sb.ToString());
        return list;
    }

    /// <summary>
    /// Simula la perdita di eventi del FileSystemWatcher (buffer overflow) per test deterministici:
    /// marca immediatamente l'indice come incompleto e avvia la riconciliazione incrementale.
    /// </summary>
    internal Task SimulateWatcherOverflowAsync(EverythingSettings? settingsOverride = null)
    {
        if (settingsOverride is not null)
        {
            _activeSettings = settingsOverride;
            _activeFilter = new ContentPathFilter(settingsOverride);
        }
        return TriggerReconciliationAsync("Eventi filesystem persi: riconciliazione in corso...");
    }

    /// <summary>
    /// Aggiornamento incrementale sincrono di un singolo file (usato da watcher e benchmark latenza).
    /// </summary>
    internal void ApplySingleFileUpdate(string fullPath, EverythingSettings settings)
    {
        var filter = new ContentPathFilter(settings);
        string? root = filter.FindOwningRoot(fullPath);
        if (root is null || !filter.IsFileAllowed(fullPath, root, out _))
        {
            RemovePathOrSubtree(fullPath);
            return;
        }

        if (!File.Exists(fullPath))
        {
            RemovePathOrSubtree(fullPath);
            return;
        }

        long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
        var fi = new FileInfo(fullPath);
        if (fi.Length > maxFileBytes)
        {
            RemovePathOrSubtree(fullPath);
            return;
        }

        long maxIndexBytes = Math.Max(64L * 1024L, settings.ContentMaxIndexBytes);
        if (GetDatabaseSizeBytes() >= maxIndexBytes)
        {
            var s = CurrentStatus;
            SetStatus(s with
            {
                State = ContentIndexState.Incomplete,
                SkippedLimitReached = s.SkippedLimitReached + 1,
                IsIncomplete = true,
                IncompleteReason = "Risultati parziali: limite spazio disco indice raggiunto."
            });
            return;
        }

        var (bytes, sha) = ReadFileBytesAndSha256(fullPath, maxFileBytes);
        string text = DecodeTextPreservingUnicode(bytes);

        lock (_dbGate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);
            FlushUpsertBatch(conn, [new PendingDoc(fullPath, fi.DirectoryName ?? "", fi.Name, fi.Extension, bytes.LongLength, fi.LastWriteTimeUtc.Ticks, sha, text)]);
            int count = CountDocs(conn);
            SetStatus(CurrentStatus with { IndexedFiles = count, LastIndexedUtc = DateTime.UtcNow, IndexSizeBytes = GetDatabaseSizeBytes() });
        }
    }

    private void ConfigureWatchers(EverythingSettings settings, ContentPathFilter filter)
    {
        DisposeWatchers();
        if (!settings.WatchFileSystem) return;

        foreach (string root in filter.CanonicalRoots)
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                    EnableRaisingEvents = true
                };

                string capturedRoot = root;
                watcher.Created += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: false);
                watcher.Changed += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: false);
                watcher.Deleted += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: true);
                watcher.Renamed += (_, e) => OnWatcherRenamed(capturedRoot, e.OldFullPath, e.FullPath);
                watcher.Error += (_, _) => _ = TriggerReconciliationAsync("Eventi filesystem persi: riconciliazione in corso...");
                _watchers.Add(watcher);
            }
            catch { }
        }
    }

    private void OnWatcherEvent(string root, string fullPath, bool isDelete)
    {
        if (_disposed || _activeFilter is null || _activeSettings is null) return;
        try
        {
            if (isDelete)
            {
                RemovePathOrSubtree(fullPath);
                return;
            }

            if (Directory.Exists(fullPath))
            {
                if (_activeFilter.IsDirectoryAllowed(fullPath, root, out _))
                    _ = ReconcileDirectorySubtreeAsync(root, fullPath);
                return;
            }

            if (!_activeFilter.IsFileAllowed(fullPath, root, out _))
                return;

            ApplySingleFileUpdate(fullPath, _activeSettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var s = CurrentStatus;
            SetStatus(s with
            {
                State = ContentIndexState.Incomplete,
                SkippedLocked = s.SkippedLocked + 1,
                IsIncomplete = true,
                IncompleteReason = $"File bloccato durante aggiornamento live: {Path.GetFileName(fullPath)}"
            });
        }
        catch { }
    }

    private void OnWatcherRenamed(string root, string oldPath, string newPath)
    {
        if (_disposed || _activeFilter is null || _activeSettings is null) return;
        try
        {
            RemovePathOrSubtree(oldPath);

            if (Directory.Exists(newPath))
            {
                if (_activeFilter.IsDirectoryAllowed(newPath, root, out _))
                    _ = ReconcileDirectorySubtreeAsync(root, newPath);
                return;
            }

            if (_activeFilter.IsFileAllowed(newPath, root, out _))
                ApplySingleFileUpdate(newPath, _activeSettings);
        }
        catch { }
    }

    private Task ReconcileDirectorySubtreeAsync(string root, string subDir)
    {
        var filter = _activeFilter;
        var settings = _activeSettings;
        if (_disposed || filter is null || settings is null)
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                var pending = new List<PendingDoc>(BatchSize);
                long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
                foreach (var fi in filter.EnumerateEligibleFilesSafe(subDir, () => { }, null, CancellationToken.None))
                {
                    if (!filter.IsFileAllowed(fi.FullName, root, out _)) continue;
                    if (fi.Length > maxFileBytes) continue;
                    try
                    {
                        var (bytes, sha) = ReadFileBytesAndSha256(fi.FullName, maxFileBytes);
                        pending.Add(new PendingDoc(fi.FullName, fi.DirectoryName ?? "", fi.Name, fi.Extension, bytes.LongLength, fi.LastWriteTimeUtc.Ticks, sha, DecodeTextPreservingUnicode(bytes)));
                    }
                    catch { continue; }

                    if (pending.Count >= BatchSize)
                    {
                        lock (_dbGate)
                        {
                            using var conn = OpenConnection();
                            EnsureSchema(conn);
                            FlushUpsertBatch(conn, pending);
                        }
                        pending.Clear();
                    }
                }

                if (pending.Count > 0)
                {
                    lock (_dbGate)
                    {
                        using var conn = OpenConnection();
                        EnsureSchema(conn);
                        FlushUpsertBatch(conn, pending);
                    }
                }

                SetStatus(CurrentStatus with { IndexedFiles = GetIndexedCountSafe(), LastIndexedUtc = DateTime.UtcNow, IndexSizeBytes = GetDatabaseSizeBytes() });
            }
            catch { }
        });
    }

    private Task TriggerReconciliationAsync(string reason)
    {
        var settings = _activeSettings;
        if (_disposed || settings is null)
            return Task.CompletedTask;

        SetStatus(CurrentStatus with
        {
            State = ContentIndexState.Incomplete,
            IsIncomplete = true,
            IncompleteReason = reason
        });

        SafeCancel(ref _reconcileCts);
        var cts = new CancellationTokenSource();
        _reconcileCts = cts;
        return RebuildOrUpdateAsync(settings, progress: null, ct: cts.Token);
    }

    private void RemovePathOrSubtree(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        lock (_dbGate)
        {
            if (!File.Exists(_dbPath)) return;
            using var conn = OpenConnection();
            EnsureSchema(conn);

            var ids = new List<long>();
            using (var find = conn.CreateCommand())
            {
                find.CommandText = """
                    SELECT doc_id FROM content_docs
                    WHERE full_path = $p OR full_path LIKE $prefix ESCAPE '\'
                    """;
                find.Parameters.AddWithValue("$p", normalized);
                find.Parameters.AddWithValue("$prefix", EscapeLike(normalized + Path.DirectorySeparatorChar) + "%");
                using var r = find.ExecuteReader();
                while (r.Read()) ids.Add(r.GetInt64(0));
            }

            if (ids.Count > 0)
            {
                using var tx = conn.BeginTransaction();
                foreach (long id in ids)
                    DeleteDocById(conn, id, tx);
                tx.Commit();
            }

            SetStatus(CurrentStatus with
            {
                IndexedFiles = CountDocs(conn),
                LastIndexedUtc = DateTime.UtcNow,
                IndexSizeBytes = GetDatabaseSizeBytes()
            });
        }
    }

    private SqliteConnection OpenConnection()
    {
        string? dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;
            PRAGMA cache_size=-16000;
            PRAGMA busy_timeout=5000;
            """;
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS content_docs (
                doc_id INTEGER PRIMARY KEY AUTOINCREMENT,
                full_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                directory TEXT NOT NULL COLLATE NOCASE,
                name TEXT NOT NULL COLLATE NOCASE,
                extension TEXT NOT NULL COLLATE NOCASE,
                size_bytes INTEGER NOT NULL,
                modified_utc_ticks INTEGER NOT NULL,
                content_sha256 TEXT NOT NULL,
                indexed_utc_ticks INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_content_docs_dir ON content_docs(directory);
            CREATE INDEX IF NOT EXISTS idx_content_docs_ext ON content_docs(extension);
            CREATE VIRTUAL TABLE IF NOT EXISTS content_fts USING fts5(
                name,
                body,
                tokenize='unicode61 remove_diacritics 2'
            );
            CREATE TABLE IF NOT EXISTS content_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<string, ExistingDocMeta> LoadExistingDocMetadata(SqliteConnection conn)
    {
        var map = new Dictionary<string, ExistingDocMeta>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT doc_id, full_path, size_bytes, modified_utc_ticks, content_sha256 FROM content_docs";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(1)] = new ExistingDocMeta(r.GetInt64(0), r.GetInt64(2), r.GetInt64(3), r.GetString(4));
        }
        return map;
    }

    private static void FlushUpsertBatch(SqliteConnection conn, List<PendingDoc> batch)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        using var tx = conn.BeginTransaction();

        using var findCmd = conn.CreateCommand();
        findCmd.Transaction = tx;
        findCmd.CommandText = "SELECT doc_id FROM content_docs WHERE full_path = $p";
        var pFind = findCmd.Parameters.Add("$p", SqliteType.Text);

        using var insDoc = conn.CreateCommand();
        insDoc.Transaction = tx;
        insDoc.CommandText = """
            INSERT INTO content_docs (full_path, directory, name, extension, size_bytes, modified_utc_ticks, content_sha256, indexed_utc_ticks)
            VALUES ($p, $d, $n, $e, $s, $m, $h, $i);
            SELECT last_insert_rowid();
            """;
        var piP = insDoc.Parameters.Add("$p", SqliteType.Text);
        var piD = insDoc.Parameters.Add("$d", SqliteType.Text);
        var piN = insDoc.Parameters.Add("$n", SqliteType.Text);
        var piE = insDoc.Parameters.Add("$e", SqliteType.Text);
        var piS = insDoc.Parameters.Add("$s", SqliteType.Integer);
        var piM = insDoc.Parameters.Add("$m", SqliteType.Integer);
        var piH = insDoc.Parameters.Add("$h", SqliteType.Text);
        var piI = insDoc.Parameters.Add("$i", SqliteType.Integer);

        using var updDoc = conn.CreateCommand();
        updDoc.Transaction = tx;
        updDoc.CommandText = """
            UPDATE content_docs
            SET directory=$d, name=$n, extension=$e, size_bytes=$s, modified_utc_ticks=$m, content_sha256=$h, indexed_utc_ticks=$i
            WHERE doc_id=$id
            """;
        var puId = updDoc.Parameters.Add("$id", SqliteType.Integer);
        var puD = updDoc.Parameters.Add("$d", SqliteType.Text);
        var puN = updDoc.Parameters.Add("$n", SqliteType.Text);
        var puE = updDoc.Parameters.Add("$e", SqliteType.Text);
        var puS = updDoc.Parameters.Add("$s", SqliteType.Integer);
        var puM = updDoc.Parameters.Add("$m", SqliteType.Integer);
        var puH = updDoc.Parameters.Add("$h", SqliteType.Text);
        var puI = updDoc.Parameters.Add("$i", SqliteType.Integer);

        using var delFts = conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM content_fts WHERE rowid = $id";
        var pdId = delFts.Parameters.Add("$id", SqliteType.Integer);

        using var insFts = conn.CreateCommand();
        insFts.Transaction = tx;
        insFts.CommandText = "INSERT INTO content_fts (rowid, name, body) VALUES ($id, $n, $b)";
        var pfId = insFts.Parameters.Add("$id", SqliteType.Integer);
        var pfN = insFts.Parameters.Add("$n", SqliteType.Text);
        var pfB = insFts.Parameters.Add("$b", SqliteType.Text);

        foreach (var doc in batch)
        {
            pFind.Value = doc.FullPath;
            object? existingId = findCmd.ExecuteScalar();
            long docId;
            if (existingId is long id)
            {
                docId = id;
                puId.Value = id;
                puD.Value = doc.Directory;
                puN.Value = doc.Name;
                puE.Value = doc.Extension;
                puS.Value = doc.SizeBytes;
                puM.Value = doc.ModifiedUtcTicks;
                puH.Value = doc.Sha256;
                puI.Value = nowTicks;
                updDoc.ExecuteNonQuery();

                pdId.Value = id;
                delFts.ExecuteNonQuery();
            }
            else
            {
                piP.Value = doc.FullPath;
                piD.Value = doc.Directory;
                piN.Value = doc.Name;
                piE.Value = doc.Extension;
                piS.Value = doc.SizeBytes;
                piM.Value = doc.ModifiedUtcTicks;
                piH.Value = doc.Sha256;
                piI.Value = nowTicks;
                docId = (long)insDoc.ExecuteScalar()!;
            }

            pfId.Value = docId;
            pfN.Value = doc.Name;
            pfB.Value = doc.Body;
            insFts.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void DeleteDocById(SqliteConnection conn, long docId, SqliteTransaction? tx = null)
    {
        using var delFts = conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM content_fts WHERE rowid = $id";
        delFts.Parameters.AddWithValue("$id", docId);
        delFts.ExecuteNonQuery();

        using var delDoc = conn.CreateCommand();
        delDoc.Transaction = tx;
        delDoc.CommandText = "DELETE FROM content_docs WHERE doc_id = $id";
        delDoc.Parameters.AddWithValue("$id", docId);
        delDoc.ExecuteNonQuery();
    }

    private static int CountDocs(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM content_docs";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private int GetIndexedCountSafe()
    {
        try
        {
            lock (_dbGate)
            {
                if (!File.Exists(_dbPath)) return 0;
                using var conn = OpenConnection();
                EnsureSchema(conn);
                return CountDocs(conn);
            }
        }
        catch { return 0; }
    }

    private static void SaveMetadata(
        SqliteConnection conn,
        bool isIncomplete,
        string? reason,
        DateTime lastIndexedUtc,
        int skippedLocked,
        int skippedTooLarge,
        int skippedLimit)
    {
        SetMeta(conn, "is_incomplete", isIncomplete ? "1" : "0");
        SetMeta(conn, "incomplete_reason", reason ?? "");
        SetMeta(conn, "last_indexed_utc", lastIndexedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        SetMeta(conn, "skipped_locked", skippedLocked.ToString(CultureInfo.InvariantCulture));
        SetMeta(conn, "skipped_too_large", skippedTooLarge.ToString(CultureInfo.InvariantCulture));
        SetMeta(conn, "skipped_limit", skippedLimit.ToString(CultureInfo.InvariantCulture));
    }

    private static void SetMeta(SqliteConnection conn, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO content_meta (key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private void TryLoadExistingMetadata()
    {
        if (!File.Exists(_dbPath)) return;
        try
        {
            lock (_dbGate)
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                int count = CountDocs(conn);
                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT key, value FROM content_meta";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) meta[r.GetString(0)] = r.GetString(1);
                }

                bool incomplete = meta.GetValueOrDefault("is_incomplete") == "1";
                string? reason = meta.GetValueOrDefault("incomplete_reason");
                if (string.IsNullOrWhiteSpace(reason)) reason = null;
                DateTime? lastUtc = long.TryParse(meta.GetValueOrDefault("last_indexed_utc"), out long t) && t > 0
                    ? new DateTime(t, DateTimeKind.Utc)
                    : null;
                int locked = int.TryParse(meta.GetValueOrDefault("skipped_locked"), out int l) ? l : 0;
                int tooLarge = int.TryParse(meta.GetValueOrDefault("skipped_too_large"), out int tl) ? tl : 0;
                int limit = int.TryParse(meta.GetValueOrDefault("skipped_limit"), out int lm) ? lm : 0;

                SetStatus(new ContentIndexStatus(
                    incomplete ? ContentIndexState.Incomplete : ContentIndexState.Idle,
                    count, tooLarge, locked, limit, 0, lastUtc, GetDatabaseSizeBytes(), incomplete, reason));
            }
        }
        catch { }
    }

    private static (byte[] Bytes, string Sha256) ReadFileBytesAndSha256(string fullPath, long maxBytes)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16384, FileOptions.SequentialScan);
        if (fs.Length > maxBytes)
            throw new FileTooLargeException();

        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        using var ms = new MemoryStream(Math.Min((int)Math.Min(fs.Length, 1024 * 1024), 65536));
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            long total = 0;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new FileTooLargeException();
                hasher.AppendData(buffer, 0, read);
                ms.Write(buffer, 0, read);
            }
            return (ms.ToArray(), Convert.ToHexString(hasher.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string DecodeTextPreservingUnicode(byte[] rawBytes)
    {
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            return Encoding.UTF8.GetString(rawBytes, 3, rawBytes.Length - 3);
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
            return Encoding.Unicode.GetString(rawBytes, 2, rawBytes.Length - 2);
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(rawBytes, 2, rawBytes.Length - 2);
        return Encoding.UTF8.GetString(rawBytes);
    }

    private long GetDatabaseSizeBytes()
    {
        long total = 0;
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string p = _dbPath + suffix;
            try { if (File.Exists(p)) total += new FileInfo(p).Length; } catch { }
        }
        return total;
    }

    private static string? BuildIncompleteReason(bool cancelled, bool hitLimit, int skippedLocked)
    {
        var parts = new List<string>();
        if (cancelled) parts.Add("indicizzazione annullata");
        if (hitLimit) parts.Add("limite spazio disco indice raggiunto");
        if (skippedLocked > 0) parts.Add($"{skippedLocked} file bloccati o non leggibili");
        return parts.Count == 0 ? null : $"Risultati parziali: {string.Join(", ", parts)}.";
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private void SetStatus(ContentIndexStatus next)
    {
        lock (_statusGate) _status = next;
        StatusChanged?.Invoke(next);
    }

    private static void SafeCancel(ref CancellationTokenSource? slot)
    {
        var cts = Interlocked.Exchange(ref slot, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void DisposeWatchers()
    {
        foreach (var w in _watchers)
        {
            try { w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pauseGate.Set();
        SafeCancel(ref _reconcileCts);
        DisposeWatchers();
        _pauseGate.Dispose();
        try
        {
            var csb = new SqliteConnectionStringBuilder { DataSource = _dbPath };
            using var conn = new SqliteConnection(csb.ToString());
            SqliteConnection.ClearPool(conn);
        }
        catch { }
    }

    private sealed class FileTooLargeException : Exception;
    private sealed record ExistingDocMeta(long DocId, long SizeBytes, long ModifiedUtcTicks, string Sha256);
    private sealed record PendingDoc(string FullPath, string Directory, string Name, string Extension, long SizeBytes, long ModifiedUtcTicks, string Sha256, string Body);
}
