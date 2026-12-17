using System.Globalization;
using System.Runtime.CompilerServices;
using Mailgrove.Localization;

/// <summary>All tests run in English: texts do not depend on the language of the PC that runs them.</summary>
internal static class TestLanguage
{
    [ModuleInitializer]
    internal static void Init() => Loc.Apply("en", CultureInfo.GetCultureInfo("en-US"));
}
