using GraniteInstallWizard.Core;
using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.UI;

public sealed class Step2PrerequisitesControl : WizardStepControl
{
    private readonly ListView _list = new()
    {
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        Width = 660,
        Height = 150
    };
    private readonly Button _btnCheck = MakeButton("Check again", 110, new Padding(0, 8, 8, 0));
    private readonly Label _lblStatus = new() { AutoSize = true, Margin = new Padding(0, 14, 0, 0) };

    private readonly CheckBox _chkIis = new() { Text = "Install missing IIS features", AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
    private readonly CheckBox _chkRewrite = new() { Text = "Install the IIS URL Rewrite module (Web Desktop needs it)", AutoSize = true };
    private readonly CheckBox _chkNet8 = new() { Text = "Install the ASP.NET Core 8 Hosting Bundle (all four apps run on .NET 8)", AutoSize = true };
    private readonly CheckBox _chkNet6 = new() { Text = "Also install the ASP.NET Core 6 Hosting Bundle (optional; not used by the core stack)", AutoSize = true };

    private readonly Label _lblInstallers = new() { AutoSize = true, MaximumSize = new Size(660, 0), Margin = new Padding(0, 10, 0, 0) };
    private readonly Button _btnDownload = MakeButton("Download from Microsoft", 180, new Padding(0, 6, 8, 0));
    private readonly Label _lblDownload = new() { AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 12, 0, 0) };

    private IReadOnlyList<PrereqStatus>? _status;
    private InstallContext? _context;
    private bool _checking;
    private bool _downloading;

    public override string StepTitle => "Step 2 of 7: Prerequisites";

    public Step2PrerequisitesControl()
    {
        _list.Columns.Add("Component", 210);
        _list.Columns.Add("Status", 80);
        _list.Columns.Add("Detail", 360);

        var page = MakePage();
        page.Controls.Add(MakeHeading(StepTitle));
        page.Controls.Add(MakeHint(
            "What this server already has. Anything missing is installed during Step 7 from the release's own " +
            "GraniteScaffold\\Prerequisites folder, so the server doesn't need internet access. If the release left an installer " +
            "out, \"Download from Microsoft\" fetches the Hosting Bundle (needs internet) and keeps it only once its Microsoft " +
            "checksum and signature both check out."));
        page.Controls.Add(_list);
        page.Controls.Add(MakeRow(_btnCheck, _lblStatus));
        page.Controls.Add(_chkIis);
        page.Controls.Add(_chkRewrite);
        page.Controls.Add(_chkNet8);
        page.Controls.Add(_chkNet6);
        page.Controls.Add(_lblInstallers);
        page.Controls.Add(MakeRow(_btnDownload, _lblDownload));
        page.Controls.Add(MakeHint(
            "Installing the Hosting Bundle restarts IIS so it picks up the new module and PATH (Process App starts " +
            "through \"dotnet\" and fails until IIS sees it). Windows may also ask for a server restart; Step 7 says so if it does."));
        Controls.Add(page);

        _btnCheck.Click += async (_, _) => await RefreshAsync();
        _btnDownload.Click += async (_, _) => await DownloadAsync();
        _btnDownload.Visible = false;
        foreach (var chk in new[] { _chkIis, _chkRewrite, _chkNet8, _chkNet6 })
            chk.CheckedChanged += (_, _) => UpdateInstallers();
    }

    /// <summary>A prerequisite that will be installed in Step 7: missing, and its option ticked.</summary>
    private bool WillInstall(PrereqStatus s) => !s.Installed && s.Id switch
    {
        PrereqId.UrlRewrite => _chkRewrite.Checked,
        PrereqId.DotNet8Hosting => _chkNet8.Checked,
        PrereqId.DotNet6Hosting => _chkNet6.Checked,
        _ => false // IIS features come from Windows itself, no installer file
    };

    /// <summary>The installers Step 7 will need and that neither the release nor the cache has.</summary>
    private List<PrereqStatus> MissingInstallers() =>
        _status is null || _context is null
            ? new List<PrereqStatus>()
            : _status.Where(s => WillInstall(s) && PrerequisiteService.FindInstaller(_context, s.Id) is null).ToList();

    /// <summary>Says where each needed installer will come from, and offers the download when one is missing.</summary>
    private void UpdateInstallers()
    {
        if (_status is null || _context is null) { _lblInstallers.Text = ""; _btnDownload.Visible = false; return; }
        var lines = new List<string>();
        foreach (var s in _status.Where(WillInstall))
        {
            string? path = PrerequisiteService.FindInstaller(_context, s.Id);
            lines.Add(path is null
                ? $"{s.Name}: installer NOT in this release" + (PrerequisiteService.HostingMajor(s.Id) is null
                    ? $" (copy {PrerequisiteService.InstallerLocation(s.Id).Pattern} into {Path.Combine(PrerequisiteService.CacheRoot, PrerequisiteService.InstallerLocation(s.Id).Sub)})"
                    : "")
                : $"{s.Name}: {Path.GetFileName(path)}" + (path.StartsWith(PrerequisiteService.CacheRoot, StringComparison.OrdinalIgnoreCase) ? " (from the wizard's Prerequisites folder)" : " (from the release)"));
        }
        var missing = MissingInstallers();
        _lblInstallers.Text = lines.Count == 0 ? "" : "Installers for Step 7:" + Environment.NewLine + string.Join(Environment.NewLine, lines);
        _lblInstallers.ForeColor = missing.Count == 0 ? Color.DimGray : Color.Firebrick;
        _btnDownload.Visible = missing.Any(m => PrerequisiteService.HostingMajor(m.Id) is not null) || _downloading;
        _btnDownload.Enabled = !_downloading;
    }

