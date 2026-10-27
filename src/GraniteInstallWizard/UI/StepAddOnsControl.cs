using GraniteInstallWizard.Core;
using GraniteInstallWizard.Models;

namespace GraniteInstallWizard.UI;

/// <summary>
/// Step 4 (v0.8.0): the add-ons beyond the core stack. The Scheduler and
/// the ZPL label printing app become IIS sites on the Websites step; the
/// BarTender build and Telemetry are Windows services set up here.
/// Everything is on by default (Izak, 2026-10-27).
/// </summary>
public sealed class StepAddOnsControl : WizardStepControl
{
    private readonly CheckBox _chkScheduler = new() { Text = "Granite Scheduler (IIS site)", AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly Label _lblScheduler = new() { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(18, 2, 0, 8) };

    private readonly RadioButton _rdoZpl = new() { Text = "ZPL (IIS site, prints ZPL straight to the printers)", AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly RadioButton _rdoBarTender = new() { Text = "BarTender (Windows service; BarTender must be installed and licensed on this server)", AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly RadioButton _rdoNone = new() { Text = "No label printing", AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly ComboBox _cmbBarTender = new() { Width = 140, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(0, 3, 12, 3) };
    private readonly NumericUpDown _numBarTenderPort = new() { Minimum = 1024, Maximum = 49151, Width = 90, Margin = new Padding(0, 3, 12, 3) };
    private readonly Label _lblLabels = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(660, 0), Margin = new Padding(18, 4, 0, 8) };

    private readonly CheckBox _chkTelemetry = new() { Text = "Telemetry: Elasticsearch, Jaeger collector and Jaeger UI (Windows services, about 830 MB)", AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
    private readonly TextBox _txtMemory = new() { Width = 70, Margin = new Padding(0, 3, 12, 3) };
    private readonly NumericUpDown _numEsPort = new() { Minimum = 1024, Maximum = 49151, Width = 80, Margin = new Padding(0, 3, 12, 3) };
    private readonly NumericUpDown _numCollectorPort = new() { Minimum = 1024, Maximum = 49151, Width = 80, Margin = new Padding(0, 3, 12, 3) };
    private readonly NumericUpDown _numUiPort = new() { Minimum = 1024, Maximum = 49151, Width = 80, Margin = new Padding(0, 3, 12, 3) };
    private readonly Label _lblTelemetry = new() { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(660, 0), Margin = new Padding(18, 4, 0, 8) };
    private readonly TableLayoutPanel _telemetryGrid = new() { AutoSize = true, ColumnCount = 4, Margin = new Padding(18, 4, 0, 0) };
    private readonly FlowLayoutPanel _barTenderRow;

    private IReadOnlyList<string> _versions = Array.Empty<string>();

    public override string StepTitle => "Step 4 of 7: Add-ons";

    public StepAddOnsControl()
    {
        var page = MakePage();
        page.Controls.Add(MakeHeading(StepTitle));
        page.Controls.Add(MakeHint("Optional parts of Granite beyond Web Desktop, Business API, Custodian and Process App. Untick anything this client doesn't use."));

        page.Controls.Add(MakeFieldLabel("Scheduler"));
        page.Controls.Add(_chkScheduler);
        page.Controls.Add(_lblScheduler);

        page.Controls.Add(MakeFieldLabel("Label printing"));
        page.Controls.Add(_rdoZpl);
        page.Controls.Add(_rdoBarTender);
        _barTenderRow = MakeRow(MakeInline("BarTender version:"), _cmbBarTender, MakeInline("HTTP port:"), _numBarTenderPort);
        _barTenderRow.Margin = new Padding(18, 2, 0, 0);
        page.Controls.Add(_barTenderRow);
        page.Controls.Add(_rdoNone);
        page.Controls.Add(_lblLabels);

        page.Controls.Add(MakeFieldLabel("Telemetry"));
        page.Controls.Add(_chkTelemetry);
        _telemetryGrid.Controls.Add(MakeInline("Elasticsearch memory:"), 0, 0);
        _telemetryGrid.Controls.Add(_txtMemory, 1, 0);
        _telemetryGrid.Controls.Add(MakeInline("Elasticsearch port:"), 2, 0);
        _telemetryGrid.Controls.Add(_numEsPort, 3, 0);
        _telemetryGrid.Controls.Add(MakeInline("Collector (OTLP) port:"), 0, 1);
        _telemetryGrid.Controls.Add(_numCollectorPort, 1, 1);
        _telemetryGrid.Controls.Add(MakeInline("Jaeger UI port:"), 2, 1);
        _telemetryGrid.Controls.Add(_numUiPort, 3, 1);
        page.Controls.Add(_telemetryGrid);
        page.Controls.Add(_lblTelemetry);
        page.Controls.Add(MakeHint(
            "Telemetry listens on this server only (127.0.0.1): the Jaeger UI has no sign-in, so open it on the server itself, " +
            "e.g. over Remote Desktop. Every Granite app is pointed at the collector. Leave the collector on 4317 unless " +
            "something else needs that port."));

        Controls.Add(page);

        _rdoZpl.CheckedChanged += (_, _) => RefreshEnabled();
        _rdoBarTender.CheckedChanged += (_, _) => RefreshEnabled();
        _rdoNone.CheckedChanged += (_, _) => RefreshEnabled();
        _chkTelemetry.CheckedChanged += (_, _) => RefreshEnabled();
    }

    private static Label MakeInline(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 7, 6, 0) };

    private void RefreshEnabled()
    {
        _barTenderRow.Enabled = _rdoBarTender.Checked && _versions.Count > 0;
        _telemetryGrid.Enabled = _chkTelemetry.Checked;
    }

    public override void OnEnter(InstallContext context)
    {
        string release = context.ReleaseFolder;
        bool hasScheduler = ReleaseLayout.DirectoryExists(release, GraniteComponent.Get(GraniteComponent.Scheduler).ReleaseFolder);
        bool hasZpl = ReleaseLayout.DirectoryExists(release, GraniteComponent.Get(GraniteComponent.LabelPrinting).ReleaseFolder);
        _versions = AddOnServices.BarTenderVersions(release);
        bool hasTelemetry = ReleaseLayout.DirectoryExists(release, AddOnServices.TelemetryReleaseFolder);

        _chkScheduler.Enabled = hasScheduler;
        _chkScheduler.Checked = hasScheduler && context.InstallScheduler;
        _lblScheduler.Text = hasScheduler
            ? $"Runs Granite's scheduled jobs. Gets an HTTPS site on the Websites step (default port {GraniteComponent.Get(GraniteComponent.Scheduler).DefaultPort})."
            : "Not in this release.";

        _rdoZpl.Enabled = hasZpl;
        _rdoBarTender.Enabled = _versions.Count > 0;
        _cmbBarTender.Items.Clear();
        foreach (string v in _versions) _cmbBarTender.Items.Add(v);
        string chosen = context.BarTenderVersion.Length > 0 && _versions.Contains(context.BarTenderVersion) ? context.BarTenderVersion : _versions.LastOrDefault() ?? "";
        if (chosen.Length > 0) _cmbBarTender.SelectedItem = chosen;
        _numBarTenderPort.Value = Math.Clamp(context.BarTenderPort, 1024, 49151);

        var provider = context.LabelPrinting;
        if (provider == LabelPrintingProvider.Zpl && !hasZpl) provider = _versions.Count > 0 ? LabelPrintingProvider.BarTender : LabelPrintingProvider.None;
        if (provider == LabelPrintingProvider.BarTender && _versions.Count == 0) provider = hasZpl ? LabelPrintingProvider.Zpl : LabelPrintingProvider.None;
        _rdoZpl.Checked = provider == LabelPrintingProvider.Zpl;
        _rdoBarTender.Checked = provider == LabelPrintingProvider.BarTender;
        _rdoNone.Checked = provider == LabelPrintingProvider.None;
        _lblLabels.Text =
            $"Either build reads label files from {context.LabelFolder} and Web Desktop and Process App are pointed at it. " +
            (hasZpl ? "" : "ZPL isn't in this release. ") +
            (_versions.Count > 0 ? "Pick the BarTender build that matches the BarTender version installed here. The BarTender service is plain HTTP (it isn't an IIS site), so it gets its own port." : "BarTender isn't in this release.");

        _chkTelemetry.Enabled = hasTelemetry;
        _chkTelemetry.Checked = hasTelemetry && context.InstallTelemetry;
        _txtMemory.Text = context.ElasticsearchMemory;
        _numEsPort.Value = Math.Clamp(context.ElasticsearchPort, 1024, 49151);
        _numCollectorPort.Value = Math.Clamp(context.CollectorPort, 1024, 49151);
        _numUiPort.Value = Math.Clamp(context.JaegerUiPort, 1024, 49151);
        _lblTelemetry.Text = hasTelemetry
            ? "Elasticsearch stores the traces; give it 1g on a typical server, more on a busy one (it needs that much free RAM)."
            : "Not in this release.";
        RefreshEnabled();
    }

    public override void OnLeave(InstallContext context)
    {
        context.InstallScheduler = _chkScheduler.Enabled && _chkScheduler.Checked;
        context.LabelPrinting = _rdoZpl.Checked ? LabelPrintingProvider.Zpl
            : _rdoBarTender.Checked ? LabelPrintingProvider.BarTender
            : LabelPrintingProvider.None;
        context.BarTenderVersion = _cmbBarTender.SelectedItem as string ?? string.Empty;
        context.BarTenderPort = (int)_numBarTenderPort.Value;
        context.InstallTelemetry = _chkTelemetry.Enabled && _chkTelemetry.Checked;
        context.ElasticsearchMemory = _txtMemory.Text.Trim().ToLowerInvariant();
        context.ElasticsearchPort = (int)_numEsPort.Value;
        context.CollectorPort = (int)_numCollectorPort.Value;
        context.JaegerUiPort = (int)_numUiPort.Value;
        // The Label Printing site row on the Websites step follows the ZPL choice.
        context.Sites[GraniteComponent.LabelPrinting].Enabled = context.LabelPrinting == LabelPrintingProvider.Zpl;
    }

    public override bool ValidateStep(InstallContext context, out string error)
    {
        error = string.Empty;
        if (_rdoBarTender.Checked && _cmbBarTender.SelectedItem is null) { error = "Pick the BarTender version installed on this server."; return false; }
        if (_chkTelemetry.Checked)
        {
            if (!AddOnServices.IsValidHeap(_txtMemory.Text.Trim())) { error = "Elasticsearch memory must be a size like 1g or 512m (256m to 31g)."; return false; }
            var ports = new[] { _numEsPort.Value, _numCollectorPort.Value, _numUiPort.Value };
            if (ports.Distinct().Count() != ports.Length) { error = "Elasticsearch, the collector and the Jaeger UI each need their own port."; return false; }
        }
        return true;
    }
}
