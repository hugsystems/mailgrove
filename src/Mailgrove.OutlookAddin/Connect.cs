using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Mailgrove.Links;
using Mailgrove.OutlookAddin.Pane;

[assembly: ComVisible(false)]

namespace Mailgrove.OutlookAddin
{
    /// <summary>
    /// The COM add-in. Design rules: no work in OnConnection (Outlook disables slow add-ins; it only keeps the Application
    /// reference), nothing that blocks, no exception leaves a callback. The Mailgrove pane (custom task pane) is built on first use;
    /// its searches run in a child process of the agent, never in Outlook's UI thread.
    /// AutoDispatch: ribbon callbacks are found by name through IDispatch (with ClassInterfaceType.None the class would expose no
    /// IDispatch of its own and Office could not resolve <c>onAction="OnTogglePane"</c>). That setting is not what kept
    /// <c>CTPFactoryAvailable</c> from arriving: the IID of <see cref="ICustomTaskPaneConsumer"/> was wrong (see ComInterfaces.cs).
    /// <see cref="ICustomQueryInterface"/> only logs which interfaces the host asks for (diagnosis, answers nothing itself).
    /// </summary>
    [ComVisible(true)]
    [Guid(AddinIds.Clsid)]
    [ProgId(AppIdentity.AddinProgId)]
    [ClassInterface(ClassInterfaceType.AutoDispatch)]
    public sealed class Connect : IDTExtensibility2, IRibbonExtensibility, ICustomTaskPaneConsumer, ICustomQueryInterface
    {
        private readonly AddinCommands _commands;
        private readonly Func<object?, IMailItemData?> _mailFromContext;
        private readonly IAddinLog _log;
        private object? _application;
        private object? _taskPaneFactory;
        private object? _ribbon;
        private PaneComposition? _composition;
        private ControlPost? _hookThread;
        private readonly bool _paneEnabled;
        private readonly HashSet<Guid> _askedIids = new HashSet<Guid>();

        public Connect()
        {
            _log = FileLog.CreateDefault();
            _paneEnabled = true;
            _commands = new AddinCommands(new ShellLauncher(), () => ProtocolRegistration.IsSchemeKnownToShell(), new MessageBoxNotifier(), _log, GetPanes);
            _mailFromContext = ComMailItemData.FromContext;
        }

        internal Connect(AddinCommands commands, Func<object?, IMailItemData?> mailFromContext, IAddinLog log)
        {
            _commands = commands; _mailFromContext = mailFromContext; _log = log;
        }

        /// <summary>The pane service, created on the first use (UI thread, after a click), never during loading.</summary>
        private IPaneService? GetPanes()
        {
            if (!_paneEnabled) return null;
            if (_composition == null)
            {
                _composition = new PaneComposition(() => _application, _log, (query, messageId) => _commands.ShowInApp(query, messageId));
                _composition.Panes.VisibilityChanged += InvalidateRibbon;
            }
            _composition.Panes.SetFactory(_taskPaneFactory);
            return _composition.Panes;
        }

        // ---- ICustomQueryInterface: diagnosis only (which interfaces does the host ask for?) ----
        private static readonly Dictionary<Guid, string> KnownIids = new Dictionary<Guid, string>
        {
            { new Guid("B65AD801-ABAF-11D0-BB8B-00A0C90F2744"), "IDTExtensibility2" },
            { new Guid("000C0396-0000-0000-C000-000000000046"), "IRibbonExtensibility" },
            { new Guid("000C033E-0000-0000-C000-000000000046"), "ICustomTaskPaneConsumer" },
            { new Guid("000C033A-0000-0000-C000-000000000046"), "(old, wrong IID of ICustomTaskPaneConsumer)" },
            { new Guid("00020400-0000-0000-C000-000000000046"), "IDispatch" },
            { new Guid("00000000-0000-0000-C000-000000000046"), "IUnknown" },
            { new Guid("00000003-0000-0000-C000-000000000046"), "IMarshal" },
            { new Guid("00000144-0000-0000-C000-000000000046"), "IRpcOptions" },
        };

        private static readonly HashSet<Guid> OfferedIids = new HashSet<Guid>
        {
            new Guid("B65AD801-ABAF-11D0-BB8B-00A0C90F2744"), new Guid("000C0396-0000-0000-C000-000000000046"),
            new Guid("000C033E-0000-0000-C000-000000000046"), new Guid("00020400-0000-0000-C000-000000000046"),
            new Guid("00000000-0000-0000-C000-000000000046"),
        };

        CustomQueryInterfaceResult ICustomQueryInterface.GetInterface(ref Guid iid, out IntPtr ppv)
        {
            ppv = IntPtr.Zero;
            try
            {
                bool first;
                lock (_askedIids) first = _askedIids.Count < 64 && _askedIids.Add(iid);
                if (first)
                {
                    string name;
                    if (!KnownIids.TryGetValue(iid, out name)) name = "(unknown)";
                    _log.Info("Host asks for interface {" + iid.ToString().ToUpperInvariant() + "} " + name + (OfferedIids.Contains(iid) ? " - offered" : " - not offered"));
                }
            }
            catch (Exception) { /* diagnosis must never disturb the host */ }
            return CustomQueryInterfaceResult.NotHandled;   // the runtime answers as usual
        }

