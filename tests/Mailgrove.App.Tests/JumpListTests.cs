using System.Text;
using Mailgrove.App.Services.Integration;
using Mailgrove.Links;

namespace Mailgrove.App.Tests;

/// <summary>Writes a jump list for a throw-away AppUserModelID, finds it on disk and deletes it again.</summary>
public class JumpListTests
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent\CustomDestinations");


    private static List<string> FilesContaining(string text)
    {
        var result = new List<string>();
        if (!Directory.Exists(Dir)) return result;
        var needle = Encoding.Unicode.GetBytes(text);
        foreach (var f in Directory.GetFiles(Dir, "*.customDestinations-ms"))
        {
            byte[] data;
            try { data = File.ReadAllBytes(f); } catch (IOException) { continue; }
            if (data.AsSpan().IndexOf(needle) >= 0) result.Add(f);
        }
        return result;
    }

    [Fact]
    public void Search_task_is_written_to_the_jump_list_and_removed_again()
    {
        var id = "MailgroveTest." + Guid.NewGuid().ToString("N");
        var exe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        // A real installation of the app may already own a jump list with the same label: only files that appear
        // during this test count, so pre-existing lists of the user are neither required to be absent nor touched.
        var before = FilesContaining(AppIdentity.JumpListSearchLabel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            JumpListBuilder.Apply(exe, id);
            Assert.True(FilesContaining(AppIdentity.JumpListSearchLabel).Any(f => !before.Contains(f)), "Titel der Aufgabe steht in einer neuen Sprunglistendatei");
            Assert.True(FilesContaining(JumpListBuilder.SearchLinkArgument).Any(f => !before.Contains(f)), "Argument mailgrove://search steht in der neuen Sprunglistendatei");
        }
        finally { JumpListBuilder.Delete(id); }
        Assert.DoesNotContain(FilesContaining(AppIdentity.JumpListSearchLabel), f => !before.Contains(f));   // cleaned up
    }
}
