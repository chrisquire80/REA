using NoreaDesign;

namespace NotepadREA;

/// <summary>
/// Barra laterale Esplora file NoreaDesign 3.0 con caricamento lazy delle cartelle e filtro live.
/// </summary>
public sealed class FileExplorerPanel : UserControl
{
    static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs"
    };

    readonly Label _lblTitle = new() { Text = "Esplora file", AutoSize = true, UseMnemonic = false };
    readonly NoreaFluentButton _btnOpen = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "folder", Text = "", AccessibleName = "Apri cartella in Esplora file" };
    readonly NoreaFluentButton _btnRefresh = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "refresh", Text = "", AccessibleName = "Aggiorna albero file" };
    readonly NoreaFluentButton _btnClose = new() { Kind = NoreaButtonKind.Secondary, IconGlyph = "close", Text = "", AccessibleName = "Chiudi Esplora file" };
    readonly NoreaSearchBox _filterBox = new() { PlaceholderText = "Filtra file...", AccessibleName = "Filtra file nell'esploratore" };
    readonly Label _lblRoot = new() { AutoSize = false, AutoEllipsis = true, UseMnemonic = false };
    readonly TreeView _tree = new()
    {
        BorderStyle = BorderStyle.None,
        HideSelection = false,
        ShowLines = false,
        ShowPlusMinus = true,
        FullRowSelect = true,
        AccessibleName = "Albero file cartella"
    };

    readonly Font _headerFont = NoreaStyles.CreateUiFont(9f, FontStyle.Bold);
    readonly Font _metaFont = NoreaStyles.CreateUiFont(7.9f);
    readonly Font _treeFont = NoreaStyles.CreateUiFont(8.8f);

    Theme _theme = Theme.Dark;
    string? _rootPath;

    public event EventHandler<string>? FileActivated;
    public event EventHandler? CloseRequested;

    public string? RootPath => _rootPath;

    public FileExplorerPanel()
    {
        Dock = DockStyle.Left;
        Width = S(248);
        DoubleBuffered = true;
        AccessibleName = "Pannello esplora file";

        _lblTitle.Font = _headerFont;
        _lblRoot.Font = _metaFont;
        _tree.Font = _treeFont;
        _filterBox.Font = _treeFont;

        _btnOpen.Clicked += (_, _) => BrowseFolder();
        _btnRefresh.Clicked += (_, _) => RefreshTree();
        _btnClose.Clicked += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        _filterBox.QueryChanged += (_, _) => RefreshTree();

        _tree.BeforeExpand += OnBeforeExpand;
        _tree.NodeMouseDoubleClick += (_, e) => ActivateNode(e.Node);
        _tree.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _tree.SelectedNode is not null)
            {
                ActivateNode(_tree.SelectedNode);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };

        Controls.AddRange([_lblTitle, _btnOpen, _btnRefresh, _btnClose, _filterBox, _lblRoot, _tree]);
        Resize += (_, _) => LayoutPanel();
        LayoutPanel();
    }

    int S(int px) => (int)Math.Round(px * (DeviceDpi / 96f));

    public void UpdateDpiLayout()
    {
        Width = S(248);
        _tree.ItemHeight = S(24);
        LayoutPanel();
    }

    void LayoutPanel()
    {
        int pad = S(8);
        int w = ClientSize.Width;
        _lblTitle.Location = new Point(pad, S(10));

        int bs = S(24);
        int bx = w - pad - bs;
        _btnClose.Bounds = new Rectangle(bx, S(6), bs, bs); bx -= bs + S(3);
        _btnRefresh.Bounds = new Rectangle(bx, S(6), bs, bs); bx -= bs + S(3);
        _btnOpen.Bounds = new Rectangle(bx, S(6), bs, bs);

        _filterBox.Bounds = new Rectangle(pad, S(36), Math.Max(40, w - pad * 2), S(28));
        _lblRoot.Bounds = new Rectangle(pad, _filterBox.Bottom + S(4), Math.Max(40, w - pad * 2), S(16));
        int treeTop = _lblRoot.Bottom + S(4);
        _tree.Bounds = new Rectangle(S(4), treeTop, Math.Max(40, w - S(8)), Math.Max(40, ClientSize.Height - treeTop - S(4)));
    }

    public void SetRoot(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        string full = Path.GetFullPath(dir);
        if (string.Equals(_rootPath, full, StringComparison.OrdinalIgnoreCase) && _tree.Nodes.Count > 0) return;
        _rootPath = full;
        RefreshTree();
    }

    public void BrowseFolder()
    {
        using var fbd = new FolderBrowserDialog { SelectedPath = _rootPath ?? "" };
        if (fbd.ShowDialog(FindForm()) == DialogResult.OK)
            SetRoot(fbd.SelectedPath);
    }

    public void RefreshTree()
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        if (string.IsNullOrWhiteSpace(_rootPath) || !Directory.Exists(_rootPath))
        {
            _lblRoot.Text = "Nessuna cartella selezionata";
            _tree.EndUpdate();
            return;
        }

        _lblRoot.Text = Path.GetFileName(_rootPath.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name ? name : _rootPath;
        PopulateChildren(_tree.Nodes, _rootPath, _filterBox.Text.Trim());
        _tree.EndUpdate();
    }

    void PopulateChildren(TreeNodeCollection target, string dir, string filter)
    {
        try
        {
            if (string.IsNullOrEmpty(filter))
            {
                foreach (string sub in Directory.EnumerateDirectories(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(sub);
                    if (SkippedDirs.Contains(name)) continue;
                    var node = new TreeNode($"▸ {name}") { Tag = sub, ForeColor = _theme.Accent };
                    node.Nodes.Add(new TreeNode("...") { Tag = null });
                    target.Add(node);
                }
                foreach (string file in Directory.EnumerateFiles(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Take(400))
                {
                    target.Add(new TreeNode(Path.GetFileName(file)) { Tag = file, ForeColor = _theme.Fore });
                }
            }
            else
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
                {
                    if (file.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}") ||
                        file.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}"))
                        continue;
                    string name = Path.GetFileName(file);
                    if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    target.Add(new TreeNode(name) { Tag = file, ForeColor = _theme.Fore, ToolTipText = file });
                    if (target.Count >= 200) break;
                }
            }
        }
        catch { }
    }

    void OnBeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        if (e.Node is null || e.Node.Nodes.Count != 1 || e.Node.Nodes[0].Tag is not null) return;
        if (e.Node.Tag is not string dir || !Directory.Exists(dir)) return;
        e.Node.Nodes.Clear();
        PopulateChildren(e.Node.Nodes, dir, "");
    }

    void ActivateNode(TreeNode? node)
    {
        if (node?.Tag is not string path) return;
        if (File.Exists(path)) FileActivated?.Invoke(this, path);
        else if (Directory.Exists(path))
        {
            if (node.IsExpanded) node.Collapse();
            else node.Expand();
        }
    }

    public void ApplyTheme(Theme t)
    {
        _theme = t;
        var pal = t.ToNoreaPalette();
        BackColor = t.UiBack;
        ForeColor = t.UiFore;
        _lblTitle.ForeColor = t.UiFore;
        _lblTitle.BackColor = t.UiBack;
        _lblRoot.ForeColor = t.MarginFore;
        _lblRoot.BackColor = t.UiBack;
        _btnOpen.ApplyPalette(pal);
        _btnRefresh.ApplyPalette(pal);
        _btnClose.ApplyPalette(pal);
        _filterBox.ApplyPalette(pal);
        _tree.BackColor = t.TabInactive;
        _tree.ForeColor = t.Fore;
        NoreaFluentChrome.ApplyDarkScrollbars(_tree, t.IsDark);
        if (string.IsNullOrEmpty(_rootPath) && _tree.Nodes.Count == 0)
            _lblRoot.Text = "Nessuna cartella selezionata";
        else
            RefreshTree();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(_theme.UiBorder, 1f);
        e.Graphics.DrawLine(pen, Width - 1, 0, Width - 1, Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _headerFont.Dispose();
            _metaFont.Dispose();
            _treeFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
