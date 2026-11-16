using System.Reflection;
using GraniteRemoveTool.Services;

namespace GraniteRemoveTool;

/// <summary>
/// One screen: pick the install, read exactly what belongs to it and what
/// stays, try a dry run, then remove it after typing REMOVE.
/// </summary>
internal sealed class MainForm : Form
{
    private static readonly Color GunMetal = ColorTranslator.FromHtml("#1D252C");
    private static readonly Color Page = ColorTranslator.FromHtml("#F4F4F3");
    private static readonly Color Bad = ColorTranslator.FromHtml("#C62828");
    private static readonly Color Muted = ColorTranslator.FromHtml("#5A6672");

    /// <summary>An install in the list, marked when the Install Wizard didn't make it.</summary>
    private sealed record InstallItem(GraniteInstall Install, bool ByWizard)
    {
        public override string ToString() => Install.DisplayName + (ByWizard ? "" : "  [not installed by the Install Wizard]");
    }

    private readonly ComboBox _cmbInstall = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 700 };
    private readonly Button _btnReload = new() { Text = "Reload", AutoSize = true };
    private readonly Label _lblInstall = new() { AutoSize = true, MaximumSize = new Size(860, 0) };
    private readonly TextBox _plan = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 860, Height = 250, Font = new Font("Consolas", 9F), BackColor = Color.White };
    private readonly RadioButton _rbRename = new() { Text = "Rename the folder and keep it as a backup (.bak-date-time)", AutoSize = true, Checked = true };
    private readonly RadioButton _rbDelete = new() { Text = "Delete the folder permanently", AutoSize = true, ForeColor = Bad };
    private readonly CheckBox _chkDatabase = new() { Text = "Also drop its database and SQL login (backed up first)", AutoSize = true, ForeColor = Bad, Enabled = false, Margin = new Padding(0, 10, 0, 0) };
    private readonly Label _lblDatabase = new() { AutoSize = true, MaximumSize = new Size(860, 0), ForeColor = Muted, Margin = new Padding(0, 2, 0, 0) };
    private readonly Button _btnDryRun = new() { Text = "Dry run", AutoSize = true, Enabled = false };
    private readonly Button _btnRemove = new() { Text = "Remove this install...", AutoSize = true, Enabled = false };
    private readonly TextBox _output = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9F), BackColor = Color.White };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 26, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0) };

    private readonly ToolLog _log = new();
    private IisScanResult? _scan;
    private RemovalPlan? _current;
    /// <summary>The selected install's own database, when the tool can tell which it is and nothing else shares it.</summary>
    private DatabaseTarget? _database;
    private bool _busy;

    public MainForm()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
        Text = $"GraniteWMS Remove Install v{version}";
        Font = new Font("Segoe UI", 9.5F);
        BackColor = Page;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(940, 860);
        MinimumSize = new Size(840, 700);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = GunMetal };
        header.Controls.Add(new Label
        {
            Text = "Remove a GraniteWMS install",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(18, 14)
        });

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16, 12, 16, 0) };
        top.Controls.Add(Field("GraniteWMS install to remove"));
        top.Controls.Add(Row(_cmbInstall, _btnReload));
        top.Controls.Add(_lblInstall);
        top.Controls.Add(Field("What belongs to it, and what stays"));
        top.Controls.Add(_plan);
        top.Controls.Add(Field("Its files"));
        // Own container: radio buttons group by parent.
        var folderChoice = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        folderChoice.Controls.Add(_rbRename);
        folderChoice.Controls.Add(_rbDelete);
        top.Controls.Add(folderChoice);
        top.Controls.Add(_chkDatabase);
        top.Controls.Add(_lblDatabase);
        var buttons = Row(_btnDryRun, _btnRemove);
        buttons.Margin = new Padding(0, 12, 0, 0);
        top.Controls.Add(buttons);
        top.Controls.Add(Field("Log"));
        top.Resize += (_, _) =>
        {
            int w = Math.Max(600, top.ClientSize.Width - top.Padding.Horizontal - 4);
            _lblInstall.MaximumSize = _lblDatabase.MaximumSize = new Size(w, 0);
            _plan.Width = w;
        };

        var outputHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 16, 8) };
        outputHost.Controls.Add(_output);

        Controls.Add(outputHost);
        Controls.Add(_status);
        Controls.Add(top);
        Controls.Add(header);

        SetBusy(false, null);

        _btnReload.Click += async (_, _) => await LoadInstallsAsync();
        // A different install never inherits the tick: dropping a database is chosen afresh each time.
        _cmbInstall.SelectedIndexChanged += (_, _) => { _chkDatabase.Checked = false; ShowPlan(); };
        _rbRename.CheckedChanged += (_, _) => ShowPlan();
        _chkDatabase.CheckedChanged += (_, _) => ShowPlan();
        _btnDryRun.Click += async (_, _) => await RunAsync(dryRun: true);
        _btnRemove.Click += async (_, _) => await RunAsync(dryRun: false);
        Shown += async (_, _) => await LoadInstallsAsync();
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
    }

    private static Label Field(string text) => new()
    {
        Text = text,
        Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
        ForeColor = GunMetal,
        AutoSize = true,
        Margin = new Padding(0, 12, 0, 4)
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var c in controls) { c.Margin = new Padding(0, c.Margin.Top, 8, 0); row.Controls.Add(c); }
        return row;
    }

    private void Log(LogEntry e)
    {
        _log.Write(e);
        if (InvokeRequired) BeginInvoke(() => _output.AppendText($"{e.Prefix} {e.Message}{Environment.NewLine}"));
        else _output.AppendText($"{e.Prefix} {e.Message}{Environment.NewLine}");
    }

    private static string ProfilePath(string root) => Path.Combine(root, "InstallProfile.json");

    /// <summary>Reads IIS again and refills the list, keeping the selection when that install is still there.</summary>
    private async Task LoadInstallsAsync()
    {
        string? selected = (_cmbInstall.SelectedItem as InstallItem)?.Install.RootFolder;
        SetBusy(true, "Reading IIS...");
        _current = null;
        try
        {
            _scan = await Task.Run(() => GraniteInstallScanner.ScanAsync(CancellationToken.None));
            _cmbInstall.Items.Clear();
            foreach (var install in _scan.Installs)
                _cmbInstall.Items.Add(new InstallItem(install, File.Exists(ProfilePath(install.RootFolder))));
            if (_scan.Installs.Count == 0)
            {
                _lblInstall.Text = "No GraniteWMS install found in IIS on this server.";
                _lblInstall.ForeColor = Bad;
                _plan.Clear();
                return;
            }
            _lblInstall.Text = "Nothing is changed until you click Remove and confirm. Start with a dry run.";
            _lblInstall.ForeColor = Color.Black;
        }
        catch (Exception ex)
        {
            _scan = null;
            _lblInstall.Text = "Couldn't read IIS: " + ex.Message;
            _lblInstall.ForeColor = Bad;
            _plan.Clear();
            return;
        }
        finally
        {
            SetBusy(false, null);
        }

        int index = 0;
        for (int i = 0; i < _cmbInstall.Items.Count; i++)
            if (_cmbInstall.Items[i] is InstallItem item && string.Equals(item.Install.RootFolder, selected, StringComparison.OrdinalIgnoreCase)) index = i;
        if (_cmbInstall.SelectedIndex == index) ShowPlan();
        else _cmbInstall.SelectedIndex = index; // triggers ShowPlan
    }

    /// <summary>Builds the plan for an install from the last scan and what Windows reports now. Read-only.</summary>
    private RemovalPlan BuildPlan(GraniteInstall install)
    {
        var scan = _scan ?? throw new InvalidOperationException("IIS hasn't been read yet.");
        return RemovalPlan.Build(install.RootFolder, scan.Sites, scan.Apps, scan.Vdirs, ServerState.Services(),
            File.Exists(ProfilePath(install.RootFolder)), ServerState.ProtectedFolders(), Environment.ExpandEnvironmentVariables);
    }

    /// <summary>The database an install's apps point at, read from their appsettings.json. Read-only.</summary>
    private static (DatabaseTarget? Target, string? Problem) ReadDatabase(GraniteInstall install)
    {
        var connections = new List<string?>();
        foreach (var app in install.DatabaseApps)
        {
            try { connections.Add(AppSettingsReader.ConnectionString(File.ReadAllBytes(app.AppSettingsPath), app.ConnectionName!)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* that app's file can't be read: go by the others */ }
        }
        return DatabaseTargets.Resolve(connections, Environment.MachineName);
    }

    /// <summary>Works out whether "also drop its database" can be offered for this install, and says why not.</summary>
    private void ShowDatabaseChoice(InstallItem item)
    {
        _database = null;
        var (target, problem) = ReadDatabase(item.Install);
        string? sharedWith = target is null || _scan is null ? null : DatabaseTargets.SharedWith(target,
            _scan.Installs.Where(i => !ReferenceEquals(i, item.Install)).Select(i => (i.RootFolder, ReadDatabase(i).Target)), Environment.MachineName);

        if (target is null) _lblDatabase.Text = "Not available: " + problem;
        else if (sharedWith is not null) _lblDatabase.Text = $"Not available: {target.Where} is also used by the install in {sharedWith}.";
        else
        {
            _database = target;
            _lblDatabase.Text = $"{target.Where}. Off by default. When ticked, it is backed up to SQL Server's backup folder and then dropped, using your Windows account. " +
                                "The SQL login is dropped only if nothing else on the server uses it. There is no undo other than restoring the backup.";
        }
        if (_database is null) _chkDatabase.Checked = false;
    }

    private void ShowPlan()
    {
        if (_busy) return;
        if (_cmbInstall.SelectedItem is not InstallItem item || _scan is null)
        {
            _current = null;
            _database = null;
            SetBusy(false, null);
            return;
        }
        try
        {
            _current = BuildPlan(item.Install);
            ShowDatabaseChoice(item);
            bool dropDatabase = _chkDatabase.Checked && _database is not null;
            var lines = _current.Describe(_rbDelete.Checked, ".bak-<date>-<time>").ToList();
            if (_current.CanRun && dropDatabase)
            {
                lines.Remove("  " + RemovalPlan.DatabaseLeftAloneLine);
                int at = lines.IndexOf("LEFT ALONE");
                lines.InsertRange(at < 0 ? lines.Count : at, new[]
                {
                    "DATABASE DROPPED (after a backup)",
                    $"  {_database!.Where}",
                    _database.SqlLogin is null ? "  Its Windows login stays." : $"  SQL login {_database.SqlLogin}: dropped too, unless something else uses it.",
                    ""
                });
            }
            if (_current.CanRun)
            {
                string? profile = null;
                try { if (_current.InstalledByWizard) profile = File.ReadAllText(ProfilePath(_current.RootFolder)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the plan stands without it */ }
                if (!dropDatabase) foreach (string line in RemovalPlan.DescribeProfile(profile)) lines.Add("  " + line);
                if (_current.Services.Any(s => s.Contains("jaeger", StringComparison.OrdinalIgnoreCase)) && _scan.Installs.Count > 1)
                {
                    lines.Add("");
                    lines.Add("NOTE: other Granite installs on this server may send their telemetry to this install's collector.");
                    lines.Add("      They keep working without it; their traces just stop being recorded.");
                }
            }
            _plan.Lines = lines.ToArray();
        }
        catch (Exception ex)
        {
            _current = null;
            _database = null;
            _plan.Text = "Couldn't work out what belongs to this install: " + ex.Message;
        }
        SetBusy(false, null);
    }

    private async Task RunAsync(bool dryRun)
    {
        if (_busy || _cmbInstall.SelectedItem is not InstallItem item) return;
        bool delete = _rbDelete.Checked;
        bool wantDatabase = _chkDatabase.Checked;

        // Always act on the server as it is now, not as it was when the list was filled.
        await LoadInstallsAsync();
        // Reloading keeps the selection but may refill the list, which clears the tick; put the operator's choice back.
        if (wantDatabase && _database is not null && !_chkDatabase.Checked) _chkDatabase.Checked = true;
        if (_scan is null || _cmbInstall.SelectedItem is not InstallItem fresh
            || !string.Equals(fresh.Install.RootFolder, item.Install.RootFolder, StringComparison.OrdinalIgnoreCase))
        {
            _lblInstall.Text = "That install is no longer in IIS. The list has been reloaded.";
            return;
        }
        var plan = _current;
        if (plan is null || !plan.CanRun) return;

        DatabaseTarget? database = wantDatabase && _chkDatabase.Checked ? _database : null;
        if (wantDatabase && database is null)
        {
            _lblInstall.Text = "The database can't be dropped with this install any more (see below the tick box). Nothing was changed.";
            return;
        }

        if (!dryRun && !ConfirmDialog.Ask(this, plan, delete, database)) return;

        SetBusy(true, dryRun ? "Dry run..." : "Removing...");
        try
        {
            await new RemovalRunner(Log).RunAsync(plan, delete, dryRun, database, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log(new LogEntry(LogLevel.Error, ex.Message));
            Log(new LogEntry(LogLevel.Error, dryRun ? "The dry run stopped." : "Stopped. What was removed before this is listed above; fix the cause and run it again."));
        }
        finally
        {
            SetBusy(false, null);
        }
        if (!dryRun) await LoadInstallsAsync();
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        _cmbInstall.Enabled = _btnReload.Enabled = _rbRename.Enabled = _rbDelete.Enabled = !busy;
        bool ready = !busy && _current is { CanRun: true };
        _chkDatabase.Enabled = ready && _database is not null;
        _btnDryRun.Enabled = ready;
        _btnRemove.Enabled = ready;
        UseWaitCursor = busy;
        _status.Text = text ?? (_log.Problem is null ? $"Log: {_log.FilePath}" : $"No log file: {_log.Problem}");
    }
}
