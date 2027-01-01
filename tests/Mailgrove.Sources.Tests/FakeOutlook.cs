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
    internal sealed class Item(string id, DateTime? deliveryUtc, string? name = null)
    {
        public string Id { get; set; } = id;
        /// <summary>The id it had first; subject, Message-ID and content name it.</summary>
        public string Name { get; } = name ?? id;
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
        public string Text { get; private set; } = "";
        /// <summary>When the item was saved last (UTC). Outlook sets it with every change, also of a flag or a category.</summary>
        public DateTime? Modified { get; set; } = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public List<string> Categories { get; private set; } = [];
        /// <summary>0 none, 1 complete, 2 flagged, as in Outlook.</summary>
        public int Flag { get; private set; }
        public string FlagText { get; private set; } = "";
        public DateTime? Due { get; private set; }
        /// <summary>The user changes the item and saves it.</summary>
        public void Edit(string text) { Text = text; Saved(); }
        /// <param name="flag">0 takes the flag away, and with it its text and date.</param>
        public void Mark(int flag, string text = "", DateTime? due = null)
        {
            HadFlag |= Flag != 0;
            (Flag, FlagText, Due) = flag == 0 ? (0, "", null) : (flag, text, due);
            Saved();
        }
        /// <summary>It was flagged once. When it is not any more, Outlook leaves something behind in the exported file (see <see cref="MarkedMsg"/>).</summary>
        public bool HadFlag { get; set; }
        /// <summary>Only in real files: which delivery of the email this is (see <see cref="MarkedMsg"/>). 0: nothing of it.</summary>
        public int DeliveryNumber { get; set; }
        /// <summary>Only in real files: the address it was delivered to, in its headers.</summary>
        public string? DeliveredTo { get; set; }
        public void Categorize(params string[] categories) { Categories = [.. categories]; Saved(); }
        private void Saved() => Modified = (Modified ?? DateTime.UnixEpoch).AddMinutes(1);
        /// <summary>What a reader of the item sees, with flag and categories.</summary>
        public string State => $"{Name}|{Text}|{Marks}";
        public string Marks => Flag == 0 && Categories.Count == 0 ? "" : $"{Flag};{FlagText};{Due:yyyy-MM-dd};{string.Join(',', Categories)}";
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
    private int _exports, _deliveries = 1;
    /// <summary>An export is a real .msg file, with the properties that were measured in Outlook. Otherwise it is a line of text for <see cref="ComparingParser"/>.</summary>
    public bool RealFiles { get; set; }
    /// <summary>What a real file says, as the line of text it would be otherwise: by the hash of the file.</summary>
    public Dictionary<string, string> Exported { get; } = [];
    /// <summary>The address in the headers of a real file, by its hash.</summary>
    public Dictionary<string, string?> ExportedAddress { get; } = [];

    private void Export(Item item, string path)
    {
        var line = "MSG:" + item.Name + item.Text + (item.Marks.Length == 0 ? "" : ComparingParser.MarksSign + item.Marks) + (UniqueExports ? "#" + ++_exports : "");
        if (!RealFiles) { File.WriteAllText(path, line.PadRight(item.ExportSize)); return; }
        var file = new Mailgrove.Engine.Tests.MarkedMsg(item.Name, "Text" + item.Text, item.Flag, item.FlagText, [.. item.Categories], item.HasMessageId, Cleared: item.HadFlag, Delivery: item.DeliveryNumber,
            DueInDays: item.Due is { } due ? (due.Date - Mailgrove.Engine.Tests.MarkedMsg.Sent.Date).Days : null, DeliveryHeaders: item.DeliveredTo is { } address ? "Delivered-To: " + address : null).Bytes();
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();
        lock (Exported) (Exported[sha], ExportedAddress[sha]) = (line, item.DeliveredTo);
        File.WriteAllBytes(path, file);
    }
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

    /// <summary>Emails that were in the mailbox more than once, by their name.</summary>
    public HashSet<string> Copied { get; } = [];

    /// <summary>The same email a second time in the mailbox, delivered once more: another item with the same content, and with the marks that <paramref name="item"/> has now.</summary>
    public Item Copy(Item item, string path, string id)
    {
        var copy = new Item(id, item.Delivery, item.Name) { Folder = this[path], HasMessageId = item.HasMessageId, HadFlag = item.HadFlag, DeliveryNumber = item.DeliveryNumber == 0 ? 0 : ++_deliveries,
            DeliveredTo = item.DeliveredTo is null ? null : $"box{_deliveries % 4}@example.com" };
        copy.Edit(item.Text);
        copy.Mark(item.Flag, item.FlagText, item.Due);
        copy.Categorize([.. item.Categories]);
        this[path].Items.Add(copy);
        Copied.Add(item.Name);
        return copy;
    }

    public void Move(Item item, string path)
    {
        item.Folder.Items.Remove(item);
        item.Folder = this[path];
        this[path].Items.Add(item);
        if (NewIdOnMove) item.Id += "'";
    }

    public void Remove(Item item) => item.Folder.Items.Remove(item);

    /// <summary>Called right before an item leaves its folder by a deletion of the program.</summary>
    public Action<Item>? OnDelete { get; set; }
    /// <summary>The items the program has deleted, by their first id, in order.</summary>
    public List<string> Deleted { get; } = [];

    private void Delete(Item item)
    {
        var inTrash = TrashPath is not null && ReferenceEquals(item.Folder, this[TrashPath]);
        if (!inTrash) { OnDelete?.Invoke(item); Deleted.Add(item.Name); }
        if (inTrash || TrashPath is null) Remove(item); else Move(item, TrashPath);
    }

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
        "Store" => StoreObject(),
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
            "LastModificationTime" => item.Modified?.ToLocalTime() ?? throw Failed(),
            "Categories" => string.Join(", ", item.Categories),
            "FlagStatus" => item.Flag,
            "FlagRequest" => item.FlagText,
            "TaskDueDate" => item.Due ?? NoDate,
            "Delete" => Method(_ => { Delete(item); return null; }),
            "Move" => Method(_ => { OnDelete?.Invoke(item); Deleted.Add(item.Name); Move(item, TrashPath!); return ItemObject(item); }),
            "PropertyAccessor" => new Late(n => n != "GetProperty" ? Late.Missing : Method(a => Property(item, (string)a[0]!))),
            "SaveAs" => Method(a =>
            {
                if (item.ErrorOf("SaveAs") is { } saveError) throw saveError;
                Export(item, (string)a[0]!);
                return null;
            }),
            _ => Late.Missing,
        };
    });

    private static object? Property(Item item, string tag)
    {
        if (tag.EndsWith("0x1035001F", StringComparison.Ordinal)) return item.HasMessageId ? "<" + item.Name + "@example.com>" : throw NotFound();
        if (tag.EndsWith("0x30080040", StringComparison.Ordinal)) return item.Modified ?? throw Failed();
        if (!tag.EndsWith("0x0E060040", StringComparison.Ordinal)) throw NotFound();
        if (item.ErrorOf("delivery") is { } error) throw error;
        return item.Delivery ?? throw NotFound();
    }
}
