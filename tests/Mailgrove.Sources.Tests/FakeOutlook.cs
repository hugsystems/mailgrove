using System.Dynamic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Mailgrove.Sources.Outlook;

namespace Mailgrove.Sources.Tests;

/// <summary>
/// The Outlook object model in memory, late-bound (DynamicObject) like the real COM objects, so the tests run the real
/// <see cref="OutlookComSession"/> (Walk, GetItems, StepOnce/Next, GetItemById, ExportMsg) without Outlook. One PST store.
/// </summary>
internal sealed class FakeOutlook : IDisposable
{
    public const string StoreId = "STORE1";
    private static readonly DateTime NoDate = new(4501, 1, 1);

    public static COMException NotFound() => new("An object could not be found.", unchecked((int)0x8004010F));
    public static COMException Failed() => new("The operation failed.", unchecked((int)0x80004005));

    /// <summary>One item. <see cref="Delivery"/> is what the store holds (it decides what a Restrict finds); <see cref="Fail"/> is what a read does.</summary>
    internal sealed class Item(string id, DateTime? deliveryUtc)
    {
        public string Id { get; set; } = id;
        /// <summary>The id it had first; subject, Message-ID and content name it.</summary>
        public string Name { get; } = id;
        public DateTime? Delivery { get; } = deliveryUtc;
        public int Class { get; set; } = 43;
        public DateTime SentOn { get; set; } = new(2019, 5, 6, 7, 8, 9);
        public bool Sent { get; set; } = true;
        /// <summary>A ReportItem has no ReceivedTime at all (a missing member, not a COM error).</summary>
        public bool HasReceivedTime { get; set; } = true;
        /// <summary>false: the item has no Message-ID, so only its EntryID says that it is the same mail.</summary>
        public bool HasMessageId { get; set; } = true;
        /// <summary>The exported .msg is filled up to this many characters.</summary>
        public int ExportSize { get; set; }
        /// <summary>What the user has written into the item.</summary>
        public string Text { get; set; } = "";
        /// <summary>Member name (or "delivery" for the property accessor, "SaveAs", "*" for every member but EntryID and Parent) → the error of a read.</summary>
        public Dictionary<string, Func<Exception>> Fail { get; } = new();
        public Folder Folder { get; set; } = null!;

        public Exception? ErrorOf(string member) =>
            Fail.TryGetValue(member, out var f) || (member is not ("EntryID" or "Parent") && Fail.TryGetValue("*", out f)) ? f() : null;
    }

    internal sealed class Folder(string name, string id, Folder? parent)
    {
        public string Name { get; } = name;
        public string Id { get; } = id;
        public Folder? Parent { get; } = parent;
        public List<Folder> Children { get; } = [];
        public List<Item> Items { get; } = [];
    }

    private readonly Folder _root = new("Archive", "FID-ROOT", null);
    private readonly Dictionary<string, Folder> _folders = new();
    private readonly ManualResetEventSlim _released = new();

    /// <summary>Like real Outlook: no two exports of an item have the same bytes, so the hash does not recognise it.</summary>
    public bool UniqueExports { get; set; }
    private int _exports;
    public string? TrashPath { get; set; }
    /// <summary>Like a PST file (measured with real Outlook): an item gets a new EntryID when it is moved.</summary>
    public bool NewIdOnMove { get; set; }
    /// <summary>The region of Windows ("en-US"), by which Outlook reads a date in a filter. Null: the one of this PC.</summary>
    public string? Region { get; set; }
    /// <summary>GetItemFromID fails with this for an id (null = no error).</summary>
    public Func<string, Exception?>? OpenFails { get; set; }
    /// <summary>GetItemFromID never answers for these ids (until the fake is disposed).</summary>
    public HashSet<string> Hangs { get; } = [];
    /// <summary>Reading the store itself fails (not reachable).</summary>
    public bool StoreUnreachable { get; set; }
    /// <summary>The ids GetItemFromID was asked for by the retry (not by an export), in order.</summary>
    public List<string> Opened { get; } = [];
    /// <summary>GetNext/GetFirst never answers in this folder.</summary>
    public string? HangingFolder { get; set; }

    [System.Runtime.CompilerServices.IndexerName("ByPath")]
    public Folder this[string path]
    {
        get
        {
            if (_folders.TryGetValue(path, out var known)) return known;
            var cut = path.LastIndexOf('/');
            var parent = cut < 0 ? _root : this[path[..cut]];
            var folder = new Folder(path[(cut + 1)..], "FID-" + path, parent);
            parent.Children.Add(folder);
            return _folders[path] = folder;
        }
    }

    public Item Add(string path, string id, DateTimeOffset? received)
    {
        var item = new Item(id, received?.UtcDateTime) { Folder = this[path] };
        this[path].Items.Add(item);
        return item;
    }

    public void Move(Item item, string path)
    {
        item.Folder.Items.Remove(item);
        item.Folder = this[path];
        this[path].Items.Add(item);
        if (NewIdOnMove) item.Id += "'";
    }

    public void Remove(Item item) => item.Folder.Items.Remove(item);

    public void Dispose() => _released.Set();

    private void Hang() => _released.Wait(TimeSpan.FromSeconds(30));

    // ---- the late-bound objects ------------------------------------------------------------------------

    private sealed class Late(Func<string, object?> get) : DynamicObject
    {
        public static readonly object Missing = new();

        public override bool TryGetMember(GetMemberBinder binder, out object? result)
        {
            result = get(binder.Name);
            return !ReferenceEquals(result, Missing);                       // missing member: RuntimeBinderException
        }

        public override bool TryInvokeMember(InvokeMemberBinder binder, object?[]? args, out object? result)
        {
            result = get(binder.Name);
            if (result is not Func<object?[], object?> method) return false;
            result = method(args ?? []);
            return true;
        }
    }

