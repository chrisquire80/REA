using System.Text;
using ScintillaNET;

namespace NotepadREA;

/// <summary>Un documento aperto: il suo editor Scintilla e i metadati del file.</summary>
public sealed class Document : UserControl
{
    public const int BookmarkMarker = 24;
    public const int SmartIndicator = 9;
    const int BookmarkMargin = 1, FoldMargin = 2, SeparatorMargin = 3;

    static int _untitledCounter;

    public Scintilla Editor { get; }
    public string? FilePath { get; private set; }
    public FileEncoding Encoding { get; set; } = FileEncoding.Utf8;
    public Language Language { get; private set; } = Languages.Normal;
    public DateTime LastWriteUtc { get; private set; }
    DiskFileSnapshot? _diskSnapshot;
    public string DisplayName { get; private set; }
    public bool HasMixedEol { get; private set; }
    public bool WasDetectedAsBinary { get; private set; }

    /// <summary>File di backup (sessione/recupero) associato a questo buffer.</summary>
    public string? BackupFile { get; set; }
    /// <summary>Il contenuto è cambiato dopo l'ultimo backup.</summary>
    public bool DirtySinceBackup { get; set; }
    /// <summary>L'utente ha già risposto all'avviso "file eliminato".</summary>
    public bool MissingAcknowledged { get; set; }

    bool _forcedDirty;
    Theme _theme = Theme.Light;
    readonly CancellationTokenSource _disposeCts = new();
    int _disposedFlag;

    public event EventHandler? StateChanged;

