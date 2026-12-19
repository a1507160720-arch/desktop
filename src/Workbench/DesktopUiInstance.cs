using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace DailyWorkDesk
{
    internal sealed class DesktopUiInstance : IDisposable
    {
        private const string Name = @"Local\DailyWorkDesk.DesktopUi";
        private readonly Mutex mutex;
        private readonly EventWaitHandle show;
        private readonly EventWaitHandle settings;
        private RegisteredWaitHandle showListener;
        private RegisteredWaitHandle settingsListener;

        private DesktopUiInstance(Mutex mutex, EventWaitHandle show, EventWaitHandle settings)
        {
            this.mutex = mutex;
            this.show = show;
            this.settings = settings;
        }

        internal static DesktopUiInstance TryEnter(bool settingsOnly)
        {
            var mutex = new Mutex(false, Name);
            EventWaitHandle show = null;
            EventWaitHandle settings = null;
            bool acquired = false;
            try
            {
                show = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".Show");
                settings = new EventWaitHandle(false, EventResetMode.AutoReset, Name + ".Settings");
                try { acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    (settingsOnly ? settings : show).Set();
                    return null;
                }
                var owner = new DesktopUiInstance(mutex, show, settings);
                mutex = null;
                return owner;
            }
            finally
            {
                if (mutex != null)
                {
                    if (settings != null) settings.Dispose();
                    if (show != null) show.Dispose();
                    if (acquired) mutex.ReleaseMutex();
                    mutex.Dispose();
                }
            }
        }

        internal void Listen(MainWindow window, bool settingsOnly)
        {
            showListener = ListenFor(show, window, false, settingsOnly);
            settingsListener = ListenFor(settings, window, true, settingsOnly);
        }

        private static RegisteredWaitHandle ListenFor(EventWaitHandle signal, MainWindow window, bool openSettings, bool settingsOnly)
        {
            return ThreadPool.RegisterWaitForSingleObject(signal, delegate {
                if (window.Dispatcher.HasShutdownStarted) return;
                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
                    Window foreground = window;
                    foreach (Window candidate in Application.Current.Windows)
                    {
                        if (candidate.IsVisible && candidate.Owner == foreground) foreground = candidate;
                    }
                    if (foreground.WindowState == WindowState.Minimized) foreground.WindowState = WindowState.Normal;
                    foreground.Activate();
                    if (openSettings && !settingsOnly && foreground == window && window.IsEnabled)
                        window.ShowReadOnlyDiagnostics();
                }));
            }, null, Timeout.Infinite, false);
        }

        public void Dispose()
        {
            if (showListener != null) showListener.Unregister(null);
            if (settingsListener != null) settingsListener.Unregister(null);
            show.Dispose();
            settings.Dispose();
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
