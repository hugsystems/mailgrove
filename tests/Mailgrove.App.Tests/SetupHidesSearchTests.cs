using System.Xml.Linq;
using Mailgrove.App.Services.Fakes;
using Mailgrove.App.ViewModels;
using Mailgrove.Contracts;

namespace Mailgrove.App.Tests;

/// <summary>During the setup there is nothing to search: the search box and "Advanced" are gone from the title bar and come back afterwards.</summary>
public class SetupHidesSearchTests
{
    private static (MainViewModel Main, OnboardingViewModel Setup) Create()
    {
        var settings = new StubSettings(new AppSettings());
        var reader = new ReadingPaneViewModel(new FakeArchiveStore(), new FakeMessageParser(), new RecordingLauncher());
        var main = new MainViewModel(new RecordingRun(), new ArchiveViewModel(new FakeSearchIndex(), reader, settings), settings, new StubStorageService());
        main.StopStorageChecks();
        var setup = new OnboardingViewModel(settings, new ScriptedStorage(), new MemoryCreds(), new FakeOutlookAccountDiscovery(), new RecordingRun(), new ScriptedImapTester(), new MappedDrives());
        return (main, setup);
    }

    [Fact]
    public void The_search_is_there_without_a_setup_and_gone_while_it_is_open()
    {
        var (main, setup) = Create();
        Assert.True(main.ShowSearch);
        var changed = new List<string?>();
        main.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        main.BeginSetup(setup);

        Assert.False(main.ShowSearch);
        Assert.Contains(nameof(main.ShowSearch), changed);
    }

    [Fact]
    public async Task Skipping_the_setup_brings_the_search_back()
    {
        var (main, setup) = Create();
        main.BeginSetup(setup);
        Assert.False(main.ShowSearch);
        await setup.SkipAsync();
        Assert.True(main.ShowSearch);
    }

    [Fact]
    public async Task Finishing_the_setup_brings_the_search_back()
    {
        var (main, setup) = Create();
        main.BeginSetup(setup);
        Assert.False(main.ShowSearch);
        await setup.FinishAsync(false);
        Assert.True(main.ShowSearch);
    }

    [Fact]
    public async Task Running_the_setup_again_hides_the_search_again_each_time()
    {
        var (main, setup) = Create();
        for (var i = 0; i < 3; i++)
        {
            main.BeginSetup(setup);   // the window reuses one view model for every run of the setup
            Assert.False(main.ShowSearch);
            await setup.SkipAsync();
            Assert.True(main.ShowSearch);
        }
    }

    /// <summary>The whole search area is one element in the flexible column: hiding it moves neither the title nor the space for the caption buttons.</summary>
    [Fact]
    public void The_title_bar_hides_search_box_and_advanced_button_together_and_keeps_its_columns()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mailgrove.sln"))) dir = dir.Parent;
        // with an artifacts folder outside the repository the tests do not run below the solution
        var root = dir?.FullName ?? SourceRoot();
        var xaml = XDocument.Load(Path.Combine(root, "src", "Mailgrove.App", "MainWindow.xaml"));
        XElement Named(string name) => xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);

        var area = Named("SearchArea");
        Assert.Equal("{x:Bind helpers:Vis.Show(ViewModel.ShowSearch), Mode=OneWay}", (string?)area.Attribute("Visibility"));
        Assert.Contains(Named("SearchBox"), area.Descendants());
        Assert.Contains(Named("AdvancedButton"), area.Descendants());

        var bar = Named("TitleBarGrid");
        Assert.Same(bar, area.Parent);
        Assert.Equal("48", (string?)bar.Attribute("Height"));
        Assert.Null(bar.Attribute("Visibility"));
        Assert.Equal("1", (string?)area.Attribute("Grid.Column"));
        Assert.Equal(["Auto", "*", "140"], bar.Elements().First().Elements().Select(c => (string?)c.Attribute("Width")));
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
}
