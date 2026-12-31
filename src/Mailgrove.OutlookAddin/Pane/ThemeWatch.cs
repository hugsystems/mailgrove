using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>Tells the pane that the Office theme, the Windows app mode or the system colours may have changed.</summary>
    internal interface IThemeWatch : IDisposable
    {
        /// <summary>Raised on any thread, possibly without a real change: the receiver reads the theme again.</summary>
        event Action? Changed;
    }

    /// <summary>
    /// Office announces no theme change to add-ins, so the two registry keys are watched (RegNotifyChangeKeyValue on a pool wait: no polling, no
    /// timer, no thread of its own). High contrast and system colours come from <see cref="SystemEvents"/>. Dispose releases all of it;
    /// SystemEvents is static and would otherwise keep the pane alive. Never throws: without a watch the theme is read when the pane is shown.
    /// </summary>
    internal sealed class ThemeWatch : IThemeWatch
    {
        private const int NotifyLastSet = 0x00000004;
        private const int NotifyThreadAgnostic = 0x10000000;   // the pool thread that armed the watch may end
        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool subtree, int filter, SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] bool async);

        private sealed class Watched
        {
            public RegistryKey Key = null!;
            public AutoResetEvent Signal = null!;
            public RegisteredWaitHandle? Wait;
        }

        private readonly object _gate = new object();
        private readonly List<Watched> _watched = new List<Watched>();
        private bool _disposed;

        public event Action? Changed;

        public ThemeWatch() : this(ThemeDetector.OfficeKey, ThemeDetector.WindowsKey) { }

        internal ThemeWatch(params string[] paths)
        {
            foreach (var path in paths)
            {
                try { Watch(path); }
                catch (Exception) { /* key missing or not readable: the pane reads the theme when it is shown */ }
            }
            try { SystemEvents.UserPreferenceChanged += OnPreferenceChanged; } catch (Exception) { }
        }

        private void Watch(string path)
        {
            var key = Registry.CurrentUser.OpenSubKey(path, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadKey);
            if (key == null) return;
            var w = new Watched { Key = key, Signal = new AutoResetEvent(false) };
            lock (_gate)
            {
                _watched.Add(w);
                if (!Arm(w)) return;
                w.Wait = ThreadPool.RegisterWaitForSingleObject(w.Signal, (s, timedOut) => OnSignal(w), null, Timeout.Infinite, false);
            }
        }

        private static bool Arm(Watched w)
        {
            return RegNotifyChangeKeyValue(w.Key.Handle, false, NotifyLastSet | NotifyThreadAgnostic, w.Signal.SafeWaitHandle, true) == 0;
        }

        private void OnSignal(Watched w)
        {
            try
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    Arm(w);   // one notification per call: arm again before the values are read, so that no change is lost
                }
                Changed?.Invoke();
            }
            catch (Exception) { /* a pool thread of Outlook: nothing may escape */ }
        }

        private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.Accessibility && e.Category != UserPreferenceCategory.Color && e.Category != UserPreferenceCategory.General) return;
            try { Changed?.Invoke(); } catch (Exception) { }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var w in _watched)
                {
                    try { w.Wait?.Unregister(null); } catch (Exception) { }
                    try { w.Key.Dispose(); } catch (Exception) { }      // closing the key signals the event once more; the wait is gone by then
                    try { w.Signal.Dispose(); } catch (Exception) { }
                }
                _watched.Clear();
            }
            Changed = null;
            try { SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; } catch (Exception) { }
        }
    }
}
