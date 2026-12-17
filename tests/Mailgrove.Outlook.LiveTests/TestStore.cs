using System.Runtime.InteropServices;
using Mailgrove.Sources.Outlook;

namespace Mailgrove.Outlook.LiveTests;

/// <summary>Where a synthetic test mail comes from and what it contains.</summary>
internal sealed record TestMail(
    string Subject,
    string Body,
    string FromName,
    string FromAddress,
    string To,
    DateTime? ReceivedLocal,           // null = no delivery time (Outlook reports year 4501)
    string? AttachmentName = null,
    string? AttachmentText = null);

internal sealed record StoredItem(string FolderPath, string EntryId, string Subject);

/// <summary>
/// A dedicated PST attached to the user's running Outlook for the duration of a test. All access goes through Store.FilePath
/// (never the display name), every write/delete asserts that its target belongs to exactly this file, and Dispose detaches and
/// deletes the file again. Never touches anything else in the profile except reading the store list.
/// </summary>
internal sealed class TestStore : IDisposable
{
    private const int OlStoreUnicode = 3;
    private const int OlMailItem = 0;
    private const int OlFolderDeletedItems = 3;
    private const int OlByValue = 1;

    private readonly StaThread _sta = new("LiveTests.Outlook") { DefaultTimeout = TimeSpan.FromSeconds(60) };
    private string _path;

    /// <summary>Set when the preferred file name could not be used (see Attach); the reason as Outlook reported it.</summary>
    public string? FallbackReason { get; private set; }
    private readonly string _displayName;
    private dynamic? _ns;
    private string? _storeId;
    private bool _attached;

    public int StoresBefore { get; private set; }
    public int StoresAfter { get; private set; }
    public string StoreId => _storeId ?? throw new InvalidOperationException("not attached");
    public string FilePath => _path;

    private TestStore(string path, string displayName)
    {
        _path = Path.GetFullPath(path);
        _displayName = displayName;
    }

