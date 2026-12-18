using System.Diagnostics;

namespace MiniMilitiaController;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--test-frames", string frames, string output, ..])
        {
            double fps = args.Length > 3 && double.TryParse(args[3], System.Globalization.CultureInfo.InvariantCulture,
                out double rate) ? rate : 30;
            int from = args.Length > 5 && int.TryParse(args[4], out int a) ? a : -1;
            int to = args.Length > 5 && int.TryParse(args[5], out int b) ? b : -1;
            FrameTest.Run(frames, output, fps, from, to);
            return;
        }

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

        // scrcpy v4.1 unzipped into the user's Downloads folder, or the original install location.
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "scrcpy-win64-v4.1"),
            @"C:\Data\Tools\scrcpy-win64-v4.1\scrcpy-win64-v4.1",
        ];
        return candidates.FirstOrDefault(IsScrcpyDirectory);
    }

    public static bool IsScrcpyDirectory(string? directory) =>
        directory is not null && File.Exists(Path.Combine(directory, "scrcpy-server")) &&
        File.Exists(Path.Combine(directory, "avcodec-62.dll")) &&
        File.Exists(Path.Combine(directory, "avutil-60.dll"));
}
