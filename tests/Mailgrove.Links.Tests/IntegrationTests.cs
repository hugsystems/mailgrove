using System;
using Microsoft.Win32;
using Mailgrove.Links;
using Xunit;

namespace Mailgrove.Links.Tests
{
    public class ProtocolSyncTests
    {
        private const string Exe = @"C:\Apps\Mailgrove\Mailgrove.App.exe";

        [Fact]
        public void EnsureCurrent_registers_when_missing()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            Assert.Equal(ProtocolSyncResult.Registered, reg.EnsureCurrent(Exe));
            Assert.Equal(Exe, reg.GetStatus().ExecutablePath);
        }

        [Fact]
        public void EnsureCurrent_does_nothing_when_it_already_points_to_this_exe()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);
            // Mark the key: an unneeded rewrite would remove the marker (Register recreates the values, not the key, so use a value in the command key).
            using (var cmd = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme + @"\shell\open\command", true)!)
                cmd.SetValue("marker", "1");
            Assert.Equal(ProtocolSyncResult.AlreadyCurrent, reg.EnsureCurrent(Exe));
            using var after = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme + @"\shell\open\command")!;
            Assert.Equal("1", after.GetValue("marker"));
        }

        [Fact]
        public void EnsureCurrent_ignores_case_of_the_path()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);
            Assert.Equal(ProtocolSyncResult.AlreadyCurrent, reg.EnsureCurrent(Exe.ToUpperInvariant()));
        }

        [Fact]
        public void EnsureCurrent_updates_when_it_points_to_another_exe()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(@"D:\old\Other.exe");
            Assert.Equal(ProtocolSyncResult.Updated, reg.EnsureCurrent(Exe));
            Assert.Equal(Exe, reg.GetStatus().ExecutablePath);
        }

        [Fact]
        public void EnsureCurrent_repairs_a_command_without_the_link_argument()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);
            using (var cmd = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme + @"\shell\open\command", true)!)
                cmd.SetValue("", "\"" + Exe + "\"");
            Assert.Equal(ProtocolSyncResult.Updated, reg.EnsureCurrent(Exe));
            Assert.Equal("\"" + Exe + "\" \"%1\"", reg.GetStatus().Command);
        }

        [Fact]
        public void EnsureCurrent_validates_the_path_like_Register()
        {
            using var t = new TestRegistryRoot();
            Assert.Throws<ArgumentException>(() => new ProtocolRegistration(t.Root).EnsureCurrent("relative.exe"));
        }
    }

    public class AutostartRegistrationTests
    {
        private const string Exe = @"C:\Apps\Mailgrove\Mailgrove.App.exe";

        [Fact]
        public void Enable_writes_a_run_value_with_the_tray_argument()
        {
            using var t = new TestRegistryRoot();
            var auto = new AutostartRegistration(t.Root);
            Assert.False(auto.IsEnabled);
            auto.Enable(Exe);
            Assert.True(auto.IsEnabled);
            using var run = t.Root.OpenSubKey(AppIdentity.AutostartSubKey)!;
            Assert.Equal("\"" + Exe + "\" " + AppIdentity.AutostartTrayArgument, run.GetValue(AppIdentity.AutostartValueName));
        }

        [Fact]
        public void Disable_removes_only_its_own_value_and_is_idempotent()
        {
            using var t = new TestRegistryRoot();
            using (var run = t.Root.CreateSubKey(AppIdentity.AutostartSubKey)!) run.SetValue("Foreign", "x.exe");
            var auto = new AutostartRegistration(t.Root);
            auto.Enable(Exe);
            auto.Disable();
            auto.Disable();
            Assert.False(auto.IsEnabled);
            using var after = t.Root.OpenSubKey(AppIdentity.AutostartSubKey)!;
            Assert.Equal("x.exe", after.GetValue("Foreign"));
            Assert.Null(after.GetValue(AppIdentity.AutostartValueName));
        }

        [Fact]
        public void Disable_without_a_run_key_does_not_throw_or_create_it()
        {
            using var t = new TestRegistryRoot();
            new AutostartRegistration(t.Root).Disable();
            using var run = t.Root.OpenSubKey(AppIdentity.AutostartSubKey);
            Assert.Null(run);
        }

        [Fact]
        public void IsEnabledFor_compares_the_exe_so_a_moved_app_is_detected()
        {
            using var t = new TestRegistryRoot();
            var auto = new AutostartRegistration(t.Root);
            auto.Enable(Exe);
            Assert.True(auto.IsEnabledFor(Exe));
            Assert.False(auto.IsEnabledFor(@"D:\elsewhere\Mailgrove.App.exe"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("relative.exe")]
        [InlineData("C:\\a\"b.exe")]
        public void Enable_rejects_bad_paths(string path)
        {
            using var t = new TestRegistryRoot();
            Assert.Throws<ArgumentException>(() => new AutostartRegistration(t.Root).Enable(path));
        }
    }

    public class ActivationRequestTests
    {
        [Fact]
        public void Parses_a_search_link()
        {
            var r = ActivationRequest.Parse(new[] { "mailgrove://search?q=Rechnung&from=a%40b.example&account=lima" });
            Assert.NotNull(r.Link);
            Assert.Equal("Rechnung", r.Link!.Query);
            Assert.Equal("a@b.example", r.Link.From);
            Assert.Equal("lima", r.Link.Account);
            Assert.True(r.HasWork);
        }

        [Fact]
        public void Parses_search_option_with_text()
        {
            var r = ActivationRequest.Parse(new[] { "--search", "Rechnung 2024" });
            Assert.Null(r.Link);
            Assert.Equal("Rechnung 2024", r.SearchText);
            Assert.Equal("Rechnung 2024", r.ToSearchLink()!.Query);
        }

        [Fact]
        public void Link_wins_over_search_option()
        {
            var r = ActivationRequest.Parse(new[] { "--search", "alt", "mailgrove://search?q=neu" });
            Assert.Equal("neu", r.ToSearchLink()!.Query);
        }

        [Fact]
        public void Invalid_link_is_ignored_and_flagged()
        {
            var r = ActivationRequest.Parse(new[] { "mailgrove://search?q=%ZZ" });
            Assert.Null(r.Link);
            Assert.True(r.IgnoredInvalidLink);
            Assert.False(r.HasWork);
        }

        [Fact]
        public void Foreign_scheme_is_not_a_link()
        {
            var r = ActivationRequest.Parse(new[] { "https://example.com/?q=1" });
            Assert.Null(r.Link);
            Assert.False(r.IgnoredInvalidLink);
        }

        [Fact]
        public void Open_link_is_empty_link_without_search_text()
        {
            var r = ActivationRequest.Parse(new[] { "mailgrove://open" });
            Assert.NotNull(r.Link);
            Assert.True(r.Link!.IsEmpty);
            Assert.True(r.HasWork);
        }

        [Fact]
        public void No_arguments_means_no_work()
        {
            var r = ActivationRequest.Parse(new string[0]);
            Assert.False(r.HasWork);
            Assert.Null(r.ToSearchLink());
        }

        [Fact]
        public void Other_options_are_skipped_and_tray_is_detected()
        {
            var r = ActivationRequest.Parse(new[] { "--demo", "--tray", "--theme", "dark", "--search", "x" });
            Assert.True(r.Tray);
            Assert.Equal("x", r.SearchText);
        }

        [Fact]
        public void Search_option_without_value_is_ignored()
        {
            var r = ActivationRequest.Parse(new[] { "--search" });
            Assert.Null(r.SearchText);
        }

        [Fact]
        public void Search_text_is_trimmed_capped_and_stripped_of_control_characters()
        {
            var r = ActivationRequest.Parse(new[] { "--search", "  a\u0001b  " });
            Assert.Equal("a b", r.SearchText);
            var longText = new string('x', SearchLinks.MaxQueryLength + 50);
            Assert.Equal(SearchLinks.MaxQueryLength, ActivationRequest.Parse(new[] { "--search", longText }).SearchText!.Length);
        }

        [Fact]
        public void ParseCommandLine_handles_quotes_like_windows()
        {
            var r = ActivationRequest.ParseCommandLine("\"C:\\Program Files\\App\\Mailgrove.App.exe\" --search \"zwei Worte\" mailgrove://open");
            Assert.Equal("zwei Worte", r.SearchText);
            Assert.NotNull(r.Link);
        }

        [Fact]
        public void ParseCommandLine_of_redirected_arguments_without_exe()
        {
            var r = ActivationRequest.ParseCommandLine("--search \"a b\"");
            Assert.Equal("a b", r.SearchText);
        }

        [Theory]
        [InlineData("", new string[0])]
        [InlineData("a b  c", new[] { "a", "b", "c" })]
        [InlineData("\"a b\" c", new[] { "a b", "c" })]
        [InlineData("a\\\"b", new[] { "a\"b" })]
        [InlineData("\"a\\\\\" b", new[] { "a\\", "b" })]
        [InlineData("a\\\\b", new[] { "a\\\\b" })]
        [InlineData("\"\" x", new[] { "", "x" })]
        public void SplitCommandLine_follows_the_windows_rules(string line, string[] expected)
        {
            Assert.Equal(expected, ActivationRequest.SplitCommandLine(line));
        }
    }
}
