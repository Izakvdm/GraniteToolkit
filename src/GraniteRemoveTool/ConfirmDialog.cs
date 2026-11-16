namespace GraniteRemoveTool;

/// <summary>
/// The last question before anything is removed. A Yes/No box is too easy
/// to click through for something this final, so the word REMOVE has to be
/// typed.
/// </summary>
internal static class ConfirmDialog
{
    public const string Word = "REMOVE";

    public static bool Ask(IWin32Window owner, RemovalPlan plan, bool deleteFolders)
    {
        using var form = new Form
        {
            Text = "Remove this GraniteWMS install",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Font = new Font("Segoe UI", 9.5F),
            AutoScaleMode = AutoScaleMode.Dpi
        };

        string what = $"{plan.Sites.Count} IIS site{(plan.Sites.Count == 1 ? "" : "s")}" +
                      (plan.Services.Count > 0 ? $" and {plan.Services.Count} Windows service{(plan.Services.Count == 1 ? "" : "s")}" : "");
        var text = new Label
        {
            Text = $"This removes {what} in\n{plan.RootFolder}\n\n" +
                   (deleteFolders
                       ? "The folder will be DELETED permanently. There is no backup and no undo."
                       : "The folder is renamed and kept as a backup.") +
                   "\n\nUsers and scanners on this install will stop working straight away. The database is not touched." +
                   $"\n\nType {Word} to go ahead:",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            Margin = new Padding(0, 0, 0, 10)
        };
        var box = new TextBox { Width = 200, Margin = new Padding(0, 0, 0, 14) };
        var ok = new Button { Text = "Remove", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK, Margin = new Padding(0, 0, 8, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        box.TextChanged += (_, _) => ok.Enabled = string.Equals(box.Text.Trim(), Word, StringComparison.Ordinal);

        // Laid out by flow, not by fixed positions, so a long folder path or a larger display scale can't push the box off the form.
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        var page = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(20) };
        page.Controls.Add(text);
        page.Controls.Add(box);
        page.Controls.Add(buttons);
        form.Controls.Add(page);
        form.CancelButton = cancel; // Enter is deliberately not wired to Remove
        form.Shown += (_, _) => box.Focus();
        return form.ShowDialog(owner) == DialogResult.OK && string.Equals(box.Text.Trim(), Word, StringComparison.Ordinal);
    }
}
