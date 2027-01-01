namespace DualDeckCommander;

/// <summary>„Xbox lemezkép készítése mappából” párbeszédablak.</summary>
internal sealed class XisoForm : Form
{
    private readonly TextBox _output;
    private readonly CheckBox? _god;
    private readonly CheckBox _show;

    public string OutputPath => _output.Text.Trim().Trim('"');
    public bool ConvertToGod => _god?.Checked == true;
    public bool ShowResult => _show.Checked;

    public XisoForm(string sourceDir, XisoBuilder.Plan plan, (string Platform, uint TitleId, string? Title)? game,
                    string defaultOutput, bool showResult)
    {
        Text = "Xbox lemezkép (ISO) készítése mappából";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        Font = new Font("Segoe UI", 9F);
        AutoScaleMode = AutoScaleMode.Font;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        int w = UiScale.S(560);
        var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Label Lbl(string t, bool bold = false, Padding? m = null) => new()
        {
            Text = t, AutoSize = true, MaximumSize = new Size(w, 0),
            Margin = m ?? new Padding(0, 0, 0, 4),
            Font = bold ? new Font(Font, FontStyle.Bold) : Font,
        };
        void Full(Control c) { layout.Controls.Add(c); layout.SetColumnSpan(c, 2); }

        // ---- forrás ----
        Full(Lbl(sourceDir, true));
        if (game is { } g)
        {
            string title = g.Title != null ? $"{g.Title}   •   " : "";
            Full(Lbl($"{g.Platform} játék   •   {title}Title ID: {g.TitleId:X8}"));
        }
        Label? warn = null;
        if (game == null)
        {
            warn = Lbl("Nincs a mappa gyökerében default.xex (Xbox 360) vagy default.xbe (Xbox) fájl. " +
                           "A lemezkép elkészül, de játékként nem lesz indítható – ellenőrizd, hogy a játék " +
                           "főmappáját választottad-e.");
            Full(warn);
        }
        string skipped = plan.Skipped.Count > 0 ? $"   •   {plan.Skipped.Count} rendszerfájl kihagyva (pl. Thumbs.db)" : "";
        Full(Lbl($"{plan.FileCount:N0} fájl, {plan.DirCount:N0} mappa, {FilePanel.FormatBytes(plan.FileBytes)}   →   " +
                 $"lemezkép: {FilePanel.FormatBytes(plan.ImageSize)}{skipped}", m: new Padding(0, 0, 0, 12)));

        // ---- cél ----
        Full(Lbl("A lemezkép helye és neve:"));
        _output = new TextBox { Text = defaultOutput, Width = w - UiScale.S(100), Margin = new Padding(0, 0, 6, 10) };
        var browse = new Button { Text = "Tallózás...", AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
        browse.Click += (_, _) =>
        {
            using var d = new SaveFileDialog
            {
                Filter = "Xbox lemezkép (*.iso)|*.iso|Minden fájl|*.*",
                FileName = Path.GetFileName(OutputPath),
                OverwritePrompt = false,
            };
            try { var dir = Path.GetDirectoryName(OutputPath); if (Directory.Exists(dir)) d.InitialDirectory = dir; } catch { }
            if (d.ShowDialog(this) == DialogResult.OK) _output.Text = d.FileName;
        };
        layout.Controls.Add(_output);
        layout.Controls.Add(browse);

        // ---- beállítások ----
        if (game?.Platform == "Xbox 360")
        {
            _god = new CheckBox
            {
                Text = "Utána átalakítás Games on Demand (GoD) formátumra is",
                AutoSize = true, Margin = new Padding(0, 0, 0, 2),
            };
            Full(_god);
        }
        _show = new CheckBox
        {
            Text = "Kész után a lemezkép megjelenítése a másik panelen",
            Checked = showResult, AutoSize = true, Margin = new Padding(0, 0, 0, 12),
        };
        Full(_show);

        var info = Lbl(
            "XISO formátumú lemezkép készül (ugyanaz a szerkezet, mint az extract-xiso programé). " +
            "A fájlok változtatás nélkül kerülnek bele. Emulátorokkal (xemu, Xenia) és a szokásos " +
            "Xbox-eszközökkel használható. A forrásmappa nem változik.",
            m: new Padding(0, 0, 0, 14));
        Full(info);

        // ---- gombok ----
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        var cancel = new Button { Text = "Mégse", DialogResult = DialogResult.Cancel, AutoSize = true };
        var ok = new Button { Text = "Lemezkép készítése", AutoSize = true };
        ok.Click += (_, _) =>
        {
            if (OutputPath.Length == 0 || !Path.IsPathRooted(OutputPath))
            {
                Msg.Show(this, "Add meg a lemezkép teljes útvonalát (pl. D:\\Xbox\\Játék.iso).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!OutputPath.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) _output.Text = OutputPath + ".iso";
            string full = Path.GetFullPath(OutputPath);
            string src = Path.GetFullPath(sourceDir).TrimEnd('\\') + "\\";
            if (full.StartsWith(src, StringComparison.OrdinalIgnoreCase))
            {
                Msg.Show(this, "A lemezkép nem kerülhet a forrásmappába (önmagát is beleírná). Válassz másik helyet.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        Full(buttons);

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => ok.Focus();
        ThemeHelper.Apply(this);
        info.ForeColor = Theme.Current.TextDim;
        if (warn != null) warn.ForeColor = Theme.Current.Marked;
    }
}
