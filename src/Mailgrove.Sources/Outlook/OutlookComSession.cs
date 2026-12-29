using Mailgrove.Localization;
using System.Runtime.InteropServices;
using Mailgrove.Contracts;

namespace Mailgrove.Sources.Outlook;

/// <summary>
/// Classic Outlook via COM, late binding (dynamic), no interop assembly. All COM objects live on one STA thread
/// and every call has a timeout. Tested against classic Outlook (Microsoft 365, 16.0.20625) with a test PST in a profile with an
/// Exchange mailbox: tests/Mailgrove.Outlook.LiveTests, findings in docs/outlook-live-test.md.
/// </summary>
internal sealed class OutlookComSession : IOutlookSession, IOutlookProfile
{
    private const int OlMailItemFolder = 0;      // OlItemType.olMailItem (folder.DefaultItemType)
    private const int OlFolderDeletedItems = 3;  // OlDefaultFolders.olFolderDeletedItems
    private const int OlMsgUnicode = 9;          // OlSaveAsType.olMSGUnicode

    private const string PrSenderSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
    private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";

    private IReadOnlyList<string> _unreadableFolders = [];

    public IReadOnlyList<string> UnreadableFolders => _unreadableFolders;

    private const int OlStoreUnicode = 3;        // OlStoreType.olStoreUnicode

    private readonly StaThread _sta = new("Mailgrove.OutlookCom");
    private dynamic? _namespace;
    private string? _mountedRootEntryId;         // set when this session attached a PST itself

    public OutlookComSession()
    {
        _sta.Invoke(() =>
        {
            var type = Type.GetTypeFromProgID("Outlook.Application")
                ?? throw new InvalidOperationException("Classic Outlook (Outlook.Application) is not installed.");
            dynamic app = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("Could not start Outlook.");
            _namespace = app.GetNamespace("MAPI");
        });
    }

