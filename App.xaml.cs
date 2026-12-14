using System.Windows;
using SharpDX.MediaFoundation;

namespace LandingRecorder;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
/// <remarks>
/// No RoInitialize here: WPF has already initialized the UI thread as an STA before OnStartup, which is all
/// the WinRT interop in WindowVideoRecorder needs (an RoInitialize(MULTITHREADED) call on this thread could
/// only ever fail with RPC_E_CHANGED_MODE).
/// </remarks>
public partial class App : Application
{
    private bool _mfInitialized;

    protected override void OnStartup(StartupEventArgs e)
    {
        MediaFactory.Startup(MediaFactory.Version, 0);
        _mfInitialized = true;

        WindowTitleBar.ApplyToAllWindows();

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mfInitialized)
        {
            MediaFactory.Shutdown();
        }

        base.OnExit(e);
    }
}
