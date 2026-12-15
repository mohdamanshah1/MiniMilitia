using System.Diagnostics;

namespace MiniMilitiaController;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using Mutex session = new(true, @"Local\MiniMilitiaController.Desktop", out bool first);
        if (!first)
        {
            MessageBox.Show("Mini Militia Controller is already open.", "Mini Militia Controller");
            return;
        }

        string? monitorFile = args is ["--monitor", string path] ? Path.GetFullPath(path) : null;
        Application.Run(new MainForm(FindScrcpy(), monitorFile));
    }

    private static string? FindScrcpy()
    {
        foreach (Process process in Process.GetProcessesByName("scrcpy"))
        {
            using (process)
            {
                try
                {
                    string? directory = Path.GetDirectoryName(process.MainModule?.FileName);
                    if (IsScrcpyDirectory(directory))
                        return directory;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }

        const string installedDirectory = @"C:\Data\Tools\scrcpy-win64-v4.1\scrcpy-win64-v4.1";
        return IsScrcpyDirectory(installedDirectory) ? installedDirectory : null;
    }

    public static bool IsScrcpyDirectory(string? directory) =>
        directory is not null && File.Exists(Path.Combine(directory, "scrcpy-server")) &&
        File.Exists(Path.Combine(directory, "avcodec-62.dll")) &&
        File.Exists(Path.Combine(directory, "avutil-60.dll"));
}
