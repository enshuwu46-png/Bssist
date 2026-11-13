using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Bssist.Installer;

public partial class InstallerWindow : Window
{
    private const string AppName = "Bssist";
    private const string AppVersion = "1.2.0";
    private const string AppPublisher = "Eric_Wu";
    private const string UninstallRegKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Bssist";

    private string _installedExePath = "";
    private readonly bool _isUninstallMode;

    public InstallerWindow()
    {
        InitializeComponent();
        SourceInitialized += OnWindowSourceInitialized;

        string localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            AppName);
        InstallPathBox.Text = localPrograms;

        string[] args = Environment.GetCommandLineArgs();
        _isUninstallMode = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));

        if (_isUninstallMode)
        {
            Title = "Bssist 卸载程序";
            HeaderTitleText.Text = "Bssist 卸载向导";
            Loaded += async (_, _) => await RunUninstallAsync();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetModuleHandleA(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    private static bool IsRunningUnderWine()
    {
        try
        {
            IntPtr ntdll = GetModuleHandleA("ntdll.dll");
            if (ntdll != IntPtr.Zero && GetProcAddress(ntdll, "wine_get_version") != IntPtr.Zero)
                return true;
        }
        catch { }
        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINEPREFIX")) ||
               !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CX_BOTTLE"));
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        if (IsRunningUnderWine()) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int darkMode = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int));
            int backdropType = 3;
            _ = DwmSetWindowAttribute(hwnd, 38, ref backdropType, sizeof(int));
        }
        catch { }
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new OpenFolderDialog
            {
                Title = "选择 Bssist 安装目录"
            };
            if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            {
                string selected = dlg.FolderName.Trim();
                if (!selected.EndsWith(AppName, StringComparison.OrdinalIgnoreCase))
                {
                    selected = Path.Combine(selected, AppName);
                }
                InstallPathBox.Text = selected;
            }
        }
        catch (Exception ex)
        {
            ConfigErrorText.Text = $"打开文件夹选择器失败，可直接手动输入路径（{ex.Message}）";
        }
    }

    private async void StartInstallBtn_Click(object sender, RoutedEventArgs e)
    {
        string targetDir = InstallPathBox.Text.Trim();
        if (string.IsNullOrEmpty(targetDir))
        {
            ConfigErrorText.Text = "请选择有效的安装路径";
            return;
        }

        bool createDesktop = DesktopShortcutCheck.IsChecked == true;
        bool createStartMenu = StartMenuShortcutCheck.IsChecked == true;
        bool registerUninstall = RegisterUninstallCheck.IsChecked == true;

        ConfigPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;

        try
        {
            await Task.Run(async () =>
            {
                KillRunningBssistProcesses();
                Directory.CreateDirectory(targetDir);

                string targetExe = Path.Combine(targetDir, "Bssist.exe");
                _installedExePath = targetExe;

                await ExtractZipPayloadAsync(targetDir, pct =>
                {
                    Dispatcher.InvokeAsync(() =>
                    {
                        InstallProgressBar.Value = pct;
                        ProgressPercentText.Text = $"{pct:F0}%";
                    });
                });

                // Copy current installer as Uninstall.exe for clean removal
                string uninstallerPath = Path.Combine(targetDir, "Uninstall.exe");
                if (Environment.ProcessPath is { } selfPath && File.Exists(selfPath))
                {
                    try
                    {
                        if (!string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(selfPath, uninstallerPath, overwrite: true);
                        }
                    }
                    catch { }
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    ProgressStageText.Text = "正在配置系统快捷方式与注册表...";
                    InstallProgressBar.Value = 96;
                    ProgressPercentText.Text = "96%";
                });

                if (createDesktop)
                {
                    string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Bssist.lnk");
                    CreateWindowsShortcut(desktopLnk, targetExe, targetDir, "Bssist 哔哩哔哩 & YouTube 视频下载器");
                }

                if (createStartMenu)
                {
                    string startMenuPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                    string startLnk = Path.Combine(startMenuPrograms, "Bssist.lnk");
                    CreateWindowsShortcut(startLnk, targetExe, targetDir, "Bssist 哔哩哔哩 & YouTube 视频下载器");
                }

                if (registerUninstall)
                {
                    RegisterUninstallEntry(targetDir, targetExe, uninstallerPath);
                }
            });

            ProgressPanel.Visibility = Visibility.Collapsed;
            CompletePanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigPanel.Visibility = Visibility.Visible;
            ConfigErrorText.Text = $"安装失败：{ex.Message}";
        }
    }

    private static async Task ExtractZipPayloadAsync(string destinationDir, Action<double> onProgress)
    {
        var asm = Assembly.GetExecutingAssembly();
        using Stream? resStream = asm.GetManifestResourceStream("Bssist-win-x64.zip")
            ?? throw new InvalidOperationException("未找到内置安装包资源 Bssist-win-x64.zip");

        using var archive = new ZipArchive(resStream, ZipArchiveMode.Read);
        int totalEntries = Math.Max(1, archive.Entries.Count);
        int processed = 0;
        byte[] buffer = new byte[131072];

        foreach (var entry in archive.Entries)
        {
            processed++;
            if (string.IsNullOrEmpty(entry.Name)) continue;

            string destPath = Path.Combine(destinationDir, entry.FullName);
            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var entryStream = entry.Open();
            using var outFile = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
            int n;
            while ((n = await entryStream.ReadAsync(buffer)) > 0)
            {
                await outFile.WriteAsync(buffer.AsMemory(0, n));
            }

            double pct = Math.Clamp((double)processed / totalEntries * 92.0, 1.0, 92.0);
            onProgress(pct);
        }
    }

    private static void KillRunningBssistProcesses()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("Bssist"))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(2000);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void CreateWindowsShortcut(string lnkPath, string targetExe, string workingDir, string description)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return;
            object? shell = Activator.CreateInstance(shellType);
            if (shell is null) return;
            object? shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                [lnkPath]);
            if (shortcut is null) return;

            Type scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [targetExe]);
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [workingDir]);
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, [description]);
            scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, [$"{targetExe},0"]);
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
        catch
        {
            // Ignore shortcut creation errors if COM is restricted
        }
    }

    private static void RegisterUninstallEntry(string installDir, string targetExe, string uninstallerPath)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallRegKeyPath);
            if (key is null) return;
            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", AppVersion);
            key.SetValue("Publisher", AppPublisher);
            key.SetValue("DisplayIcon", targetExe);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    private async Task RunUninstallAsync()
    {
        ConfigPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStageText.Text = "正在卸载 Bssist...";
        InstallProgressBar.Value = 35;
        ProgressPercentText.Text = "35%";

        string? installDir = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKeyPath);
            installDir = key?.GetValue("InstallLocation") as string;
        }
        catch { }

        if (string.IsNullOrEmpty(installDir) && Environment.ProcessPath is { } selfPath)
        {
            installDir = Path.GetDirectoryName(selfPath);
        }

        await Task.Run(() =>
        {
            KillRunningBssistProcesses();

            try
            {
                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Bssist.lnk");
                if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

                string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Bssist.lnk");
                if (File.Exists(startLnk)) File.Delete(startLnk);

                Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKeyPath, throwOnMissingSubKey: false);

                if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
                {
                    foreach (string file in Directory.GetFiles(installDir))
                    {
                        if (!file.EndsWith("Uninstall.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }
            }
            catch { }
        });

        ProgressPanel.Visibility = Visibility.Collapsed;
        CompletePanel.Visibility = Visibility.Visible;
        CompleteTitleText.Text = "Bssist 已成功卸载";
        LaunchNowCheck.Visibility = Visibility.Collapsed;
        LaunchNowCheck.IsChecked = false;
    }

    private void FinishBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isUninstallMode && LaunchNowCheck.IsChecked == true && !string.IsNullOrEmpty(_installedExePath) && File.Exists(_installedExePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _installedExePath,
                    WorkingDirectory = Path.GetDirectoryName(_installedExePath) ?? "",
                    UseShellExecute = true
                });
            }
            catch { }
        }
        Close();
    }

    private void EasterEggDotBtn_Click(object sender, RoutedEventArgs e)
    {
        DateTime startDate = new(2024, 1, 30);
        int days = Math.Max(0, (DateTime.Today - startDate).Days);
        EasterEggDaysText.Text = $"Eric与Eva认识{days}天，我们是永远的最好的朋友！";
        EasterEggPopup.IsOpen = !EasterEggPopup.IsOpen;
    }
}
