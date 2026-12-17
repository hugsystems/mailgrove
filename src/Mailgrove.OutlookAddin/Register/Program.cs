using System;

namespace Mailgrove.OutlookAddin.Register
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try { return RegisterCli.Run(args, Console.Out); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Error: " + ex.Message);
                return 1;
            }
        }
    }
}
