using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>
    /// <see cref="IOutlookExplorer"/> through Outlook's object model by late binding (no PIA), on Outlook's UI thread. Read-only: it looks
    /// mails up and moves the explorer (<c>CurrentFolder</c>, <c>ClearSelection</c>, <c>AddToSelection</c>). It never moves, flags, edits or
    /// deletes a mail. Every COM object it creates is released. Not covered by the unit tests (they use a fake); see docs/outlook-addin.md.
    /// </summary>
    internal sealed class ComOutlookExplorer : IOutlookExplorer
    {
        private const int OlMail = 43;
        private const int OlFolderInbox = 6;
        private const string PrInternetMessageId = "http://schemas.microsoft.com/mapi/proptag/0x1035001F";

        private readonly Func<object?> _application;
        private readonly IAddinLog _log;

        public ComOutlookExplorer(Func<object?> application, IAddinLog log) { _application = application; _log = log; }

        private dynamic App()
        {
            var app = _application();
            if (app == null) throw new InvalidOperationException("Outlook is not connected.");
            return app;
        }

        public bool IsAvailable
        {
            get
            {
                using (var scope = new Scope())
                {
                    try { return scope.Explorer(_application()) != null; }
                    catch (Exception) { return false; }
                }
            }
        }

        public OutlookItemRef? FindByEntryId(string entryId, string storeId)
        {
            using (var scope = new Scope())
            {
                try
                {
                    dynamic session = scope.Add(App().Session);
                    object? raw = scope.Add<object?>(session.GetItemFromID(entryId, storeId));   // throws when the mail is gone or belongs to another store
                    if (raw == null) return null;
                    dynamic item = raw;
                    if ((int)item.Class != OlMail) return null;
                    return ToRef(scope, item, storeId);
                }
                catch (COMException ex) { _log.Info("Lookup by EntryID: Outlook says no (0x" + ex.HResult.ToString("X8") + ")."); return null; }
                catch (Exception ex) { _log.Info("Lookup by EntryID failed (" + ex.GetType().Name + ")."); return null; }
            }
        }

        public OutlookItemRef? FindByMessageId(string storeId, string folderPath, string messageId)
        {
            using (var scope = new Scope())
            {
                try
                {
                    dynamic session = scope.Add(App().Session);
                    dynamic store = scope.Add(session.GetStoreFromID(storeId));
                    dynamic folder = WalkTo(scope, store, folderPath);
                    if (folder == null) return null;
                    dynamic items = scope.Add(folder.Items);
                    foreach (var candidate in IdForms(messageId))
                    {
                        // DASL on PR_INTERNET_MESSAGE_ID, in this one folder only: fast, and it never walks a whole store.
                        object? raw = scope.Add<object?>(items.Find("@SQL=\"" + PrInternetMessageId + "\" = '" + candidate.Replace("'", "''") + "'"));
                        if (raw == null) continue;
                        dynamic found = raw;
                        if ((int)found.Class == OlMail) return ToRef(scope, found, storeId);
                    }
                    return null;
                }
                catch (COMException) { return null; }
                catch (Exception ex) { _log.Info("Lookup by Message-ID failed (" + ex.GetType().Name + ")."); return null; }
            }
        }

        public OutlookPlace? CurrentPlace()
        {
            using (var scope = new Scope())
            {
                try
                {
                    object? exp = scope.Explorer(_application());
                    if (exp == null) return null;
                    dynamic explorer = exp;
                    dynamic folder = scope.Add(explorer.CurrentFolder);
                    var place = new OutlookPlace { FolderEntryId = folder.EntryID as string, FolderStoreId = scope.StoreId(folder) };
                    dynamic selection = scope.Add(explorer.Selection);
                    if ((int)selection.Count > 0)
                    {
                        dynamic first = scope.Add(selection[1]);
                        place.ItemEntryId = first.EntryID as string;
                        place.ItemStoreId = place.FolderStoreId;
                    }
                    return place;
                }
                catch (Exception ex) { _log.Info("Reading the current Outlook place failed (" + ex.GetType().Name + ")."); return null; }
            }
        }

        public bool IsFolderCurrent(OutlookItemRef item)
        {
            using (var scope = new Scope())
            {
                try
                {
                    object? exp = scope.Explorer(_application());
                    if (exp == null) return false;
                    dynamic explorer = exp;
                    dynamic current = scope.Add(explorer.CurrentFolder);
                    return string.Equals(current.EntryID as string, item.FolderEntryId, StringComparison.Ordinal);
                }
                catch (Exception) { return false; }
            }
        }

        public bool SwitchFolder(OutlookItemRef item)
        {
            using (var scope = new Scope())
            {
                try
                {
                    if (string.IsNullOrEmpty(item.FolderEntryId)) return false;
                    dynamic app = App();
                    dynamic explorer = scope.Explorer(app);
                    if (explorer == null) return false;
                    dynamic session = scope.Add(app.Session);
                    dynamic folder = scope.Add(session.GetFolderFromID(item.FolderEntryId, item.StoreId));
                    explorer.CurrentFolder = folder;                            // opens the mail's folder in the active window; the view follows a moment later
                    return true;
                }
                catch (Exception ex) { _log.Info("Switching the folder in Outlook failed (" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + ")."); return false; }
            }
        }

        public bool TrySelect(OutlookItemRef item)
        {
            using (var scope = new Scope())
            {
                try
                {
                    dynamic app = App();
                    dynamic explorer = scope.Explorer(app);
                    if (explorer == null) return false;
                    dynamic session = scope.Add(app.Session);
                    dynamic mail = scope.Add(session.GetItemFromID(item.EntryId, item.StoreId));
                    // A filtered or grouped view, or one that is still being built, does not contain the mail: AddToSelection would throw 0x80004005.
                    var selectable = false;
                    try { selectable = (bool)explorer.IsItemSelectableInView(mail); } catch (COMException) { }
                    if (!selectable) { _log.Info("Select: Outlook reports the mail as not selectable in the current view."); return false; }
                    explorer.ClearSelection();
                    explorer.AddToSelection(mail);                              // Outlook's reading pane shows the selected mail
                    return true;
                }
                catch (Exception ex) { _log.Info("Selecting in Outlook failed (" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + ")."); return false; }
            }
        }

        public string? SelectedEntryId()
        {
            using (var scope = new Scope())
            {
                try
                {
                    object? exp = scope.Explorer(_application());
                    if (exp == null) return null;
                    dynamic explorer = exp;
                    dynamic selection = scope.Add(explorer.Selection);
                    if ((int)selection.Count < 1) return null;
                    dynamic first = scope.Add(selection[1]);
                    return first.EntryID as string;
                }
                catch (Exception ex) { _log.Info("Reading the selection in Outlook failed (" + ex.GetType().Name + ")."); return null; }
            }
        }

        public bool OpenInWindow(OutlookItemRef item)
        {
            using (var scope = new Scope())
            {
                try
                {
                    dynamic app = App();
                    dynamic session = scope.Add(app.Session);
                    dynamic mail = scope.Add(session.GetItemFromID(item.EntryId, item.StoreId));
                    mail.Display(false);                                        // its own inspector window, not modal; the mail is only shown
                    return true;
                }
                catch (Exception ex) { _log.Info("Opening the mail in its own window failed (" + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + ")."); return false; }
            }
        }

        public bool GoTo(OutlookPlace place)
        {
            using (var scope = new Scope())
            {
                try
                {
                    if (string.IsNullOrEmpty(place.FolderEntryId) || string.IsNullOrEmpty(place.FolderStoreId)) return false;
                    dynamic app = App();
                    dynamic explorer = scope.Explorer(app);
                    if (explorer == null) return false;
                    dynamic session = scope.Add(app.Session);
                    dynamic folder = scope.Add(session.GetFolderFromID(place.FolderEntryId, place.FolderStoreId));
                    explorer.CurrentFolder = folder;
                    explorer.ClearSelection();
                    if (!string.IsNullOrEmpty(place.ItemEntryId))
                    {
                        try
                        {
                            dynamic mail = scope.Add(session.GetItemFromID(place.ItemEntryId, place.ItemStoreId ?? place.FolderStoreId));
                            if ((bool)explorer.IsItemSelectableInView(mail)) explorer.AddToSelection(mail);
                        }
                        catch (COMException) { /* the mail that was selected before is gone: the folder alone is fine */ }
                    }
                    return true;
                }
                catch (Exception ex) { _log.Info("Going back in Outlook failed (" + ex.GetType().Name + ")."); return false; }
            }
        }

        /// <summary>"INBOX/Sub/Deeper" from the archive to a folder of the store. IMAP calls the inbox INBOX, Outlook localizes it: that segment is the default Inbox.</summary>
        private static object? WalkTo(Scope scope, dynamic store, string folderPath)
        {
            var segments = (folderPath ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return null;
            dynamic current;
            var start = 0;
            if (string.Equals(segments[0], "INBOX", StringComparison.OrdinalIgnoreCase)) { current = scope.Add(store.GetDefaultFolder(OlFolderInbox)); start = 1; }
            else current = scope.Add(store.GetRootFolder());
            for (var i = start; i < segments.Length; i++)
            {
                dynamic children = scope.Add(current.Folders);
                object? next = null;
                int count = children.Count;
                for (var k = 1; k <= count && next == null; k++)
                {
                    dynamic child = scope.Add(children[k]);
                    if (string.Equals(child.Name as string, segments[i], StringComparison.OrdinalIgnoreCase)) next = child;
                }
                if (next == null) return null;
                current = (dynamic)next;
            }
            return current;
        }

        private static IEnumerable<string> IdForms(string messageId)
        {
            var bare = messageId.Trim().Trim('<', '>').Trim();
            if (bare.Length == 0) yield break;
            yield return "<" + bare + ">";
            yield return bare;
        }

        private static OutlookItemRef ToRef(Scope scope, dynamic mail, string storeId)
        {
            dynamic parent = scope.Add(mail.Parent);
            return new OutlookItemRef { EntryId = mail.EntryID as string ?? "", StoreId = storeId, FolderEntryId = parent.EntryID as string ?? "" };
        }

        /// <summary>Collects the COM objects of one operation and releases them at the end. The Application object belongs to Outlook and is never released.</summary>
        private sealed class Scope : IDisposable
        {
            private readonly List<object> _owned = new List<object>();

            public T Add<T>(T o) { if (o != null && Marshal.IsComObject(o)) _owned.Add(o!); return o; }

            public object? Explorer(object? app)
            {
                if (app == null) return null;
                try { return Add(((dynamic)app).ActiveExplorer()); }
                catch (Exception) { return null; }
            }

            public string? StoreId(dynamic folder)
            {
                try { return folder.StoreID as string; }
                catch (Exception) { return null; }
            }

            public void Dispose()
            {
                for (var i = _owned.Count - 1; i >= 0; i--)
                    try { Marshal.FinalReleaseComObject(_owned[i]); } catch (Exception) { }
                _owned.Clear();
            }
        }
    }
}
