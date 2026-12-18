using System;
using System.Collections.Generic;
using System.Linq;
using Mailgrove.OutlookAddin.Archive;

namespace Mailgrove.OutlookAddin.Pane
{
    /// <summary>A mail in Outlook: its EntryID and store, and its folder.</summary>
    internal sealed class OutlookItemRef
    {
        public string EntryId { get; set; } = "";
        public string StoreId { get; set; } = "";
        public string FolderEntryId { get; set; } = "";
    }

    /// <summary>Where the user was in Outlook: the folder and the selected mail (both may be missing).</summary>
    internal sealed class OutlookPlace
    {
        public string? FolderEntryId { get; set; }
        public string? FolderStoreId { get; set; }
        public string? ItemEntryId { get; set; }
        public string? ItemStoreId { get; set; }
    }

    /// <summary>
    /// What the add-in does in Outlook's active window, behind an interface so that the decision can be tested without Outlook.
    /// Read-only: it only looks mails up and changes folder and selection of the explorer. No moves, no flags, no changes to mails.
    /// </summary>
    internal interface IOutlookExplorer
    {
        bool IsAvailable { get; }
        /// <summary>The mail with this EntryID in this store, or null when it is gone.</summary>
        OutlookItemRef? FindByEntryId(string entryId, string storeId);
        /// <summary>The mail with this Message-ID in the folder with this path (case-insensitive) of the store, or null. Looks only in that folder.</summary>
        OutlookItemRef? FindByMessageId(string storeId, string folderPath, string messageId);
        OutlookPlace? CurrentPlace();
        /// <summary>The active explorer shows the mail's folder now.</summary>
        bool IsFolderCurrent(OutlookItemRef item);
        /// <summary>Starts the switch of the active explorer to the mail's folder. Outlook may finish it a moment later: see <see cref="IsFolderCurrent"/>.</summary>
        bool SwitchFolder(OutlookItemRef item);
        /// <summary>Clears the selection and selects the mail in the current view. False when the view cannot select it (filtered, grouped, not built yet) or Outlook refuses.</summary>
        bool TrySelect(OutlookItemRef item);
        /// <summary>EntryID of the first selected item of the active explorer, or null.</summary>
        string? SelectedEntryId();
        /// <summary>Opens the mail in its own (read-only) Outlook window.</summary>
        bool OpenInWindow(OutlookItemRef item);
        bool GoTo(OutlookPlace place);
    }

    /// <summary>
    /// NotInOutlook: the mail is not in Outlook (archive preview). Selected: selected in Outlook and verified. OpenedWindow: it could not be
    /// selected in the (filtered) view, so it was opened in its own window. Failed: Outlook could neither select nor open it.
    /// </summary>
    internal enum JumpResult { NotInOutlook, Selected, OpenedWindow, Failed }

    /// <summary>Runs an action once after a delay on Outlook's UI thread (never blocks). Disposing cancels it.</summary>
    internal interface IUiDelay
    {
        IDisposable After(TimeSpan delay, Action action);
    }

    /// <summary><see cref="IUiDelay"/> with a WinForms timer: must be used from the UI thread.</summary>
    internal sealed class WinFormsUiDelay : IUiDelay
    {
        public IDisposable After(TimeSpan delay, Action action)
        {
            var timer = new System.Windows.Forms.Timer { Interval = Math.Max(1, (int)delay.TotalMilliseconds) };
            timer.Tick += (s, e) => { timer.Stop(); timer.Dispose(); action(); };
            timer.Start();
            return timer;
        }
    }

    /// <summary>The pane's door to Outlook: show a hit in Outlook, remember where the user was, go back.</summary>
    internal interface IOutlookJump
    {
        /// <summary>Must run on Outlook's UI thread. Never throws and never blocks; <paramref name="done"/> is called once, on the UI thread, unless a newer call replaced this one.</summary>
        void Show(ArchiveHit hit, Action<JumpResult> done);
        void SetAccounts(IReadOnlyList<ArchiveAccount> accounts);
        bool CanReturn { get; }
        event Action? CanReturnChanged;
        bool ReturnToOrigin();
    }

    /// <summary>
    /// The decision (brief U1, part 5): a hit of an Outlook source is looked up by its EntryID in the store of its account; a hit of an IMAP
    /// source by its Message-ID in the same folder of an Outlook store with the same address; everything else (PST files, mails that are
    /// gone, unknown addresses, no Outlook) stays an archive preview. The first jump remembers the folder and selection before it.
    /// </summary>
    internal sealed class OutlookJump : IOutlookJump
    {
        private readonly IOutlookExplorer _explorer;
        private readonly IAddinLog _log;
        private readonly IUiDelay _delay;
        private IReadOnlyList<ArchiveAccount> _accounts = new ArchiveAccount[0];
        private OutlookPlace? _origin;
        private IDisposable? _pending;
        private int _generation;

        /// <summary>Outlook builds the view of a new folder a moment after <c>CurrentFolder</c> was set: poll for up to 15 x 100 ms = 1.5 s.</summary>
        public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
        public const int MaxPolls = 15;

        public OutlookJump(IOutlookExplorer explorer, IAddinLog log, IUiDelay? delay = null) { _explorer = explorer; _log = log; _delay = delay ?? new WinFormsUiDelay(); }

        public event Action? CanReturnChanged;

        public bool CanReturn { get { return _origin != null; } }

