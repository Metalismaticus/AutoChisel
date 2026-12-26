using System;
using System.Threading;
using System.Threading.Tasks;

namespace AutoChiselMcpBridge;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args != null && args.Length > 0)
        {
            if (args.Length == 1 && string.Equals(args[0], "--self-check", StringComparison.Ordinal))
                return await VoxMcpBridge.RunSelfCheckAsync(Console.OpenStandardOutput(), CancellationToken.None).ConfigureAwait(false);
            try { Console.Out.WriteLine("{\"ok\":false,\"error\":\"invalid_arguments\"}"); } catch (Exception) { }
            return 1;
        }

        try
        {
            return await VoxMcpBridge.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine("bridge failure: " + ex.GetType().Name); } catch (Exception) { }
            return 1;
        }
    }
}
