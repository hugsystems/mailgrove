using Mailgrove.Localization;
using Mailgrove.Composition;
using Mailgrove.Contracts;
using Mailgrove.Engine;
using Mailgrove.Store;

namespace Mailgrove.Agent;

/// <summary>
/// Composition root. <see cref="Current"/> is wired to the real Store / Index / Sources (<see cref="Mailgrove.Composition.RealBackend"/>).
/// Tests replace single parts (the properties are init-only: build a new root with <c>with</c> or <see cref="CreateReal"/>).
/// </summary>
public sealed record CompositionRoot
{
    public required Func<AppSettings, IArchiveStore> CreateStore { get; init; }
    /// <summary>The archive for commands that change nothing.</summary>
    public Func<AppSettings, IArchiveStore> CreateReadOnlyStore { get; init; } = s => RealBackend.CreateReadOnlyStore(s);
    public required Func<AppSettings, ISearchIndex> CreateIndex { get; init; }
    public required Func<IMessageParser> CreateParser { get; init; }
    public required Func<AppSettings, IMailSourceFactory> CreateSources { get; init; }
    /// <summary>True if at least one enabled storage target answers (a run with none is not started).</summary>
    public Func<AppSettings, bool> AnyStorageReachable { get; init; } = _ => true;
    /// <summary>Read-only view on the storage targets (copy status for "status"); null if there is none.</summary>
    public Func<AppSettings, IReplicaStore?> CreateView { get; init; } = _ => null;
    /// <summary>The Windows Credential Manager (passwords never live in settings.json).</summary>
    public Func<ICredentialStore> CreateCredentials { get; init; } = RealBackend.CreateCredentialStore;
    /// <summary>Finds the accounts of the classic Outlook profile ("account discover"). Starts Outlook in the background when it is called.</summary>
    public Func<IOutlookAccountDiscovery> CreateDiscovery { get; init; } = () => new Mailgrove.Sources.Outlook.OutlookAccountDiscovery();

    public static CompositionRoot Current { get; set; } = CreateReal();

    public static CompositionRoot CreateReal() => new()
    {
        AnyStorageReachable = s => StorageProbe.AnyPathReachable(s, TimeSpan.FromSeconds(15)),
        CreateStore = s => RealBackend.CreateStore(s),
        CreateView = s => RealBackend.CreateView(s),
        CreateIndex = RealBackend.CreateIndex,
        CreateParser = RealBackend.CreateParser,
        CreateSources = s => RealBackend.CreateSources(s, RealBackend.CreateCredentialStore()),
    };
}
