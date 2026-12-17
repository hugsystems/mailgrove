using System.Runtime.CompilerServices;

// The live tests (tests/Mailgrove.Outlook.LiveTests, not part of the solution) drive OutlookComSession directly.
// A code attribute instead of an <InternalsVisibleTo> item because the .csproj stays untouched.
[assembly: InternalsVisibleTo("Mailgrove.Outlook.LiveTests")]
