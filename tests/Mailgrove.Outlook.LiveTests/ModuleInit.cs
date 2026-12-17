using System.Runtime.CompilerServices;
using System.Text;

namespace Mailgrove.Outlook.LiveTests;

internal static class ModuleInit
{
    /// <summary>MsgReader needs Windows-1252 and friends, which .NET only has after registering the code pages provider.</summary>
    [ModuleInitializer]
    internal static void Init() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
}