        public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { _accounts = accounts ?? new ArchiveAccount[0]; }

        public void Show(ArchiveHit hit, Action<JumpResult> done)
        {
            _pending?.Dispose();
            _pending = null;
            var generation = ++_generation;
            Action<JumpResult> finish = r =>
            {
                if (generation != _generation) return;   // a newer jump owns the screen
                _pending?.Dispose();
                _pending = null;
                try { done(r); } catch (Exception ex) { _log.Warn("Jump result handler failed: " + ex.GetType().Name); }
            };
            try
            {
                if (hit == null) { finish(JumpResult.NotInOutlook); return; }
                if (!_explorer.IsAvailable) { _log.Info("Jump: no active Outlook window."); finish(JumpResult.NotInOutlook); return; }
                var account = _accounts.FirstOrDefault(a => string.Equals(a.Id, hit.AccountId, StringComparison.Ordinal));
                if (account == null) { _log.Info("Jump: account of the hit unknown (" + _accounts.Count + " accounts loaded)."); finish(JumpResult.NotInOutlook); return; }
                var found = Find(hit, account);
                if (found == null) { _log.Info("Jump: mail not found in Outlook (source " + hit.Source + ", kind " + account.Kind + ", store id " + (string.IsNullOrEmpty(account.StoreId) ? "missing" : "set") + ")."); finish(JumpResult.NotInOutlook); return; }

                var place = _origin == null ? _explorer.CurrentPlace() : null;
                var folderChanges = !_explorer.IsFolderCurrent(found);
                if (folderChanges && !_explorer.SwitchFolder(found))
                {
                    _log.Info("Jump: Outlook did not switch to the folder of the mail.");
                    OpenWindow(found, place, true, "folder switch refused", finish);
                    return;
                }

                var polls = 0;
                Action step = null!;
                step = () =>
                {
                    if (generation != _generation) return;
                    polls++;
                    try
                    {
                        if (_explorer.IsFolderCurrent(found) && _explorer.TrySelect(found))
                        {
                            var selected = _explorer.SelectedEntryId();
                            if (string.Equals(selected, found.EntryId, StringComparison.OrdinalIgnoreCase))
                            {
                                Remember(place);
                                _log.Info("Jump: mail selected in Outlook and verified.");
                                finish(JumpResult.Selected);
                                return;
                            }
                            _log.Info("Jump: Outlook selected a different item than asked (poll " + polls + ").");
                        }
                    }
                    catch (Exception ex) { _log.Info("Jump: selecting failed (" + ex.GetType().Name + "), poll " + polls + "."); }
                    if (polls < MaxPolls) { _pending = _delay.After(PollInterval, step); return; }
                    OpenWindow(found, place, folderChanges, "not selectable in the current view after " + polls + " polls", finish);
                };
                step();
            }
            catch (Exception ex)
            {
                _log.Warn("Showing the mail in Outlook failed, showing the archive preview: " + ex.GetType().Name + ": " + ex.Message);
                finish(JumpResult.NotInOutlook);
            }
        }

        /// <summary>The reliable, read-only fallback: the mail in its own Outlook window. Only the honest result goes back to the pane.</summary>
        private void OpenWindow(OutlookItemRef found, OutlookPlace? place, bool folderMayHaveChanged, string why, Action<JumpResult> finish)
        {
            if (folderMayHaveChanged) Remember(place);
            var opened = false;
            try { opened = _explorer.OpenInWindow(found); }
            catch (Exception ex) { _log.Warn("Opening the mail in its own window failed: " + ex.GetType().Name + ": " + ex.Message); }
            _log.Info(opened ? "Jump: " + why + "; opened the mail in its own window." : "Jump: " + why + "; the mail could not be opened in a window either.");
            finish(opened ? JumpResult.OpenedWindow : JumpResult.Failed);
        }

        private void Remember(OutlookPlace? place)
        {
            if (_origin != null || place == null) return;
            _origin = place;
            CanReturnChanged?.Invoke();
        }

        private OutlookItemRef? Find(ArchiveHit hit, ArchiveAccount account)
        {
            if (hit.Source == "outlook")
            {
                if (string.IsNullOrEmpty(hit.ItemId) || string.IsNullOrEmpty(account.StoreId)) return null;
                return _explorer.FindByEntryId(hit.ItemId, account.StoreId!);
            }
            if (hit.Source == "imap")
            {
                if (string.IsNullOrWhiteSpace(hit.MessageId) || string.IsNullOrWhiteSpace(account.Address)) return null;
                foreach (var store in _accounts.Where(a => a.Kind == "outlook" && !string.IsNullOrEmpty(a.StoreId)
                                                           && string.Equals(a.Address, account.Address, StringComparison.OrdinalIgnoreCase)))
                {
                    var found = _explorer.FindByMessageId(store.StoreId!, hit.Folder, hit.MessageId!);
                    if (found != null) return found;
                }
            }
            return null;   // PST files are read directly and are not in Outlook
        }

        public bool ReturnToOrigin()
        {
            var origin = _origin;
            if (origin == null) return false;
            _origin = null;
            CanReturnChanged?.Invoke();
            try { return _explorer.GoTo(origin); }
            catch (Exception ex) { _log.Warn("Going back in Outlook failed: " + ex.GetType().Name + ": " + ex.Message); return false; }
        }
    }
}
