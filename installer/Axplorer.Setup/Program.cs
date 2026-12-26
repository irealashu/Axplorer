using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace Axplorer.Setup;

internal static class Program
{
    private const string AppName = "Axplorer";
    private const string AppVersion = "1.0.0";
    private const string Publisher = "Axplorer";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        bool silent = args.Any(a => a.Equals("/silent", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("/S", StringComparison.OrdinalIgnoreCase));
        bool uninstall = args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase) ||
                                       a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));

        if (uninstall)
        {
            return RunUninstall(silent);
        }

        if (silent)
        {
            try
            {
                InstallApp(createDesktopShortcut: true, addContextMenu: true, progress: null);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        Application.Run(new SetupForm());
        return 0;
    }

    internal static string GetInstallDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

    internal static void InstallApp(bool createDesktopShortcut, bool addContextMenu, Action<int, string>? progress)
    {
        progress?.Invoke(5, "Closing any running Axplorer instance...");
        foreach (var proc in Process.GetProcessesByName(AppName))
        {
            try { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); } catch { }
        }

        var installDir = GetInstallDir();
        Directory.CreateDirectory(installDir);

        progress?.Invoke(15, "Extracting Axplorer native Win64 + WinUI 3 files...");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AxplorerPayload.zip")
            ?? throw new InvalidOperationException("Embedded payload AxplorerPayload.zip not found.");

        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            int total = Math.Max(1, archive.Entries.Count);
            int done = 0;
            foreach (var entry in archive.Entries)
            {
                var destPath = Path.Combine(installDir, entry.FullName);
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
                done++;
                if (done % 10 == 0 || done == total)
                {
                    int pct = 15 + (int)(done * 65.0 / total);
                    progress?.Invoke(pct, $"Installing files ({done}/{total})...");
                }
            }
        }

        var exePath = Path.Combine(installDir, "Axplorer.exe");
        var iconPath = Path.Combine(installDir, "Assets", "axplorer.ico");
        if (!File.Exists(iconPath)) iconPath = exePath;

        // Copy this setup executable as Uninstaller inside installDir
        progress?.Invoke(84, "Creating uninstaller...");
        var currentExe = Environment.ProcessPath;
        var uninstallExe = Path.Combine(installDir, "Uninstall-Axplorer.exe");
        if (!string.IsNullOrEmpty(currentExe) && File.Exists(currentExe) &&
            !string.Equals(currentExe, uninstallExe, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(currentExe, uninstallExe, overwrite: true);
        }

        // Start Menu Shortcut
        progress?.Invoke(88, "Creating Start Menu & Desktop shortcuts...");
        var startMenuDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        CreateShortcut(Path.Combine(startMenuDir, $"{AppName}.lnk"), exePath, installDir, iconPath, "Axplorer — Native Windows 11 Explorer (Axil + WinUI 3)");

        if (createDesktopShortcut)
        {
            var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcut(Path.Combine(desktopDir, $"{AppName}.lnk"), exePath, installDir, iconPath, "Axplorer — Native Windows 11 Explorer");
        }

        // App Paths (Win+R -> axplorer)
        progress?.Invoke(92, "Registering Windows App Paths & Installed Apps...");
        using (var appPathKey = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\axplorer.exe"))
        {
            appPathKey.SetValue("", exePath);
            appPathKey.SetValue("Path", installDir);
        }

        // Windows Settings -> Apps -> Installed apps entry
        long totalKb = Directory.GetFiles(installDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024;
        using (var uninstKey = Registry.CurrentUser.CreateSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{AppName}"))
        {
            uninstKey.SetValue("DisplayName", AppName);
            uninstKey.SetValue("DisplayVersion", AppVersion);
            uninstKey.SetValue("Publisher", Publisher);
            uninstKey.SetValue("DisplayIcon", iconPath);
            uninstKey.SetValue("InstallLocation", installDir);
            uninstKey.SetValue("UninstallString", $"\"{uninstallExe}\" /uninstall");
            uninstKey.SetValue("QuietUninstallString", $"\"{uninstallExe}\" /uninstall /silent");
            uninstKey.SetValue("EstimatedSize", (int)totalKb, RegistryValueKind.DWord);
            uninstKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninstKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        // Optional Windows Explorer Context Menu ("Open in Axplorer")
        if (addContextMenu)
        {
            progress?.Invoke(96, "Adding 'Open in Axplorer' folder context menu...");
            RegisterContextMenu(@"Software\Classes\Directory\shell\Axplorer", exePath, iconPath, "\"%1\"");
            RegisterContextMenu(@"Software\Classes\Directory\Background\shell\Axplorer", exePath, iconPath, "\"%V\"");
        }

        progress?.Invoke(100, "Axplorer installed successfully!");
    }

    private static void RegisterContextMenu(string keyPath, string exePath, string iconPath, string argTemplate)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        key.SetValue("", "Open in Axplorer");
        key.SetValue("Icon", iconPath);
        using var cmd = key.CreateSubKey("command");
        cmd.SetValue("", $"\"{exePath}\" {argTemplate}");
    }

    internal static int RunUninstall(bool silent)
    {
        if (!silent)
        {
            var res = MessageBox.Show(
                "Are you sure you want to uninstall Axplorer?",
                "Uninstall Axplorer",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (res != DialogResult.Yes) return 0;
        }

        foreach (var proc in Process.GetProcessesByName(AppName))
        {
            try { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); } catch { }
        }

        var startShortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), $"{AppName}.lnk");
        var desktopShortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk");
        TryDelete(startShortcut);
        TryDelete(desktopShortcut);

        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{AppName}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\App Paths\axplorer.exe", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Directory\shell\Axplorer", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Directory\Background\shell\Axplorer", throwOnMissingSubKey: false);

        var installDir = GetInstallDir();
        if (Directory.Exists(installDir))
        {
            // Deferred cleanup so Uninstall-Axplorer.exe can delete its own directory after exit
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C ping 127.0.0.1 -n 3 > nul & rmdir /S /Q \"{installDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }

        if (!silent)
            MessageBox.Show("Axplorer has been uninstalled.", "Uninstall Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);

        return 0;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.IconLocation = iconPath;
        shortcut.Description = description;
        shortcut.Save();
    }
}

internal sealed class SetupForm : Form
{
    private readonly ProgressBar _progressBar;
    private readonly Label _statusLabel;
    private readonly CheckBox _chkDesktop;
    private readonly CheckBox _chkContext;
    private readonly CheckBox _chkLaunch;
    private readonly Button _btnInstall;

    public SetupForm()
    {
        Text = "Axplorer Setup";
        if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        }
        Width = 500;
        Height = 320;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 24, 28);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        var title = new Label
        {
            Text = "Install Axplorer",
            Font = new Font("Segoe UI Semibold", 17f),
            ForeColor = Color.White,
            Location = new Point(26, 20),
            AutoSize = true
        };

        var subtitle = new Label
        {
            Text = Program.GetInstallDir(),
            ForeColor = Color.FromArgb(160, 170, 185),
            Location = new Point(28, 60),
            Size = new Size(430, 24)
        };

        _chkDesktop = new CheckBox
        {
            Text = "Create a Desktop shortcut",
            Checked = true,
            ForeColor = Color.White,
            Location = new Point(28, 108),
            AutoSize = true
        };

        _chkContext = new CheckBox
        {
            Text = "Add \"Open in Axplorer\" to folder right-click menu",
            Checked = true,
            ForeColor = Color.White,
            Location = new Point(28, 136),
            AutoSize = true
        };

        _chkLaunch = new CheckBox
        {
            Text = "Launch Axplorer after installation",
            Checked = true,
            ForeColor = Color.White,
            Location = new Point(28, 164),
            AutoSize = true
        };

        _progressBar = new ProgressBar
        {
            Location = new Point(28, 200),
            Size = new Size(430, 18),
            Maximum = 100
        };

        _statusLabel = new Label
        {
            Text = "Ready to install.",
            ForeColor = Color.FromArgb(148, 163, 184),
            Location = new Point(28, 224),
            Size = new Size(300, 22)
        };

        _btnInstall = new Button
        {
            Text = "Install",
            BackColor = Color.FromArgb(56, 189, 248),
            ForeColor = Color.FromArgb(15, 23, 42),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI Semibold", 9.5f),
            Location = new Point(358, 228),
            Size = new Size(100, 34)
        };
        _btnInstall.FlatAppearance.BorderSize = 0;
        _btnInstall.Click += BtnInstall_Click;

        Controls.AddRange([title, subtitle, _chkDesktop, _chkContext, _chkLaunch, _progressBar, _statusLabel, _btnInstall]);
    }

    private async void BtnInstall_Click(object? sender, EventArgs e)
    {
        _btnInstall.Enabled = false;
        _chkDesktop.Enabled = false;
        _chkContext.Enabled = false;
        _chkLaunch.Enabled = false;

        try
        {
            await Task.Run(() => Program.InstallApp(
                _chkDesktop.Checked,
                _chkContext.Checked,
                (pct, msg) => BeginInvoke(() =>
                {
                    _progressBar.Value = Math.Clamp(pct, 0, 100);
                    _statusLabel.Text = msg;
                })));

            if (_chkLaunch.Checked)
            {
                var exe = Path.Combine(Program.GetInstallDir(), "Axplorer.exe");
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
            }
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Installation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _btnInstall.Enabled = true;
        }
    }
}
