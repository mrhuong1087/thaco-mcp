using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TiaPortalMcpServer;

/// <summary>
/// Entry point for TiaPortalMcpServer.
/// IMPORTANT: Do NOT reference any Siemens.Engineering types in this class so that
/// TiaOpennessResolver.Initialize() always runs before Openness assemblies are loaded.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        TiaOpennessResolver.Initialize();

        if (args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return SelfTest.RunAsync().GetAwaiter().GetResult();
        }

        var provisionIdx = Array.FindIndex(args, a => string.Equals(a, "--provision-thaco", StringComparison.OrdinalIgnoreCase));
        if (provisionIdx >= 0)
        {
            var targetDir = provisionIdx + 1 < args.Length ? args[provisionIdx + 1] : string.Empty;
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                Console.Error.WriteLine("[tia-portal-mcp] Usage: --provision-thaco <parentDirectory>");
                return 1;
            }
            return ThacoProjectProvisioner.Run(targetDir);
        }

        return RunServerAsync().GetAwaiter().GetResult();
    }

    private static async Task<int> RunServerAsync()
    {
        // Strict UTF-8 without BOM for MCP stdio framing; NEVER write logs to stdout.
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var timeoutMs = int.TryParse(Environment.GetEnvironmentVariable("TIA_TIMEOUT_MS"), out var t) && t > 0
            ? t
            : 60000;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            using var session = new TiaPortalSession(timeoutMs);
            var server = new McpServer(session);

            Console.Error.WriteLine(
                $"[tia-portal-mcp] Started (TIA {TiaOpennessResolver.TiaPortalVersion}, " +
                $"opennessDir='{TiaOpennessResolver.OpennessDir}', timeout={timeoutMs}ms, x64={Environment.Is64BitProcess}).");

            await server.RunAsync(Console.In, Console.Out, cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tia-portal-mcp] Fatal error: {ex}");
            return 1;
        }
    }
}
