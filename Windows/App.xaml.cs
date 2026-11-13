using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Bssist.Services;
using Microsoft.Win32;

namespace Bssist;

public partial class App : Application
{
    static App()
    {
        ConfigureWineAndWpfSwitches();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ConfigureWineAndWpfSwitches()
    {
        // Prevent PenIMC_cor3.dll / Wisptis tablet COM crash on Wine / CrossOver
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);

        if (WineCompat.IsRunningUnderWine)
        {
            try
            {
                // Instruct native wpfgfx_cor3.dll at the C++ level to skip Direct3DCreate9Ex in Wine / CrossOver
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Avalon.Graphics");
                key?.SetValue("DisableHWAcceleration", 1, RegistryValueKind.DWord);
            }
            catch
            {
                // Ignore registry write failures
            }
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);
    }
}
