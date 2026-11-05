using System.Text;

namespace GraniteCustodianTool.Services;

/// <summary>
/// Appends to C:\ProgramData\Granite Toolkit\Logs\custodian-yyyyMMdd.log
/// (admin-only, see SecureFolders). Records what was done, never the token,
/// the encryption key or a connection string. If the folder can't be
/// secured, there's no file log and the screen says so.
/// </summary>
public sealed class ToolLog
{
    private readonly string? _file;
    public string? Problem { get; }
    public string? FilePath => _file;

    public ToolLog()
    {
        try
        {
            SecureFolders.EnsureAdminOnly(ToolkitPaths.DataRoot);
            SecureFolders.EnsureAdminOnly(ToolkitPaths.Logs);
            _file = Path.Combine(ToolkitPaths.Logs, $"custodian-{DateTime.Now:yyyyMMdd}.log");
        }
        catch (Exception ex)
        {
            Problem = ex.Message;
        }
    }

    public void Write(LogEntry entry)
    {
        if (_file is null) return;
        try
        {
            File.AppendAllText(_file, $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss} {entry.Prefix} {entry.Message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { /* the log never stops the change */ }
    }
}