    public OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null) => _sta.Invoke(() =>
    {
        var wantedPath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        if (!string.IsNullOrWhiteSpace(storeId))
        {
            // The StoreID is the identity. A path given in addition must belong to the same store (otherwise the settings are
            // inconsistent and a later delete pass must not guess which store is meant).
            var byId = FindStoreById(storeId);
            if (byId is not null)
            {
                if (wantedPath is not null && byId.FilePath is not null && !SamePath(byId.FilePath, wantedPath))
                    throw new InvalidOperationException(Loc.Get("Source.StoreMismatch"));
                return byId;
            }
            // Unknown id (a PST that was removed and attached again gets a new one): the file path still identifies the file.
            if (wantedPath is null)
                throw new InvalidOperationException($"Outlook store not found (store id '{Shorten(storeId)}').");
        }
        var found = FindStore(wantedPath, displayName);
        if (found is not null) return found;
        if (!mountIfMissing || wantedPath is null || !File.Exists(wantedPath))
            throw new InvalidOperationException($"Outlook store not found (path '{filePath}', name '{displayName}').");

        // One-off PST import: attach the file to the profile, remember it, detach it again in Dispose.
        _namespace!.AddStoreEx(wantedPath, OlStoreUnicode);
        found = FindStore(wantedPath, null) ?? throw new InvalidOperationException($"Outlook could not open the PST file '{filePath}'.");
        dynamic st = _namespace!.GetStoreFromID(found.StoreId);
        dynamic root = st.GetRootFolder();
        try { _mountedRootEntryId = (string)root.EntryID; }
        finally { Release(root); Release(st); }
        return found;
    });

    private OutlookStoreInfo? FindStoreById(string storeId)
    {
        dynamic stores = _namespace!.Stores;
        try
        {
            foreach (dynamic store in stores)
            {
                try
                {
                    if (string.Equals((string)store.StoreID, storeId, StringComparison.Ordinal))
                        return new OutlookStoreInfo(storeId, (string)store.DisplayName, ReadFilePath((object)store), Classify((object)store));
                }
                finally { Release(store); }
            }
            return null;
        }
        finally { Release(stores); }
    }

    private static string Shorten(string id) => id.Length <= 12 ? id : id[..6] + "…" + id[^4..];

    /// <summary>
    /// Finds the store. With a file path the store is identified ONLY by <c>Store.FilePath</c>: a store with the same display
    /// name but another file is never accepted (display names are not unique and a delete pass must never hit the wrong store).
    /// Without a path the display name must match exactly one store.
    /// </summary>
    private OutlookStoreInfo? FindStore(string? wantedPath, string? displayName)
    {
        dynamic stores = _namespace!.Stores;
        try
        {
            var byName = new List<OutlookStoreInfo>();
            foreach (dynamic store in stores)
            {
                try
                {
                    var path = ReadFilePath((object)store);
                    string name = store.DisplayName;
                    var info = new OutlookStoreInfo((string)store.StoreID, name, path, Classify((object)store));
                    if (wantedPath is not null && path is not null && SamePath(path, wantedPath))
                        return info;
                    if (!string.IsNullOrWhiteSpace(displayName) && string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase))
                        byName.Add(info);
                }
                finally
                {
                    Release(store);
                }
            }
            if (wantedPath is not null) return null;   // a path was given: no fallback to the name
            if (byName.Count > 1)
                throw new InvalidOperationException($"Outlook store name '{displayName}' is ambiguous ({byName.Count} stores); select the store by file path.");
            return byName.FirstOrDefault();
        }
        finally
        {
            Release(stores);
        }
    }

    /// <summary>
    /// Store.FilePath, or null when the store has no file. Exchange/online stores report an EMPTY string (measured with
    /// Microsoft 365 Outlook), some providers throw: both mean "no file".
    /// </summary>
    internal static string? ReadFilePath(object storeObject)
    {
        dynamic store = storeObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        string? path = null;
        try { path = (string?)store.FilePath; } catch (COMException) { /* store without a file */ }
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    internal static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }   // not a valid path: cannot be the wanted file
        catch (NotSupportedException) { return false; }
    }

    /// <summary>
    /// Kind of the store. <c>ExchangeStoreType</c>: 0 primary mailbox, 1 further mailbox (online archive, shared mailbox), 2 public
    /// folders, 3 not Exchange (PST, IMAP/POP OST). MEASURED: an IMAP OST reports type 3 and an EMPTY FilePath.
    /// </summary>
    internal static OutlookStoreType Classify(object storeObject)
    {
        dynamic store = storeObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        int exchange = 3;
        try { exchange = (int)store.ExchangeStoreType; } catch (COMException) { /* property missing: treat as non-Exchange */ }
        return ClassifyStore(exchange, ReadFilePath((object)store));
    }

    internal static OutlookStoreType ClassifyStore(int exchangeStoreType, string? filePath) => exchangeStoreType switch
    {
        0 => OutlookStoreType.ExchangePrimary,
        1 or 4 => OutlookStoreType.ExchangeArchive,
        2 => OutlookStoreType.Public,
        _ when filePath is null => OutlookStoreType.OstImap,
        _ when filePath.EndsWith(".pst", StringComparison.OrdinalIgnoreCase) => OutlookStoreType.Pst,
        _ when filePath.EndsWith(".ost", StringComparison.OrdinalIgnoreCase) => OutlookStoreType.OstImap,
        _ => OutlookStoreType.Other,
    };

    internal static OutlookAccountType MapAccountType(int olAccountType) => olAccountType switch
    {
        0 => OutlookAccountType.Exchange,   // olExchange
        1 => OutlookAccountType.Imap,       // olImap
        2 => OutlookAccountType.Pop3,       // olPop3
        _ => OutlookAccountType.Other,      // olHttp, olEas, olOtherAccount
    };

    public string? ProfileName => _sta.Invoke(() =>
    {
        try { return (string?)_namespace!.CurrentProfileName; } catch (COMException) { return null; }
    });

    /// <summary>Accounts of the profile (e-mail address, type, delivery store). No server data, no passwords.</summary>
    public IReadOnlyList<OutlookAccountRaw> ListAccounts() => _sta.Invoke(() =>
    {
        var list = new List<OutlookAccountRaw>();
        dynamic accounts = _namespace!.Accounts;
        try
        {
            foreach (dynamic account in accounts)
            {
                try
                {
                    string email = "", display = "", user = "";
                    try { email = (string?)account.SmtpAddress ?? ""; } catch (COMException) { }
                    try { display = (string?)account.DisplayName ?? ""; } catch (COMException) { }
                    try { user = (string?)account.UserName ?? ""; } catch (COMException) { }
                    var type = OutlookAccountType.Other;
                    try { type = MapAccountType((int)account.AccountType); } catch (COMException) { }
                    string? storeId = null;
                    try
                    {
                        dynamic delivery = account.DeliveryStore;
                        try { storeId = (string?)delivery.StoreID; } finally { Release(delivery); }
                    }
                    catch (COMException) { /* account without a delivery store */ }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                    list.Add(new OutlookAccountRaw(email, display, user, type, storeId));
                }
                finally { Release(account); }
            }
        }
        finally { Release(accounts); }
        return (IReadOnlyList<OutlookAccountRaw>)list;
    });

    /// <summary>Every store of the profile with kind, file (if any) and the account that delivers into it. Metadata only.</summary>
    public IReadOnlyList<OutlookStoreDescriptor> ListStoreDescriptors()
    {
        var accounts = ListAccounts();
        return _sta.Invoke(() =>
        {
            var list = new List<OutlookStoreDescriptor>();
            dynamic stores = _namespace!.Stores;
            try
            {
                foreach (dynamic store in stores)
                {
                    try
                    {
                        var id = (string)store.StoreID;
                        var acc = accounts.FirstOrDefault(a => string.Equals(a.DeliveryStoreId, id, StringComparison.Ordinal));
                        list.Add(new OutlookStoreDescriptor(id, (string)store.DisplayName, Classify((object)store), ReadFilePath((object)store),
                            acc is null ? null : new OutlookAccountInfo(acc.EmailAddress, acc.DisplayName, acc.Type)));
                    }
                    finally { Release(store); }
                }
            }
            finally { Release(stores); }
            return (IReadOnlyList<OutlookStoreDescriptor>)list;
        });
    }

    public IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store) => _sta.Invoke(() =>
    {
        var result = new List<OutlookFolderInfo>();
        dynamic st = _namespace!.GetStoreFromID(store.StoreId);
        dynamic root = st.GetRootFolder();
        string? deletedId = null;
        try
        {
            dynamic deleted = st.GetDefaultFolder(OlFolderDeletedItems);
            try { deletedId = (string)deleted.EntryID; }
            finally { Release(deleted); }
        }
        catch (COMException) { /* store without a Deleted Items folder */ }
        var unreadable = new List<string>();
        try { Walk(root, "", result, deletedId, false, unreadable); }
        finally { Release(root); Release(st); }
        _unreadableFolders = unreadable;
        return (IReadOnlyList<OutlookFolderInfo>)result;
    });

    /// <summary>
    /// Collects the mail folders below <paramref name="folder"/>. A folder that cannot be read (search folder, broken folder in an old
    /// PST, no permission in an Exchange/OST store) is skipped with its subtree and its name goes into <paramref name="unreadable"/>;
    /// the rest goes on. "Outlook is gone" still propagates.
    /// </summary>
    internal static void Walk(dynamic folder, string parentPath, List<OutlookFolderInfo> result, string? deletedId, bool insideDeleted, List<string> unreadable)
    {
        dynamic? children = null;
        try { children = folder.Folders; }
        catch (Exception ex) when (ComRead.IsReadFailure(ex))
        {
            unreadable.Add(parentPath.Length == 0 ? "(root)" : parentPath);
            return;
        }
        try
        {
            // Enumerate by hand: MoveNext itself can throw on a broken folder collection.
            var enumerator = ((System.Collections.IEnumerable)children).GetEnumerator();
            while (true)
            {
                dynamic? child = null;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    child = enumerator.Current;
                }
                catch (Exception ex) when (ComRead.IsReadFailure(ex))
                {
                    unreadable.Add((parentPath.Length == 0 ? "" : parentPath + "/") + "?");
                    break;   // the collection cannot be advanced: the siblings behind it are unreachable
                }

                try
                {
                    string? name = null;
                    string path;
                    string entryId;
                    bool isMail;
                    try
                    {
                        name = ((string)child!.Name).Replace('/', '_');
                        path = parentPath.Length == 0 ? name : parentPath + "/" + name;
                        entryId = (string)child.EntryID;
                        isMail = (int)child.DefaultItemType == OlMailItemFolder;
                    }
                    catch (Exception ex) when (ComRead.IsReadFailure(ex))
                    {
                        unreadable.Add((parentPath.Length == 0 ? "" : parentPath + "/") + (name ?? "?"));
                        continue;
                    }
                    var isDeleted = insideDeleted || (deletedId is not null && string.Equals(entryId, deletedId, StringComparison.Ordinal));
                    if (isMail)
                        result.Add(new OutlookFolderInfo(entryId, path, isDeleted));
                    Walk(child, path, result, deletedId, isDeleted, unreadable);
                }
                finally
                {
                    Release(child);
                }
            }
        }
        finally
        {
            Release(children);
        }
    }

    public IOutlookItemCursor GetItems(OutlookStoreInfo store, OutlookFolderInfo folder, DateTimeOffset? receivedFrom, DateTimeOffset? receivedBefore)
    {
        var filter = OutlookRestrictFilter.Build(receivedFrom, receivedBefore);
        return _sta.Invoke(() =>
        {
            dynamic f = _namespace!.GetFolderFromID(folder.FolderId, store.StoreId);
            dynamic items = f.Items;
            dynamic scoped = filter is null ? items : items.Restrict(filter);
            scoped.Sort("[ReceivedTime]", false);
            return (IOutlookItemCursor)new ComItemCursor(this, f, items, scoped);
        });
    }

    /// <summary>DASL filter: items without PR_MESSAGE_DELIVERY_TIME (0x0E060040), i.e. without a receive date.</summary>
    internal const string UndatedFilter = "@SQL=\"http://schemas.microsoft.com/mapi/proptag/0x0E060040\" IS NULL";

    public IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder) => _sta.Invoke(() =>
    {
        // "Undated" items (old PST imports, drafts) have NO PR_MESSAGE_DELIVERY_TIME at all; Outlook reports 4501 for the missing value.
        // MEASURED: a Restrict on [ReceivedTime] (">= 2100") never matches them. A DASL "IS NULL" on the property does.
        dynamic f = _namespace!.GetFolderFromID(folder.FolderId, store.StoreId);
        dynamic items = f.Items;
        dynamic scoped = items.Restrict(UndatedFilter);
        return (IOutlookItemCursor)new ComItemCursor(this, f, items, scoped, undatedPass: true);
    });

    /// <summary>
    /// The date of an item. <c>ReceivedTime</c> is read late-bound and guarded: a ReportItem (delivery/read receipt) has no such
    /// property. Then PR_MESSAGE_DELIVERY_TIME (0x0E060040), and only when <paramref name="allowFallback"/> is set SentOn, then CreationTime.
    /// Year 4501 and later counts as "no date". Null: the item has no usable date.
    /// </summary>
    internal static DateTimeOffset? ReceivedOf(object itemObject, bool allowFallback)
    {
        dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        DateTime? received = ComRead.Optional<DateTime?>(() => (DateTime)item.ReceivedTime);
        DateTime? delivery = null, sentOn = null, created = null;
        if (OutlookDates.PickReceived(received, null) is null)
        {
            delivery = ComRead.Optional<DateTime?>(() =>
            {
                dynamic pa = item.PropertyAccessor;
                try
                {
                    // The property accessor hands out UTC.
                    var v = (DateTime)pa.GetProperty(DeliveryTimeTag);
                    return DateTime.SpecifyKind(v, DateTimeKind.Utc);
                }
                finally { Release(pa); }
            });
            if (allowFallback && OutlookDates.PickReceived(null, delivery) is null)
            {
                sentOn = ComRead.Optional<DateTime?>(() => (DateTime)item.SentOn);
                created = ComRead.Optional<DateTime?>(() => (DateTime)item.CreationTime);
            }
        }
        return OutlookDates.Pick(received, delivery, sentOn, created);
    }

    internal static string? ComItemCursorReadSender(object item) => ComItemCursor.ReadSenderAddress(item);
    internal static (string[] To, string[] Cc) ComItemCursorReadRecipients(object item) => ComItemCursor.ReadRecipients(item);
    internal static OutlookItemInfo ComItemCursorDescribe(object item, bool undatedPass) => ComItemCursor.Describe(item, undatedPass);
    internal static void AssertItemMatchesForTest(object item, OutlookDeleteTarget target) => AssertItemMatches(item, target);

    private const string DeliveryTimeTag = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";

    public void ExportMsg(OutlookStoreInfo store, string entryId, string targetPath) => _sta.Invoke(() =>
    {
        dynamic item = _namespace!.GetItemFromID(entryId, store.StoreId);
        try { item.SaveAs(targetPath, OlMsgUnicode); }
        finally { Release(item); }
    });

    public void Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent) => _sta.Invoke(() =>
    {
        dynamic st = _namespace!.GetStoreFromID(store.StoreId);
        // Deleting is only live-tested for PST files: OST (IMAP) and Exchange stores stay locked. Classified afresh from Outlook, not
        // taken from the caller, so a wrongly labelled OutlookStoreInfo cannot unlock it.
        var type = Classify((object)st);
        if (type != OutlookStoreType.Pst)
        {
            Release(st);
            throw new InvalidOperationException(OutlookDeleteHint.Text + " " + Loc.Get("Source.NotAPst") + " " + Loc.Get("Source.NothingDeleted"));
        }
        dynamic? deleted = null;
        try
        {
            // Pass 1 (read only): every item must still be the archived email. One mismatch aborts before anything is deleted.
            foreach (var target in targets)
            {
                dynamic check = _namespace!.GetItemFromID(target.EntryId, store.StoreId);
                try
                {
                    AssertItemInStore((object)check, store);
                    AssertItemMatches((object)check, target);
                }
                finally { Release(check); }
            }

            deleted = permanent ? st.GetDefaultFolder(OlFolderDeletedItems) : null;
            foreach (var id in targets.Select(t => t.EntryId))
            {
                dynamic item = _namespace!.GetItemFromID(id, store.StoreId);
                string? movedId = null;
                try
                {
                    // Second safety net: never delete anything that is not in the expected store. (Measured: Outlook itself already
                    // refuses a foreign EntryID in GetItemFromID(id, storeId) with "Das Element konnte nicht geöffnet werden" (L10N-DATA: Outlook's German error text).)
                    AssertItemInStore((object)item, store);
                    if (permanent)
                    {
                        // Move to "Deleted Items" first, then delete that copy for good (below, with a fresh object).
                        dynamic moved = item.Move(deleted);
                        try { movedId = (string)moved.EntryID; }
                        finally { Release(moved); }
                    }
                    else
                    {
                        item.Delete(); // Outlook moves it to "Deleted Items"
                    }
                }
                finally
                {
                    Release(item);
                }
                if (movedId is not null) DeletePermanently(store, movedId);
            }
        }
        finally
        {
            if (deleted is not null) Release(deleted);
            Release(st);
        }
    });

    /// <summary>
    /// Deletes an item that already sits in "Deleted Items" for good and verifies that it is gone. MEASURED with classic Outlook
    /// (Microsoft 365): Delete() on the object returned by Move() does NOT delete permanently (the item stays in Deleted Items);
    /// on an object fetched afresh by EntryID it does.
    /// </summary>
    private void DeletePermanently(OutlookStoreInfo store, string entryId)
    {
        dynamic fresh = _namespace!.GetItemFromID(entryId, store.StoreId);
        try
        {
            AssertItemInStore((object)fresh, store);
            fresh.Delete();
        }
        finally { Release(fresh); }

        try
        {
            dynamic still = _namespace.GetItemFromID(entryId, store.StoreId);
            Release(still);
        }
        catch (COMException)
        {
            return;   // not resolvable any more: deleted
        }
        throw new InvalidOperationException(Loc.Get("Source.NotPermanentlyDeleted"));
    }

    /// <summary>Throws unless the item still has the received time and Message-ID (or subject) the archive recorded.</summary>
    private static void AssertItemMatches(object itemObject, OutlookDeleteTarget target)
    {
        dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        string? messageId = null;
        try
        {
            dynamic pa = item.PropertyAccessor;
            try { messageId = (string?)pa.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x1035001F"); }
            finally { Release(pa); }
        }
        catch (COMException) { /* property not set */ }
        // Same date rule as the archive (incl. the SentOn fallback for undated items), so what was archived can be recognised.
        var received = ReceivedOf((object)item, allowFallback: true);
        var subject = (string?)item.Subject;
        if (received is null || !OutlookDeleteCheck.Matches(target, received.Value, subject, messageId))
            throw new InvalidOperationException(Loc.Get("Source.ItemChanged"));
    }

    /// <summary>Throws unless the (saved) item's folder belongs to the store: compared by Store.StoreID, not by name.</summary>
    private static void AssertItemInStore(object itemObject, OutlookStoreInfo store)
    {
        dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        dynamic? parent = null;
        dynamic? itemStore = null;
        try
        {
            parent = item.Parent;
            itemStore = parent.Store;
            if (!string.Equals((string)itemStore.StoreID, store.StoreId, StringComparison.Ordinal))
                throw new InvalidOperationException(Loc.Get("Source.ForeignItem"));
        }
        finally
        {
            Release(itemStore);
            Release(parent);
        }
    }

    internal static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
            Marshal.ReleaseComObject(com);
    }

    public void Dispose()
    {
        try
        {
            _sta.Invoke(() =>
            {
                if (_mountedRootEntryId is not null && _namespace is not null)
                {
                    // Detach only what this session attached.
                    try
                    {
                        dynamic root = _namespace.GetFolderFromID(_mountedRootEntryId);
                        try { _namespace.RemoveStore(root); }
                        finally { Release(root); }
                    }
                    catch (COMException) { /* already gone */ }
                    _mountedRootEntryId = null;
                }
                Release(_namespace);
                _namespace = null;
            }, TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException) { /* stuck Outlook: nothing more we can do */ }
        _sta.Dispose();
    }

    private sealed class ComItemCursor : IOutlookItemCursor
    {
        private readonly OutlookComSession _owner;
        private dynamic? _folder, _items, _scoped;
        private readonly bool _undatedPass;
        private bool _started;

        public ComItemCursor(OutlookComSession owner, dynamic folder, dynamic items, dynamic scoped, bool undatedPass = false)
        {
            _owner = owner; _folder = folder; _items = items; _scoped = scoped; _undatedPass = undatedPass;
        }

        public int Skipped { get; private set; }

        private readonly Dictionary<string, int> _leftOut = new();
        public IReadOnlyDictionary<string, int> LeftOutClasses => _leftOut;

        private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
        /// <summary>Why items were skipped: "ExceptionType: message" → count (no mail content; the message is cut to 160 characters).</summary>
        public IReadOnlyDictionary<string, int> SkipReasons => _reasons;

        private enum StepKind { Item, Skip, End }

        /// <summary>
        /// One item per STA call, so every item gets the full COM time limit. 1.2.4 skipped thousands of items inside one call and ran
        /// into the 120 s limit of that single call; the run then ended with a TimeoutException.
        /// </summary>
        public OutlookItemInfo? Next()
        {
            while (true)
            {
                var (kind, info) = _owner._sta.Invoke(Step);
                if (kind == StepKind.Skip) continue;
                return kind == StepKind.End ? null : info;
            }
        }

        private (StepKind, OutlookItemInfo?) Step()
        {
            dynamic? item = _started ? _scoped!.GetNext() : _scoped!.GetFirst();
            _started = true;
            if (item is null) return (StepKind.End, null);
            try
            {
                var itemClass = (int)item.Class;
                if (!OutlookClasses.IsArchivable(itemClass))
                {
                    // Counted once, in the dated pass (the undated pass would see the same item again).
                    if (!_undatedPass)
                    {
                        var className = OutlookClasses.NameOf(itemClass);
                        _leftOut[className] = _leftOut.GetValueOrDefault(className) + 1;
                    }
                    return (StepKind.Skip, null);
                }
                return (StepKind.Item, Describe((object)item, _undatedPass));
            }
            catch (Exception ex) when (!OutlookRpc.IsServerGone(ex)
                                       && ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or FormatException)
            {
                // One odd item must never stop a folder or an account: skip it, count it and why (the source reports both).
                Skipped++;
                var reason = SkipReason(ex);
                _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
                return (StepKind.Skip, null);
            }
            finally
            {
                Release(item);
            }
        }

        internal static string SkipReason(Exception ex)
        {
            var message = (ex.Message ?? "").ReplaceLineEndings(" ").Trim();
            if (message.Length > 160) message = message[..160] + "…";
            return ex is COMException com ? $"{ex.GetType().Name} 0x{com.HResult:X8}: {message}" : $"{ex.GetType().Name}: {message}";
        }

        internal static OutlookItemInfo Describe(object itemObject, bool undatedPass)
        {
            dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
            string? messageId = null;
            try
            {
                dynamic pa = item.PropertyAccessor;
                try { messageId = (string?)pa.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x1035001F"); }
                finally { Release(pa); }
            }
            catch (COMException) { /* property not set */ }

            string from;
            var senderName = ComRead.Optional<string>(() => (string?)item.SenderName);
            var senderAddress = ReadSenderAddress((object)item);
            from = senderName is null && senderAddress is null ? "" : $"{senderName} <{senderAddress}>";

            // Dated pass: only a real receive date counts; an item without one gets the "no date" sentinel and is skipped by the source
            // (the undated pass picks it up). Undated pass: SentOn, then CreationTime.
            var date = ReceivedOf((object)item, allowFallback: undatedPass)
                       ?? throw new FormatException("Outlook item without a usable date");
            var isDraft = false;
            if (undatedPass && (int)item.Class == 43)
                isDraft = ComRead.Optional<bool?>(() => (bool)item.Sent) == false;   // Sent == false: never sent, a real draft

            var recipients = ReadRecipients((object)item);

            return new OutlookItemInfo(
                EntryId: (string)item.EntryID,
                Subject: ComRead.Optional<string>(() => (string?)item.Subject) ?? "",
                From: from,
                To: recipients.To,
                Cc: recipients.Cc,
                Received: date,
                HasAttachments: ComRead.Optional<int?>(() => (int)item.Attachments.Count) > 0,
                Size: ComRead.Optional<long?>(() => (long)(int)item.Size) ?? 0,
                MessageId: messageId,
                IsDraft: isDraft);
        }

        /// <summary>
        /// SMTP address of the sender (like the add-in, ComMailItemData): PR_SENDER_SMTP_ADDRESS, then for Exchange senders
        /// <c>Sender.GetExchangeUser().PrimarySmtpAddress</c>, then what Outlook reports (for "EX" the legacy DN). Every read is guarded.
        /// </summary>
        internal static string? ReadSenderAddress(object itemObject)
        {
            dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
            var type = ComRead.Optional<string>(() => (string?)item.SenderEmailType);
            var address = ComRead.Optional<string>(() => (string?)item.SenderEmailAddress);
            var viaProperty = ComRead.Optional<string>(() =>
            {
                dynamic pa = item.PropertyAccessor;
                try { return (string?)pa.GetProperty(PrSenderSmtpAddress); }
                finally { Release(pa); }
            });
            string? viaExchange = null;
            if (OutlookAddresses.NeedsExchangeLookup(type, viaProperty))
            {
                viaExchange = ComRead.Optional<string>(() =>
                {
                    dynamic sender = item.Sender;
                    try
                    {
                        dynamic user = sender.GetExchangeUser();
                        try { return (string?)user.PrimarySmtpAddress; }
                        finally { Release(user); }
                    }
                    finally { Release(sender); }
                });
            }
            return OutlookAddresses.PickSender(type, address, viaProperty, viaExchange);
        }

        /// <summary>
        /// To and Cc with SMTP addresses: <c>Recipients</c> with PR_SMTP_ADDRESS per recipient (type 1 = To, 2 = Cc). Without a usable
        /// Recipients collection it falls back to the display-name lists <c>To</c> / <c>CC</c>.
        /// </summary>
        internal static (string[] To, string[] Cc) ReadRecipients(object itemObject)
        {
            dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
            var to = new List<string>();
            var cc = new List<string>();
            var ok = ComRead.Optional<bool?>(() =>
            {
                dynamic recipients = item.Recipients;
                try
                {
                    foreach (dynamic r in recipients)
                    {
                        try
                        {
                            var kind = ComRead.Optional<int?>(() => (int)r.Type);
                            if (kind is not (1 or 2)) continue;
                            var name = ComRead.Optional<string>(() => (string?)r.Name);
                            var smtp = ComRead.Optional<string>(() =>
                            {
                                dynamic pa = r.PropertyAccessor;
                                try { return (string?)pa.GetProperty(PrSmtpAddress); }
                                finally { Release(pa); }
                            });
                            var text = OutlookAddresses.FormatRecipient(name, smtp);
                            if (text.Length > 0) (kind == 1 ? to : cc).Add(text);
                        }
                        finally { Release(r); }
                    }
                    return true;
                }
                finally { Release(recipients); }
            });
            if (ok == true && (to.Count > 0 || cc.Count > 0)) return (to.ToArray(), cc.ToArray());
            return (Split(ComRead.Optional<string>(() => (string?)item.To)), Split(ComRead.Optional<string>(() => (string?)item.CC)));
        }

        private static string[] Split(string? list) =>
            string.IsNullOrWhiteSpace(list) ? [] : list.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public void Dispose()
        {
            try
            {
                _owner._sta.Invoke(() =>
                {
                    Release(_scoped); Release(_items); Release(_folder);
                    _scoped = _items = _folder = null;
                }, TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is TimeoutException or COMException or ObjectDisposedException) { /* Outlook gone or stuck: nothing to release */ }
        }
    }
}
