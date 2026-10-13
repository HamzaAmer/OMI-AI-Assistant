using System;
using System.Windows.Threading;
using Jarvis.Shell;

namespace Jarvis.Desktop;

/// <summary>Posts presentation updates to the WPF UI thread. Nothing the runtime does ever waits for it.</summary>
public sealed class WpfDispatcher(Dispatcher dispatcher) : IShellDispatcher
{
    public void Post(Action action)
    {
        if (dispatcher.HasShutdownStarted)
        {
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }
}
