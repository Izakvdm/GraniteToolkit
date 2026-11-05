using System.Reflection;
using GraniteCustodianTool.Services;

namespace GraniteCustodianTool;

/// <summary>
/// One screen: pick the install, see the token the database holds and
/// whether Custodian reaches its repository, pick a Custodian.md, apply.
/// Applying always recycles Custodian; "Recycle Custodian only" covers a
/// token someone ran by hand in SSMS.
/// </summary>
internal sealed class MainForm : Form
{
    private static readonly Color GunMetal = ColorTranslator.FromHtml("#1D252C");
    private static readonly Color Page = ColorTranslator.FromHtml("#F4F4F3");
    private static readonly Color Good = ColorTranslator.FromHtml("#2E7D32");
    private static readonly Color Warn = ColorTranslator.FromHtml("#B26A00");
    private static readonly Color Bad = ColorTranslator.FromHtml("#C62828");
    private static readonly Color Muted = ColorTranslator.FromHtml("#5A6672");

    private readonly ComboBox _cmbInstall = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 560 };
    private readonly Button _btnReload = new() { Text = "Reload", AutoSize = true };
    private readonly Label _lblInstall = new() { AutoSize = true, MaximumSize = new Size(860, 0) };
    private readonly Label _lblToken = new() { AutoSize = true, MaximumSize = new Size(860, 0) };
    private readonly Label _lblRepo = new() { AutoSize = true, MaximumSize = new Size(700, 0), Margin = new Padding(0, 6, 8, 0) };
    private readonly Button _btnCheck = new() { Text = "Check again", AutoSize = true };
    private readonly TextBox _txtFile = new() { ReadOnly = true, Width = 560 };
    private readonly Button _btnBrowse = new() { Text = "Browse...", AutoSize = true };
    private readonly Label _lblFile = new() { AutoSize = true, MaximumSize = new Size(860, 0), Margin = new Padding(0, 4, 0, 0) };
    private readonly CheckBox _chkWindowsAuth = new()
    {
        Text = "Connect to SQL Server with my Windows account instead of Custodian's own SQL login",
        AutoSize = true,
        Margin = new Padding(0, 10, 0, 0)
    };
    private readonly Button _btnApply = new() { Text = "Apply token and recycle Custodian", AutoSize = true, Enabled = false };
    private readonly Button _btnRecycle = new() { Text = "Recycle Custodian only", AutoSize = true, Enabled = false };
    private readonly TextBox _output = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9F), BackColor = Color.White };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 26, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0) };

    private readonly ToolLog _log = new();
    private IReadOnlyList<GraniteInstall> _installs = Array.Empty<GraniteInstall>();
    private CustodianTarget? _target;
    private CustodianTokenValues? _values;
    private IReadOnlyList<string> _otherKeys = Array.Empty<string>();
    private bool _busy;

    public MainForm()
    {
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
        Text = $"GraniteWMS Custodian Token v{version}";
        Font = new Font("Segoe UI", 9.5F);
        BackColor = Page;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(940, 800);
        MinimumSize = new Size(820, 660);
        AutoScaleMode = AutoScaleMode.Dpi;

        var header = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = GunMetal };
        header.Controls.Add(new Label
        {
            Text = "Custodian token",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(18, 14)
        });

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16, 12, 16, 0) };
        top.Controls.Add(Field("GraniteWMS install"));
        top.Controls.Add(Row(_cmbInstall, _btnReload));
        top.Controls.Add(_lblInstall);
        top.Controls.Add(Field("Token in the database now"));
        top.Controls.Add(_lblToken);
        top.Controls.Add(Field("Process repository (as Custodian reports it)"));
        top.Controls.Add(Row(_lblRepo, _btnCheck));
        top.Controls.Add(Field("Custodian.md from Granite"));
        top.Controls.Add(Row(_txtFile, _btnBrowse));
        top.Controls.Add(_lblFile);
        top.Controls.Add(_chkWindowsAuth);
        var buttons = Row(_btnApply, _btnRecycle);
        buttons.Margin = new Padding(0, 12, 0, 0);
        top.Controls.Add(buttons);
        top.Controls.Add(Field("Log"));
        top.Resize += (_, _) =>
        {
            int w = Math.Max(600, top.ClientSize.Width - top.Padding.Horizontal - 4);
            _lblInstall.MaximumSize = _lblToken.MaximumSize = _lblFile.MaximumSize = new Size(w, 0);
            _lblRepo.MaximumSize = new Size(Math.Max(300, w - 140), 0);
        };

        var outputHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 4, 16, 8) };
        outputHost.Controls.Add(_output);

        Controls.Add(outputHost);
        Controls.Add(_status);
        Controls.Add(top);
        Controls.Add(header);

        SetBusy(false, null);

        _btnReload.Click += async (_, _) => await LoadInstallsAsync();
        _cmbInstall.SelectedIndexChanged += async (_, _) => await LoadTargetAsync();
        _btnCheck.Click += async (_, _) => await RefreshStateAsync();
        _btnBrowse.Click += (_, _) => Browse();
        _btnApply.Click += async (_, _) => await ApplyAsync();
        _btnRecycle.Click += async (_, _) => await RecycleAsync();
        _chkWindowsAuth.CheckedChanged += async (_, _) => await RefreshStateAsync();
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

    // ---- loading ---------------------------------------------------------------

    private async Task LoadInstallsAsync()
    {
        SetBusy(true, "Reading IIS...");
        try
        {
            var scan = await Task.Run(() => GraniteInstallScanner.ScanAsync(CancellationToken.None));
            _installs = scan.Installs.Where(i => i.Get(GraniteAppKind.Custodian) is not null).ToList();
            _cmbInstall.Items.Clear();
            foreach (var i in _installs) _cmbInstall.Items.Add(i);
            if (_installs.Count == 0)
            {
                _lblInstall.Text = scan.Installs.Count == 0
                    ? "No GraniteWMS install found in IIS on this server."
                    : "GraniteWMS is installed, but no Custodian site was found.";
                _lblInstall.ForeColor = Bad;
                return;
            }
        }
        catch (Exception ex)
        {
            _lblInstall.Text = "Couldn't read IIS: " + ex.Message;
            _lblInstall.ForeColor = Bad;
            return;
        }
        finally
        {
            SetBusy(false, null);
        }
        _cmbInstall.SelectedIndex = 0; // triggers LoadTargetAsync
    }

    private async Task LoadTargetAsync()
    {
        if (_cmbInstall.SelectedItem is not GraniteInstall install) return;
        _target = CustodianTarget.For(install);
        if (_target is null) return;
        if (_target.Problem is not null)
        {
            _lblInstall.Text = $"Custodian: site \"{_target.Custodian.SiteName}\", app pool \"{_target.Custodian.AppPool}\". {_target.Problem}";
            _lblInstall.ForeColor = Bad;
        }
        else
        {
            _lblInstall.Text = $"Custodian: site \"{_target.Custodian.SiteName}\", app pool \"{_target.Custodian.AppPool}\", database {_target.Where}" +
                               (_target.UsesSqlLogin ? " (Custodian's own SQL login)" : " (Windows authentication)") + ".";
            _lblInstall.ForeColor = Color.Black;
        }
        await RefreshStateAsync();
    }

    /// <summary>Reads the token row and asks Custodian about the repository. Read-only.</summary>
    private async Task RefreshStateAsync()
    {
        if (_target is null || _busy) return;
        SetBusy(true, "Reading the token and asking Custodian...");
        try
        {
            if (_target.ConnectionString is null)
            {
                _lblToken.Text = "Not read: " + _target.Problem;
                _lblToken.ForeColor = Bad;
            }
            else
            {
                try
                {
                    string conn = _target.ConnectionFor(_chkWindowsAuth.Checked);
                    var rows = await Task.Run(() => CustodianTokenService.ReadTokenAsync(conn, CancellationToken.None));
                    _lblToken.Text = CustodianTokenService.Describe(rows);
                    _lblToken.ForeColor = rows.Any(r => r.HasValue) ? Color.Black : Warn;
                }
                catch (Exception ex)
                {
                    _lblToken.Text = $"Couldn't read it from {_target.Where}: {ex.Message}" +
                                     (_chkWindowsAuth.Checked ? "" : " Try ticking \"Connect with my Windows account\".");
                    _lblToken.ForeColor = Bad;
                }
            }

            if (_target.Custodian.LocalUrl is string url)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                var check = await CustodianRepository.CheckAsync(http, url, CancellationToken.None);
                (_lblRepo.Text, _lblRepo.ForeColor) = check.Health switch
                {
                    RepositoryHealth.Connected => ("Connected.", Good),
                    RepositoryHealth.TokenRejected => ("Token rejected by GitHub: " + check.Message, Bad),
                    RepositoryHealth.Failed => ("Not connected: " + check.Message, Bad),
                    _ => ("Not checked: " + check.Message, Muted)
                };
            }
            else
            {
                _lblRepo.Text = "Custodian has no http or https binding to check.";
                _lblRepo.ForeColor = Muted;
            }
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    // ---- the file --------------------------------------------------------------

    private void Browse()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Custodian.md from Granite",
            Filter = "Custodian token (*.md)|*.md|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        _txtFile.Text = dlg.FileName;
        try
        {
            (_values, _otherKeys) = CustodianTokenService.ReadFile(dlg.FileName);
            _lblFile.Text = $"Token version {_values.Version}, read and checked. Nothing in the file is run as SQL: only the token, key and version are applied." +
                            (_otherKeys.Count > 0 ? $" The file also changes {string.Join(", ", _otherKeys)}; that part isn't applied." : "") +
                            " The file holds a live token, so delete it from this server when you're done.";
            _lblFile.ForeColor = _otherKeys.Count > 0 ? Warn : Good;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _values = null;
            _lblFile.Text = ex.Message;
            _lblFile.ForeColor = Bad;
        }
        SetBusy(false, null);
    }

    // ---- actions ---------------------------------------------------------------

    private async Task ApplyAsync()
    {
        if (_target is null || _values is null) return;
        var answer = MessageBox.Show(this,
            $"Replace the Custodian token in {_target.Where} with version {_values.Version} from {Path.GetFileName(_txtFile.Text)}?\n\n" +
            $"Custodian's app pool \"{_target.Custodian.AppPool}\" is then recycled, so the process catalogue reloads.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        _output.Clear();
        SetBusy(true, "Applying...");
        try
        {
            var service = new CustodianTokenService(Log);
            var target = _target; var values = _values; var other = _otherKeys; bool windows = _chkWindowsAuth.Checked;
            await Task.Run(() => service.ApplyAsync(target, values, other, windows, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log(new LogEntry(LogLevel.Error, ex.Message +
                (ex is Microsoft.Data.SqlClient.SqlException && !_chkWindowsAuth.Checked ? " If Custodian's login can't change settings, tick \"Connect with my Windows account\" and try again." : "")));
        }
        finally
        {
            SetBusy(false, null);
        }
        await RefreshStateAsync();
    }

    private async Task RecycleAsync()
    {
        if (_target is null) return;
        _output.Clear();
        SetBusy(true, "Recycling Custodian...");
        try
        {
            var service = new CustodianTokenService(Log);
            var app = _target.Custodian;
            await Task.Run(() => service.RecycleAndCheckAsync(app, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log(new LogEntry(LogLevel.Error, ex.Message));
        }
        finally
        {
            SetBusy(false, null);
        }
        await RefreshStateAsync();
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        _cmbInstall.Enabled = _btnReload.Enabled = _btnBrowse.Enabled = _chkWindowsAuth.Enabled = !busy;
        _btnCheck.Enabled = !busy && _target is not null;
        _btnRecycle.Enabled = !busy && _target is not null;
        _btnApply.Enabled = !busy && _target?.ConnectionString is not null && _values is not null;
        UseWaitCursor = busy;
        _status.Text = text ?? (_log.Problem is null ? $"Log: {_log.FilePath}" : $"No log file: {_log.Problem}");
    }
}
