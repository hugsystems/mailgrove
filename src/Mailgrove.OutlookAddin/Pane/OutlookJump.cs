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
        /// <summary>Opens the mail's folder in the active explorer and selects the mail there, so that Outlook's reading pane shows it.</summary>
        bool Select(OutlookItemRef item);
        bool GoTo(OutlookPlace place);
    }

    internal enum JumpResult { NotInOutlook, Selected }

    /// <summary>The pane's door to Outlook: select a hit in Outlook, remember where the user was, go back.</summary>
    internal interface IOutlookJump
    {
        /// <summary>Must run on Outlook's UI thread. Never throws.</summary>
        JumpResult TryShow(ArchiveHit hit);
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
        private IReadOnlyList<ArchiveAccount> _accounts = new ArchiveAccount[0];
        private OutlookPlace? _origin;

        public OutlookJump(IOutlookExplorer explorer, IAddinLog log) { _explorer = explorer; _log = log; }

        public event Action? CanReturnChanged;

        public bool CanReturn { get { return _origin != null; } }

        public void SetAccounts(IReadOnlyList<ArchiveAccount> accounts) { _accounts = accounts ?? new ArchiveAccount[0]; }

        public JumpResult TryShow(ArchiveHit hit)
        {
            try
            {
                if (hit == null) return JumpResult.NotInOutlook;
                if (!_explorer.IsAvailable) { _log.Info("Jump: no active Outlook window."); return JumpResult.NotInOutlook; }
                var account = _accounts.FirstOrDefault(a => string.Equals(a.Id, hit.AccountId, StringComparison.Ordinal));
                if (account == null) { _log.Info("Jump: account of the hit unknown (" + _accounts.Count + " accounts loaded)."); return JumpResult.NotInOutlook; }
                var found = Find(hit, account);
                if (found == null) { _log.Info("Jump: mail not found in Outlook (source " + hit.Source + ", kind " + account.Kind + ", store id " + (string.IsNullOrEmpty(account.StoreId) ? "missing" : "set") + ")."); return JumpResult.NotInOutlook; }

                var firstJump = _origin == null;
                var place = firstJump ? _explorer.CurrentPlace() : null;
                if (!_explorer.Select(found)) { _log.Info("Jump: Outlook did not select the mail."); return JumpResult.NotInOutlook; }
                if (firstJump && place != null) { _origin = place; CanReturnChanged?.Invoke(); }
                _log.Info("Jump: mail selected in Outlook.");
                return JumpResult.Selected;
            }
            catch (Exception ex)
            {
                _log.Warn("Selecting the mail in Outlook failed, showing the archive preview: " + ex.GetType().Name + ": " + ex.Message);
                return JumpResult.NotInOutlook;
            }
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