    private async Task DownloadAsync()
    {
        if (_downloading || _context is null) return;
        var wanted = MissingInstallers().Where(m => PrerequisiteService.HostingMajor(m.Id) is not null).ToList();
        if (wanted.Count == 0) { UpdateInstallers(); return; }

        _downloading = true;
        _btnDownload.Enabled = false;
        _btnCheck.Enabled = false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            foreach (var item in wanted)
            {
                int major = PrerequisiteService.HostingMajor(item.Id)!.Value;
                ShowResult(_lblDownload, $"Asking Microsoft for the current .NET {major} Hosting Bundle...", Color.DimGray);
                var release = await HostingBundleDownloader.GetLatestAsync(http, major, CancellationToken.None);
                string describe = DotNetReleaseMetadata.Describe(release, DateOnly.FromDateTime(DateTime.Today));
                string folder = PrerequisiteService.PrepareCacheFolder(item.Id);
                var progress = new Progress<int>(p => ShowResult(_lblDownload, $"Downloading {release.FileName}: {p}%", Color.DimGray));
                string path = await HostingBundleDownloader.DownloadAsync(http, release, folder, progress, CancellationToken.None);
                ShowResult(_lblDownload, $"{describe}. Checksum and Microsoft signature verified: {Path.GetFileName(path)}.", Color.SeaGreen);
            }
        }
        catch (Exception ex)
        {
            string reason = ex is HttpRequestException or TaskCanceledException
                ? $"Couldn't reach Microsoft ({ex.Message}). This server may have no internet access: download the Hosting Bundle on another PC and copy it into {Path.Combine(PrerequisiteService.CacheRoot, ".NET")}."
                : ex.Message;
            ShowResult(_lblDownload, "Download failed: " + reason, Color.Firebrick);
        }
        finally
        {
            _downloading = false;
            _btnCheck.Enabled = !_checking;
            UpdateInstallers();
        }
    }

    private async Task RefreshAsync()
    {
        if (_checking) return;
        _checking = true;
        _btnCheck.Enabled = false;
        ShowResult(_lblStatus, "Checking (DISM can take up to a minute)...", Color.DimGray);
        try
        {
            _status = await new PrerequisiteService(_ => { }).CheckAsync(CancellationToken.None);
            _list.Items.Clear();
            foreach (var s in _status)
            {
                string state = s.Installed ? "OK" : s.Required ? "Missing" : "Optional";
                var item = new ListViewItem(new[] { s.Name, state, s.Detail })
                {
                    ForeColor = s.Installed ? Color.SeaGreen : s.Required ? Color.Firebrick : Color.DimGray
                };
                _list.Items.Add(item);
            }
            int missing = _status.Count(s => s.Required && !s.Installed);
            ShowResult(_lblStatus, missing == 0 ? "Everything the core stack needs is already installed." : $"{missing} missing; installed during Step 7.",
                missing == 0 ? Color.SeaGreen : Color.DarkOrange);
            UpdateInstallers();
        }
        catch (Exception ex)
        {
            ShowResult(_lblStatus, $"Check failed: {ex.Message}", Color.Firebrick);
        }
        finally
        {
            _btnCheck.Enabled = true;
            _checking = false;
        }
    }

    public override void OnEnter(InstallContext context)
    {
        _context = context;
        _chkIis.Checked = context.InstallIisFeatures;
        _chkRewrite.Checked = context.InstallUrlRewrite;
        _chkNet8.Checked = context.InstallDotNet8Hosting;
        _chkNet6.Checked = context.InstallDotNet6Hosting;
        if (_status is null) _ = RefreshAsync();
        else UpdateInstallers();
    }

    public override void OnLeave(InstallContext context)
    {
        context.InstallIisFeatures = _chkIis.Checked;
        context.InstallUrlRewrite = _chkRewrite.Checked;
        context.InstallDotNet8Hosting = _chkNet8.Checked;
        context.InstallDotNet6Hosting = _chkNet6.Checked;
    }

    public override bool ValidateStep(InstallContext context, out string error)
    {
        if (_status is not null)
        {
            var blocked = new List<string>();
            foreach (var s in _status.Where(s => s.Required && !s.Installed))
            {
                bool willInstall = s.Id switch
                {
                    PrereqId.IisFeatures => _chkIis.Checked,
                    PrereqId.UrlRewrite => _chkRewrite.Checked,
                    PrereqId.DotNet8Hosting => _chkNet8.Checked,
                    _ => true
                };
                if (!willInstall) blocked.Add(s.Name);
            }
            if (blocked.Count > 0)
            {
                error = "These are missing and the core stack needs them, so leave their install options ticked: " + string.Join(", ", blocked) + ".";
                return false;
            }
            if (_downloading)
            {
                error = "Wait for the download to finish.";
                return false;
            }
            var noInstaller = MissingInstallers();
            if (noInstaller.Count > 0)
            {
                error = "This release has no installer for: " + string.Join(", ", noInstaller.Select(s => s.Name)) + ". " +
                        (noInstaller.Any(s => PrerequisiteService.HostingMajor(s.Id) is not null)
                            ? "Click \"Download from Microsoft\", or copy the installer into " + PrerequisiteService.CacheRoot + "."
                            : "Copy the installer into " + PrerequisiteService.CacheRoot + ".");
                return false;
            }
        }
        error = string.Empty;
        return true;
    }
}
