using System;
using System.Collections.Generic;
using Microsoft.Win32;
using Mailgrove.OutlookAddin;

namespace Mailgrove.OutlookAddin.Tests
{
    public sealed class FakeMail : IMailItemData
    {
        public string? SenderEmailType { get; set; } = "SMTP";
        public string? SenderEmailAddress { get; set; } = "anna@example.org";
        public string? SenderName { get; set; } = "Anna";
        public string? ExchangeSmtp { get; set; }
        public string? PropertySmtp { get; set; }
        public string? Subject { get; set; } = "Hallo";
        public string? ConversationTopic { get; set; } = "Hallo";
        public bool Disposed { get; private set; }
        public bool ThrowOnSubject { get; set; }
        public string? GetExchangePrimarySmtp() { return ExchangeSmtp; }
        public string? GetPropertyAccessorSmtp() { return PropertySmtp; }
        string? IMailItemData.Subject { get { if (ThrowOnSubject) throw new InvalidOperationException("boom"); return Subject; } }
        public void Dispose() { Disposed = true; }
    }

    public sealed class FakeShell : IShellLauncher
    {
        public List<string> Opened { get; } = new List<string>();
        public Exception? Throw { get; set; }
        public void Open(string url) { if (Throw != null) throw Throw; Opened.Add(url); }
    }

    public sealed class FakeNotifier : IUserNotifier
    {
        public List<string> Messages { get; } = new List<string>();
        public void Show(string message) { Messages.Add(message); }
    }

    public sealed class FakeLog : IAddinLog
    {
        public List<string> Entries { get; } = new List<string>();
        public void Info(string message) { Entries.Add("I " + message); }
        public void Warn(string message) { Entries.Add("W " + message); }
        public void Error(string message, Exception? ex) { Entries.Add("E " + message + (ex != null ? " | " + ex.GetType().Name : "")); }
    }

    public sealed class FakeRibbonControl : IRibbonControl
    {
        public string Id { get; set; } = "x";
        public object? Context { get; set; }
        public string Tag { get; set; } = "";
    }

    public sealed class TestRegistryRoot : IDisposable
    {
        public string Path { get; } = @"Software\MailgroveTest_" + Guid.NewGuid().ToString("N");
        public RegistryKey Root { get; }
        public TestRegistryRoot() { using (var h = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)) Root = h.CreateSubKey(Path)!; }
        public void Dispose()
        {
            Root.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(Path, false);
            using (var k = Registry.CurrentUser.OpenSubKey(Path))
                if (k != null) throw new InvalidOperationException("Test key not removed: " + Path);
        }
    }
}
