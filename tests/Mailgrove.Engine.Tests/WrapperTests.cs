using System.Reflection;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Sources.Imap;
using Mailgrove.Sources.Outlook;
using Mailgrove.Sources.Pst;
using Mailgrove.Store;

namespace Mailgrove.Engine.Tests;

/// <summary>
/// The engine asks a store or a source with "is" for what it can do besides. A class that wraps another one and does not announce such an interface hides it, and nobody notices: nothing fails, something just
/// does not happen. So every wrapper is compared with what it wraps.
/// </summary>
public sealed class WrapperTests
{
    private static readonly Type[] Wrapped = [typeof(IArchiveStore), typeof(IReplicaStore), typeof(IMailSource), typeof(ISearchIndex), typeof(IMessageParser)];

    private const string OnlyReads = "only for reading: nothing is written, noted or deleted through it";
    private const string Chosen = "ModeTaggedSource.Create chooses the class that announces what the source can do (see the test below)";

    /// <summary>What a wrapper does not pass on, on purpose. An entry that is not true any more fails too.</summary>
    private static readonly Dictionary<string, string> OnPurpose = new()
    {
        ["ReadOnlyArchiveStore hides IConfirmsEvents"] = OnlyReads,
        ["ReadOnlyArchiveStore hides IJournalWriter"] = OnlyReads,
        ["ReadOnlyArchiveStore hides IReplicaStore"] = OnlyReads + "; the commands for the copies use ReplicaView",
        ["ReplicaView hides IArchiveStore"] = "state of the copies and planning; its property Archive is the archive for reading",
        ["ReplicaView hides IConfirmsEvents"] = OnlyReads,
        ["ReplicaView hides IJournalWriter"] = OnlyReads,
        ["SettingsBoundArchiveStore hides IConfirmsEvents"] = "the window of the app shows emails with it; runs, which delete, are made by the agent with a store of its own",
        ["SettingsBoundArchiveStore hides IJournalWriter"] = "the same; the agent removes duplicates",
        ["SettingsBoundArchiveStore hides IReplicaStore"] = "the same; the app opens a ReplicaView for the copies",
        ["JournalTapStore hides IConfirmsEvents"] = "only for the index that is rebuilt in a restore, which reads the journal and the emails",
        ["JournalTapStore hides IJournalWriter"] = "the same",
        ["JournalTapStore hides IReplicaStore"] = "the same",
        ["ModeTaggedSource hides IDeletableSource"] = Chosen,
        ["ModeTaggedSource hides IChangingSource"] = Chosen,
        ["DeletableModeTaggedSource hides IChangingSource"] = Chosen,
    };

    private static List<Type> Classes()
    {
        var names = Directory.GetFiles(AppContext.BaseDirectory, "Mailgrove.*.dll").Select(f => Path.GetFileNameWithoutExtension(f)).Where(n => !n.Contains("Test"));
        return names.SelectMany(n => Assembly.Load(n).GetTypes()).Where(t => t is { IsClass: true, IsAbstract: false }).ToList();
    }

    private static IEnumerable<Type> Ours(Type t) => t.GetInterfaces().Where(i => i.Assembly.GetName().Name!.StartsWith("Mailgrove.", StringComparison.Ordinal));

