using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// The ActiveX host Outlook creates by ProgID for a custom task pane (<c>ICTPFactory.CreateCTP</c>). A thin shell: the real
    /// content is <see cref="SearchPaneView"/>, attached by <see cref="CtpPaneService"/> right after the pane was created
    /// (same process, same thread; the class is only instantiated by Outlook).
    /// </summary>
    [ComVisible(true)]
    [Guid(AddinIds.PaneClsid)]
    [ProgId(AddinIds.PaneProgId)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class PaneHostControl : UserControl
    {
        private static readonly ConcurrentQueue<PaneHostControl> Pending = new ConcurrentQueue<PaneHostControl>();

        public PaneHostControl()
        {
            Name = "MailgroveHost";
            Pending.Enqueue(this);
        }

        internal static PaneHostControl? TakePending()
        {
            PaneHostControl? last = null;
            PaneHostControl? c;
            while (Pending.TryDequeue(out c)) last = c;   // the newest one belongs to the CreateCTP call that just returned
            return last;
        }

        internal void Attach(Control content)
        {
            SuspendLayout();
            Controls.Clear();
            content.Dock = DockStyle.Fill;
            Controls.Add(content);
            BackColor = content.BackColor;
            content.BackColorChanged += (s, e) => { if (!IsDisposed) BackColor = content.BackColor; };   // the pane follows the Office theme while it is open
            ResumeLayout(true);
        }
    }

    /// <summary>Opens (and re-uses) the "Mailgrove" pane of an Explorer window. False = not possible, the caller falls back to the app link.</summary>
    internal interface IPaneService
    {
        bool ShowPane(string? query);
        /// <summary>Hides the pane of the active window if it is shown, otherwise shows it. True = the pane is shown afterwards.</summary>
        bool TogglePane();
        /// <summary>Hides the pane of the active window (no-op if there is none).</summary>
        void HidePane();
        /// <summary>The pane of the active window is shown.</summary>
        bool IsPaneVisible { get; }
    }

    /// <summary>
    /// One pane per Explorer window through Office's task pane factory (<c>ICTPFactory</c>, late bound: no PIA). Only called from
    /// Outlook's UI thread (ribbon callbacks, pane events). Panes of closed windows are detected when they are next addressed.
    /// The width is remembered (<see cref="IPaneSettings"/>) and applied to every new pane.
    /// </summary>
    internal sealed class CtpPaneService : IPaneService, IDisposable
    {
        public const string PaneTitle = AddinTexts.PaneTitle;
        public const int DockRight = 2;          // msoCTPDockPositionRight
        public const int DefaultWidth = FilePaneSettings.DefaultWidth;

        private sealed class Entry
        {
            public object Pane = null!;
            public SearchPaneView View = null!;
            public PaneHostControl Host = null!;
            public Timer? WidthTimer;
        }

        private readonly Func<object?> _application;
        private readonly Func<SearchPaneView> _createView;
        private readonly IAddinLog _log;
        private readonly IPaneSettings _settings;
        private readonly Dictionary<IntPtr, Entry> _panes = new Dictionary<IntPtr, Entry>();
        private object? _factory;

        public CtpPaneService(Func<object?> application, Func<SearchPaneView> createView, IAddinLog log, IPaneSettings? settings = null)
        {
            _application = application; _createView = createView; _log = log; _settings = settings ?? new FilePaneSettings();
        }

        public void SetFactory(object? factory) { _factory = factory; }

        public bool HasFactory { get { return _factory != null; } }

        public int PaneCount { get { return _panes.Count; } }

        /// <summary>Raised on the UI thread when a pane (or the window) was shown or hidden, so that the ribbon button can follow.</summary>
        public event Action? VisibilityChanged;

        /// <summary>The search view of the pane of the active Explorer window (null if there is none yet).</summary>
        public SearchPaneView? ActiveView
        {
            get
            {
                var explorer = ActiveExplorer();
                if (explorer == null) return null;
                try
                {
                    var key = KeyOf(explorer);
                    return _panes.TryGetValue(key, out var e) && IsAlive(e) ? e.View : null;
                }
                finally { Release(explorer); }
            }
        }

        public bool IsPaneVisible
        {
            get
            {
                var explorer = ActiveExplorer();
                if (explorer != null)
                {
                    try
                    {
                        if (_panes.TryGetValue(KeyOf(explorer), out var e) && IsAlive(e)) return (bool)((dynamic)e.Pane).Visible;
                    }
                    catch (Exception) { }
                    finally { Release(explorer); }
                }
                return _window != null && !_window.IsDisposed && _window.Visible;
            }
        }

        public bool TogglePane()
        {
            if (IsPaneVisible) { HidePane(); return false; }
            return ShowPane(null);
        }

        public void HidePane()
        {
            var explorer = ActiveExplorer();
            try
            {
                if (explorer != null && _panes.TryGetValue(KeyOf(explorer), out var e) && IsAlive(e))
                {
                    SaveWidth(e);
                    ((dynamic)e.Pane).Visible = false;
                    VisibilityChanged?.Invoke();
                    return;
                }
            }
            catch (Exception ex) { _log.Warn("Hiding the task pane failed: " + ex.GetType().Name); }
            finally { Release(explorer); }
            if (_window != null && !_window.IsDisposed && _window.Visible) { _window.Hide(); VisibilityChanged?.Invoke(); }
        }

        /// <summary>
        /// Opens the pane docked in the active Explorer window. Office hands over the pane factory only while it starts the add-in
        /// (<c>ICustomTaskPaneConsumer.CTPFactoryAvailable</c>); if it is missing or the pane cannot be created, the same view opens in
        /// a window pinned to Outlook (owned by it, right next to the Explorer) so that the search still works.
        /// </summary>
        public bool ShowPane(string? query)
        {
            if (_factory == null)
            {
                _log.Warn("Task pane factory not delivered by Outlook (CTPFactoryAvailable was not called); using the pinned window.");
                return ShowWindow(query);
            }
            var explorer = ActiveExplorer();
            if (explorer == null) { _log.Warn("No active explorer for the task pane."); return ShowWindow(query); }
            try
            {
                Prune();
                var key = KeyOf(explorer);
                if (_panes.TryGetValue(key, out var existing))
                {
                    if (IsAlive(existing))
                    {
                        ((dynamic)existing.Pane).Visible = true;
                        existing.View.ShowQuery(query);
                        VisibilityChanged?.Invoke();
                        return true;
                    }
                    Drop(key, existing);
                }

                dynamic factory = _factory;
                object pane = factory.CreateCTP(AddinIds.PaneProgId, PaneTitle, explorer);
                var host = PaneHostControl.TakePending();
                if (host == null)
                {
                    try { host = ((dynamic)pane).ContentControl as PaneHostControl; } catch (Exception) { }
                }
                if (host == null)
                {
                    _log.Error("Task pane created but its host control was not found.", null);
                    Release(pane);
                    return ShowWindow(query);
                }
                var view = _createView();
                host.Attach(view);
                dynamic p = pane;
                p.DockPosition = DockRight;
                p.Width = _settings.Width;
                p.Visible = true;
                var entry = new Entry { Pane = pane, View = view, Host = host };
                _panes[key] = entry;
                host.SizeChanged += (s, e) => OnHostSizeChanged(entry);
                host.VisibleChanged += (s, e) => VisibilityChanged?.Invoke();
                view.Model.LoadAccountsOnce();
                view.ShowQuery(query);
                _log.Info("Task pane opened (width " + _settings.Width + ").");
                VisibilityChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                _log.Error("Opening the task pane failed", ex);
                return ShowWindow(query);
            }
            finally { Release(explorer); }
        }

        // The user drags the pane's edge: remember the new width once the dragging has paused.
        private void OnHostSizeChanged(Entry entry)
        {
            try
            {
                if (entry.WidthTimer == null)
                {
                    entry.WidthTimer = new Timer { Interval = 600 };
                    entry.WidthTimer.Tick += (s, e) => { entry.WidthTimer!.Stop(); SaveWidth(entry); };
                }
                entry.WidthTimer.Stop();
                entry.WidthTimer.Start();
            }
            catch (Exception) { }
        }

        private void SaveWidth(Entry entry)
        {
            try
            {
                var width = (int)((dynamic)entry.Pane).Width;
                if (width >= FilePaneSettings.MinWidth) _settings.Width = width;   // hidden or collapsed panes report 0
            }
            catch (Exception) { /* pane already gone */ }
        }

        /// <summary>false in tests: the search window is created and usable but not shown on the screen.</summary>
        internal bool ShowWindowsOnScreen { get; set; } = true;

        private Form? _window;
        private SearchPaneView? _windowView;

        private sealed class OwnerWindow : IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public OwnerWindow(IntPtr handle) { Handle = handle; }
        }

        /// <summary>
        /// The search view in a window pinned to Outlook (one per session, non-modal, owned by the Outlook window so that it stays with it,
        /// placed right beside the Explorer); false only if even that fails. No separate command: it is the same Mailgrove pane.
        /// </summary>
        public bool ShowWindow(string? query)
        {
            try
            {
                if (_window == null || _window.IsDisposed)
                {
                    var view = _createView();
                    var form = new Form
                    {
                        Text = PaneTitle, Size = new Size(_settings.Width + 16, 760), MinimumSize = new Size(340, 420),
                        FormBorderStyle = FormBorderStyle.SizableToolWindow, StartPosition = FormStartPosition.Manual,
                        BackColor = view.BackColor, ShowInTaskbar = false,
                    };
                    view.Dock = DockStyle.Fill;
                    form.Controls.Add(view);
                    view.BackColorChanged += (s, e) => { if (!form.IsDisposed) form.BackColor = view.BackColor; };
                    form.FormClosed += (s, e) => { try { view.Model.Dispose(); } catch (Exception) { } VisibilityChanged?.Invoke(); };
                    _window = form;
                    _windowView = view;
                    view.Model.LoadAccountsOnce();
                    if (ShowWindowsOnScreen) PlaceBesideExplorer(form);
                }
                if (ShowWindowsOnScreen)
                {
                    if (!_window.Visible)
                    {
                        var owner = OutlookWindow();
                        if (owner != IntPtr.Zero) _window.Show(new OwnerWindow(owner)); else _window.Show();
                    }
                    if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
                    _window.Activate();
                }
                _windowView!.ShowQuery(query);
                VisibilityChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                _log.Error("Opening the search window failed", ex);
                return false;
            }
        }

        private static IntPtr OutlookWindow()
        {
            try { using (var p = System.Diagnostics.Process.GetCurrentProcess()) return p.MainWindowHandle; }
            catch (Exception) { return IntPtr.Zero; }
        }

        /// <summary>Right beside the active Explorer (inside its right edge if the screen has no room), as tall as the Explorer.</summary>
        private void PlaceBesideExplorer(Form form)
        {
            try
            {
                Rectangle? bounds = null;
                var explorer = ActiveExplorer();
                if (explorer != null)
                {
                    try
                    {
                        dynamic ex = explorer;
                        if ((int)ex.WindowState == 0)   // olNormalWindow: Left/Top/Width/Height are only valid then
                            bounds = new Rectangle((int)ex.Left, (int)ex.Top, (int)ex.Width, (int)ex.Height);
                    }
                    catch (Exception) { }
                    finally { Release(explorer); }
                }
                var area = Screen.FromRectangle(bounds ?? new Rectangle(0, 0, 1, 1)).WorkingArea;
                if (bounds == null) { form.Bounds = new Rectangle(area.Right - form.Width, area.Top, form.Width, area.Height); return; }
                var b = bounds.Value;
                var x = b.Right + form.Width <= area.Right ? b.Right : Math.Max(area.Left, b.Right - form.Width);
                form.Bounds = new Rectangle(x, b.Top, form.Width, Math.Max(form.MinimumSize.Height, b.Height));
            }
            catch (Exception) { form.StartPosition = FormStartPosition.CenterScreen; }
        }

        public void CloseWindow()
        {
            var w = _window;
            if (w != null && !w.IsDisposed) w.Close();
            _window = null; _windowView = null;
        }

        /// <summary>The view of the pane in the active Explorer, or of the search window if that is what is open.</summary>
        public SearchPaneView? CurrentView
        {
            get
            {
                var docked = ActiveView;
                if (docked != null) return docked;
                return _window != null && !_window.IsDisposed ? _windowView : null;
            }
        }

        private object? ActiveExplorer()
        {
            try
            {
                var app = _application();
                if (app == null) return null;
                return ((dynamic)app).ActiveExplorer();
            }
            catch (Exception ex) { _log.Warn("ActiveExplorer failed: " + ex.GetType().Name); return null; }
        }

        /// <summary>Identity of the COM object (its IUnknown), the same for every wrapper of the same Explorer.</summary>
        /// <summary>
        /// Identity of an Explorer window: its window handle (IOleWindow, which Outlook's Explorer implements). Not the COM pointer:
        /// <c>ActiveExplorer()</c> hands out a new wrapper on every call once the previous one is released, so the pointer changed
        /// between two clicks, the pane was not found and a second pane opened instead of the first one closing.
        /// </summary>
        private static IntPtr KeyOf(object explorer)
        {
            try
            {
                if (explorer is IOleWindow window && window.GetWindow(out var hwnd) == 0 && hwnd != IntPtr.Zero) return hwnd;
            }
            catch (Exception) { /* not a window object (tests, odd hosts): fall back to the COM identity */ }
            var unknown = Marshal.GetIUnknownForObject(explorer);
            Marshal.Release(unknown);
            return unknown;
        }

        [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IOleWindow
        {
            [PreserveSig] int GetWindow(out IntPtr hwnd);
            [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enterMode);
        }

        private static bool IsAlive(Entry e)
        {
            try { var _ = ((dynamic)e.Pane).Visible; return !e.View.IsDisposed; }
            catch (Exception) { return false; }
        }

        private void Prune()
        {
            List<IntPtr>? dead = null;
            foreach (var kv in _panes) if (!IsAlive(kv.Value)) (dead ?? (dead = new List<IntPtr>())).Add(kv.Key);
            if (dead == null) return;
            foreach (var k in dead) Drop(k, _panes[k]);
        }

        private void Drop(IntPtr key, Entry e)
        {
            _panes.Remove(key);
            try { e.WidthTimer?.Dispose(); } catch (Exception) { }
            try { e.View.Model.Dispose(); } catch (Exception) { }
            try { e.View.Dispose(); } catch (Exception) { }
            Release(e.Pane);
        }

        private static void Release(object? o)
        {
            try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch (Exception) { }
        }

        public void Dispose()
        {
            foreach (var kv in new List<KeyValuePair<IntPtr, Entry>>(_panes)) { SaveWidth(kv.Value); Drop(kv.Key, kv.Value); }
            _factory = null;
            try { if (_window != null && !_window.IsDisposed) _window.Dispose(); } catch (Exception) { }
            _window = null; _windowView = null;
        }
    }

    /// <summary>Marshals work to the thread that created it (Outlook's UI thread): a hidden control with a window handle.</summary>
    internal sealed class ControlPost : IUiPost, IDisposable
    {
        private readonly Control _control = new Control();

        public ControlPost()
        {
            _control.CreateControl();
            var _ = _control.Handle;   // force the handle onto this (the UI) thread
        }

        public void Post(Action action)
        {
            try
            {
                if (_control.IsDisposed) return;
                _control.BeginInvoke(action);
            }
            catch (InvalidOperationException) { /* window gone */ }
        }

        /// <summary>Runs <paramref name="func"/> on the thread that owns this post (directly if already there) and returns its result.</summary>
        public T Invoke<T>(Func<T> func)
        {
            if (!_control.InvokeRequired) return func();
            return (T)_control.Invoke(func);
        }

        public void Dispose() { _control.Dispose(); }
    }
}
