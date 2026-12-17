using System;
using Microsoft.Win32;
using Mailgrove.Links;
using Xunit;

namespace Mailgrove.Links.Tests
{
    /// <summary>Creates a uniquely named key below HKCU\Software and removes it again.</summary>
    public sealed class TestRegistryRoot : IDisposable
    {
        public string Path { get; } = @"Software\MailgroveTest_" + Guid.NewGuid().ToString("N");
        public RegistryKey Root { get; }

        public TestRegistryRoot() { Root = Registry.CurrentUser.CreateSubKey(Path)!; }

        public void Dispose()
        {
            Root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Path, false);
            using (var k = Registry.CurrentUser.OpenSubKey(Path))
                if (k != null) throw new InvalidOperationException("Test key not removed: " + Path);
        }
    }

    public class ProtocolRegistrationTests
    {
        private const string Exe = @"C:\Program Files\Mailgrove\Mailgrove.App.exe";

        [Fact]
        public void Register_writes_user_protocol_with_quoted_command()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);

            using var k = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme);
            Assert.NotNull(k);
            Assert.Equal(AppIdentity.ProtocolDisplayName, k!.GetValue(""));
            Assert.Equal("", k.GetValue("URL Protocol"));
            using var cmd = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme + @"\shell\open\command");
            Assert.Equal("\"" + Exe + "\" \"%1\"", cmd!.GetValue(""));
        }

        [Fact]
        public void Status_reports_registered_command_and_exe()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            Assert.False(reg.GetStatus().IsRegistered);
            reg.Register(Exe);
            var s = reg.GetStatus();
            Assert.True(s.IsRegistered);
            Assert.Equal(Exe, s.ExecutablePath);
            Assert.Equal("\"" + Exe + "\" \"%1\"", s.Command);
        }

        [Fact]
        public void Register_twice_overwrites_command()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);
            reg.Register(@"D:\neu\App.exe");
            Assert.Equal(@"D:\neu\App.exe", reg.GetStatus().ExecutablePath);
        }

        [Fact]
        public void Unregister_removes_everything_and_is_idempotent()
        {
            using var t = new TestRegistryRoot();
            var reg = new ProtocolRegistration(t.Root);
            reg.Register(Exe);
            reg.Unregister();
            reg.Unregister();
            using var k = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme);
            Assert.Null(k);
            Assert.False(reg.GetStatus().IsRegistered);
        }

        [Fact]
        public void Unregister_leaves_foreign_keys_with_same_name_alone()
        {
            using var t = new TestRegistryRoot();
            using (var k = t.Root.CreateSubKey(@"Classes\" + AppIdentity.ProtocolScheme)!)
                k.SetValue("", "something else"); // no "URL Protocol" value: not ours
            new ProtocolRegistration(t.Root).Unregister();
            using var after = t.Root.OpenSubKey(@"Classes\" + AppIdentity.ProtocolScheme);
            Assert.NotNull(after);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("relative\\app.exe")]
        [InlineData("C:\\a\"b\\app.exe")]
        public void Register_rejects_bad_paths(string path)
        {
            using var t = new TestRegistryRoot();
            Assert.Throws<ArgumentException>(() => new ProtocolRegistration(t.Root).Register(path));
        }

        [Fact]
        public void Register_does_not_touch_anything_outside_its_root()
        {
            using var t = new TestRegistryRoot();
            new ProtocolRegistration(t.Root).Register(Exe);
            using var real = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + AppIdentity.ProtocolScheme + @"\shell\open\command");
            // Only fails if the user really has the protocol registered for some other reason.
            if (real != null) Assert.NotEqual("\"" + Exe + "\" \"%1\"", real.GetValue("") as string);
        }
    }
}
