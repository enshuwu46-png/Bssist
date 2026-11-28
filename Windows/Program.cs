using System;
using System.Threading;
using System.Windows.Forms;
using Bssist.Services;

namespace Bssist;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        }
        catch
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Application.ThreadException += (_, e) =>
        {
            System.Diagnostics.Debug.WriteLine(e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => { };

        using var form = new MainForm(args);
        WineCompat.RegisterUiContext(SynchronizationContext.Current);
        Application.Run(form);
    }
}
