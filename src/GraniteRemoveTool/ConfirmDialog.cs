namespace GraniteRemoveTool;

/// <summary>
/// The last question before anything is removed. A Yes/No box is too easy
/// to click through for something this final, so the word REMOVE has to be
/// typed.
/// </summary>
internal static class ConfirmDialog
{
    public const string Word = "REMOVE";

    /// <param name="database">Set when the database is to be dropped too: its name then has to be typed as well.</param>
    public static bool Ask(IWin32Window owner, RemovalPlan plan, bool deleteFolders, DatabaseTarget? database = null)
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
                   "\n\nUsers and scanners on this install will stop working straight away. " +
                   (database is null
                       ? "The database is not touched."
                       : $"The database {database.Where} will be backed up and then DROPPED, with everything in it.") +
                   $"\n\nType {Word} to go ahead:",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            Margin = new Padding(0, 0, 0, 10)
        };
        var box = new TextBox { Width = 200, Margin = new Padding(0, 0, 0, 14) };
        var dbLabel = new Label { Text = $"Type the database's name ({database?.Database}) to drop it too:", AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(0, 0, 0, 6), Visible = database is not null };
        var dbBox = new TextBox { Width = 200, Margin = new Padding(0, 0, 0, 14), Visible = database is not null };
        bool Typed() => string.Equals(box.Text.Trim(), Word, StringComparison.Ordinal)
                        && (database is null || string.Equals(dbBox.Text.Trim(), database.Database, StringComparison.OrdinalIgnoreCase));
        var ok = new Button { Text = "Remove", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK, Margin = new Padding(0, 0, 8, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        box.TextChanged += (_, _) => ok.Enabled = Typed();
        dbBox.TextChanged += (_, _) => ok.Enabled = Typed();

        // Laid out by flow, not by fixed positions, so a long folder path or a larger display scale can't push the box off the form.
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        var page = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(20) };
        page.Controls.Add(text);
        page.Controls.Add(box);
        page.Controls.Add(dbLabel);
        page.Controls.Add(dbBox);
        page.Controls.Add(buttons);
        form.Controls.Add(page);
        form.CancelButton = cancel; // Enter is deliberately not wired to Remove
        form.Shown += (_, _) => box.Focus();
        return form.ShowDialog(owner) == DialogResult.OK && Typed();
    }
}
