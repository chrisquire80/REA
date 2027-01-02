using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace EverythingREA;

/// <summary>
/// Motore locale di ricerca nel contenuto basato su SQLite FTS5
/// (unicode61 remove_diacritics 2), separato dalla cache dei nomi.
/// - Solo ricerca nella colonna body (separata da Nome).
/// - Revoca consenso immediata (EnforceScope / ClearIndex) con epoch,
///   cancellazione lavori background, arresto watcher e WAL checkpoint + VACUUM.
/// - Letture in sola lettura tramite handle verificato (ContentPathFilter).
/// - Pipeline di scrittura unificata con limiti RAM/disco/WAL proattivi,
///   rimozione estratti obsoleti per file bloccati e persistenza stato incompleto.
/// </summary>
public sealed class ContentIndexService : IDisposable
{
    private const int MaxBatchDocs = 250;
    private const int CheckpointEveryBatches = 10;

    private readonly string _dbPath;
    private readonly object _dbGate = new();
    private readonly object _statusGate = new();
    private readonly object _bgTasksGate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly HashSet<Task> _bgTasks = [];
    private readonly ManualResetEventSlim _pauseGate = new(initialState: true);

    private ContentPathFilter? _activeFilter;
    private EverythingSettings? _activeSettings;
    private ContentIndexStatus _status = ContentIndexStatus.Empty;
    private CancellationTokenSource _workCts = new();
    private CancellationTokenSource? _reconcileCts;
    private long _epoch;
    private long _dataVersion;
    private bool _disposed;

    internal Action<string>? BeforeReadFileForTest { get; set; }
    internal Action<string>? BeforeSubtreeFileForTest { get; set; }
    internal Action? BeforeSearchForTest { get; set; }

    public event Action<ContentIndexStatus>? StatusChanged;
    public event Action<long>? IndexChanged;

    public long DataVersion => Volatile.Read(ref _dataVersion);

    public string DatabasePath => _dbPath;

    public bool IsPaused => !_pauseGate.IsSet;

    public ContentIndexStatus CurrentStatus
    {
        get { lock (_statusGate) return _status; }
    }