    private static Func<object?[], object?> Method(Func<object?[], object?> body) => body;

    public object Namespace => new Late(name => name switch
    {
        "Stores" => new List<object> { StoreObject() },
        "GetStoreFromID" => Method(_ => StoreObject()),
        "GetFolderFromID" => Method(a => FolderObject(_folders.Values.First(f => f.Id == (string)a[0]!))),
        "GetItemFromID" => Method(a => OpenItem((string)a[0]!)),
        _ => Late.Missing,
    });

    private object OpenItem(string id)
    {
        Opened.Add(id);
        if (Hangs.Contains(id)) Hang();
        if (OpenFails?.Invoke(id) is { } error) throw error;
        var item = _folders.Values.SelectMany(f => f.Items).FirstOrDefault(i => i.Id == id) ?? throw NotFound();
        return ItemObject(item);
    }

    private object StoreObject() => new Late(name => name switch
    {
        "StoreID" => StoreId,
        "DisplayName" => "Archive",
        "FilePath" => @"C:\mail\archive.pst",
        "ExchangeStoreType" => 3,
        "GetRootFolder" => Method(_ => StoreUnreachable && Opened.Count > 0 ? throw Failed() : FolderObject(_root)),
        "GetDefaultFolder" => Method(_ => TrashPath is null ? throw NotFound() : FolderObject(this[TrashPath])),
        _ => Late.Missing,
    });

    private object FolderObject(Folder folder) => new Late(name => name switch
    {
        "Class" => 2,
        "Name" => folder.Name,
        "EntryID" => folder.Id,
        "DefaultItemType" => 0,
        "Folders" => folder.Children.Select(FolderObject).ToList(),
        "Items" => ItemsObject(folder, folder.Items),
        "Parent" => folder.Parent is null ? new Late(n => n == "Class" ? 1 : Late.Missing) : FolderObject(folder.Parent),
        _ => Late.Missing,
    });

    private object ItemsObject(Folder folder, List<Item> source)
    {
        var list = source.ToList();
        var next = 0;
        object? Step()
        {
            if (HangingFolder is not null && ReferenceEquals(folder, this[HangingFolder])) Hang();
            return next < list.Count ? ItemObject(list[next++]) : null;
        }
        return new Late(name => name switch
        {
            "Restrict" => Method(a => ItemsObject(folder, Restrict(folder.Items, (string)a[0]!))),
            "Sort" => Method(_ => { list = list.OrderBy(i => i.Delivery ?? NoDate).ToList(); return null; }),
            "GetFirst" => Method(_ => { next = 0; return Step(); }),
            "GetNext" => Method(_ => Step()),
            _ => Late.Missing,
        });
    }

    private List<Item> Restrict(List<Item> items, string filter)
    {
        if (filter == OutlookComSession.UndatedFilter) return items.Where(i => i.Delivery is null).ToList();
        DateTime? Bound(string op) => Regex.Match(filter, @"\[ReceivedTime\] " + op + " '([^']+)'") is { Success: true } m
            ? ReadDate(m.Groups[1].Value).ToUniversalTime() : null;
        var (from, before) = (Bound(">="), Bound("<"));
        return items.Where(i => i.Delivery is { } d && (from is null || d >= from) && (before is null || d < before)).ToList();
    }

    /// <summary>The date parser of Windows for automation: in the order of the region, and in another one when that makes no date ("12/25/2026" is 25 December everywhere).</summary>
    private DateTime ReadDate(string text)
    {
        var region = Region is null ? 0x0400u : (uint)CultureInfo.GetCultureInfo(Region).LCID;
        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(VarDateFromStr(text, region, 0, out var date));
        return DateTime.SpecifyKind(DateTime.FromOADate(date), DateTimeKind.Local);
    }

    [System.Runtime.InteropServices.DllImport("oleaut32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int VarDateFromStr(string text, uint lcid, uint flags, out double date);

    private object ItemObject(Item item) => new Late(name =>
    {
        if (name != "SaveAs" && item.ErrorOf(name) is { } error) throw error;
        return name switch
        {
            "Class" => item.Class,
            "EntryID" => item.Id,
            "Subject" => "Subject " + item.Name,
            "SenderName" => "Alex Meyer",
            "SenderEmailType" => "SMTP",
            "SenderEmailAddress" => "alex.meyer@example.com",
            "ReceivedTime" => item.HasReceivedTime ? item.Delivery?.ToLocalTime() ?? NoDate : Late.Missing,
            "SentOn" => item.SentOn,
            "CreationTime" => item.SentOn,
            "Sent" => item.Sent,
            "Size" => 100,
            "Parent" => FolderObject(item.Folder),
            "PropertyAccessor" => new Late(n => n != "GetProperty" ? Late.Missing : Method(a => Property(item, (string)a[0]!))),
            "SaveAs" => Method(a =>
            {
                if (item.ErrorOf("SaveAs") is { } saveError) throw saveError;
                File.WriteAllText((string)a[0]!, ("MSG:" + item.Name + item.Text + (UniqueExports ? "#" + ++_exports : "")).PadRight(item.ExportSize));
                return null;
            }),
            _ => Late.Missing,
        };
    });

    private static object? Property(Item item, string tag)
    {
        if (tag.EndsWith("0x1035001F", StringComparison.Ordinal)) return item.HasMessageId ? "<" + item.Name + "@example.com>" : throw NotFound();
        if (!tag.EndsWith("0x0E060040", StringComparison.Ordinal)) throw NotFound();
        if (item.ErrorOf("delivery") is { } error) throw error;
        return item.Delivery ?? throw NotFound();
    }
}