    /// <summary>What the fields of this class hold, also in lists and in its base classes.</summary>
    private static IEnumerable<Type> Inside(Type t)
    {
        for (var c = t; c is not null && c != typeof(object); c = c.BaseType)
            foreach (var f in c.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                foreach (var held in f.FieldType.IsArray ? [f.FieldType.GetElementType()!] : f.FieldType.IsGenericType ? f.FieldType.GetGenericArguments() : new[] { f.FieldType }) yield return held;
    }

    private static List<(Type Wrapper, List<Type> Inner)> Wrappers()
    {
        var classes = Classes();
        return classes.Select(w => (w, Inside(w).Distinct().Where(h => h != w && Wrapped.Any(k => k.IsAssignableFrom(w) && k.IsAssignableFrom(h)))
            .SelectMany(h => h.IsInterface ? classes.Where(h.IsAssignableFrom) : [h]).Distinct().ToList())).Where(x => x.Item2.Count > 0).ToList();
    }

    [Fact]
    public void No_wrapper_hides_what_the_wrapped_class_can_do()
    {
        var wrappers = Wrappers();
        Assert.Superset(new HashSet<string> { "FlushReportingArchiveStore", "SettingsBoundArchiveStore", "ReadOnlyArchiveStore", "ReplicaView", "JournalTapStore", "ReplicatedArchiveStore", "ModeTaggedSource", "DeletableModeTaggedSource", "ChangingModeTaggedSource" },
            wrappers.Select(w => w.Wrapper.Name).ToHashSet());
        var hidden = wrappers.SelectMany(w => w.Inner.SelectMany(Ours).Distinct().Except(Ours(w.Wrapper)).Select(i => $"{w.Wrapper.Name} hides {i.Name}"));
        Assert.Equal(OnPurpose.Keys.Order(StringComparer.Ordinal), hidden.Order(StringComparer.Ordinal));
    }

    /// <summary>A member with a default in the interface: the compiler says nothing when a wrapper does not pass it on, and the default answers instead of the wrapped class.</summary>
    [Fact]
    public void No_wrapper_leaves_an_answer_to_the_default_of_the_interface()
    {
        var open = Wrappers().SelectMany(w => Ours(w.Wrapper).SelectMany(i => w.Wrapper.GetInterfaceMap(i).TargetMethods)
            .Where(m => m?.DeclaringType is { IsInterface: true })
            // Calls the other overload with the marks, and that one has no default.
            .Where(m => m.Name != nameof(IArchiveStore.LocateAsync) || m.GetParameters().Length != 3)
            .Select(m => $"{w.Wrapper.Name}: {m.Name}({m.GetParameters().Length})"));
        Assert.Empty(open);
        Assert.True(typeof(IArchiveStore).GetMethods().Single(m => m.Name == nameof(IArchiveStore.LocateAsync) && m.GetParameters().Length == 4).IsAbstract);
    }

    private sealed class Changing : IMailSource, IDeletableSource, IChangingSource
    {
        public SourceMessage Found { get; } = new(new MessageEnvelope { AccountId = "a", FolderPath = "Inbox", Source = SourceKind.OutlookStore, SourceItemId = "1", Format = MessageFormat.Msg }, _ => throw new NotSupportedException());
        public SourceKind Kind => SourceKind.OutlookStore;
        public SourceCursor CurrentCursor => new("a", "0");
        public IReadOnlySet<string> LeftAlone { get; } = new HashSet<string> { "left" };
        public IAsyncEnumerable<SourceMessage> EnumerateAsync(SourceCursor? cursor, SourceFilter filter, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(IReadOnlyList<MessageEnvelope> items, bool permanent, CancellationToken ct) => throw new NotSupportedException();
        public Task EnsureDeletableAsync(CancellationToken ct) => throw new InvalidOperationException("nothing can be deleted here");
        public Task<SourceMessage?> FindAsync(MessageEnvelope item, CancellationToken ct) => Task.FromResult<SourceMessage?>(Found);
        public Task<bool?> ExistsAsync(string id, CancellationToken ct) => Task.FromResult<bool?>(id == "there" ? true : null);
    }

    /// <summary>A PST account is read through Outlook, and Outlook only deletes what was read again before. The wrapper must say that the source can do that, and must not say it about one that cannot.</summary>
    [Fact]
    public async Task A_source_with_a_mode_announces_exactly_what_the_source_in_it_can_do()
    {
        var account = new AccountSettings { Id = "p", DisplayName = "p", Kind = SourceKind.PstFile, PstFilePath = @"D:\x.pst", ImapHost = "h", CredentialTarget = "t" };
        var none = new Dictionary<string, (string, string)>().AsCredentialStore();
        IMailSource[] sources = [new PstFileSource(account), new ImapMailSource(account, none), new OutlookComMailSource(account), new FolderSource("a", SourceKind.OutlookStore, [], []), new FakeDeletableSource("a", []), new FakeMailSource("a", [])];
        Assert.Empty(Classes().Where(t => typeof(IMailSource).IsAssignableFrom(t) && !typeof(ModeTaggedSource).IsAssignableFrom(t)).Except(sources.Select(s => s.GetType())));
        foreach (var source in sources)
        {
            var tagged = ModeTaggedSource.Create("x", source);
            Assert.Equal((source is IDeletableSource, source is IChangingSource), (tagged is IDeletableSource, tagged is IChangingSource));
            Assert.Empty(Ours(source.GetType()).Except(Ours(tagged.GetType())));
        }
        // And what it announces comes from the source in it: an item that was left alone must not count as deleted.
        var changing = new Changing();
        var wrapped = Assert.IsAssignableFrom<IChangingSource>(ModeTaggedSource.Create("x", changing));
        Assert.Equal(["left"], wrapped.LeftAlone);
        Assert.Equal((true, null), (await wrapped.ExistsAsync("there", default), await wrapped.ExistsAsync("?", default)));
        Assert.Same(changing.Found, await wrapped.FindAsync(changing.Found.Envelope, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapped.EnsureDeletableAsync(default));
        var factory = RealBackend.CreateSources(new AppSettings { PstImport = PstImportMode.OutlookCom }, none, () => true);
        Assert.IsAssignableFrom<IChangingSource>(factory.Create(account));
    }
}