    public ContentIndexService(string? dbPathOverride = null, EverythingSettings? initialSettings = null)
    {
        _dbPath = string.IsNullOrWhiteSpace(dbPathOverride)
            ? EverythingSettings.ContentIndexPath
            : Path.GetFullPath(dbPathOverride);

        TryLoadExistingMetadata();
        if (initialSettings is not null)
            EnforceScope(initialSettings);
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

    /// <summary>
    /// Svuota l'indice, ferma tutti i watcher e annulla ogni lavoro in corso
    /// (inclusi quelli in pausa) impedendo che ripopolino il database.
    /// Non tocca mai i documenti originali.
    /// </summary>
    public void ClearIndex()
    {
        AdvanceEpochAndCancelWork();
        _activeFilter = null;
        _activeSettings = null;

        Exception? cleanupError = null;
        lock (_dbGate)
        {
            try
            {
                WipeDatabaseAndCheckpoint();
            }
            catch (Exception ex)
            {
                cleanupError = ex;
            }
        }

        if (cleanupError is not null)
        {
            string reason = $"Pulizia/compattazione indice non completata: {cleanupError.Message}";
            SetStatus(new ContentIndexStatus(
                ContentIndexState.Error,
                IndexedFiles: GetIndexedCountNoThrow(),
                SkippedTooLarge: 0,
                SkippedLocked: 0,
                SkippedLimitReached: 0,
                SkippedExcludedOrLink: 0,
                LastIndexedUtc: CurrentStatus.LastIndexedUtc,
                IndexSizeBytes: GetDatabaseSizeBytes(),
                IsIncomplete: true,
                IncompleteReason: reason,
                ErrorMessage: cleanupError.Message));
            NotifyIndexChanged();
            return;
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
        NotifyIndexChanged();
    }

    /// <summary>
    /// Applica immediatamente il perimetro di consenso corrente: ferma watcher e lavori precedenti,
    /// elimina dal database (con rebuild FTS5, VACUUM e checkpoint WAL verificato anche su revoca parziale)
    /// qualsiasi documento non più autorizzato, oppure svuota l'intero indice se nessuna cartella è selezionata.
    /// </summary>
    public ContentIndexStatus EnforceScope(EverythingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        long myEpoch = AdvanceEpochAndCancelWork();

        var filter = new ContentPathFilter(settings);
        _activeSettings = settings;
        _activeFilter = filter;

        if (filter.CanonicalRoots.Count == 0)
        {
            Exception? wipeError = null;
            lock (_dbGate)
            {
                if (File.Exists(_dbPath))
                {
                    try { WipeDatabaseAndCheckpoint(); }
                    catch (Exception ex) { wipeError = ex; }
                }
            }

            if (wipeError is not null)
            {
                string reason = $"Pulizia/compattazione indice dopo revoca non completata: {wipeError.Message}";
                var errStatus = new ContentIndexStatus(
                    ContentIndexState.Error,
                    IndexedFiles: GetIndexedCountNoThrow(),
                    SkippedTooLarge: 0,
                    SkippedLocked: 0,
                    SkippedLimitReached: 0,
                    SkippedExcludedOrLink: 0,
                    LastIndexedUtc: CurrentStatus.LastIndexedUtc,
                    IndexSizeBytes: GetDatabaseSizeBytes(),
                    IsIncomplete: true,
                    IncompleteReason: reason,
                    ErrorMessage: wipeError.Message);
                SetStatus(errStatus);
                NotifyIndexChanged();
                return errStatus;
            }

            var empty = new ContentIndexStatus(
                ContentIndexState.Idle,
                IndexedFiles: 0,
                SkippedTooLarge: 0,
                SkippedLocked: 0,
                SkippedLimitReached: 0,
                SkippedExcludedOrLink: 0,
                LastIndexedUtc: null,
                IndexSizeBytes: GetDatabaseSizeBytes(),
                IsIncomplete: false,
                IncompleteReason: null);
            SetStatus(empty);
            NotifyIndexChanged();
            return empty;
        }

        int remaining = 0;
        bool changed = false;
        Exception? cleanupError = null;
        lock (_dbGate)
        {
            if (Volatile.Read(ref _epoch) != myEpoch)
                return CurrentStatus;

            if (File.Exists(_dbPath))
            {
                try
                {
                    using var conn = OpenConnection();
                    EnsureSchema(conn);
                    var toRemove = new List<long>();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT doc_id, full_path FROM content_docs";
                        using var r = cmd.ExecuteReader();
                        while (r.Read())
                        {
                            long id = r.GetInt64(0);
                            string path = r.GetString(1);
                            string? owner = filter.FindOwningRoot(path);
                            if (owner is null || !filter.IsFileAllowed(path, owner, out _))
                                toRemove.Add(id);
                        }
                    }

                    if (toRemove.Count > 0)
                    {
                        changed = true;
                        ResetMaxPageCount(conn);
                        using var tx = conn.BeginTransaction();
                        foreach (long id in toRemove)
                            DeleteDocById(conn, id, tx);
                        tx.Commit();

                        remaining = CountDocs(conn);
                        CompactAndVerifyCheckpoint(conn, rebuildFts: remaining > 0);
                    }
                    else
                    {
                        remaining = CountDocs(conn);
                    }
                }
                catch (Exception ex)
                {
                    cleanupError = ex;
                    remaining = GetIndexedCountNoThrow();
                }
            }
        }

        ConfigureWatchers(settings, filter, myEpoch);

        ContentIndexStatus updated;
        if (cleanupError is not null)
        {
            string reason = $"Pulizia/compattazione indice dopo revoca non completata: {cleanupError.Message}";
            updated = CurrentStatus with
            {
                State = ContentIndexState.Error,
                IndexedFiles = remaining,
                IndexSizeBytes = GetDatabaseSizeBytes(),
                IsIncomplete = true,
                IncompleteReason = reason,
                ErrorMessage = cleanupError.Message
            };
        }
        else
        {
            updated = CurrentStatus with
            {
                IndexedFiles = remaining,
                IndexSizeBytes = GetDatabaseSizeBytes(),
                State = remaining == 0 && !CurrentStatus.IsIncomplete ? ContentIndexState.Idle : CurrentStatus.State
            };
        }

        SetStatus(updated);
        if (changed || cleanupError is not null)
            NotifyIndexChanged();
        return updated;
    }

    public async Task<ContentIndexStatus> RebuildOrUpdateAsync(
        EverythingSettings settings,
        IProgress<ContentIndexStatus>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var filter = new ContentPathFilter(settings);
        if (filter.CanonicalRoots.Count == 0)
        {
            var revoked = EnforceScope(settings);
            progress?.Report(revoked);
            return revoked;
        }

        long myEpoch = AdvanceEpochAndCancelWork();
        _activeFilter = filter;
        _activeSettings = settings;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _workCts.Token);
        CancellationToken token = linkedCts.Token;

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
                    if (Volatile.Read(ref _epoch) != myEpoch)
                        token.ThrowIfCancellationRequested();

                    using var conn = OpenConnection();
                    EnsureSchema(conn);

                    var existing = LoadExistingDocMetadata(conn);
                    long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
                    long maxIndexBytes = Math.Max(64L * 1024L, settings.ContentMaxIndexBytes);
                    long maxBatchTextBytes = ComputeMaxBatchTextBytes(maxIndexBytes);
                    var pendingUpserts = new List<PendingDoc>(MaxBatchDocs);
                    long pendingBytes = 0;
                    int batchesFlushed = 0;

                    foreach (string root in filter.CanonicalRoots)
                    {
                        foreach (var fi in filter.EnumerateEligibleFilesSafe(root, () => Interlocked.Increment(ref skippedExcluded), _pauseGate, token))
                        {
                            token.ThrowIfCancellationRequested();
                            _pauseGate.Wait(token);
                            if (Volatile.Read(ref _epoch) != myEpoch)
                                throw new OperationCanceledException(token);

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
                                RemoveDocIfExists(conn, existing, fullPath);
                                skippedLocked++;
                                continue;
                            }

                            if (fileLen > maxFileBytes)
                            {
                                skippedTooLarge++;
                                RemoveDocIfExists(conn, existing, fullPath);
                                continue;
                            }

                            if (hitDiskLimit)
                            {
                                RemoveDocIfExists(conn, existing, fullPath);
                                skippedLimit++;
                                continue;
                            }

                            VerifiedFileRead? readResult;
                            try
                            {
                                readResult = ReadVerifiedFileBytesAndSha256(filter, fullPath, maxFileBytes, out _);
                            }
                            catch (FileTooLargeException)
                            {
                                skippedTooLarge++;
                                RemoveDocIfExists(conn, existing, fullPath);
                                continue;
                            }
                            catch (FileNotFoundException)
                            {
                                RemoveDocIfExists(conn, existing, fullPath);
                                continue;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                // Non presentare un estratto obsoleto come attuale se il file ora è bloccato.
                                RemoveDocIfExists(conn, existing, fullPath);
                                skippedLocked++;
                                continue;
                            }

                            if (readResult is null)
                            {
                                skippedExcluded++;
                                RemoveDocIfExists(conn, existing, fullPath);
                                continue;
                            }

                            var (rawBytes, sha256, finalPath, finalDir, finalName, finalExt) = readResult;
                            if (!seenPaths.Contains(finalPath))
                                seenPaths.Add(finalPath);

                            // Verifica completa: size + mtime + SHA-256 (rileva modifiche anche a parità di lunghezza e timestamp).
                            if (existing.TryGetValue(finalPath, out var exDoc) &&
                                exDoc.SizeBytes == rawBytes.LongLength &&
                                exDoc.ModifiedUtcTicks == mtimeTicks &&
                                string.Equals(exDoc.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            long incomingEstimate = EstimateDocBytes(rawBytes.LongLength);
                            if (pendingUpserts.Count > 0 && pendingBytes + incomingEstimate >= maxBatchTextBytes)
                            {
                                if (!TryWriteDocsWithinBudget(conn, myEpoch, pendingUpserts, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                                {
                                    hitDiskLimit = true;
                                    skippedLimit += skippedBatch;
                                }
                                pendingUpserts.Clear();
                                pendingBytes = 0;
                                ReportMidProgress(conn, ref indexedCount, skippedTooLarge, skippedLocked, skippedLimit, skippedExcluded, hitDiskLimit, progress);
                            }

                            if (hitDiskLimit)
                            {
                                RemoveDocIfExists(conn, existing, finalPath);
                                skippedLimit++;
                                continue;
                            }

                            string text = DecodeTextPreservingUnicode(rawBytes);
                            pendingUpserts.Add(new PendingDoc(
                                finalPath,
                                finalDir,
                                finalName,
                                finalExt,
                                rawBytes.LongLength,
                                mtimeTicks,
                                sha256,
                                text));
                            pendingBytes += incomingEstimate;

                            if (pendingUpserts.Count >= MaxBatchDocs || pendingBytes >= maxBatchTextBytes)
                            {
                                if (!TryWriteDocsWithinBudget(conn, myEpoch, pendingUpserts, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                                {
                                    hitDiskLimit = true;
                                    skippedLimit += skippedBatch;
                                }
                                pendingUpserts.Clear();
                                pendingBytes = 0;
                                ReportMidProgress(conn, ref indexedCount, skippedTooLarge, skippedLocked, skippedLimit, skippedExcluded, hitDiskLimit, progress);
                            }
                        }
                    }

                    if (Volatile.Read(ref _epoch) != myEpoch)
                        throw new OperationCanceledException(token);

                    if (pendingUpserts.Count > 0)
                    {
                        if (!hitDiskLimit)
                        {
                            if (!TryWriteDocsWithinBudget(conn, myEpoch, pendingUpserts, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                            {
                                hitDiskLimit = true;
                                skippedLimit += skippedBatch;
                            }
                        }
                        else
                        {
                            ResetMaxPageCount(conn);
                            foreach (var doc in pendingUpserts)
                                RemoveDocIfExists(conn, existing, doc.FullPath);
                            skippedLimit += pendingUpserts.Count;
                        }
                        pendingUpserts.Clear();
                    }

                    // Rimozione file eliminati, spostati o usciti dai filtri/root selezionate.
                    var staleIds = existing
                        .Where(kv => !seenPaths.Contains(kv.Key))
                        .Select(kv => kv.Value.DocId)
                        .ToList();
                    if (staleIds.Count > 0)
                    {
                        ResetMaxPageCount(conn);
                        using var tx = conn.BeginTransaction();
                        foreach (long id in staleIds)
                            DeleteDocById(conn, id, tx);
                        tx.Commit();
                    }

                    CheckpointWal(conn, truncate: true);
                    if (GetDbAndWalBytes() > maxIndexBytes)
                        hitDiskLimit = true;

                    indexedCount = CountDocs(conn);
                    bool incomplete = hitDiskLimit || skippedLocked > 0;
                    string? reason = BuildIncompleteReason(false, hitDiskLimit, skippedLocked);
                    SaveMetadata(conn, incomplete, reason, DateTime.UtcNow, skippedLocked, skippedTooLarge, skippedLimit);
                    CheckpointWal(conn, truncate: true);
                }
            }, token).ConfigureAwait(false);

            if (Volatile.Read(ref _epoch) != myEpoch)
                return CurrentStatus;

            ConfigureWatchers(settings, filter, myEpoch);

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
            NotifyIndexChanged();
            progress?.Report(finalStatus);
            return finalStatus;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _epoch) != myEpoch)
                return CurrentStatus;

            int countNow = 0;
            lock (_dbGate)
            {
                if (File.Exists(_dbPath))
                {
                    using var conn = OpenConnection();
                    EnsureSchema(conn);
                    countNow = CountDocs(conn);
                    SaveMetadata(conn, true, "Indicizzazione interrotta dall'utente (risultati parziali).", DateTime.UtcNow, skippedLocked, skippedTooLarge, skippedLimit);
                    CheckpointWal(conn, truncate: true);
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
            if (Volatile.Read(ref _epoch) != myEpoch)
                return CurrentStatus;

            string errReason = $"Errore indicizzazione: {ex.Message}";
            PersistIncompleteErrorSafe(errReason, skippedLocked, skippedTooLarge, skippedLimit);
            var err = CurrentStatus with
            {
                State = ContentIndexState.Error,
                IsIncomplete = true,
                IncompleteReason = errReason,
                ErrorMessage = ex.Message,
                IndexSizeBytes = GetDatabaseSizeBytes()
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

        var activeFilter = _activeFilter;
        if (activeFilter is not null && activeFilter.CanonicalRoots.Count == 0)
            return [];

        string ftsQuery = BuildSafeFtsQuery(query ?? "", out var terms);
        if (string.IsNullOrEmpty(ftsQuery))
            return [];

        var status = CurrentStatus;
        var results = new List<ContentSearchResult>();
        int maxResults = Math.Clamp(options.MaxResults, 1, 2000);

        BeforeSearchForTest?.Invoke();
        ct.ThrowIfCancellationRequested();

        lock (_dbGate)
        {
            using var conn = OpenConnection();
            EnsureSchema(conn);

            using var cmd = conn.CreateCommand();
            var sql = new StringBuilder("""
                SELECT d.full_path, d.directory, d.name, d.extension, d.size_bytes, d.modified_utc_ticks,
                       snippet(content_fts, 1, '«', '»', '…', 20) AS snip,
                       bm25(content_fts, 0.0, 1.0) AS rank_score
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
                if (activeFilter is not null && activeFilter.FindOwningRoot(fullPath) is null)
                    continue;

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
    /// Costruisce una query FTS5 sicura limitata esclusivamente alla colonna body
    /// (la ricerca per nome resta separata in modalità Nome).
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

        return clauses.Count == 0 ? "" : $"body : ({string.Join(" AND ", clauses)})";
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
    /// Decodifica testo preservando BOM e codifiche UTF-8, UTF-16 LE/BE e UTF-32 LE/BE.
    /// </summary>
    public static string DecodeTextPreservingUnicode(ReadOnlySpan<byte> rawBytes)
    {
        if (rawBytes.Length >= 4 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE && rawBytes[2] == 0x00 && rawBytes[3] == 0x00)
            return Encoding.UTF32.GetString(rawBytes[4..]);
        if (rawBytes.Length >= 4 && rawBytes[0] == 0x00 && rawBytes[1] == 0x00 && rawBytes[2] == 0xFE && rawBytes[3] == 0xFF)
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(rawBytes[4..]);
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            return Encoding.UTF8.GetString(rawBytes[3..]);
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
            return Encoding.Unicode.GetString(rawBytes[2..]);
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(rawBytes[2..]);
        return Encoding.UTF8.GetString(rawBytes);
    }

    /// <summary>
    /// Costruisce una finestra di anteprima coerente con la codifica del file
    /// e centrata sulla prima corrispondenza (anche oltre i 64 KB).
    /// </summary>
    public static ContentPreviewSlice BuildPreviewFromStream(
        Stream stream,
        long maxReadBytes,
        IReadOnlyList<string> terms,
        int maxPreviewChars = 32_768)
    {
        ArgumentNullException.ThrowIfNull(stream);
        long readCap = Math.Max(64L * 1024L, maxReadBytes);
        long fileSize = stream.CanSeek ? stream.Length : 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        using var ms = new MemoryStream(Math.Min((int)Math.Min(fileSize > 0 ? fileSize : 65536, 1024 * 1024), 65536));
        try
        {
            long totalRead = 0;
            int read;
            while (totalRead < readCap && (read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, readCap - totalRead))) > 0)
            {
                ms.Write(buffer, 0, read);
                totalRead += read;
            }
            if (fileSize == 0) fileSize = totalRead;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        string fullText = DecodeTextPreservingUnicode(ms.GetBuffer().AsSpan(0, (int)ms.Length))
            .Replace("\r\n", "\n")
            .Replace("\r", "\n");

        var compareInfo = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions opts = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var orderedTerms = terms.Where(t => !string.IsNullOrWhiteSpace(t)).OrderByDescending(t => t.Length).ToList();

        int firstGlobalHit = -1;
        foreach (string term in orderedTerms)
        {
            int found = compareInfo.IndexOf(fullText, term, 0, opts);
            if (found >= 0 && (firstGlobalHit < 0 || found < firstGlobalHit))
                firstGlobalHit = found;
        }

        string sliceText;
        bool isWindowed = false;
        if (fullText.Length <= maxPreviewChars)
        {
            sliceText = fullText;
        }
        else
        {
            isWindowed = true;
            int anchor = firstGlobalHit >= 0 ? firstGlobalHit : 0;
            int half = maxPreviewChars / 2;
            int start = Math.Max(0, anchor - half);
            if (start + maxPreviewChars > fullText.Length)
                start = Math.Max(0, fullText.Length - maxPreviewChars);

            if (start > 0)
            {
                int nl = fullText.IndexOf('\n', start);
                if (nl >= 0 && nl < Math.Min(fullText.Length, anchor) && nl - start < 2048)
                    start = nl + 1;
            }

            int length = Math.Min(maxPreviewChars, fullText.Length - start);
            string body = fullText.Substring(start, length);
            sliceText = start > 0
                ? $"[… estratto attorno alla corrispondenza …]\n{body}"
                : body;
        }

        int firstSliceHit = -1;
        int totalMatches = 0;
        foreach (string term in orderedTerms)
        {
            int idx = 0;
            while (idx < sliceText.Length)
            {
                int found = compareInfo.IndexOf(sliceText, term, idx, opts);
                if (found < 0) break;
                if (firstSliceHit < 0 || found < firstSliceHit) firstSliceHit = found;
                totalMatches++;
                idx = found + Math.Max(1, term.Length);
            }
        }

        return new ContentPreviewSlice(sliceText, firstSliceHit, totalMatches, isWindowed, fullText.Length, fileSize);
    }

    internal Task SimulateWatcherOverflowAsync(EverythingSettings? settingsOverride = null)
    {
        if (settingsOverride is not null)
        {
            _activeSettings = settingsOverride;
            _activeFilter = new ContentPathFilter(settingsOverride);
        }
        return TriggerReconciliationAsync("Eventi filesystem persi: riconciliazione in corso...");
    }

    internal Task TriggerSubtreeReconcileForTestAsync(string subDir, EverythingSettings settings)
    {
        var filter = new ContentPathFilter(settings);
        _activeSettings = settings;
        _activeFilter = filter;
        string? root = filter.FindOwningRoot(subDir);
        if (root is null)
            return Task.CompletedTask;
        return ReconcileDirectorySubtreeAsync(root, subDir, Volatile.Read(ref _epoch), _workCts.Token);
    }

    internal Task WaitForBackgroundJobsForTestAsync()
    {
        Task[] snapshot;
        lock (_bgTasksGate)
            snapshot = [.. _bgTasks];
        return snapshot.Length == 0 ? Task.CompletedTask : Task.WhenAll(snapshot);
    }

    internal void ApplySingleFileUpdate(string fullPath, EverythingSettings settings)
        => ApplySingleFileUpdate(fullPath, settings, Volatile.Read(ref _epoch));

    private void ApplySingleFileUpdate(string fullPath, EverythingSettings settings, long expectedEpoch)
    {
        if (Volatile.Read(ref _epoch) != expectedEpoch)
            return;

        var filter = new ContentPathFilter(settings);
        string? root = filter.FindOwningRoot(fullPath);
        if (root is null || !filter.IsFileAllowed(fullPath, root, out _))
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            return;
        }

        if (!File.Exists(fullPath))
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            return;
        }

        long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
        long maxIndexBytes = Math.Max(64L * 1024L, settings.ContentMaxIndexBytes);

        VerifiedFileRead? readResult;
        try
        {
            readResult = ReadVerifiedFileBytesAndSha256(filter, fullPath, maxFileBytes, out _);
        }
        catch (FileTooLargeException)
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            MarkAndPersistIncomplete(expectedEpoch, "Risultati parziali: file oltre limite dimensione.", addLocked: 0, addTooLarge: 1, addLimit: 0);
            return;
        }
        catch (FileNotFoundException)
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            MarkAndPersistIncomplete(expectedEpoch, $"Risultati parziali: file bloccato o non leggibile ({Path.GetFileName(fullPath)}).", addLocked: 1, addTooLarge: 0, addLimit: 0);
            return;
        }

        if (readResult is null)
        {
            RemovePathOrSubtree(fullPath, expectedEpoch);
            return;
        }

        var (bytes, sha, finalPath, finalDir, finalName, finalExt) = readResult;
        long mtimeTicks;
        try { mtimeTicks = File.GetLastWriteTimeUtc(finalPath).Ticks; }
        catch { mtimeTicks = DateTime.UtcNow.Ticks; }

        lock (_dbGate)
        {
            if (Volatile.Read(ref _epoch) != expectedEpoch)
                return;

            using var conn = OpenConnection();
            EnsureSchema(conn);

            string text = DecodeTextPreservingUnicode(bytes);
            var doc = new PendingDoc(finalPath, finalDir, finalName, finalExt, bytes.LongLength, mtimeTicks, sha, text);
            int batchesFlushed = 0;
            bool withinBudget = TryWriteDocsWithinBudget(conn, expectedEpoch, [doc], maxIndexBytes, ref batchesFlushed, out _, out int skippedByBudget);
            CheckpointWal(conn, truncate: true);

            int count = CountDocs(conn);
            var cur = CurrentStatus;
            if (!withinBudget || skippedByBudget > 0 || GetDbAndWalBytes() > maxIndexBytes)
            {
                int newLimit = cur.SkippedLimitReached + Math.Max(1, skippedByBudget);
                string reason = "Risultati parziali: limite spazio disco indice raggiunto.";
                SaveMetadata(conn, true, reason, DateTime.UtcNow, cur.SkippedLocked, cur.SkippedTooLarge, newLimit);
                CheckpointWal(conn, truncate: true);
                SetStatus(cur with
                {
                    State = ContentIndexState.Incomplete,
                    IndexedFiles = count,
                    SkippedLimitReached = newLimit,
                    IsIncomplete = true,
                    IncompleteReason = reason,
                    LastIndexedUtc = DateTime.UtcNow,
                    IndexSizeBytes = GetDatabaseSizeBytes()
                });
            }
            else
            {
                SetStatus(cur with { IndexedFiles = count, LastIndexedUtc = DateTime.UtcNow, IndexSizeBytes = GetDatabaseSizeBytes() });
            }
        }
        NotifyIndexChanged();
    }

    private void ConfigureWatchers(EverythingSettings settings, ContentPathFilter filter, long watcherEpoch)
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
                CancellationToken workToken = _workCts.Token;
                watcher.Created += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: false, watcherEpoch, workToken);
                watcher.Changed += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: false, watcherEpoch, workToken);
                watcher.Deleted += (_, e) => OnWatcherEvent(capturedRoot, e.FullPath, isDelete: true, watcherEpoch, workToken);
                watcher.Renamed += (_, e) => OnWatcherRenamed(capturedRoot, e.OldFullPath, e.FullPath, watcherEpoch, workToken);
                watcher.Error += (_, _) =>
                {
                    if (Volatile.Read(ref _epoch) == watcherEpoch)
                        _ = TriggerReconciliationAsync("Eventi filesystem persi: riconciliazione in corso...");
                };
                _watchers.Add(watcher);
            }
            catch { }
        }
    }

    private void OnWatcherEvent(string root, string fullPath, bool isDelete, long watcherEpoch, CancellationToken workToken)
    {
        if (_disposed || Volatile.Read(ref _epoch) != watcherEpoch || workToken.IsCancellationRequested)
            return;

        var filter = _activeFilter;
        var settings = _activeSettings;
        if (filter is null || settings is null)
            return;

        try
        {
            if (isDelete)
            {
                RemovePathOrSubtree(fullPath, watcherEpoch);
                return;
            }

            if (Directory.Exists(fullPath))
            {
                if (filter.IsDirectoryAllowed(fullPath, root, out _))
                    _ = ReconcileDirectorySubtreeAsync(root, fullPath, watcherEpoch, workToken);
                return;
            }

            if (!filter.IsFileAllowed(fullPath, root, out _))
                return;

            ApplySingleFileUpdate(fullPath, settings, watcherEpoch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RemovePathOrSubtree(fullPath, watcherEpoch);
            MarkAndPersistIncomplete(watcherEpoch, $"Risultati parziali: file bloccato durante aggiornamento live ({Path.GetFileName(fullPath)}).", addLocked: 1, addTooLarge: 0, addLimit: 0);
        }
        catch { }
    }

    private void OnWatcherRenamed(string root, string oldPath, string newPath, long watcherEpoch, CancellationToken workToken)
    {
        if (_disposed || Volatile.Read(ref _epoch) != watcherEpoch || workToken.IsCancellationRequested)
            return;

        var filter = _activeFilter;
        var settings = _activeSettings;
        if (filter is null || settings is null)
            return;

        try
        {
            RemovePathOrSubtree(oldPath, watcherEpoch);

            if (Directory.Exists(newPath))
            {
                if (filter.IsDirectoryAllowed(newPath, root, out _))
                    _ = ReconcileDirectorySubtreeAsync(root, newPath, watcherEpoch, workToken);
                return;
            }

            if (filter.IsFileAllowed(newPath, root, out _))
                ApplySingleFileUpdate(newPath, settings, watcherEpoch);
        }
        catch { }
    }

    private Task ReconcileDirectorySubtreeAsync(string root, string subDir, long expectedEpoch, CancellationToken workToken)
    {
        var filter = _activeFilter;
        var settings = _activeSettings;
        if (_disposed || filter is null || settings is null || Volatile.Read(ref _epoch) != expectedEpoch || workToken.IsCancellationRequested)
            return Task.CompletedTask;

        Task task = Task.Run(() =>
        {
            int skippedTooLarge = 0;
            int skippedLocked = 0;
            int skippedLimit = 0;
            bool hitDiskLimit = false;
            int batchesFlushed = 0;

            try
            {
                long maxFileBytes = Math.Max(1024L, settings.ContentMaxFileBytes);
                long maxIndexBytes = Math.Max(64L * 1024L, settings.ContentMaxIndexBytes);
                long maxBatchTextBytes = ComputeMaxBatchTextBytes(maxIndexBytes);
                var pending = new List<PendingDoc>(MaxBatchDocs);
                long pendingBytes = 0;

                foreach (var fi in filter.EnumerateEligibleFilesSafe(subDir, () => { }, _pauseGate, workToken))
                {
                    workToken.ThrowIfCancellationRequested();
                    _pauseGate.Wait(workToken);
                    if (Volatile.Read(ref _epoch) != expectedEpoch)
                        return;

                    BeforeSubtreeFileForTest?.Invoke(fi.FullName);
                    workToken.ThrowIfCancellationRequested();
                    _pauseGate.Wait(workToken);
                    if (Volatile.Read(ref _epoch) != expectedEpoch)
                        return;

                    if (!filter.IsFileAllowed(fi.FullName, root, out _))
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
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        skippedLocked++;
                        continue;
                    }

                    if (fileLen > maxFileBytes)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        skippedTooLarge++;
                        continue;
                    }

                    if (hitDiskLimit)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        skippedLimit++;
                        continue;
                    }

                    VerifiedFileRead? readResult;
                    try
                    {
                        readResult = ReadVerifiedFileBytesAndSha256(filter, fi.FullName, maxFileBytes, out _);
                    }
                    catch (FileTooLargeException)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        skippedTooLarge++;
                        continue;
                    }
                    catch (FileNotFoundException)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        skippedLocked++;
                        continue;
                    }

                    if (readResult is null)
                    {
                        RemovePathOrSubtree(fi.FullName, expectedEpoch);
                        continue;
                    }

                    var (bytes, sha, finalPath, finalDir, finalName, finalExt) = readResult;
                    long estimate = EstimateDocBytes(bytes.LongLength);

                    if (pending.Count > 0 && pendingBytes + estimate >= maxBatchTextBytes)
                    {
                        lock (_dbGate)
                        {
                            if (Volatile.Read(ref _epoch) != expectedEpoch || workToken.IsCancellationRequested)
                                return;
                            using var conn = OpenConnection();
                            EnsureSchema(conn);
                            if (!TryWriteDocsWithinBudget(conn, expectedEpoch, pending, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                            {
                                hitDiskLimit = true;
                                skippedLimit += skippedBatch;
                            }
                        }
                        pending.Clear();
                        pendingBytes = 0;
                    }

                    if (hitDiskLimit)
                    {
                        RemovePathOrSubtree(finalPath, expectedEpoch);
                        skippedLimit++;
                        continue;
                    }

                    pending.Add(new PendingDoc(finalPath, finalDir, finalName, finalExt, bytes.LongLength, mtimeTicks, sha, DecodeTextPreservingUnicode(bytes)));
                    pendingBytes += estimate;

                    if (pending.Count >= MaxBatchDocs || pendingBytes >= maxBatchTextBytes)
                    {
                        lock (_dbGate)
                        {
                            if (Volatile.Read(ref _epoch) != expectedEpoch || workToken.IsCancellationRequested)
                                return;
                            using var conn = OpenConnection();
                            EnsureSchema(conn);
                            if (!TryWriteDocsWithinBudget(conn, expectedEpoch, pending, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                            {
                                hitDiskLimit = true;
                                skippedLimit += skippedBatch;
                            }
                        }
                        pending.Clear();
                        pendingBytes = 0;
                    }
                }

                lock (_dbGate)
                {
                    if (Volatile.Read(ref _epoch) != expectedEpoch || workToken.IsCancellationRequested)
                        return;

                    using var conn = OpenConnection();
                    EnsureSchema(conn);

                    if (pending.Count > 0)
                    {
                        if (!hitDiskLimit)
                        {
                            if (!TryWriteDocsWithinBudget(conn, expectedEpoch, pending, maxIndexBytes, ref batchesFlushed, out _, out int skippedBatch))
                            {
                                hitDiskLimit = true;
                                skippedLimit += skippedBatch;
                            }
                        }
                        else
                        {
                            ResetMaxPageCount(conn);
                            foreach (var doc in pending)
                                DeleteDocByPath(conn, doc.FullPath);
                            skippedLimit += pending.Count;
                        }
                        pending.Clear();
                    }

                    CheckpointWal(conn, truncate: true);
                    if (GetDbAndWalBytes() > maxIndexBytes)
                        hitDiskLimit = true;

                    int count = CountDocs(conn);
                    var cur = CurrentStatus;
                    int totalLocked = cur.SkippedLocked + skippedLocked;
                    int totalLarge = cur.SkippedTooLarge + skippedTooLarge;
                    int totalLimit = cur.SkippedLimitReached + skippedLimit;
                    bool incomplete = cur.IsIncomplete || hitDiskLimit || skippedLocked > 0;
                    string? reason = incomplete
                        ? BuildIncompleteReason(false, hitDiskLimit || totalLimit > 0, totalLocked)
                        : null;

                    SaveMetadata(conn, incomplete, reason, DateTime.UtcNow, totalLocked, totalLarge, totalLimit);
                    CheckpointWal(conn, truncate: true);
                    SetStatus(cur with
                    {
                        State = incomplete ? ContentIndexState.Incomplete : ContentIndexState.Idle,
                        IndexedFiles = count,
                        SkippedTooLarge = totalLarge,
                        SkippedLocked = totalLocked,
                        SkippedLimitReached = totalLimit,
                        LastIndexedUtc = DateTime.UtcNow,
                        IndexSizeBytes = GetDatabaseSizeBytes(),
                        IsIncomplete = incomplete,
                        IncompleteReason = reason
                    });
                }
                NotifyIndexChanged();
            }
            catch (OperationCanceledException)
            {
                if (Volatile.Read(ref _epoch) != expectedEpoch)
                    return;
                MarkAndPersistIncomplete(expectedEpoch, "Riconciliazione sottocartella interrotta (risultati parziali).", skippedLocked, skippedTooLarge, skippedLimit);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _epoch) != expectedEpoch)
                    return;
                MarkAndPersistIncomplete(expectedEpoch, $"Errore riconciliazione sottocartella: {ex.Message}", skippedLocked, skippedTooLarge, skippedLimit);
            }
        });

        TrackBackgroundTask(task);
        return task;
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

        // RebuildOrUpdateAsync invoca AdvanceEpochAndCancelWork(), che annulla automaticamente
        // eventuali riconciliazioni/lavori precedenti senza auto-annullarsi.
        return RebuildOrUpdateAsync(settings, progress: null, ct: CancellationToken.None);
    }

    private void RemovePathOrSubtree(string fullPath, long expectedEpoch)
    {
        if (Volatile.Read(ref _epoch) != expectedEpoch)
            return;

        string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool removedAny = false;
        lock (_dbGate)
        {
            if (Volatile.Read(ref _epoch) != expectedEpoch || !File.Exists(_dbPath))
                return;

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
                removedAny = true;
                ResetMaxPageCount(conn);
                using var tx = conn.BeginTransaction();
                foreach (long id in ids)
                    DeleteDocById(conn, id, tx);
                tx.Commit();
                CheckpointWal(conn, truncate: false);
            }

            SetStatus(CurrentStatus with
            {
                IndexedFiles = CountDocs(conn),
                LastIndexedUtc = DateTime.UtcNow,
                IndexSizeBytes = GetDatabaseSizeBytes()
            });
        }
        if (removedAny)
            NotifyIndexChanged();
    }

    /// <summary>
    /// Scrive un batch di documenti rispettando rigorosamente il budget DB+WAL tramite
    /// PRAGMA max_page_count (rollback pre-commit su SQLITE_FULL), margine WAL e checkpoint.
    /// Per ogni documento saltato perché non rientra nel budget rimuove l'eventuale estratto obsoleto.
    /// </summary>
    private bool TryWriteDocsWithinBudget(
        SqliteConnection conn,
        long expectedEpoch,
        IReadOnlyList<PendingDoc> docs,
        long maxIndexBytes,
        ref int batchesFlushed,
        out int writtenCount,
        out int skippedByBudget)
    {
        writtenCount = 0;
        skippedByBudget = 0;
        if (docs.Count == 0)
            return true;
        if (Volatile.Read(ref _epoch) != expectedEpoch)
        {
            skippedByBudget = docs.Count;
            return false;
        }

        long pageSize = GetPageSize(conn);
        long walReserve = ComputeWalReserveBytes(maxIndexBytes);
        long maxMainPages = ComputeMaxMainPages(maxIndexBytes, pageSize);
        long singleDocCeiling = maxIndexBytes < 96L * 1024
            ? Math.Max(4L * 1024, maxIndexBytes - 44L * 1024)
            : Math.Max(4L * 1024, maxIndexBytes - walReserve - 44L * 1024);

        // Mantieni WAL sotto la riserva prima di tentare nuove scritture.
        if (GetFileSizeSafe(_dbPath + "-wal") > Math.Max(16L * 1024, walReserve / 2))
            CheckpointWal(conn, truncate: true);

        bool budgetExhausted = false;
        var candidates = new List<PendingDoc>(docs.Count);
        foreach (var doc in docs)
        {
            if (EstimateDocBytes(doc.SizeBytes) > singleDocCeiling)
            {
                ResetMaxPageCount(conn);
                DeleteDocByPath(conn, doc.FullPath);
                skippedByBudget++;
                budgetExhausted = true;
            }
            else
            {
                candidates.Add(doc);
            }
        }

        if (candidates.Count == 0)
        {
            CheckpointWal(conn, truncate: true);
            ResetMaxPageCount(conn);
            return false;
        }

        if (GetDbAndWalBytes() >= maxIndexBytes)
            CheckpointWal(conn, truncate: true);

        if (GetDbAndWalBytes() >= maxIndexBytes)
        {
            ResetMaxPageCount(conn);
            foreach (var doc in candidates)
                DeleteDocByPath(conn, doc.FullPath);
            skippedByBudget += candidates.Count;
            CheckpointWal(conn, truncate: true);
            return false;
        }

        try
        {
            ApplyMaxPageCount(conn, maxMainPages);
            FlushUpsertBatch(conn, candidates);
            writtenCount += candidates.Count;
            batchesFlushed++;

            if (GetDbAndWalBytes() > maxIndexBytes
                || batchesFlushed % CheckpointEveryBatches == 0
                || GetFileSizeSafe(_dbPath + "-wal") >= Math.Max(32L * 1024, walReserve))
            {
                CheckpointWal(conn, truncate: true);
            }

            if (GetDbAndWalBytes() > maxIndexBytes)
            {
                CheckpointWal(conn, truncate: true);
                if (GetDbAndWalBytes() > maxIndexBytes)
                    budgetExhausted = true;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 13) // SQLITE_FULL: limite max_page_count prima del commit
        {
            budgetExhausted = true;
            ResetMaxPageCount(conn);
            CheckpointWal(conn, truncate: true);

            if (candidates.Count == 1)
            {
                DeleteDocByPath(conn, candidates[0].FullPath);
                CheckpointWal(conn, truncate: true);
                skippedByBudget++;
                return false;
            }

            // Fallback per singolo documento: inserisce finché c'è spazio e rimuove eventuali vecchi estratti dei saltati.
            for (int i = 0; i < candidates.Count; i++)
            {
                if (Volatile.Read(ref _epoch) != expectedEpoch)
                {
                    skippedByBudget += candidates.Count - i;
                    break;
                }

                var single = candidates[i];
                try
                {
                    if (GetFileSizeSafe(_dbPath + "-wal") > Math.Max(16L * 1024, walReserve / 2))
                        CheckpointWal(conn, truncate: true);

                    ApplyMaxPageCount(conn, maxMainPages);
                    FlushUpsertBatch(conn, [single]);
                    writtenCount++;
                    batchesFlushed++;

                    if (GetDbAndWalBytes() > maxIndexBytes)
                        CheckpointWal(conn, truncate: true);
                }
                catch (SqliteException singleEx) when (singleEx.SqliteErrorCode == 13)
                {
                    ResetMaxPageCount(conn);
                    for (int j = i; j < candidates.Count; j++)
                        DeleteDocByPath(conn, candidates[j].FullPath);
                    CheckpointWal(conn, truncate: true);
                    skippedByBudget += candidates.Count - i;
                    break;
                }
            }
        }
        finally
        {
            ResetMaxPageCount(conn);
        }

        return !budgetExhausted;
    }

    private static void DeleteDocByPath(SqliteConnection conn, string fullPath)
    {
        using var find = conn.CreateCommand();
        find.CommandText = "SELECT doc_id FROM content_docs WHERE full_path = $p";
        find.Parameters.AddWithValue("$p", fullPath);
        object? existingId = find.ExecuteScalar();
        if (existingId is long id)
            DeleteDocById(conn, id);
    }

    private static long GetPageSize(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA page_size;";
            long sz = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return sz > 0 ? sz : 4096;
        }
        catch
        {
            return 4096;
        }
    }

    private static long ComputeWalReserveBytes(long maxIndexBytes) =>
        maxIndexBytes < 96L * 1024
            ? 0L
            : Math.Min(4L * 1024 * 1024, Math.Max(32L * 1024, maxIndexBytes / 4));

    private static long ComputeMaxMainPages(long maxIndexBytes, long pageSize)
    {
        long reserve = ComputeWalReserveBytes(maxIndexBytes);
        long mainCap = Math.Max(16L * pageSize, maxIndexBytes - reserve);
        return Math.Max(16L, mainCap / pageSize);
    }

    private static void ApplyMaxPageCount(SqliteConnection conn, long maxPages)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA max_page_count = {maxPages};";
        cmd.ExecuteNonQuery();
    }

    private static void ResetMaxPageCount(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA max_page_count = 1073741823;";
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private int GetIndexedCountNoThrow()
    {
        try
        {
            if (!File.Exists(_dbPath)) return 0;
            lock (_dbGate)
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                return CountDocs(conn);
            }
        }
        catch { return CurrentStatus.IndexedFiles; }
    }

    private void NotifyIndexChanged()
    {
        long v = Interlocked.Increment(ref _dataVersion);
        IndexChanged?.Invoke(v);
    }

    private void ReportMidProgress(
        SqliteConnection conn,
        ref int indexedCount,
        int skippedTooLarge,
        int skippedLocked,
        int skippedLimit,
        int skippedExcluded,
        bool hitDiskLimit,
        IProgress<ContentIndexStatus>? progress)
    {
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

    private void MarkAndPersistIncomplete(long expectedEpoch, string reason, int addLocked, int addTooLarge, int addLimit)
    {
        if (Volatile.Read(ref _epoch) != expectedEpoch)
            return;

        lock (_dbGate)
        {
            if (Volatile.Read(ref _epoch) != expectedEpoch)
                return;

            var s = CurrentStatus;
            int totalLocked = s.SkippedLocked + addLocked;
            int totalLarge = s.SkippedTooLarge + addTooLarge;
            int totalLimit = s.SkippedLimitReached + addLimit;

            if (File.Exists(_dbPath))
            {
                try
                {
                    using var conn = OpenConnection();
                    EnsureSchema(conn);
                    SaveMetadata(conn, true, reason, DateTime.UtcNow, totalLocked, totalLarge, totalLimit);
                    CheckpointWal(conn, truncate: false);
                }
                catch { }
            }

            SetStatus(s with
            {
                State = ContentIndexState.Incomplete,
                SkippedLocked = totalLocked,
                SkippedTooLarge = totalLarge,
                SkippedLimitReached = totalLimit,
                IsIncomplete = true,
                IncompleteReason = reason,
                IndexSizeBytes = GetDatabaseSizeBytes()
            });
        }
    }

    private void PersistIncompleteErrorSafe(string reason, int skippedLocked, int skippedTooLarge, int skippedLimit)
    {
        try
        {
            lock (_dbGate)
            {
                using var conn = OpenConnection();
                EnsureSchema(conn);
                SaveMetadata(conn, true, reason, DateTime.UtcNow, skippedLocked, skippedTooLarge, skippedLimit);
                CheckpointWal(conn, truncate: true);
            }
        }
        catch { }
    }

    private void WipeDatabaseAndCheckpoint()
    {
        if (!File.Exists(_dbPath))
            return;

        using var conn = OpenConnection();
        EnsureSchema(conn);
        ResetMaxPageCount(conn);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DELETE FROM content_fts;
                DELETE FROM content_docs;
                DELETE FROM content_meta;
                """;
            cmd.ExecuteNonQuery();
        }
        CompactAndVerifyCheckpoint(conn, rebuildFts: false);
    }

    /// <summary>
    /// Compatta le pagine attive del database (e ricostruisce l'indice FTS5 quando restano documenti
    /// autorizzati) e verifica che il checkpoint WAL TRUNCATE sia completato senza pagine bloccate.
    /// Non sostituisce una cancellazione forense su supporto fisico.
    /// </summary>
    private static void CompactAndVerifyCheckpoint(SqliteConnection conn, bool rebuildFts)
    {
        using (var bt = conn.CreateCommand())
        {
            bt.CommandText = "PRAGMA busy_timeout = 500;";
            bt.ExecuteNonQuery();
        }

        if (rebuildFts)
        {
            using var rebuild = conn.CreateCommand();
            rebuild.CommandText = "INSERT INTO content_fts(content_fts) VALUES('rebuild');";
            rebuild.ExecuteNonQuery();
        }

        using (var vac = conn.CreateCommand())
        {
            vac.CommandText = "VACUUM;";
            vac.ExecuteNonQuery();
        }

        using (var cp = conn.CreateCommand())
        {
            cp.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = cp.ExecuteReader();
            if (reader.Read())
            {
                int busy = reader.GetInt32(0);
                int log = reader.GetInt32(1);
                int checkpointed = reader.GetInt32(2);
                if (busy != 0 || log != checkpointed)
                    throw new IOException($"Checkpoint WAL incompleto (busy={busy}, log={log}, checkpointed={checkpointed}).");
            }
        }

        SqliteConnection.ClearPool(conn);
    }

    private static void CheckpointWal(SqliteConnection conn, bool truncate)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = truncate ? "PRAGMA wal_checkpoint(TRUNCATE);" : "PRAGMA wal_checkpoint(PASSIVE);";
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private long AdvanceEpochAndCancelWork()
    {
        long next = Interlocked.Increment(ref _epoch);
        DisposeWatchers();
        SafeCancel(ref _reconcileCts);
        var prevWork = Interlocked.Exchange(ref _workCts, new CancellationTokenSource());
        try { prevWork.Cancel(); } catch { }
        try { prevWork.Dispose(); } catch { }
        _pauseGate.Set();
        return next;
    }

    private void TrackBackgroundTask(Task task)
    {
        lock (_bgTasksGate)
            _bgTasks.Add(task);
        _ = task.ContinueWith(t =>
        {
            lock (_bgTasksGate)
                _bgTasks.Remove(t);
        }, TaskScheduler.Default);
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

    private static void RemoveDocIfExists(SqliteConnection conn, Dictionary<string, ExistingDocMeta> existing, string fullPath)
    {
        if (existing.Remove(fullPath, out var old))
            DeleteDocById(conn, old.DocId);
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

    private VerifiedFileRead? ReadVerifiedFileBytesAndSha256(
        ContentPathFilter filter,
        string fullPath,
        long maxBytes,
        out string? skipReason)
    {
        BeforeReadFileForTest?.Invoke(fullPath);

        if (!filter.TryOpenVerifiedReadStream(fullPath, out FileStream? fs, out skipReason) || fs is null)
            return null;

        using (fs)
        {
            if (fs.CanSeek && fs.Length > maxBytes)
                throw new FileTooLargeException();

            string finalPath = ContentPathFilter.TryGetFinalPathByHandle(fs.SafeFileHandle) ?? Path.GetFullPath(fullPath);
            string finalDir = Path.GetDirectoryName(finalPath) ?? "";
            string finalName = Path.GetFileName(finalPath);
            string finalExt = Path.GetExtension(finalPath);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
            using var ms = new MemoryStream(Math.Min((int)Math.Min(fs.CanSeek ? fs.Length : 65536, 1024 * 1024), 65536));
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
                return new VerifiedFileRead(ms.ToArray(), Convert.ToHexString(hasher.GetHashAndReset()), finalPath, finalDir, finalName, finalExt);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static long ComputeMaxBatchTextBytes(long maxIndexBytes) =>
        Math.Min(8L * 1024 * 1024, Math.Max(16L * 1024, maxIndexBytes / 8));

    private static long EstimateDocBytes(long rawBytes) =>
        rawBytes * 2 + 512;

    private static long GetFileSizeSafe(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private long GetDbAndWalBytes() =>
        GetFileSizeSafe(_dbPath) + GetFileSizeSafe(_dbPath + "-wal");

    private long GetDatabaseSizeBytes()
    {
        return GetFileSizeSafe(_dbPath)
            + GetFileSizeSafe(_dbPath + "-wal")
            + GetFileSizeSafe(_dbPath + "-shm");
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
        AdvanceEpochAndCancelWork();
        _pauseGate.Dispose();
        try { _workCts.Dispose(); } catch { }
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
    private sealed record VerifiedFileRead(byte[] Bytes, string Sha256, string FinalPath, string FinalDir, string FinalName, string FinalExt);
    private sealed record PendingDoc(string FullPath, string Directory, string Name, string Extension, long SizeBytes, long ModifiedUtcTicks, string Sha256, string Body);
}
