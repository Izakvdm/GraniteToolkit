using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GraniteRemoveTool.Services;

/// <summary>What the tool reads from Windows to build a RemovalPlan. Read-only.</summary>
internal static class ServerState
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    /// <summary>
    /// Every Windows service (not drivers) with the command line it starts.
    /// For an NSSM service the program NSSM runs is added too, since NSSM
    /// itself may live outside the install folder.
    /// </summary>
    public static IReadOnlyList<ServiceOnServer> Services()
    {
        var list = new List<ServiceOnServer>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(ServicesKey);
            if (root is null) return list;
            foreach (string name in root.GetSubKeyNames())
            {
                try
                {
                    using var key = root.OpenSubKey(name);
                    if (key?.GetValue("ImagePath") is not string image || image.Length == 0) continue;
                    // 0x10 and 0x20: services that run in a process of their own or a shared one. Everything else is a driver.
                    if (key.GetValue("Type") is not int type || (type & 0x30) == 0) continue;
                    string application = string.Empty;
                    using (var parameters = key.OpenSubKey("Parameters"))
                        if (parameters?.GetValue("Application") is string app) application = app;
                    list.Add(new ServiceOnServer(name, Environment.ExpandEnvironmentVariables(image + (application.Length > 0 ? " " + application : ""))));
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                    // A key this account can't read isn't one of ours.
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // No access to the services list: the plan is built without services, and says what it found.
        }
        return list;
    }

    /// <summary>Folders that are never an install to remove, whatever IIS says is in them.</summary>
    public static IReadOnlyList<string> ProtectedFolders()
    {
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ToolkitPaths.AppFolder,
            ToolkitPaths.DataRoot
        };
        string? users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!string.IsNullOrEmpty(users)) folders.Add(users);
        string systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        folders.Add(Path.Combine(systemDrive, "inetpub"));
        folders.Add(Path.Combine(systemDrive, "inetpub", "wwwroot"));
        return folders.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
    }

    /// <summary>
    /// The BarTender label printing service's own port, read from its
    /// config in the install folder, so its firewall rule goes too. Null
    /// when there is no such service or the port can't be read.
    /// </summary>
    public static int? BarTenderPort(string rootFolder)
    {
        try
        {
            string? config = Directory.EnumerateFiles(rootFolder, "Granite.LabelPrinting.exe.config", SearchOption.AllDirectories).FirstOrDefault();
            if (config is null) return null;
            var m = Regex.Match(File.ReadAllText(config), "key=\"EndPoint\"\\s+value=\"https?://[^:\"]+:(\\d{2,5})/?\"", RegexOptions.IgnoreCase);
            return m.Success && int.TryParse(m.Groups[1].Value, out int port) ? port : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
