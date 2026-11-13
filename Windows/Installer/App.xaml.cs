using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Bssist.Installer;

public partial class App : Application
{
    static App()
    {
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);
    }
}