    /// <summary>Creates the PST at <paramref name="path"/> (must not exist) and attaches it to the profile.</summary>
    public static TestStore Create(string path, string displayName)
    {
        var store = new TestStore(path, displayName);
        try
        {
            store.Attach();
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private void Attach()
    {
        var scratch = Path.GetFullPath(LiveGate.ScratchDir);
        if (!_path.StartsWith(scratch + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new StoreSafetyException($"Test-PST muss unter {scratch} liegen: {_path}");
        Directory.CreateDirectory(scratch);
        // Measured: classic Outlook keeps the PST file locked after RemoveStore until Outlook itself ends (see docs/outlook-live-test.md).
        // A file left over from an earlier run is therefore attached again and emptied instead of failing.
        ReusedLeftover = File.Exists(_path);

        _sta.Invoke(() =>
        {
            var type = Type.GetTypeFromProgID("Outlook.Application") ?? throw new InvalidOperationException("Outlook.Application fehlt");
            dynamic app = Activator.CreateInstance(type)!;
            _ns = app.GetNamespace("MAPI");
            StoresBefore = (int)_ns!.Stores.Count;
            if (FindStoreByPath() is not null)
                throw new StoreSafetyException("Ein Store mit dem Testpfad ist schon im Profil.");
            try
            {
                _ns!.AddStoreEx(_path, OlStoreUnicode);
            }
            catch (COMException ex) when (!ReusedLeftover && FindStoreByPath() is null)
            {
                // The failed attempt may have left a partial file that this very call created (it did not exist before): remove it.
                try { File.Delete(_path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                // MEASURED: after a PST file of this session was deleted, Outlook refuses to create a file at the same path again
                // ("Fehler beim Laden der Outlook-Datendatei", the German Outlook error text)  // L10N-DATA. Same folder, new name; the first choice is the brief's name.
                var alternative = Path.Combine(Path.GetDirectoryName(_path)!,
                    Path.GetFileNameWithoutExtension(_path) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".pst");
                FallbackReason = $"{Path.GetFileName(_path)}: {ex.Message.Trim()}";
                _path = alternative;
                ReusedLeftover = false;
                _ns!.AddStoreEx(_path, OlStoreUnicode);
            }
            _attached = true;
            dynamic? store = FindStoreByPath() ?? throw new InvalidOperationException("Test-PST nach AddStoreEx nicht in Session.Stores");
            try
            {
                _storeId = (string)store.StoreID;
                dynamic root = store.GetRootFolder();
                try { root.Name = _displayName; }   // the root folder name is the display name of a PST store
                finally { Release(root); }
            }
            finally { Release(store); }
            if (ReusedLeftover) Purge();
        });
    }

    /// <summary>True when the PST file of an earlier run (still locked by Outlook) was attached again.</summary>
    public bool ReusedLeftover { get; private set; }

    /// <summary>True when Dispose could delete the file; false = Outlook still holds it (store itself is detached either way).</summary>
    public bool FileDeleted { get; private set; }

    /// <summary>Empties the (re-used) test PST: all folders and items, every step asserted to belong to the test PST.</summary>
    private void Purge()
    {
        dynamic root = RootFolder();
        dynamic st = _ns!.GetStoreFromID(_storeId);
        dynamic deleted = st.GetDefaultFolder(OlFolderDeletedItems);
        try
        {
            AssertOwned(root, false);
            var deletedId = (string)deleted.EntryID;
            dynamic children = root.Folders;
            try
            {
                for (var i = (int)children.Count; i >= 1; i--)
                {
                    dynamic child = children.Item(i);
                    try
                    {
                        AssertOwned(child, false);
                        if ((string)child.EntryID == deletedId) continue;
                        try { child.Delete(); }                  // moves to Deleted Items; special folders (Search Folders) refuse
                        catch (COMException) { EmptyFolder(child); }
                    }
                    finally { Release(child); }
                }
            }
            finally { Release(children); }
            AssertOwned(deleted, false);
            EmptyFolder(deleted);
        }
        finally { Release(deleted); Release(st); Release(root); }
    }

    private void EmptyFolder(dynamic folder)
    {
        AssertOwned(folder, false);
        dynamic items = folder.Items;
        try
        {
            for (var i = (int)items.Count; i >= 1; i--)
            {
                dynamic it = items.Item(i);
                try { AssertOwned(it, true); it.Delete(); }
                finally { Release(it); }
            }
        }
        finally { Release(items); }
        dynamic subs = folder.Folders;
        try
        {
            for (var i = (int)subs.Count; i >= 1; i--)
            {
                dynamic sub = subs.Item(i);
                try { AssertOwned(sub, false); sub.Delete(); }
                finally { Release(sub); }
            }
        }
        finally { Release(subs); }
    }

    /// <summary>The store whose FilePath equals the test path (case-insensitive). Caller releases.</summary>
    private dynamic? FindStoreByPath()
    {
        dynamic stores = _ns!.Stores;
        try
        {
            foreach (dynamic s in stores)
            {
                string? p = null;
                try { p = (string?)s.FilePath; } catch (COMException) { }
                // Exchange stores report "" (measured): never feed that to Path.GetFullPath.
                if (!string.IsNullOrWhiteSpace(p) && OutlookComSession.SamePath(p, _path))
                    return s;
                Release(s);
            }
            return null;
        }
        finally { Release(stores); }
    }

    public string[] StoreDisplayNamesViaPath()
    {
        return _sta.Invoke(() =>
        {
            dynamic? s = FindStoreByPath();
            try { return new[] { (string)s!.DisplayName }; }
            finally { Release(s); }
        });
    }

    public int CurrentStoreCount() => _sta.Invoke(() => (int)_ns!.Stores.Count);

    /// <summary>Safety assert: the folder or item belongs to the test PST (checked by Store.FilePath, not by name).</summary>
    private void AssertOwned(dynamic folderOrItem, bool isItem)
    {
        dynamic? folder = isItem ? folderOrItem.Parent : folderOrItem;
        dynamic? store = null;
        try
        {
            store = folder!.Store;
            string? p = null;
            try { p = (string?)store.FilePath; } catch (COMException) { }
            if (string.IsNullOrWhiteSpace(p) || !OutlookComSession.SamePath(p, _path))
                throw new StoreSafetyException("Ziel gehört nicht zur Test-PST. Abbruch.");
            if (!string.Equals((string)store.StoreID, _storeId, StringComparison.Ordinal))
                throw new StoreSafetyException("StoreID passt nicht zur Test-PST. Abbruch.");
        }
        finally
        {
            Release(store);
            if (isItem) Release(folder);
        }
    }

    private dynamic RootFolder()
    {
        dynamic st = _ns!.GetStoreFromID(_storeId);
        try { return st.GetRootFolder(); }
        finally { Release(st); }
    }

    /// <summary>Gets (and creates) a mail folder below the store root, '/' separated. Caller releases.</summary>
    private dynamic Folder(string path)
    {
        dynamic current = RootFolder();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            dynamic? next = null;
            dynamic children = current.Folders;
            try
            {
                foreach (dynamic c in children)
                {
                    if (string.Equals((string)c.Name, part, StringComparison.Ordinal)) { next = c; break; }
                    Release(c);
                }
                if (next is null)
                {
                    AssertOwned(current, false);
                    next = children.Add(part);
                }
            }
            finally { Release(children); }
            Release(current);
            current = next!;
        }
        AssertOwned(current, false);
        return current;
    }

    public void CreateFolder(string path) => _sta.Invoke(() => { Release(Folder(path)); });

    /// <summary>The store's own "Deleted Items" folder (the path as the source reports it).</summary>
    public string DeletedItemsFolderName() => _sta.Invoke(() =>
    {
        dynamic st = _ns!.GetStoreFromID(_storeId);
        try
        {
            dynamic d = st.GetDefaultFolder(OlFolderDeletedItems);
            try { return (string)d.Name; }
            finally { Release(d); }
        }
        finally { Release(st); }
    });

    /// <summary>
    /// Adds a synthetic mail to a folder of the test PST and returns its EntryID.
    /// NEVER via Items.Add + Save: measured, that saved the item in the user's Exchange mailbox (see docs/outlook-live-test.md).
    /// Instead the mail is written as .msg without Outlook (MsgKit), opened with OpenSharedItem (a file, no store, nothing written)
    /// and moved with an EXPLICIT destination folder of the test PST. Every step is asserted; any mismatch aborts.
    /// </summary>
    public string AddMail(string folderPath, TestMail mail, bool inDeletedItems = false) => _sta.Invoke(() =>
    {
        var dir = Path.Combine(LiveGate.ScratchDir, "msg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var msgPath = Path.Combine(dir, "mail.msg");
        dynamic? folder = null;
        dynamic? opened = null;
        dynamic? moved = null;
        try
        {
            WriteMsg(msgPath, dir, mail);

            if (inDeletedItems)
            {
                dynamic st = _ns!.GetStoreFromID(_storeId);
                try { folder = st.GetDefaultFolder(OlFolderDeletedItems); }
                finally { Release(st); }
            }
            else
            {
                folder = Folder(folderPath);
            }
            AssertOwned(folder, false);                       // destination is in the test PST (asserted before anything is moved)

            opened = _ns!.OpenSharedItem(msgPath);            // item from a file: belongs to no store, nothing is written anywhere
            moved = opened.Move(folder);                      // explicit destination: the test PST folder
            AssertOwned(moved, true);                         // after the move the Parent is real: must be the test PST
            dynamic parent = moved.Parent;
            try
            {
                if ((string)parent.EntryID != (string)folder.EntryID)
                    throw new StoreSafetyException("Element liegt nicht im vorgesehenen Testordner. Abbruch.");
            }
            finally { Release(parent); }

            if (mail.ReceivedLocal is { } received)
            {
                // The .msg carries the time already; verify and, if Outlook did not take it, set it on the (asserted) item.
                var actual = (DateTime)moved.ReceivedTime;
                if (Math.Abs((actual - received).TotalMinutes) > 1)
                {
                    dynamic pa = moved.PropertyAccessor;
                    try { pa.SetProperty("http://schemas.microsoft.com/mapi/proptag/0x0E060040", received.ToUniversalTime()); }
                    finally { Release(pa); }
                    moved.Save();
                    TimeSetViaPropertyAccessor++;
                }
            }
            return (string)moved.EntryID;
        }
        finally
        {
            Release(moved); Release(opened); Release(folder);
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    });

    /// <summary>How often ReceivedTime had to be set through PropertyAccessor because the .msg value was not taken over.</summary>
    public int TimeSetViaPropertyAccessor { get; private set; }

    private static void WriteMsg(string msgPath, string dir, TestMail mail)
    {
        var email = new MsgKit.Email(new MsgKit.Sender(mail.FromAddress, mail.FromName), mail.Subject, draft: false)
        {
            BodyText = mail.Body,
        };
        email.Recipients.AddTo(mail.To, mail.To);
        if (mail.ReceivedLocal is { } received)
        {
            email.ReceivedOn = received.ToUniversalTime();
            email.SentOn = received.ToUniversalTime().AddMinutes(-1);
        }
        if (mail.AttachmentName is not null)
        {
            var attPath = Path.Combine(dir, mail.AttachmentName);
            File.WriteAllText(attPath, mail.AttachmentText ?? "Anhang", new System.Text.UTF8Encoding(false));
            email.Attachments.Add(attPath);
        }
        using var fs = File.Create(msgPath);
        email.Save(fs);
    }

    /// <summary>All mail items of the test store (all folders including Deleted Items), for before/after comparisons.</summary>
    public List<StoredItem> Snapshot() => _sta.Invoke(() =>
    {
        var list = new List<StoredItem>();
        dynamic root = RootFolder();
        try { WalkItems(root, "", list); }
        finally { Release(root); }
        return list;
    });

    private static void WalkItems(dynamic folder, string parentPath, List<StoredItem> list)
    {
        dynamic children = folder.Folders;
        try
        {
            foreach (dynamic child in children)
            {
                try
                {
                    var path = parentPath.Length == 0 ? (string)child.Name : parentPath + "/" + (string)child.Name;
                    dynamic items = child.Items;
                    try
                    {
                        foreach (dynamic it in items)
                        {
                            try { list.Add(new StoredItem(path, (string)it.EntryID, (string?)it.Subject ?? "")); }
                            finally { Release(it); }
                        }
                    }
                    finally { Release(items); }
                    WalkItems(child, path, list);
                }
                finally { Release(child); }
            }
        }
        finally { Release(children); }
    }

    /// <summary>
    /// Sets PR_MESSAGE_DELIVERY_TIME (= ReceivedTime) of a saved item of the test PST through PropertyAccessor and returns the
    /// ReceivedTime that Outlook reports afterwards (local time).
    /// </summary>
    public DateTime SetDeliveryTimeViaPropertyAccessor(string entryId, DateTime localTime) => _sta.Invoke(() =>
    {
        dynamic item = _ns!.GetItemFromID(entryId, _storeId);
        try
        {
            AssertOwned(item, true);
            dynamic pa = item.PropertyAccessor;
            try { pa.SetProperty("http://schemas.microsoft.com/mapi/proptag/0x0E060040", localTime.ToUniversalTime()); }
            finally { Release(pa); }
            item.Save();
            return (DateTime)item.ReceivedTime;
        }
        finally { Release(item); }
    });

    /// <summary>Number of items in a test-PST folder that match a raw Items.Restrict filter (read-only).</summary>
    public int RestrictCount(string folderPath, string filter) => _sta.Invoke(() =>
    {
        dynamic folder = Folder(folderPath);
        dynamic items = folder.Items;
        dynamic scoped = items.Restrict(filter);
        try { return (int)scoped.Count; }
        finally { Release(scoped); Release(items); Release(folder); }
    });

    /// <summary>Reads ReceivedTime of an item of the test PST (local time).</summary>
    public DateTime ReceivedTimeOf(string entryId) => _sta.Invoke(() =>
    {
        dynamic item = _ns!.GetItemFromID(entryId, _storeId);
        try { AssertOwned(item, true); return (DateTime)item.ReceivedTime; }
        finally { Release(item); }
    });

    /// <summary>Detaches the PST from the profile, deletes the file and verifies both. Safe to call repeatedly.</summary>
    public void Dispose()
    {
        Exception? failure = null;
        try
        {
            if (_ns is not null)
            {
                // Always look by path: even if AddStoreEx threw half-way, only a store with exactly this FilePath is removed.
                _sta.Invoke(() =>
                {
                    dynamic? store = FindStoreByPath();
                    if (store is not null)
                    {
                        // Re-verify identity right before removing: only the store whose FilePath is the test path.
                        dynamic? root = null;
                        try
                        {
                            root = store.GetRootFolder();
                            _ns!.RemoveStore(root);
                        }
                        finally { Release(root); Release(store); }
                    }
                    _attached = false;
                });
            }
            // Measured: Outlook keeps the file locked after RemoveStore (for minutes up to the end of the Outlook process).
            // Try briefly; a lock is reported (FileDeleted = false), not an error: the store is detached either way.
            for (var i = 0; i < 10 && File.Exists(_path); i++)
            {
                try { File.Delete(_path); }
                catch (IOException) { Thread.Sleep(1000); }
                catch (UnauthorizedAccessException) { Thread.Sleep(1000); }
            }
            foreach (var tmp in new[] { Path.Combine(Path.GetDirectoryName(_path)!, "~" + Path.GetFileName(_path) + ".tmp") })
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            FileDeleted = !File.Exists(_path);
            if (_ns is not null)
            {
                _sta.Invoke(() =>
                {
                    dynamic? still = FindStoreByPath();
                    var present = still is not null;
                    Release(still);
                    StoresAfter = (int)_ns!.Stores.Count;
                    if (present) throw new InvalidOperationException("Test-PST steht nach RemoveStore noch in Session.Stores.");
                });
            }
            try
            {
                File.AppendAllText(Path.Combine(LiveGate.ScratchDir, "cleanup.log"),
                    $"{DateTime.Now:s} {Path.GetFileName(_path)}: Stores vorher={StoresBefore} nachher={StoresAfter}, " +
                    $"Store entfernt={(StoresAfter == StoresBefore)}, Datei gelöscht={FileDeleted}, Rest-Datei wiederverwendet={ReusedLeftover}" +
                    $"{(FallbackReason is null ? "" : ", Ausweichname wegen: " + FallbackReason)}{Environment.NewLine}");
            }
            catch (IOException) { }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { _sta.Invoke(() => { Release(_ns); _ns = null; }); } catch { }
            _sta.Dispose();
        }
        if (failure is not null) throw new InvalidOperationException("Aufräumen der Test-PST fehlgeschlagen: " + failure.Message, failure);
    }

    internal static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }
}
