using System.Diagnostics;

namespace DualDeckCommander;

/// <summary>
/// Letöltéskezelő ablak (Ctrl+J). Nem modális: bezárva elrejtődik, a letöltések a háttérben futnak tovább.
/// </summary>
internal sealed class DownloadsForm : Form
{
    private readonly DownloadEngine _engine;
    private readonly Settings _settings;
    private readonly Func<string> _defaultDir;
    private readonly Action<string, string?> _showInPanel;   // mappa, kijelölendő fájlnév
    private readonly ListView _list;
    private readonly Label _summary;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Dictionary<Guid, ListViewItem> _rows = new();
    private readonly List<(ToolStripItem Item, char Glyph)> _glyphItems = new();
    private readonly ToolStripButton _start, _pause, _remove, _open;
    private readonly ToolStripComboBox _limit;
    private readonly ToolStrip _bar;
    private NotifyIcon? _tray;

    private const int ColName = 0, ColSize = 1, ColProgress = 2, ColSpeed = 3, ColEta = 4, ColStatus = 5, ColDir = 6;

    private static readonly (string Text, long Kb)[] Limits =
    {
        ("Korlátlan", 0), ("100 KB/s", 100), ("500 KB/s", 500), ("1 MB/s", 1024), ("2 MB/s", 2048),
        ("5 MB/s", 5120), ("10 MB/s", 10240), ("20 MB/s", 20480), ("50 MB/s", 51200),
    };

    public DownloadsForm(DownloadEngine engine, Settings settings, Func<string> defaultDir, Action<string, string?> showInPanel)
    {
        _engine = engine;
        _settings = settings;
        _defaultDir = defaultDir;
        _showInPanel = showInPanel;

        Text = "Letöltések – Dual Deck Commander";
        Icon = AppAssets.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        Font = new Font("Segoe UI", 9F);
        Size = new Size(UiScale.S(1000), UiScale.S(520));
        MinimumSize = new Size(UiScale.S(640), UiScale.S(300));
        KeyPreview = true;
        AllowDrop = true;

        // ---- eszköztár ----
        _bar = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden,
            RenderMode = ToolStripRenderMode.ManagerRenderMode,
            Padding = new Padding(UiScale.S(6), UiScale.S(3), UiScale.S(6), UiScale.S(3)),
            ImageScalingSize = new Size(UiScale.S(16), UiScale.S(16)),
        };
        ToolStripButton Tool(char glyph, string text, string tip, Action a)
        {
            var b = new ToolStripButton(text)
            {
                ToolTipText = tip,
                DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                Padding = new Padding(UiScale.S(4), UiScale.S(2), UiScale.S(4), UiScale.S(2)),
            };
            b.Click += (_, _) => a();
            _bar.Items.Add(b);
            _glyphItems.Add((b, glyph));
            return b;
        }
        Tool(Glyphs.Add, "Új letöltés", "Linkek hozzáadása (Ins, Ctrl+V)", () => AddDialog(null));
        _bar.Items.Add(new ToolStripSeparator());
        _start = Tool(Glyphs.Play, "Indítás", "A kijelöltek indítása / folytatása (Enter)", () => ForSelected(_engine.Resume));
        _pause = Tool(Glyphs.Pause, "Szünet", "A kijelöltek szüneteltetése (Szóköz)", () => ForSelected(_engine.Pause));
        Tool(Glyphs.Play, "Mind", "Minden szüneteltetett / hibás letöltés folytatása", _engine.ResumeAll);
        Tool(Glyphs.Pause, "Mind", "Minden letöltés szüneteltetése", _engine.PauseAll);
        _bar.Items.Add(new ToolStripSeparator());
        _remove = Tool(Glyphs.Delete, "Eltávolítás", "Eltávolítás a listából (Del) – a kész fájl megmarad", () => RemoveSelected(false));
        Tool(Glyphs.Clear, "Kész elemek", "A befejezett letöltések törlése a listából (a fájlok megmaradnak)", ClearCompleted);
        _bar.Items.Add(new ToolStripSeparator());
        _open = Tool(Glyphs.OpenFolder, "Megnyitás a panelen", "A fájl mappájának megnyitása a Dual Deck Commanderben", OpenSelectedInPanel);

