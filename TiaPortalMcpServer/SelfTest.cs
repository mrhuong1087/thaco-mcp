using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Siemens.Engineering;

namespace TiaPortalMcpServer;

public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        Console.WriteLine("Running TIA Portal V17 MCP Server self-test...");

        // 1. Verify Openness resolver locates and resolves Siemens.Engineering.dll without copying to bin/
        TiaOpennessResolver.Initialize();
        var env = TiaOpennessResolver.CheckEnvironment();
        AssertTrue(env.EngineeringDllExists, $"Siemens.Engineering.dll exists at '{env.EngineeringDllPath}'");
        AssertTrue(env.Is64BitProcess, "Process is x64");

        var localCopiedDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Siemens.Engineering.dll");
        AssertTrue(!File.Exists(localCopiedDll), $"Siemens.Engineering.dll is NOT copied into bin/ ({localCopiedDll})");

        var tiaType = typeof(TiaPortal);
        AssertTrue(tiaType.FullName == "Siemens.Engineering.TiaPortal", "Siemens.Engineering.TiaPortal resolves via AssemblyResolve");
        AssertTrue(tiaType.Assembly.GetName().Version?.Major == 17, $"Openness assembly major version == 17 (got {tiaType.Assembly.GetName().Version})");

        // 2. Verify STA dispatcher executes on an ApartmentState.STA thread
        using (var dispatcher = new TiaStaDispatcher("SelfTestSTA"))
        {
            var apt = await dispatcher.InvokeAsync(() => Thread.CurrentThread.GetApartmentState(), 5000).ConfigureAwait(false);
            AssertTrue(apt == ApartmentState.STA, $"STA dispatcher runs on STA thread (got {apt})");
        }

        // 3. Offline MCP JSON-RPC protocol & safety gate tests
        using var session = new TiaPortalSession(defaultTimeoutMs: 10000);
        var server = new McpServer(session);

        // initialize
        var initResp = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}").ConfigureAwait(false);
        AssertEqual("tia-portal-mcp-server", initResp["result"]?["serverInfo"]?["name"]?.Value<string>(), "initialize serverInfo.name");

        // ping
        var pingResp = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}").ConfigureAwait(false);
        AssertTrue(pingResp["result"] is JObject, "ping returns empty result object");

        // notification produces null response
        var notifResp = await server.HandleJsonLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}").ConfigureAwait(false);
        AssertTrue(notifResp is null, "notification returns null");

        // tools/list count == 18
        var listResp = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}").ConfigureAwait(false);
        var tools = listResp["result"]?["tools"] as JArray;
        AssertTrue(tools is not null && tools.Count == 18, $"tools/list count == 18 (got {tools?.Count})");

        // tia_check_environment
        var envResp = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_check_environment\",\"arguments\":{}}}").ConfigureAwait(false);
        AssertTrue(envResp["result"]?["isError"]?.Value<bool>() == false, "tia_check_environment ok");
        var envJson = JObject.Parse(envResp["result"]!["content"]![0]!["text"]!.Value<string>()!);
        AssertTrue(envJson["EngineeringDllExists"]?.Value<bool>() == true, "tia_check_environment EngineeringDllExists == true");

        // tia_status disconnected
        var statusResp = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_status\",\"arguments\":{}}}").ConfigureAwait(false);
        AssertTrue(statusResp["result"]?["isError"]?.Value<bool>() == false, "tia_status ok");
        var statusJson = JObject.Parse(statusResp["result"]!["content"]![0]!["text"]!.Value<string>()!);
        AssertTrue(statusJson["connected"]?.Value<bool>() == false, "tia_status initial connected == false");

        // Safety Gates: blocked without confirm=true
        var saveBlocked = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_save_project\",\"arguments\":{}}}").ConfigureAwait(false);
        AssertTrue(saveBlocked["result"]?["isError"]?.Value<bool>() == true, "tia_save_project without confirm blocked");

        var closeBlocked = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_close_project\",\"arguments\":{}}}").ConfigureAwait(false);
        AssertTrue(closeBlocked["result"]?["isError"]?.Value<bool>() == true, "tia_close_project without confirm blocked");

        var importXmlBlocked = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_import_xml\",\"arguments\":{\"kind\":\"block\",\"xmlPath\":\"C:\\\\temp\\\\FB_Test.xml\",\"overrideExisting\":true}}}").ConfigureAwait(false);
        AssertTrue(importXmlBlocked["result"]?["isError"]?.Value<bool>() == true, "tia_import_xml override without confirm blocked");

        var importSclBlocked = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_import_scl_source\",\"arguments\":{\"sclPath\":\"C:\\\\temp\\\\FB_Test.scl\",\"overrideExisting\":true}}}").ConfigureAwait(false);
        AssertTrue(importSclBlocked["result"]?["isError"]?.Value<bool>() == true, "tia_import_scl_source override without confirm blocked");

        // Dry-run checks (100% offline)
        var dryLaunch = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_launch\",\"arguments\":{\"withUi\":false,\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryLaunch["result"]?["isError"]?.Value<bool>() == false, "tia_launch dryRun ok");

        var dryOpen = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_open_project\",\"arguments\":{\"projectPath\":\"D:\\\\Dummy\\\\Line1.ap17\",\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryOpen["result"]?["isError"]?.Value<bool>() == false, "tia_open_project dryRun ok");

        var dryOpenBadExt = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":12,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_open_project\",\"arguments\":{\"projectPath\":\"D:\\\\Dummy\\\\Line1.txt\",\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryOpenBadExt["result"]?["isError"]?.Value<bool>() == true, "tia_open_project rejects non-.ap17");

        var dryArchive = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":13,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_archive_project\",\"arguments\":{\"targetDirectory\":\"D:\\\\Backup\",\"archiveName\":\"Line1.zap17\",\"mode\":\"Compressed\",\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryArchive["result"]?["isError"]?.Value<bool>() == false, "tia_archive_project dryRun ok");

        var dryScl = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":14,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_import_scl_source\",\"arguments\":{\"sclPath\":\"D:\\\\Dummy\\\\FB_State.scl\",\"overrideExisting\":true,\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryScl["result"]?["isError"]?.Value<bool>() == false, "tia_import_scl_source dryRun ok");

        var dryCompile = await CallAsync(server, "{\"jsonrpc\":\"2.0\",\"id\":15,\"method\":\"tools/call\",\"params\":{\"name\":\"tia_compile\",\"arguments\":{\"scope\":\"both\",\"dryRun\":true}}}").ConfigureAwait(false);
        AssertTrue(dryCompile["result"]?["isError"]?.Value<bool>() == false, "tia_compile dryRun ok");

        Console.WriteLine($"Environment summary: OpennessGroup={env.IsInOpennessGroup}, RunningTIA={env.RunningTiaProcessCount}, Ready={env.ReadyForOpenness}");
        if (!env.IsInOpennessGroup)
        {
            Console.WriteLine($"[NOTE] User '{env.CurrentUser}' is not yet in 'Siemens TIA Openness' group (expected until Administrator adds it).");
        }

        Console.WriteLine("ALL SELF-TESTS PASSED.");
        return 0;
    }

    private static async Task<JObject> CallAsync(McpServer server, string json)
    {
        var resp = await server.HandleJsonLineAsync(json).ConfigureAwait(false);
        AssertTrue(resp is not null, $"Response was null for {json}");
        return JObject.Parse(resp!);
    }

    private static void AssertEqual(string expected, string? actual, string label)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Assertion failed [{label}]: expected '{expected}', got '{actual}'.");
        }
    }

    private static void AssertTrue(bool condition, string label)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion failed [{label}].");
        }
    }
}
