using System.Globalization;
using System.Runtime.CompilerServices;
using Mailgrove.Localization;

#if NETFRAMEWORK
namespace System.Runtime.CompilerServices { internal sealed class ModuleInitializerAttribute : Attribute { } }
#endif

/// <summary>All tests run in English unless a test asks for German with <c>Loc.Scope("de")</c>: texts do not depend on the language of the PC that runs them.</summary>
internal static class TestLanguage
{
    [ModuleInitializer]
    internal static void Init() => Loc.Apply("en", CultureInfo.GetCultureInfo("en-US"));
}