        _limit = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Alignment = ToolStripItemAlignment.Right, AutoSize = false, Width = UiScale.S(110) };
        foreach (var l in Limits) _limit.Items.Add(l.Text);
        int li = Array.FindIndex(Limits, l => l.Kb == _settings.DownloadSpeedLimitKB);
        if (li < 0) { _limit.Items.Add($"{_settings.DownloadSpeedLimitKB} KB/s"); li = _limit.Items.Count - 1; }
        _limit.SelectedIndex = li;
        _limit.SelectedIndexChanged += (_, _) =>
        {
            if (_limit.SelectedIndex < Limits.Length)
            {
                _settings.DownloadSpeedLimitKB = Limits[_limit.SelectedIndex].Kb;
                _engine.Limiter.BytesPerSecond = _settings.DownloadSpeedLimitKB * 1024;
                _settings.Save();
            }
        };
        _bar.Items.Add(_limit);
        _bar.Items.Add(new ToolStripLabel("Sebességkorlát:") { Alignment = ToolStripItemAlignment.Right });

        // ---- lista ----
        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            OwnerDraw = true,
            BorderStyle = BorderStyle.None,
            AllowDrop = true,
        };
        _list.Columns.Add("Fájl", UiScale.S(300));
        _list.Columns.Add("Méret", UiScale.S(80), HorizontalAlignment.Right);
        _list.Columns.Add("Haladás", UiScale.S(150));
        _list.Columns.Add("Sebesség", UiScale.S(85), HorizontalAlignment.Right);
        _list.Columns.Add("Hátra", UiScale.S(70), HorizontalAlignment.Right);
        _list.Columns.Add("Állapot", UiScale.S(160));
        _list.Columns.Add("Mappa", UiScale.S(220));
        _list.DrawColumnHeader += DrawHeader;
        _list.DrawSubItem += DrawSubItem;
        _list.DoubleClick += (_, _) => OnActivate();
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.ContextMenuStrip = BuildContextMenu();
        typeof(ListView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(_list, true);

        _summary = new Label { Dock = DockStyle.Bottom, Height = UiScale.S(26), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(UiScale.S(8), 0, 0, 0) };

        Controls.Add(_list);
        Controls.Add(_bar);
        Controls.Add(_summary);

        // ---- húzd ide: linkek szövegként ----
        DragEventHandler enter = (_, e) =>
            e.Effect = e.Data?.GetDataPresent(DataFormats.UnicodeText) == true || e.Data?.GetDataPresent(DataFormats.Text) == true
                ? DragDropEffects.Copy : DragDropEffects.None;
        DragEventHandler drop = (_, e) =>
        {
            var t = e.Data?.GetData(DataFormats.UnicodeText) as string ?? e.Data?.GetData(DataFormats.Text) as string;
            if (!string.IsNullOrWhiteSpace(t)) BeginInvoke(() => AddDialog(t));
        };
        DragEnter += enter; DragDrop += drop;
        _list.DragEnter += enter; _list.DragDrop += drop;

        _engine.ItemChanged += OnItemChanged;
        _engine.ItemCompleted += OnItemCompleted;

        _timer = new System.Windows.Forms.Timer { Interval = 500 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        Theme.Changed += OnThemeChanged;
        ApplyTheme();
        RebuildRows();
    }

    // =========================================================================
    //  Megjelenés
    // =========================================================================

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    private void ApplyTheme()
    {
        var t = Theme.Current;
        ThemeHelper.Apply(this);
        BackColor = t.Surface;
        _list.BackColor = t.Window;
        _list.ForeColor = t.Text;
        _summary.BackColor = t.Surface;
        _summary.ForeColor = t.TextDim;
        foreach (var (item, glyph) in _glyphItems)
        {
            item.Image?.Dispose();
            item.Image = Glyphs.Render(glyph, t.TextDim, UiScale.S(16));
        }
        _list.Invalidate();
    }

    private void DrawHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        var t = Theme.Current;
        using var b = new SolidBrush(t.SurfaceAlt);
        e.Graphics.FillRectangle(b, e.Bounds);
        using var p = new Pen(t.Border);
        e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        e.Graphics.DrawLine(p, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    (e.Header?.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
        var r = Rectangle.Inflate(e.Bounds, -6, 0);
        TextRenderer.DrawText(e.Graphics, e.Header?.Text, _list.Font, r, t.TextDim, flags);
    }

    private void DrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        var t = Theme.Current;
        if (e.Item?.Tag is not DownloadItem d || e.SubItem == null) return;
        bool sel = e.Item.Selected;
        var back = sel ? (_list.Focused ? t.Selection : t.CursorInactive) : (e.ItemIndex % 2 == 1 ? t.RowAlt : t.Window);
        using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, e.Bounds);

        if (e.ColumnIndex == ColProgress)
        {
            var r = Rectangle.Inflate(e.Bounds, -6, -Math.Max(4, e.Bounds.Height / 4));
            using (var bb = new SolidBrush(t.SurfaceAlt)) e.Graphics.FillRectangle(bb, r);
            double frac = d.TotalSize > 0 ? Math.Clamp(d.Downloaded / (double)d.TotalSize, 0, 1) : d.Status == DownloadStatus.Completed ? 1 : 0;
            var color = d.Status switch
            {
                DownloadStatus.Completed => t.Iso,
                DownloadStatus.Error => t.Marked,
                DownloadStatus.Paused => t.TextDim,
                _ => t.Accent,
            };
            if (frac > 0)
                using (var fb = new SolidBrush(color)) e.Graphics.FillRectangle(fb, r.X, r.Y, (int)(r.Width * frac), r.Height);
            string pct = d.TotalSize > 0 ? $"{frac * 100:0.0} %" : d.Status == DownloadStatus.Completed ? "100 %" : FilePanel.FormatBytes(d.Downloaded);
            var tc = frac > 0.5 ? t.AccentText : t.Text;
            TextRenderer.DrawText(e.Graphics, pct, _list.Font, r, tc, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        var fore = e.ColumnIndex switch
        {
            ColStatus when d.Status == DownloadStatus.Error => t.Marked,
            ColStatus when d.Status == DownloadStatus.Completed => t.Iso,
            ColDir or ColEta => t.TextDim,
            _ => t.Text,
        };
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                    (_list.Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(e.Graphics, e.SubItem.Text, _list.Font, Rectangle.Inflate(e.Bounds, -6, 0), fore, flags);
    }

    // =========================================================================
    //  Sorok
    // =========================================================================

    private void RebuildRows()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        _rows.Clear();
        foreach (var d in _engine.Snapshot()) AddRow(d);
        _list.EndUpdate();
        UpdateButtons();
        UpdateSummary();
    }

    private ListViewItem AddRow(DownloadItem d)
    {
        var row = new ListViewItem(new string[7]) { Tag = d };
        _rows[d.Id] = row;
        _list.Items.Add(row);
        Fill(row, d);
        return row;
    }

    private static void Fill(ListViewItem row, DownloadItem d)
    {
        void Set(int i, string s) { if (row.SubItems[i].Text != s) row.SubItems[i].Text = s; }
        Set(ColName, d.FileName);
        Set(ColSize, d.TotalSize >= 0 ? FilePanel.FormatBytes(d.TotalSize) : "?");
        Set(ColProgress, "");
        Set(ColSpeed, d.Status == DownloadStatus.Downloading && d.Speed > 0 ? FilePanel.FormatBytes((long)d.Speed) + "/s" : "");
        Set(ColEta, d.Status == DownloadStatus.Downloading && d.Speed > 1 && d.TotalSize > 0
            ? FormatEta((d.TotalSize - d.Downloaded) / d.Speed) : "");
        Set(ColStatus, StatusText(d));
        Set(ColDir, d.Directory);
    }

    private static string StatusText(DownloadItem d) => d.Status switch
    {
        DownloadStatus.Queued => "Sorban áll",
        DownloadStatus.Connecting => "Kapcsolódás…",
        DownloadStatus.Downloading => d.Segments.Count > 1 ? $"Letöltés ({d.Segments.Count(s => !s.Finished)} szál)" : "Letöltés",
        DownloadStatus.Paused => "Szüneteltetve",
        DownloadStatus.Verifying => "Ellenőrzés (SHA-256)…",
        DownloadStatus.Completed => d.ExpectedSha256 != null ? "Kész – ellenőrizve" : "Kész",
        DownloadStatus.Error => "Hiba: " + (d.Error ?? "").Split('\n')[0],
        _ => "",
    };

    private static string FormatEta(double sec)
    {
        if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) return "";
        var ts = TimeSpan.FromSeconds(Math.Ceiling(sec));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    private void Tick()
    {
        _engine.SampleSpeeds();
        if (!Visible) return;
        foreach (var d in _engine.Snapshot())
            if (_rows.TryGetValue(d.Id, out var row)) Fill(row, d);
        _list.Invalidate();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var all = _engine.Snapshot();
        int active = all.Count(i => i.IsActive), queued = all.Count(i => i.Status == DownloadStatus.Queued);
        double speed = all.Sum(i => i.Speed);
        string s = $"{all.Count} letöltés  •  {active} fut";
        if (queued > 0) s += $", {queued} sorban áll";
        if (speed > 0) s += $"  •  {FilePanel.FormatBytes((long)speed)}/s";
        int errors = all.Count(i => i.Status == DownloadStatus.Error);
        if (errors > 0) s += $"  •  {errors} hibás";
        s += "     Tipp: linkeket a vágólapról Ctrl+V-vel, vagy ide húzva is felvehetsz.";
        _summary.Text = s;
    }

    private void OnItemChanged(DownloadItem d)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (IsDisposed) return;
            bool exists = _engine.Snapshot().Contains(d);
            if (_rows.TryGetValue(d.Id, out var row))
            {
                if (!exists) { _list.Items.Remove(row); _rows.Remove(d.Id); }
                else Fill(row, d);
            }
            else if (exists) AddRow(d);
            UpdateButtons();
        });
    }

    private void OnItemCompleted(DownloadItem d)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            DownloadFinished?.Invoke(d);
            if (!_settings.DownloadNotify) return;
            if (Form.ActiveForm != null && ContainsFocus) return;
            _tray ??= new NotifyIcon { Icon = AppAssets.AppIcon, Text = "Dual Deck Commander – letöltések" };
            _tray.Visible = true;
            _tray.BalloonTipClicked -= TrayClicked;
            _tray.BalloonTipClicked += TrayClicked;
            _tray.ShowBalloonTip(5000, "Letöltés kész", d.FileName, ToolTipIcon.Info);
        });
    }

    /// <summary>Kész letöltés (a főablak frissíti a paneleket).</summary>
    public event Action<DownloadItem>? DownloadFinished;

    private void TrayClicked(object? sender, EventArgs e) => ShowAndFocus();

    public void ShowAndFocus()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _list.Focus();
    }

    // =========================================================================
    //  Műveletek
    // =========================================================================

    private List<DownloadItem> Selected() =>
        _list.SelectedItems.Cast<ListViewItem>().Select(r => (DownloadItem)r.Tag!).ToList();

    private void ForSelected(Action<DownloadItem> a)
    {
        foreach (var d in Selected()) a(d);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var sel = Selected();
        _start.Enabled = sel.Any(d => d.Status is DownloadStatus.Paused or DownloadStatus.Error);
        _pause.Enabled = sel.Any(d => d.IsActive || d.Status == DownloadStatus.Queued);
        _remove.Enabled = sel.Count > 0;
        _open.Enabled = sel.Count == 1;
    }

    private void OnActivate()
    {
        var d = Selected().FirstOrDefault();
        if (d == null) return;
        if (d.Status == DownloadStatus.Completed) OpenSelectedInPanel();
        else if (d.Status is DownloadStatus.Paused or DownloadStatus.Error) _engine.Resume(d);
    }

    private void ShowError(DownloadItem d) =>
        Msg.Show(this, $"{d.FileName}\n\n{d.Error}\n\nLink:\n{d.Url}", "Letöltési hiba", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private void OpenSelectedInPanel()
    {
        var d = Selected().FirstOrDefault();
        if (d == null) return;
        _showInPanel(d.Directory, d.Status == DownloadStatus.Completed ? d.FileName : null);
    }

    private async void RemoveSelected(bool deleteFiles)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        if (deleteFiles)
        {
            if (Msg.Show(this, $"{sel.Count} letöltés eltávolítása, és a letöltött fájlok törlése a lemezről?",
                    "Eltávolítás", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        }
        else if (sel.Any(d => d.Status != DownloadStatus.Completed) &&
                 Msg.Show(this, "A félbehagyott letöltések részfájljai törlődnek. Folytatod?",
                     "Eltávolítás", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        foreach (var d in sel)
        {
            if (_rows.Remove(d.Id, out var row)) _list.Items.Remove(row);
            await _engine.RemoveAsync(d, deleteFiles);
        }
        UpdateButtons();
        UpdateSummary();
    }

    private async void ClearCompleted()
    {
        foreach (var d in _engine.Snapshot().Where(d => d.Status == DownloadStatus.Completed))
        {
            if (_rows.Remove(d.Id, out var row)) _list.Items.Remove(row);
            await _engine.RemoveAsync(d, false);
        }
        UpdateSummary();
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var m = new ContextMenuStrip();
        ToolStripMenuItem Add(string t, string? keys, Action a)
        {
            var i = new ToolStripMenuItem(t) { ShortcutKeyDisplayString = keys };
            i.Click += (_, _) => a();
            m.Items.Add(i);
            return i;
        }
        var start = Add("Indítás / folytatás", "Enter", () => ForSelected(_engine.Resume));
        var pause = Add("Szünet", "Szóköz", () => ForSelected(_engine.Pause));
        var restart = Add("Újrakezdés elölről", null, () => ForSelected(_engine.Restart));
        m.Items.Add(new ToolStripSeparator());
        var open = Add("Megnyitás a panelen", null, OpenSelectedInPanel);
        var run = Add("Fájl megnyitása", null, () =>
        {
            var d = Selected().FirstOrDefault();
            if (d?.Status == DownloadStatus.Completed && File.Exists(d.FullPath))
                try { Process.Start(new ProcessStartInfo(d.FullPath) { UseShellExecute = true }); } catch (Exception ex) { Msg.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        });
        var err = Add("Hiba részletei", null, () => { var d = Selected().FirstOrDefault(); if (d != null) ShowError(d); });
        var copy = Add("Link másolása", "Ctrl+C", CopyLinks);
        m.Items.Add(new ToolStripSeparator());
        Add("Eltávolítás a listából", "Del", () => RemoveSelected(false));
        Add("Eltávolítás és a fájl törlése", "Shift+Del", () => RemoveSelected(true));
        m.Opening += (_, e) =>
        {
            var sel = Selected();
            if (sel.Count == 0) { e.Cancel = true; return; }
            start.Enabled = sel.Any(d => d.Status is DownloadStatus.Paused or DownloadStatus.Error);
            pause.Enabled = sel.Any(d => d.IsActive || d.Status == DownloadStatus.Queued);
            restart.Enabled = sel.Any(d => !d.IsActive && d.Status != DownloadStatus.Completed);
            open.Enabled = sel.Count == 1;
            run.Enabled = sel.Count == 1 && sel[0].Status == DownloadStatus.Completed;
            err.Visible = sel.Count == 1 && sel[0].Status == DownloadStatus.Error;
            copy.Enabled = true;
        };
        return m;
    }

    private void CopyLinks()
    {
        var sel = Selected();
        if (sel.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(d => d.Url)));
    }

    /// <summary>Új letöltések felvétele (előre kitöltött szöveggel, pl. vágólapról vagy húzásból).</summary>
    public void AddDialog(string? text)
    {
        ShowAndFocus();
        using var f = new AddDownloadsForm(_settings, _defaultDir(), text);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        _engine.MaxConcurrent = _settings.DownloadMaxConcurrent;
        _engine.SegmentsPerFile = _settings.DownloadSegments;
        foreach (var url in f.Urls)
        {
            try { _engine.Add(url, f.Directory, f.Urls.Count == 1 ? f.FileName : null, f.Sha256, f.StartNow); }
            catch (UriFormatException) { /* a párbeszédablak már kiszűrte */ }
        }
        _list.Focus();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_limit.Focused) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.Insert: AddDialog(null); return true;
            case Keys.Control | Keys.V:
                AddDialog(Clipboard.ContainsText() ? Clipboard.GetText() : null); return true;
            case Keys.Control | Keys.C: CopyLinks(); return true;
            case Keys.Control | Keys.A:
                foreach (ListViewItem i in _list.Items) i.Selected = true; return true;
            case Keys.Delete: RemoveSelected(false); return true;
            case Keys.Shift | Keys.Delete: RemoveSelected(true); return true;
            case Keys.Enter: OnActivate(); return true;
            case Keys.Space:
                foreach (var d in Selected())
                    if (d.IsActive || d.Status == DownloadStatus.Queued) _engine.Pause(d); else _engine.Resume(d);
                return true;
            case Keys.Escape: Hide(); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // bezáráskor csak elrejtjük – a letöltések a háttérben folytatódnak
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _engine.ItemChanged -= OnItemChanged;
            _engine.ItemCompleted -= OnItemCompleted;
            Theme.Changed -= OnThemeChanged;
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        }
        base.Dispose(disposing);
    }
}

/// <summary>Linkek felvétele: nagy szövegmező (soronként vagy bármilyen szövegből kiszedve), célmappa, beállítások.</summary>
internal sealed class AddDownloadsForm : Form
{
    private readonly TextBox _text, _dir, _name, _sha;
    private readonly CheckBox _startNow;
    private readonly Label _count;
    private readonly Button _ok;
    private readonly TableLayoutPanel _single;

    public List<string> Urls { get; private set; } = new();
    public string Directory => _dir.Text.Trim().Trim('"');
    public string? FileName => string.IsNullOrWhiteSpace(_name.Text) ? null : _name.Text.Trim();
    public string? Sha256 => string.IsNullOrWhiteSpace(_sha.Text) ? null : _sha.Text.Trim();
    public bool StartNow => _startNow.Checked;

    public AddDownloadsForm(Settings settings, string defaultDir, string? initialText)
    {
        Text = "Új letöltés";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = new Font("Segoe UI", 9F);
        ClientSize = new Size(UiScale.S(760), UiScale.S(480));
        MinimumSize = new Size(UiScale.S(520), UiScale.S(380));
        Padding = new Padding(UiScale.S(12));
        KeyPreview = true;

        var head = new Label
        {
            Dock = DockStyle.Top, Height = UiScale.S(38), AutoSize = false,
            Text = "Illeszd be a letöltendő linkeket – soronként egyet, vagy akár egy egész szöveget:\n" +
                   "a program kiszedi belőle a http:// és https:// címeket. Csak közvetlen fájllinkek tölthetők le.",
        };
        _text = new TextBox
        {
            Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5F),
        };

        // ---- alsó rész ----
        var grid = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, UiScale.S(10), 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Label L(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, UiScale.S(6), UiScale.S(10), UiScale.S(6)) };

        _dir = new TextBox { Text = defaultDir, Dock = DockStyle.Fill, Margin = new Padding(0, UiScale.S(3), UiScale.S(6), UiScale.S(3)) };
        var browse = new Button { Text = "Tallózás...", AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Hová kerüljenek a letöltött fájlok?", UseDescriptionForTitle = true, ShowNewFolderButton = true };
            if (System.IO.Directory.Exists(Directory)) d.SelectedPath = Directory;
            if (d.ShowDialog(this) == DialogResult.OK) _dir.Text = d.SelectedPath;
        };
        grid.Controls.Add(L("Célmappa:"), 0, 0);
        grid.Controls.Add(_dir, 1, 0);
        grid.Controls.Add(browse, 2, 0);

        // egyetlen linknél: fájlnév és ellenőrzőkód
        _single = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = Padding.Empty };
        _single.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _single.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _name = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "(nem kötelező – különben a szervertől / a linkből)", Margin = new Padding(0, UiScale.S(3), 0, UiScale.S(3)) };
        _sha = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "(nem kötelező – ha az oldal megadja, a végén ellenőrzi)", Font = new Font("Consolas", 9F), Margin = new Padding(0, UiScale.S(3), 0, UiScale.S(3)) };
        _single.Controls.Add(L("Fájlnév:"), 0, 0);
        _single.Controls.Add(_name, 1, 0);
        _single.Controls.Add(L("SHA-256:"), 0, 1);
        _single.Controls.Add(_sha, 1, 1);
        grid.Controls.Add(_single, 0, 1);
        grid.SetColumnSpan(_single, 3);

        _startNow = new CheckBox { Text = "Indítás azonnal (különben szüneteltetve kerül a listába)", Checked = true, AutoSize = true, Margin = new Padding(0, UiScale.S(6), 0, 0) };
        grid.Controls.Add(_startNow, 0, 2);
        grid.SetColumnSpan(_startNow, 3);

        var buttons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 4, Padding = new Padding(0, UiScale.S(10), 0, 0) };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var paste = new Button { Text = "Beillesztés", AutoSize = true };
        paste.Click += (_, _) => { if (Clipboard.ContainsText()) { _text.SelectedText = Clipboard.GetText() + Environment.NewLine; _text.Focus(); } };
        _count = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(UiScale.S(12), 0, 0, 0) };
        _ok = new Button { Text = "Letöltés", AutoSize = true, Enabled = false };
        var cancel = new Button { Text = "Mégse", AutoSize = true, DialogResult = DialogResult.Cancel };
        _ok.Click += (_, _) =>
        {
            if (Directory.Length == 0 || !Path.IsPathRooted(Directory))
            {
                Msg.Show(this, "Adj meg egy teljes célmappát (pl. D:\\Letöltések).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (FilePanel.TrySplitVirtualPath(Directory, out _, out _))
            {
                Msg.Show(this, "Archívumba vagy lemezképbe nem lehet letölteni – válassz egy mappát.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { System.IO.Directory.CreateDirectory(Directory); }
            catch (Exception ex) { Msg.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (Sha256 != null && !System.Text.RegularExpressions.Regex.IsMatch(Sha256, "^[0-9a-fA-F]{64}$"))
            {
                Msg.Show(this, "Az SHA-256 ellenőrzőkód 64 hexadecimális karakter.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            settings.DownloadLastDir = Directory;
            settings.Save();
            DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(paste, 0, 0);
        buttons.Controls.Add(_count, 1, 0);
        buttons.Controls.Add(_ok, 2, 0);
        buttons.Controls.Add(cancel, 3, 0);

        Controls.Add(_text);
        Controls.Add(head);
        Controls.Add(grid);
        Controls.Add(buttons);
        CancelButton = cancel;

        _text.TextChanged += (_, _) => Recount();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter && e.Control && _ok.Enabled) { e.SuppressKeyPress = true; _ok.PerformClick(); } };

        // kezdő szöveg: amit kaptunk, különben a vágólap linkjei
        string? start = initialText;
        if (start == null)
            try { if (Clipboard.ContainsText()) { var c = Clipboard.GetText(); if (DownloadEngine.ExtractUrls(c).Count > 0) start = c; } } catch { }
        if (start != null) _text.Text = string.Join(Environment.NewLine, DownloadEngine.ExtractUrls(start));

        Shown += (_, _) => { _text.Focus(); _text.SelectionStart = _text.TextLength; };
        ThemeHelper.Apply(this);
        Recount();
    }

    private void Recount()
    {
        Urls = DownloadEngine.ExtractUrls(_text.Text);
        _count.Text = Urls.Count switch
        {
            0 => "Nincs még link.",
            1 => "1 link",
            _ => $"{Urls.Count} link (ismétlődés nélkül)",
        };
        _ok.Enabled = Urls.Count > 0;
        _ok.Text = Urls.Count > 1 ? $"Letöltés ({Urls.Count})" : "Letöltés";
        _single.Visible = Urls.Count <= 1;
    }
}