        // ---- IDTExtensibility2: only remembers the Application (and offers the test hook object); no work ----
        void IDTExtensibility2.OnConnection(object Application, ext_ConnectMode ConnectMode, object AddInInst, ref Array custom)
        {
            _application = Application;
            AddinLanguage.Apply(Application);   // cheap: a small settings file and one property of Office
            try { _log.Info("OnConnection (mode " + ConnectMode + ")"); } catch (Exception) { }
            if (!_paneEnabled || !AddinAutomation.TestHookEnabled()) return;   // the hook exists only while the flag file is there
            try
            {
                _hookThread = new ControlPost();   // created here = on Outlook's UI thread: the hook's calls are moved onto it
                ((dynamic)AddInInst).Object = new AddinAutomation(() => GetPanes() as CtpPaneService, () => AddinAutomation.TestHookEnabled(), _log,
                    work => _hookThread.Invoke(work));
            }
            catch (Exception ex) { try { _log.Warn("Test hook object not offered: " + ex.GetType().Name + ": " + ex.Message); } catch (Exception) { } }   // optional: tests, older hosts
        }

        void IDTExtensibility2.OnDisconnection(ext_DisconnectMode RemoveMode, ref Array custom) { Shutdown(); }
        void IDTExtensibility2.OnAddInsUpdate(ref Array custom) { }
        void IDTExtensibility2.OnStartupComplete(ref Array custom) { }
        void IDTExtensibility2.OnBeginShutdown(ref Array custom) { Shutdown(); }

        private void Shutdown()
        {
            var composition = _composition;
            _composition = null;
            try { composition?.Dispose(); } catch (Exception) { }
            var hook = _hookThread;
            _hookThread = null;
            try { hook?.Dispose(); } catch (Exception) { }
            _ribbon = null;
        }

        // ---- ICustomTaskPaneConsumer: Office hands over the pane factory; storing it is all that happens here ----
        void ICustomTaskPaneConsumer.CTPFactoryAvailable(object CTPFactoryInst)
        {
            _taskPaneFactory = CTPFactoryInst;
            try { _composition?.Panes.SetFactory(CTPFactoryInst); } catch (Exception) { }
            try { _log.Info("Task pane factory received from Outlook (CTPFactoryAvailable)."); } catch (Exception) { }
        }

        // ---- IRibbonExtensibility ----
        string? IRibbonExtensibility.GetCustomUI(string RibbonID)
        {
            try
            {
                return string.Equals(RibbonID, RibbonXml.ExplorerRibbonId, StringComparison.Ordinal) ? RibbonXml.Load() : null;
            }
            catch (Exception ex)
            {
                _log.Error("GetCustomUI failed", ex);
                return null;
            }
        }

        // ---- ribbon callbacks (public: called by name through IDispatch) ----

        /// <summary>customUI onLoad: keeps the IRibbonUI so that the toggle button can follow the pane (Invalidate).</summary>
        public void OnRibbonLoad(object ribbon) { _ribbon = ribbon; }

        /// <summary>customUI loadImage: the Mailgrove logo as OLE picture (<c>image="mailgrove-32"</c> in Ribbon.xml).</summary>
        public object? OnLoadImage(string imageId)
        {
            try
            {
                using (var bitmap = Branding.Load(imageId))
                    return bitmap == null ? null : PictureConverter.ToPictureDisp(bitmap);
            }
            catch (Exception ex)
            {
                try { _log.Error("Loading ribbon image failed (" + imageId + ")", ex); } catch (Exception) { }
                return null;
            }
        }

        /// <summary>getLabel of every control: the text in the current UI language (see <see cref="AddinLanguage"/>).</summary>
        public string GetLabel(IRibbonControl control) { return Text(() => RibbonXml.LabelFor(control.Id)); }

        public string GetScreentip(IRibbonControl control) { return Text(() => RibbonXml.ScreentipFor(control.Id)); }

        public string GetSupertip(IRibbonControl control) { return Text(() => RibbonXml.SupertipFor(control.Id)); }

        private static string Text(Func<string> read)
        {
            try { return read(); }
            catch (Exception) { return ""; }
        }

        /// <summary>getPressed of the toggle buttons: the pane of the active window is shown. Never builds the pane service just for this.</summary>
        public bool GetPanePressed(IRibbonControl control)
        {
            try { return _composition != null && _commands.IsPaneShown(); }
            catch (Exception) { return false; }
        }

        public void OnTogglePane(IRibbonControl control, bool pressed) { Guard("OnTogglePane", () => _commands.TogglePane(pressed)); }

        private void InvalidateRibbon()
        {
            try { if (_ribbon != null) ((dynamic)_ribbon).Invalidate(); }
            catch (Exception) { /* ribbon gone or busy: the next click corrects the state */ }
        }

        public void OnOpenArchiveClick(IRibbonControl control) { Guard("OnOpenArchiveClick", () => _commands.OpenArchive()); }

        public void OnSameSenderClick(IRibbonControl control) { Guard("OnSameSenderClick", () => _commands.SameSender(MailOf(control))); }

        public void OnSameSubjectClick(IRibbonControl control) { Guard("OnSameSubjectClick", () => _commands.SameSubject(MailOf(control))); }

        public void OnConversationClick(IRibbonControl control) { Guard("OnConversationClick", () => _commands.SameConversation(MailOf(control))); }

        private IMailItemData? MailOf(IRibbonControl control)
        {
            return _mailFromContext(control?.Context);
        }

        private void Guard(string name, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                try { _log.Error(name + " failed", ex); } catch (Exception) { }
            }
        }
    }
}
