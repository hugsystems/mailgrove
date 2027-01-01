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
    private const int OlFolder = 2;              // OlObjectClass.olFolder
    private const int OlMsgUnicode = 9;          // OlSaveAsType.olMSGUnicode

    private const string PrSenderSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x5D01001F";
    private const string PrSmtpAddress = "http://schemas.microsoft.com/mapi/proptag/0x39FE001F";

    private IReadOnlyList<string> _unreadableFolders = [];

    public IReadOnlyList<string> UnreadableFolders => _unreadableFolders;

    private const int OlStoreUnicode = 3;        // OlStoreType.olStoreUnicode

    private readonly StaThread _sta;
    private dynamic? _namespace;
    private string? _mountedRootEntryId;         // set when this session attached a PST itself

    /// <summary>One STA call that is named for the timeout message (see <see cref="StaThread.Invoke{T}"/>). The name is looked up only when the call hangs.</summary>
    private T Sta<T>(Func<string> step, Func<T> work, TimeSpan? timeout = null) => _sta.Invoke(work, timeout, step);

    private void Sta(Func<string> step, Action work, TimeSpan? timeout = null) => _sta.Invoke(work, timeout, step);

    private static Func<string> Step(string key) => () => Loc.Get(key);
    private static Func<string> Step(string key, string folderPath) => () => Loc.Format(key, folderPath);

    /// <summary>A session on a given MAPI namespace: the tests pass a late-bound fake, so the real code runs without Outlook.</summary>
    /// <param name="timeout">Time limit per call (default: the one of <see cref="StaThread"/>).</param>
    /// <param name="dates">How dates are written in filters (default: the region settings of Windows).</param>
    internal OutlookComSession(object nameSpace, TimeSpan? timeout = null, WindowsDateFormat? dates = null)
    {
        _dates = dates;
        _sta = timeout is { } limit ? new StaThread("Mailgrove.OutlookCom") { DefaultTimeout = limit } : new StaThread("Mailgrove.OutlookCom");
        _namespace = nameSpace;
    }

    private readonly WindowsDateFormat? _dates;

    public OutlookComSession()
    {
        _sta = new StaThread("Mailgrove.OutlookCom");
        Sta(Step("Step.Connect"), () =>
        {
            var type = Type.GetTypeFromProgID("Outlook.Application")
                ?? throw new InvalidOperationException("Classic Outlook (Outlook.Application) is not installed.");
            dynamic app = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("Could not start Outlook.");
            _namespace = app.GetNamespace("MAPI");
        });
    }

    public OutlookStoreInfo OpenStore(string? filePath, string? displayName, bool mountIfMissing = false, string? storeId = null) => Sta(Step("Step.OpenStore"), () =>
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

    public string? ProfileName => Sta(Step("Step.Profile"), () =>
    {
        try { return (string?)_namespace!.CurrentProfileName; } catch (COMException) { return null; }
    });

    /// <summary>Accounts of the profile (e-mail address, type, delivery store). No server data, no passwords.</summary>
    public IReadOnlyList<OutlookAccountRaw> ListAccounts() => Sta(Step("Step.Accounts"), () =>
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
        return Sta(Step("Step.Stores"), () =>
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

    public IReadOnlyList<OutlookFolderInfo> GetMailFolders(OutlookStoreInfo store) => Sta(Step("Step.ListFolders"), () =>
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
        var filter = OutlookRestrictFilter.Build(receivedFrom, receivedBefore, _dates ?? WindowsDateFormat.OfUser());
        return Sta(Step("Step.RestrictFolder", folder.Path), () =>
        {
            dynamic f = _namespace!.GetFolderFromID(folder.FolderId, store.StoreId);
            dynamic items = f.Items;
            dynamic scoped = filter is null ? items : items.Restrict(filter);
            scoped.Sort("[ReceivedTime]", false);
            return (IOutlookItemCursor)new ComItemCursor(this, f, items, scoped, folder.Path);
        });
    }

    /// <summary>DASL filter: items without PR_MESSAGE_DELIVERY_TIME (0x0E060040), i.e. without a receive date.</summary>
    internal const string UndatedFilter = "@SQL=\"http://schemas.microsoft.com/mapi/proptag/0x0E060040\" IS NULL";

    public IOutlookItemCursor GetUndatedItems(OutlookStoreInfo store, OutlookFolderInfo folder) => Sta(Step("Step.RestrictFolder", folder.Path), () =>
    {
        // "Undated" items (old PST imports, drafts) have NO PR_MESSAGE_DELIVERY_TIME at all; Outlook reports 4501 for the missing value.
        // MEASURED: a Restrict on [ReceivedTime] (">= 2100") never matches them. A DASL "IS NULL" on the property does.
        dynamic f = _namespace!.GetFolderFromID(folder.FolderId, store.StoreId);
        dynamic items = f.Items;
        dynamic scoped = items.Restrict(UndatedFilter);
        return (IOutlookItemCursor)new ComItemCursor(this, f, items, scoped, folder.Path, undatedPass: true);
    });

    /// <summary>
    /// The date of an item. <c>ReceivedTime</c> is read late-bound and guarded: a ReportItem (delivery/read receipt) has no such
    /// property. Then PR_MESSAGE_DELIVERY_TIME (0x0E060040), and only when <paramref name="allowFallback"/> is set SentOn, then CreationTime.
    /// Year 4501 and later counts as "no date". Null: the item has no usable date. Without the fallback (the dated pass) a date that could not
    /// be read is not "no date": the error is thrown, so the item is remembered and read again instead of being taken for undated.
    /// </summary>
    internal static DateTimeOffset? ReceivedOf(object itemObject, bool allowFallback)
    {
        dynamic item = itemObject;   // late-bound inside; the parameter is object so callers bind statically (1.2.4: a dynamic argument made the tuple result dynamic)
        var (received, receivedFailure) = ComRead.Date(() => (object?)item.ReceivedTime);
        if (OutlookDates.PickReceived(received, null) is { } real) return real;
        var (delivery, deliveryFailure) = ComRead.Date(() =>
        {
            dynamic pa = item.PropertyAccessor;
            try { return (object?)pa.GetProperty(DeliveryTimeTag); }
            finally { Release(pa); }
        });
        // The property accessor hands out UTC.
        if (delivery is { } raw) delivery = DateTime.SpecifyKind(raw, DateTimeKind.Utc);
        if (OutlookDates.PickReceived(null, delivery) is { } delivered) return delivered;
        if (!allowFallback)
        {
            if ((receivedFailure ?? deliveryFailure) is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            return null;
        }
        var sentOn = ComRead.Optional<DateTime?>(() => (DateTime)item.SentOn);
        var created = ComRead.Optional<DateTime?>(() => (DateTime)item.CreationTime);
        return OutlookDates.Pick(null, null, sentOn, created);
    }

    internal static string? ComItemCursorReadSender(object item) => ComItemCursor.ReadSenderAddress(item);
    internal static (string[] To, string[] Cc) ComItemCursorReadRecipients(object item) => ComItemCursor.ReadRecipients(item);
    internal static OutlookItemInfo ComItemCursorDescribe(object item, bool undatedPass) => ComItemCursor.Describe(item, undatedPass);
    internal static void AssertItemMatchesForTest(object item, OutlookDeleteTarget target) => AssertItemMatches(item, target);

    private const string DeliveryTimeTag = "http://schemas.microsoft.com/mapi/proptag/0x0E060040";

    /// <summary>"Not found" is only proof when the store itself answers; if it does not, its error goes out as a general one.</summary>
    private void AssertStoreAnswers(OutlookStoreInfo store)
    {
        dynamic st = _namespace!.GetStoreFromID(store.StoreId);
        try
        {
            dynamic root = st.GetRootFolder();
            try { _ = (string)root.EntryID; }
            finally { Release(root); }
        }
        finally { Release(st); }
    }

    /// <summary>An item that is to be deleted. Null: the user has moved or deleted it in the meantime (in a PST file it has another id then).</summary>
    private object? OpenForDeleting(OutlookStoreInfo store, string entryId)
    {
        try { return _namespace!.GetItemFromID(entryId, store.StoreId); }
        catch (COMException ex) when (ComRead.IsObjectGone(ex))
        {
            AssertStoreAnswers(store);
            return null;
        }
    }

    /// <summary>Reads one item again by EntryID: one STA call, the same description as the cursor makes. Null for a class that is not archived.</summary>
    public OutlookRetriedItem? GetItemById(OutlookStoreInfo store, string entryId) => Sta<OutlookRetriedItem?>(Step("Step.RetryById"), () =>
    {
        dynamic item;
        try { item = _namespace!.GetItemFromID(entryId, store.StoreId); }
        catch (COMException ex) when (ComRead.IsObjectGone(ex))
        {
            AssertStoreAnswers(store);
            throw new OutlookItemNotFoundException(ex);
        }
        try
        {
            if (!OutlookClasses.IsArchivable((int)item.Class)) return null;
            OutlookItemInfo info;
            var undated = false;
            try { info = ComItemCursor.Describe((object)item, undatedPass: false); }
            catch (OutlookItemWithoutDateException)
            {
                info = ComItemCursor.Describe((object)item, undatedPass: true);
                undated = true;
            }
            var (folderId, folderPath) = FolderOf((object)item);
            return new OutlookRetriedItem(info, folderId, folderPath, undated);
        }
        finally { Release(item); }
    });

    /// <summary>The folder an item is in now: its EntryID, and its path built like <see cref="Walk"/> does (some stores hand out folder ids in another form).</summary>
    private static (string? Id, string? Path) FolderOf(object itemObject)
    {
        dynamic item = itemObject;   // late-bound inside, see ReceivedOf
        dynamic? folder = ComRead.Optional<object>(() => (object?)item.Parent);
        if (folder is null) return (null, null);
        var id = ComRead.Optional<string>(() => (string?)folder.EntryID);
        try
        {
            var names = new List<string>();
            while (true)
            {
                object? up = folder.Parent;
                try
                {
                    if ((int)((dynamic)up!).Class != OlFolder) break;    // the parent of the root folder is the namespace; the root has no name in a path
                    names.Insert(0, ((string)folder.Name).Replace('/', '_'));
                    object below = folder;
                    folder = up;
                    up = below;                                          // one level up; the folder below is released
                }
                finally { Release(up); }
            }
            return (id, names.Count == 0 ? null : string.Join('/', names));
        }
        catch (Exception ex) when (ComRead.IsReadFailure(ex)) { return (id, null); }
        finally { Release(folder); }
    }

    public OutlookStamp ExportMsg(OutlookStoreInfo store, string entryId, string targetPath) => Sta(Step("Step.Export"), () =>
    {
        dynamic item = _namespace!.GetItemFromID(entryId, store.StoreId);
        try
        {
            // First: what is changed while the file is written shows as a change then.
            OutlookStamp stamp = StampOf((object)item);
            item.SaveAs(targetPath, OlMsgUnicode);
            return stamp;
        }
        finally { Release(item); }
    });

    private const string ModifiedTag = "http://schemas.microsoft.com/mapi/proptag/0x30080040";

    internal static OutlookStamp StampOf(object itemObject)
    {
        dynamic item = itemObject;   // late-bound inside, see ReceivedOf
        var readAt = DateTime.UtcNow;
        // The property accessor hands out UTC, and more of the time than the property of the object.
        var (modified, _) = ComRead.Date(() =>
        {
            dynamic pa = item.PropertyAccessor;
            try { return (object?)pa.GetProperty(ModifiedTag); }
            finally { Release(pa); }
        });
        if (modified is { } raw) modified = DateTime.SpecifyKind(raw, DateTimeKind.Utc);
        string Read(Func<object?> read) => ComRead.Optional<object>(read) is { } value ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "" : "";
        var state = string.Join('\n', Read(() => item.Size), Read(() => item.Subject), Read(() => item.Categories), Read(() => item.FlagStatus), Read(() => item.FlagRequest),
            Read(() => item.TaskDueDate), Read(() => item.TaskCompletedDate), Read(() =>
            {
                // Moving an item does not have to change its time. The archive knows it in the folder where it was read.
                dynamic folder = item.Parent;
                try { return (object?)folder.EntryID; }
                finally { Release(folder); }
            }));
        return new OutlookStamp(modified, state, readAt);
    }

    public IReadOnlyList<string> Delete(OutlookStoreInfo store, IReadOnlyList<OutlookDeleteTarget> targets, bool permanent) => Sta(Step("Step.Delete"), () =>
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
        var changed = new List<string>();
        try
        {
            // Pass 1 (read only): every item must still be the archived email. One mismatch aborts before anything is deleted. One that was changed or moved since it was read is only left alone.
            foreach (var target in targets)
            {
                dynamic? check = OpenForDeleting(store, target.EntryId);
                if (check is null) { changed.Add(target.EntryId); continue; }
                try
                {
                    AssertItemInStore((object)check, store);
                    if (IsUnchanged((object)check, target)) AssertItemMatches((object)check, target);
                    else changed.Add(target.EntryId);
                }
                finally { Release(check); }
            }

            deleted = permanent ? st.GetDefaultFolder(OlFolderDeletedItems) : null;
            foreach (var target in targets.Where(t => !changed.Contains(t.EntryId)).ToList())
            {
                dynamic? item = OpenForDeleting(store, target.EntryId);
                if (item is null) { changed.Add(target.EntryId); continue; }
                string? movedId = null;
                try
                {
                    // Second safety net: never delete anything that is not in the expected store. (Measured: Outlook itself already
                    // refuses a foreign EntryID in GetItemFromID(id, storeId) with "Das Element konnte nicht geöffnet werden" (L10N-DATA: Outlook's German error text).)
                    AssertItemInStore((object)item, store);
                    // Once more, right before: deleting a whole batch takes a while, and the user goes on working.
                    if (!IsUnchanged((object)item, target)) { changed.Add(target.EntryId); continue; }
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
        return (IReadOnlyList<string>)changed;
    });

    private static bool IsUnchanged(object item, OutlookDeleteTarget target) => target.Stamp is { } stamp && stamp.IsStill(StampOf(item));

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
            Sta(Step("Step.Close"), () =>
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

        private readonly string _folderPath;   // named in the timeout message of "next item"

        public ComItemCursor(OutlookComSession owner, dynamic folder, dynamic items, dynamic scoped, string folderPath, bool undatedPass = false)
        {
            _owner = owner; _folder = folder; _items = items; _scoped = scoped; _folderPath = folderPath; _undatedPass = undatedPass;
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
                var (kind, info) = _owner.Sta(OutlookComSession.Step("Step.NextItem", _folderPath), StepOnce);
                if (kind == StepKind.Skip) continue;
                return kind == StepKind.End ? null : info;
            }
        }

        private readonly List<OutlookSkippedItem> _skippedItems = new();
        /// <summary>Skipped items whose EntryID could be read (the source retries those of the dated pass by id).</summary>
        public IReadOnlyList<OutlookSkippedItem> SkippedItems => _skippedItems;

        private readonly List<string> _withoutDate = new();
        public IReadOnlyList<string> WithoutDate => _withoutDate;

        private (StepKind, OutlookItemInfo?) StepOnce()
        {
            dynamic? item = _started ? _scoped!.GetNext() : _scoped!.GetFirst();
            _started = true;
            if (item is null) return (StepKind.End, null);
            // Read first, guarded: if the item fails later, this id is all that is left to find it again. Null = cannot even be identified.
            var entryId = ComRead.Optional<string>(() => (string?)item.EntryID);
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
            catch (OutlookItemWithoutDateException) when (!_undatedPass)
            {
                if (entryId is { Length: > 0 }) _withoutDate.Add(entryId);
                return (StepKind.Skip, null);   // no usable date: not an error, the undated pass archives it (or the retry, if that one does not see it)
            }
            catch (Exception ex) when (!OutlookRpc.IsServerGone(ex)
                                       && ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException or FormatException)
            {
                // One odd item must never stop a folder or an account: skip it, count it and why (the source reports both).
                Skipped++;
                var reason = SkipReason(ex);
                _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
                if (entryId is { Length: > 0 })
                    _skippedItems.Add(new OutlookSkippedItem(entryId, reason));
                return (StepKind.Skip, null);
            }
            finally
            {
                Release(item);
            }
        }

        internal static string SkipReason(Exception ex) => OutlookSkipReasons.Of(ex);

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
                       ?? throw new OutlookItemWithoutDateException("Outlook item without a usable date");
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
                _owner.Sta(Step("Step.Close"), () =>
                {
                    Release(_scoped); Release(_items); Release(_folder);
                    _scoped = _items = _folder = null;
                }, TimeSpan.FromSeconds(10));
            }
            catch (Exception ex) when (ex is TimeoutException or COMException or ObjectDisposedException) { /* Outlook gone or stuck: nothing to release */ }
        }
    }
}
