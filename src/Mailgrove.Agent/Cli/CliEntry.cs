using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mailgrove.Agent.Cli;

/// <summary>
/// The command-line entry of <c>Mailgrove.exe</c> (the window program). <c>Mailgrove.exe</c> shows the window when it gets no arguments,
/// <c>mailgrove://</c> links or <c>--search</c>; it runs the command line when the first word is a command (<c>status</c>, <c>search</c>,
/// <c>run</c>, <c>help</c>, ...). In that case it never creates a window and never starts the WinUI runtime.
/// <c>Mailgrove.com</c> (console program next to it) runs the same code and is what a terminal starts when you type <c>mailgrove</c>,
/// because a terminal waits for a console program but not for a window program.
/// </summary>
public static class CliEntry
{
    /// <summary>The optional first word <c>agent</c> (<c>Mailgrove.exe agent run --scheduled</c>) is the same as without it.</summary>
    public const string AgentWord = "agent";

    private static readonly Lazy<HashSet<string>> Verbs = new(() =>
        new HashSet<string>(CliRegistry.All.Select(c => c.Segments[0]), StringComparer.OrdinalIgnoreCase)
        {
            "help", "version", "--help", "-h", "-?", "/?", "--version", AgentWord,
        });

    private static readonly string[] GlobalOptions = ["--json", "--yes", "--lang", "--settings"];

    /// <summary>True when the arguments are a command-line call (known first word, after leading global options); false means: show the window.</summary>
    public static bool IsCliInvocation(IReadOnlyList<string> args)
    {
        var i = 0;
        while (i < args.Count - 1 && GlobalOptions.Contains(args[i], StringComparer.OrdinalIgnoreCase))
            i += args[i] is "--lang" or "--settings" ? 2 : 1;
        return i < args.Count && Verbs.Value.Contains(args[i]);
    }

    /// <summary>The arguments for the command line: without the optional first word <c>agent</c>.</summary>
    public static string[] ToCommandArguments(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], AgentWord, StringComparison.OrdinalIgnoreCase) ? [.. args.Skip(1)] : [.. args];

    /// <summary>
    /// Runs the command line from the window program: connects to the console of the parent (a terminal), keeps redirected output
    /// (<c>&gt; file</c>, <c>| findstr</c>) as it is, runs the command and returns the exit code.
    /// </summary>
    public static int Run(IReadOnlyList<string> args)
    {
        ParentConsole.Attach();
        CliHost.NoConsoleInput = true;   // Mailgrove.exe (window program): prompts need --yes; Mailgrove.com (console program) stays interactive
        try { return AgentProgram.RunAsync(ToCommandArguments(args)).GetAwaiter().GetResult(); }
        finally { CliHost.NoConsoleInput = false; ParentConsole.Detach(); }
    }
}

/// <summary>
/// Gives a window program (no console) the console of its parent for the time of one command. A handle that is already valid
/// (redirected to a file or a pipe) is never replaced, so redirection and pipes work. Without a parent console (Explorer, Task Scheduler)
/// nothing is attached and the output goes nowhere, as it should.
/// </summary>
internal static class ParentConsole
{
    private const int AttachParentProcess = -1;
    private const int StdInput = -10, StdOutput = -11, StdError = -12;
    private static bool _attached;
    internal static bool Attached => _attached;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetStdHandle(int which, IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    public static void Attach()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _attached = AttachConsole(AttachParentProcess);
            if (!_attached) return;   // already has a console, or the parent has none
            // Never stdin: cmd does not wait for a window program, so cmd and Mailgrove would read the same console input (a typed
            // password could end up as a cmd command). Redirected stdin (pipes) is untouched; prompts need --yes here.
            Rebind(StdOutput, "CONOUT$");
            Rebind(StdError, "CONOUT$");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* no console output; the command still runs */ }
    }

    public static void Detach()
    {
        if (_attached) { try { Console.Out.Flush(); Console.Error.Flush(); } catch (IOException) { } FreeConsole(); }
    }

    private static void Rebind(int which, string device)
    {
        var current = GetStdHandle(which);
        if (current != IntPtr.Zero && current != new IntPtr(-1)) return;   // redirected: keep it
        const uint genericReadWrite = 0xC0000000, shareReadWrite = 3, openExisting = 3;
        var handle = CreateFile(device, genericReadWrite, shareReadWrite, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return;
        // The handle stays open for the life of the process (the console closes it with the process).
        SetStdHandle(which, handle.DangerousGetHandle());
        handle.SetHandleAsInvalid();
    }
}
