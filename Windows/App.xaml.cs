using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Bssist;

public partial class App : Application
{
    static App()
    {
        // Crucial for Wine / CrossOver: prevents PenIMC_cor3.dll / Wisptis tablet COM crash on window creation
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Crucial for Wine / CrossOver: forces CPU software rasterization so wpfgfx_cor3 never fails on D3D9Ex shaders
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);
    }
}