    protected override void Dispose(bool disposing)
    {
        bool ownsDispose = disposing && Interlocked.Exchange(ref _disposedFlag, 1) == 0;
        if (ownsDispose)
        {
            // Cancel BEFORE base.Dispose destroys the Scintilla HWND so async continuations abort safely
            try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (ownsDispose)
            {
                try { _disposeCts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public Document()
    {
        DisplayName = $"nuovo {++_untitledCounter}";
        Dock = DockStyle.Fill;
        Editor = new Scintilla { Dock = DockStyle.Fill, BorderStyle = ScintillaNET.BorderStyle.None };
        Controls.Add(Editor);
        ConfigureEditor();
        Editor.SavePointLeft += (_, _) => RaiseState();
        Editor.SavePointReached += (_, _) => RaiseState();
        Editor.Insert += (_, _) => DirtySinceBackup = true;
        Editor.Delete += (_, _) => DirtySinceBackup = true;
    }

    public bool IsModified => Editor.Modified || _forcedDirty;
    public bool IsReadOnly => Editor.ReadOnly;
    public bool IsUntitledAndEmpty => FilePath is null && !IsModified && Editor.TextLength == 0;
    public string DisplayTitle => DisplayName + (Editor.ReadOnly ? " 🔒" : "");
    public string ToolTip => FilePath ?? DisplayName;

    public void SetUntitledName(string name)
    {
        DisplayName = name;
        if (name.StartsWith("nuovo ") && int.TryParse(name[6..], out int n)) _untitledCounter = Math.Max(_untitledCounter, n);
        RaiseState();
    }

    /// <summary>Segna il buffer come "da salvare" senza toccare il testo (es. file eliminato dal disco).</summary>
    public void MarkDirty() { _forcedDirty = true; RaiseState(); }

    public void RaiseState() => StateChanged?.Invoke(this, EventArgs.Empty);

    protected override void WndProc(ref Message m)
    {
        const int WM_NOTIFY = 0x004E;
        if (m.Msg == WM_NOTIFY && m.LParam != IntPtr.Zero)
        {
            try
            {
                int code = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, IntPtr.Size * 2);
                if (code == 2009) // SCN_MACRORECORD
                {
                    int msgOffset = IntPtr.Size == 8 ? 56 : 28;
                    int msg = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, msgOffset);
                    UIntPtr w = (UIntPtr)(ulong)System.Runtime.InteropServices.Marshal.ReadInt64(m.LParam, msgOffset + IntPtr.Size);
                    IntPtr l = System.Runtime.InteropServices.Marshal.ReadIntPtr(m.LParam, msgOffset + IntPtr.Size * 2);
                    MacroManager.Instance.RecordStep(msg, w, l);
                }
            }
            catch { }
        }
        base.WndProc(ref m);
    }

    void ConfigureEditor()
    {
        var e = Editor;
        e.EolMode = Eol.CrLf;
        e.TabWidth = 4;
        e.UseTabs = true;
        e.IndentationGuides = IndentView.LookBoth;
        e.MultipleSelection = true;              // Ctrl+clic = cursori multipli
        e.AdditionalSelectionTyping = true;
        e.MouseSelectionRectangularSwitch = true; // Alt+trascina = selezione a colonna
        e.VirtualSpaceOptions = VirtualSpace.RectangularSelection;
        e.ScrollWidthTracking = true;
        e.ScrollWidth = 1;
        e.CaretLineVisibleAlways = true;
        e.CaretWidth = 2;

        // Alt+Su/Giù: sposta le righe selezionate
        e.AssignCmdKey(Keys.Alt | Keys.Up, Command.MoveSelectedLinesUp);
        e.AssignCmdKey(Keys.Alt | Keys.Down, Command.MoveSelectedLinesDown);

        // Margine 0: numeri di riga
        e.Margins[0].Type = MarginType.Number;
        e.Margins[0].Width = 40;

        // Margine 1: segnalibri
        var bm = e.Margins[BookmarkMargin];
        bm.Type = MarginType.Symbol;
        bm.Width = 14;
        bm.Sensitive = true;
        bm.Mask = 1u << BookmarkMarker;
        var marker = e.Markers[BookmarkMarker];
        marker.Symbol = MarkerSymbol.Bookmark;
        marker.SetBackColor(Color.FromArgb(0, 120, 215));
        marker.SetForeColor(Color.FromArgb(0, 80, 160));

        // Margine 2: piegatura del codice (+ / -)
        var fm = e.Margins[FoldMargin];
        fm.Type = MarginType.Symbol;
        fm.Mask = Marker.MaskFolders;
        fm.Sensitive = true;
        fm.Width = 14;
        e.Markers[Marker.Folder].Symbol = MarkerSymbol.BoxPlus;
        e.Markers[Marker.FolderOpen].Symbol = MarkerSymbol.BoxMinus;
        e.Markers[Marker.FolderEnd].Symbol = MarkerSymbol.BoxPlusConnected;
        e.Markers[Marker.FolderMidTail].Symbol = MarkerSymbol.TCorner;
        e.Markers[Marker.FolderOpenMid].Symbol = MarkerSymbol.BoxMinusConnected;
        e.Markers[Marker.FolderSub].Symbol = MarkerSymbol.VLine;
        e.Markers[Marker.FolderTail].Symbol = MarkerSymbol.LCorner;
        e.AutomaticFold = AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change;

        // Margine 3: sottile linea verticale tra gutter e testo
        var sep = e.Margins[SeparatorMargin];
        sep.Type = MarginType.Color;
        sep.Width = 1;
        sep.Mask = 0;
        e.Margins.Left = 6; // respiro tra separatore e testo

        // Margine 4: Indicatori Git diff (aggiunte, modifiche, rimozioni)
        GitGutter.ConfigureEditor(e, _theme);

        // Evidenziazione automatica delle occorrenze della parola selezionata
        var ind = e.Indicators[SmartIndicator];
        ind.Style = IndicatorStyle.RoundBox;
        ind.Under = true;
        ind.Alpha = 90;
        ind.OutlineAlpha = 160;

        e.MarginClick += (_, a) =>
        {
            if (a.Margin == BookmarkMargin) ToggleBookmark(e.LineFromPosition(a.Position));
        };
        e.TextChanged += (_, _) => { _lastSmart = null; UpdateLineNumberWidth(); };
        e.UpdateUI += (_, a) =>
        {
            if ((a.Change & UpdateChange.Selection) == 0) return;
            HighlightBraces();
            SmartHighlight();
        };
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        var e = Editor;
        e.Margins[SeparatorMargin].BackColor = theme.UiBorder;
        e.Indicators[SmartIndicator].ForeColor = theme.SmartHighlight;
        e.Indicators[FindPanel.MarkIndicator].ForeColor = theme.IsDark ? Color.FromArgb(255, 170, 0) : Color.FromArgb(255, 200, 0);
        NoreaDesign.NoreaFluentChrome.ApplyDarkScrollbars(e, theme.IsDark);
    }

    void UpdateLineNumberWidth()
    {
        if (Editor.Margins[0].Width == 0) return;
        int digits = Math.Max(3, Editor.Lines.Count.ToString().Length);
        int w = Editor.TextWidth(Style.LineNumber, new string('9', digits + 1));
        if (Editor.Margins[0].Width != w) Editor.Margins[0].Width = w;
    }

    public void ShowLineNumbers(bool show)
    {
        Editor.Margins[0].Width = show ? 1 : 0;
        if (show) UpdateLineNumberWidth();
    }

    void HighlightBraces()
    {
        int pos = Editor.CurrentPosition;
        int brace = -1;
        if (pos > 0 && IsBrace(Editor.GetCharAt(pos - 1))) brace = pos - 1;
        else if (IsBrace(Editor.GetCharAt(pos))) brace = pos;
        if (brace < 0) { Editor.BraceHighlight(Scintilla.InvalidPosition, Scintilla.InvalidPosition); return; }
        int match = Editor.BraceMatch(brace);
        if (match == Scintilla.InvalidPosition) Editor.BraceBadLight(brace);
        else Editor.BraceHighlight(brace, match);
    }

    static bool IsBrace(int c) => c is '(' or ')' or '[' or ']' or '{' or '}';

    bool _smartHighlight = true;
    string? _lastSmart;
    int _lastSmartPos = -1;

    public bool SmartHighlightEnabled
    {
        get => _smartHighlight;
        set
        {
            if (_smartHighlight == value) return;
            _smartHighlight = value;
            _lastSmart = null;
            _lastSmartPos = -1;
            SmartHighlight();
        }
    }

    /// <summary>Se la selezione è una parola intera, evidenzia tutte le sue occorrenze (come "Smart Highlighting").</summary>
    void SmartHighlight()
    {
        var e = Editor;
        if (!_smartHighlight)
        {
            if (_lastSmart != null)
            {
                e.IndicatorCurrent = SmartIndicator;
                e.IndicatorClearRange(0, e.TextLength);
                _lastSmart = null;
                _lastSmartPos = -1;
            }
            return;
        }

        string? word = null;
        int s = e.SelectionStart, en = e.SelectionEnd;
        if (en > s && en - s <= 100 && e.Selections.Count == 1 && e.TextLength < 2_000_000)
        {
            var text = e.SelectedText;
            if (text.Length > 0 && text.All(c => char.IsLetterOrDigit(c) || c == '_')
                && e.WordStartPosition(s, true) == s && e.WordEndPosition(en, true) == en)
                word = text;
        }

        // Fast path: se non c'era smart highlight e non c'è parola selezionata, esci subito a costo zero
        if (word == null && _lastSmart == null) return;
        if (word == _lastSmart && s == _lastSmartPos) return;

        bool hadSmart = _lastSmart != null;
        _lastSmart = word;
        _lastSmartPos = s;

        if (hadSmart || word != null)
        {
            e.IndicatorCurrent = SmartIndicator;
            e.IndicatorClearRange(0, e.TextLength);
        }

        if (word is null) return;

        e.SearchFlags = SearchFlags.MatchCase | SearchFlags.WholeWord;
        int start = 0, count = 0;
        while (count < 1000)
        {
            e.TargetStart = start;
            e.TargetEnd = e.TextLength;
            if (e.SearchInTarget(word) < 0) break;
            if (e.TargetStart != s) e.IndicatorFillRange(e.TargetStart, e.TargetEnd - e.TargetStart);
            start = e.TargetEnd;
            count++;
        }
    }

    public void SetLanguage(Language lang, Theme theme, string font, int size)
    {
        Language = lang;
        Languages.Apply(Editor, lang, theme, font, size);
        ApplyTheme(theme);
        UpdateLineNumberWidth();
        RaiseState();
    }

    // ---------- Segnalibri ----------
    public void ToggleBookmark(int line)
    {
        var l = Editor.Lines[line];
        if ((l.MarkerGet() & (1u << BookmarkMarker)) != 0) l.MarkerDelete(BookmarkMarker);
        else l.MarkerAdd(BookmarkMarker);
    }

    public void GotoBookmark(bool forward)
    {
        uint mask = 1u << BookmarkMarker;
        int cur = Editor.CurrentLine;
        int found = forward ? Editor.Lines[Math.Min(cur + 1, Editor.Lines.Count - 1)].MarkerNext(mask)
                            : (cur > 0 ? Editor.Lines[cur - 1].MarkerPrevious(mask) : -1);
        if (found < 0 || (forward && found <= cur))
            found = forward ? Editor.Lines[0].MarkerNext(mask) : Editor.Lines[Editor.Lines.Count - 1].MarkerPrevious(mask);
        if (found >= 0) GotoLine(found);
    }

    public void ClearBookmarks() => Editor.MarkerDeleteAll(BookmarkMarker);

    public void GotoLine(int line)
    {
        line = Math.Clamp(line, 0, Editor.Lines.Count - 1);
        Editor.Lines[line].EnsureVisible();
        Editor.Lines[line].Goto();
        Editor.FirstVisibleLine = Math.Max(0, Editor.Lines[line].DisplayIndex - Editor.LinesOnScreen / 3);
        Editor.Focus();
    }

    // ---------- I/O file ----------
    public new void Load(string path, Theme theme, string font, int size)
    {
        var before = ReadFileMetadata(path);
        var bytes = File.ReadAllBytes(path);
        var after = DiskFileSnapshot.FromBytes(path, bytes);
        if (before != (after.LastWriteUtc, after.Length)) throw new ExternalFileChangedException(path);
        LoadBytes(path, DecodeFile(bytes), after, theme, font, size);
    }

    public async Task LoadAsync(string path, Theme theme, string font, int size)
    {
        if (Volatile.Read(ref _disposedFlag) != 0 || IsDisposed || Disposing || Editor.IsDisposed || Editor.Disposing)
            return;
        int callerThreadId = Environment.CurrentManagedThreadId;
        var ct = _disposeCts.Token;
        if (ct.IsCancellationRequested) return;
        var before = ReadFileMetadata(path);
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposedFlag) != 0 || IsDisposed || Disposing || Editor.IsDisposed || Editor.Disposing)
            return;
        var decoded = await Task.Run(() => DecodeFile(bytes), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposedFlag) != 0 || IsDisposed || Disposing || Editor.IsDisposed || Editor.Disposing)
            return;
        var after = DiskFileSnapshot.FromBytes(path, bytes);
        if (before != (after.LastWriteUtc, after.Length)) throw new ExternalFileChangedException(path);
        // Never touch Scintilla from a ThreadPool worker even if InvokeRequired returns false during handle teardown
        if (Environment.CurrentManagedThreadId != callerThreadId || InvokeRequired)
        {
            try
            {
                if (ct.IsCancellationRequested || !IsHandleCreated || IsDisposed || Disposing) return;
                Invoke(() =>
                {
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _disposedFlag) == 0 && !IsDisposed && !Disposing && !Editor.IsDisposed && !Editor.Disposing)
                        LoadBytes(path, decoded, after, theme, font, size);
                });
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            LoadBytes(path, decoded, after, theme, font, size);
    }

    static (DateTime LastWriteUtc, long Length) ReadFileMetadata(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists) throw new FileNotFoundException("File non trovato.", path);
        return (info.LastWriteTimeUtc, info.Length);
    }

    static (int ByteLength, bool Binary, string Text, FileEncoding Encoding, bool MixedEol, Eol Eol) DecodeFile(byte[] bytes)
    {
        var decoded = EditorFileSession.Decode(bytes);
        return (decoded.ByteLength, decoded.Binary, decoded.Text, decoded.Encoding, decoded.MixedEol, decoded.Eol);
    }

    void LoadBytes(string path, (int ByteLength, bool Binary, string Text, FileEncoding Encoding, bool MixedEol, Eol Eol) decoded,
        DiskFileSnapshot snapshot, Theme theme, string font, int size)
    {
        if (Volatile.Read(ref _disposedFlag) != 0 || IsDisposed || Disposing || Editor.IsDisposed || Editor.Disposing)
            return;
        WasDetectedAsBinary = decoded.Binary;
        Encoding = decoded.Encoding;
        HasMixedEol = decoded.MixedEol;
        FilePath = Path.GetFullPath(path);
        DisplayName = Path.GetFileName(path);
        _diskSnapshot = snapshot;
        LastWriteUtc = _diskSnapshot.Value.LastWriteUtc;
        _forcedDirty = false;
        MissingAcknowledged = false;
        _ = GitGutter.UpdateGutterAsync(Editor, FilePath, _disposeCts.Token);

        bool isLarge = decoded.ByteLength > 2_000_000;
        Editor.ScrollWidthTracking = !isLarge;
        Editor.AutomaticFold = isLarge ? 0 : (AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change);

        Editor.ReadOnly = WasDetectedAsBinary;
        Editor.Text = decoded.Text;
        Editor.EolMode = decoded.Eol;
        Editor.EmptyUndoBuffer();
        Editor.SetSavePoint();
        DirtySinceBackup = false;
        SetLanguage(isLarge ? Languages.Normal : Languages.FromPath(path), theme, font, size);
    }

    public void Reinterpret(FileEncoding enc)
    {
        if (FilePath is null || MissingOnDisk) return;
        var bytes = File.ReadAllBytes(FilePath);
        string text = EditorFileSession.Reinterpret(bytes, enc);

        Editor.Text = text;
        Encoding = enc;
        HasMixedEol = TextCodec.HasMixedEol(text);
        _forcedDirty = false;
        DirtySinceBackup = false;
        Editor.EmptyUndoBuffer();
        Editor.SetSavePoint();
        RaiseState();
    }

    /// <summary>Ripristina il contenuto da un backup di sessione: il buffer risulta modificato rispetto al file.</summary>
    public void RestoreFromBackup(string? path, string backupText, FileEncoding enc, Theme theme, string font, int size)
    {
        if (path != null && File.Exists(path)) Load(path, theme, font, size);
        else if (path != null)
        {
            FilePath = Path.GetFullPath(path);
            DisplayName = Path.GetFileName(path);
            MissingAcknowledged = true;
            _forcedDirty = true;
            SetLanguage(Languages.FromPath(path), theme, font, size);
        }
        Encoding = enc;
        Editor.Text = backupText;
        Editor.EolMode = TextCodec.DetectEol(backupText);
        HasMixedEol = TextCodec.HasMixedEol(backupText);
        Editor.EmptyUndoBuffer(); // azzera anche il punto di salvataggio di Scintilla...
        DirtySinceBackup = false;
        MarkDirty();              // ...quindi il buffer ripristinato va segnato esplicitamente come non salvato
    }

    public void Reload(Theme theme, string font, int size)
    {
        if (FilePath is null) return;
        int pos = Editor.CurrentPosition, first = Editor.FirstVisibleLine;
        Load(FilePath, theme, font, size);
        Editor.GotoPosition(Math.Min(pos, Editor.TextLength));
        Editor.FirstVisibleLine = first;
    }

    public void SaveTo(string path, Theme theme, string font, int size, bool overwriteExternalChanges = false)
    {
        string fullPath = Path.GetFullPath(path);
        bool sameTrackedFile = FilePath != null &&
            string.Equals(fullPath, FilePath, StringComparison.OrdinalIgnoreCase);
        bool fileExists = File.Exists(fullPath);
        bool hasSnapshot = _diskSnapshot is not null;
        bool snapshotChanged = fileExists && _diskSnapshot is { } snapshot && snapshot.HasChanged(fullPath);
        if (EditorFileSession.ShouldRejectSave(sameTrackedFile, overwriteExternalChanges, fileExists, hasSnapshot, snapshotChanged))
            throw new ExternalFileChangedException(fullPath);

        var bytes = TextCodec.Encode(Editor.Text, Encoding);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmp = fullPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);

            if (File.Exists(fullPath))
            {
                try
                {
                    File.Replace(tmp, fullPath, null);
                }
                catch
                {
                    File.Move(tmp, fullPath, overwrite: true);
                }
            }
            else
            {
                File.Move(tmp, fullPath);
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        bool langChange = FilePath is null || !string.Equals(Path.GetExtension(FilePath), Path.GetExtension(fullPath), StringComparison.OrdinalIgnoreCase);
        FilePath = fullPath;
        DisplayName = Path.GetFileName(fullPath);
        _diskSnapshot = DiskFileSnapshot.FromBytes(fullPath, bytes);
        LastWriteUtc = _diskSnapshot.Value.LastWriteUtc;
        _forcedDirty = false;
        MissingAcknowledged = false;
        if (Volatile.Read(ref _disposedFlag) == 0 && !Editor.IsDisposed && !Editor.Disposing)
            _ = GitGutter.UpdateGutterAsync(Editor, FilePath, _disposeCts.Token);
        HasMixedEol = TextCodec.HasMixedEol(Editor.Text);
        Editor.SetSavePoint();
        if (langChange) SetLanguage(Languages.FromPath(fullPath), theme, font, size);
        RaiseState();
    }

    internal static Action<string, string>? BeforeRenameMoveForTest { get; set; }
    internal static Action<string, string>? AfterRenameMoveBeforeCommitForTest { get; set; }

    /// <summary>
    /// Rinomina il file su disco SENZA scriverne o sovrascriverne il contenuto.
    /// Verifica identità fisica, timestamp, dimensione e SHA-256 prima e dopo lo spostamento.
    /// Mantiene intatte eventuali modifiche non salvate in memoria e aggiorna lo stato solo a rinomina confermata.
    /// </summary>
    public string RenameTo(string newFileName, Theme theme, string font, int size)
    {
        if (FilePath is null)
            throw new InvalidOperationException("Il documento non è ancora associato a un file su disco.");
        if (!EditorFileSession.IsValidFileName(newFileName))
            throw new ArgumentException("Nome file non valido.", nameof(newFileName));

        string cleanName = newFileName.Trim();
        string fullSource = Path.GetFullPath(FilePath);
        string parentDir = Path.GetDirectoryName(fullSource)
            ?? throw new InvalidOperationException("Impossibile determinare la cartella del file.");
        string fullTarget = Path.GetFullPath(Path.Combine(parentDir, cleanName));

        if (string.Equals(fullSource, fullTarget, StringComparison.Ordinal))
            return fullSource;

        bool isCaseOnly = string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase);

        void ValidateBeforeMove()
        {
            bool targetExists = File.Exists(fullTarget) || Directory.Exists(fullTarget);
            bool sourceExists = File.Exists(fullSource);
            bool hasSnapshot = _diskSnapshot is not null;
            bool snapshotChanged = sourceExists && _diskSnapshot is { } snap && snap.HasChanged(fullSource);

            var status = EditorFileSession.ValidateRename(
                hasTrackedFile: true,
                isValidTargetName: true,
                isCaseOnlySameFile: isCaseOnly,
                targetExists: targetExists,
                sourceExists: sourceExists,
                hasSnapshot: hasSnapshot,
                snapshotChanged: snapshotChanged);

            switch (status)
            {
                case RenameValidationStatus.TargetAlreadyExists:
                    throw new RenameTargetExistsException(fullTarget);
                case RenameValidationStatus.SourceMissing:
                    throw new FileNotFoundException("File sorgente non trovato.", fullSource);
                case RenameValidationStatus.MissingSnapshot:
                case RenameValidationStatus.ExternalChangeDetected:
                    throw new ExternalFileChangedException(fullSource);
            }
        }

        // Pre-validation
        ValidateBeforeMove();
        var expectedSnapshot = _diskSnapshot!.Value;

        // Deterministic concurrency hook for testing races between check and move
        BeforeRenameMoveForTest?.Invoke(fullSource, fullTarget);

        // Re-verify immediately before moving
        ValidateBeforeMove();

        bool moved = false;
        try
        {
            if (isCaseOnly)
            {
                // Two-phase rename for case-only changes on case-insensitive NTFS
                string tempPath = Path.Combine(parentDir, $".{Guid.NewGuid():N}.norea_ren_tmp");
                File.Move(fullSource, tempPath, overwrite: false);
                try
                {
                    File.Move(tempPath, fullTarget, overwrite: false);
                }
                catch
                {
                    if (File.Exists(tempPath) && !File.Exists(fullSource))
                    {
                        try { File.Move(tempPath, fullSource, overwrite: false); } catch { }
                    }
                    throw;
                }
            }
            else
            {
                File.Move(fullSource, fullTarget, overwrite: false);
            }
            moved = true;
        }
        catch (IOException) when (!isCaseOnly && (File.Exists(fullTarget) || Directory.Exists(fullTarget)))
        {
            throw new RenameTargetExistsException(fullTarget);
        }

        // Deterministic concurrency hook for testing races between move and state commit
        AfterRenameMoveBeforeCommitForTest?.Invoke(fullSource, fullTarget);

        DiskFileSnapshot postMoveSnapshot;
        try
        {
            postMoveSnapshot = DiskFileSnapshot.Capture(fullTarget);
            if (!expectedSnapshot.MatchesSnapshot(postMoveSnapshot))
                throw new ExternalFileChangedException(fullSource);
        }
        catch
        {
            // Roll back filesystem rename only if the original path is still free
            if (moved && File.Exists(fullTarget) && !File.Exists(fullSource))
            {
                try { File.Move(fullTarget, fullSource, overwrite: false); } catch { }
            }
            throw;
        }

        // Commit document metadata ONLY after the rename is fully verified.
        // Do NOT call SaveTo and do NOT alter Editor.Text, Encoding, EolMode, HasMixedEol or SavePoint!
        bool langChange = !string.Equals(Path.GetExtension(fullSource), Path.GetExtension(fullTarget), StringComparison.OrdinalIgnoreCase);
        FilePath = fullTarget;
        DisplayName = Path.GetFileName(fullTarget);
        _diskSnapshot = postMoveSnapshot;
        LastWriteUtc = postMoveSnapshot.LastWriteUtc;
        MissingAcknowledged = false;
        if (IsModified)
            DirtySinceBackup = true;
        if (langChange)
            SetLanguage(Languages.FromPath(fullTarget), theme, font, size);
        if (Volatile.Read(ref _disposedFlag) == 0 && !Editor.IsDisposed && !Editor.Disposing)
            _ = GitGutter.UpdateGutterAsync(Editor, FilePath, _disposeCts.Token);
        RaiseState();
        return fullTarget;
    }

    public bool ChangedOnDisk => FilePath is not null && File.Exists(FilePath) &&
        (_diskSnapshot is not { } snapshot || snapshot.MetadataChanged(FilePath));
    public bool MissingOnDisk => FilePath is not null && !File.Exists(FilePath);
    public void AcknowledgeDiskState()
    {
        if (FilePath is null || !File.Exists(FilePath)) return;
        _diskSnapshot = DiskFileSnapshot.Capture(FilePath);
        LastWriteUtc = _diskSnapshot.Value.LastWriteUtc;
    }

    public static (string, FileEncoding) Decode(byte[] b) => TextCodec.Decode(b);
    public static byte[] Encode(string text, FileEncoding enc) => TextCodec.Encode(text, enc);
    public static string EncodingLabel(FileEncoding e) => TextCodec.EncodingLabel(e);
}
