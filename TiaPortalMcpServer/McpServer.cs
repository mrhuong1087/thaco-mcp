using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TiaPortalMcpServer;

public sealed class McpServer
{
    private const string ServerName = "tia-portal-mcp-server";
    private const string ServerVersion = "1.0.0";
    private const string DefaultProtocolVersion = "2024-11-05";

    private readonly TiaPortalSession _session;
    private readonly JArray _toolDefinitions;

    public McpServer(TiaPortalSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _toolDefinitions = BuildToolDefinitions();
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var response = await HandleJsonLineAsync(line, ct).ConfigureAwait(false);
            if (response is not null)
            {
                await output.WriteLineAsync(response).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<string?> HandleJsonLineAsync(string line, CancellationToken ct = default)
    {
        JToken root;
        try
        {
            root = JToken.Parse(line);
        }
        catch (JsonException ex)
        {
            return CreateErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        if (root is not JObject req)
        {
            return CreateErrorResponse(null, -32600, "Invalid Request: expected JSON object.");
        }

        var id = req["id"]?.DeepClone();
        var method = req["method"]?.Value<string>();
        var paramsObj = req["params"] as JObject;

        if (string.IsNullOrEmpty(method))
        {
            return id is null ? null : CreateErrorResponse(id, -32600, "Invalid Request: missing method.");
        }

        // Notifications have no id and require no response.
        if (id is null)
        {
            return null;
        }

        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(id, paramsObj),
                "ping" => CreateResultResponse(id, new JObject()),
                "tools/list" => CreateResultResponse(id, new JObject
                {
                    ["tools"] = _toolDefinitions.DeepClone(),
                }),
                "tools/call" => await HandleToolCallAsync(id, paramsObj, ct).ConfigureAwait(false),
                _ => CreateErrorResponse(id, -32601, $"Method not found: {method}"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tia-portal-mcp] Unhandled error for {method}: {ex}");
            return CreateErrorResponse(id, -32603, ex.Message);
        }
    }

    private static string HandleInitialize(JToken id, JObject? paramsObj)
    {
        var protocolVersion = paramsObj?["protocolVersion"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(protocolVersion))
        {
            protocolVersion = DefaultProtocolVersion;
        }

        var result = new JObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JObject
            {
                ["tools"] = new JObject(),
            },
            ["serverInfo"] = new JObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion,
            },
        };

        return CreateResultResponse(id, result);
    }

    private async Task<string> HandleToolCallAsync(JToken id, JObject? paramsObj, CancellationToken ct)
    {
        var name = paramsObj?["name"]?.Value<string>();
        var args = paramsObj?["arguments"] as JObject ?? new JObject();

        if (string.IsNullOrWhiteSpace(name))
        {
            return CreateErrorResponse(id, -32602, "Missing tool name.");
        }

        try
        {
            var (payloadObj, isError) = await DispatchToolAsync(name!, args, ct).ConfigureAwait(false);
            var text = JsonConvert.SerializeObject(payloadObj, Formatting.Indented);

            return CreateResultResponse(id, new JObject
            {
                ["content"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "text",
                        ["text"] = text,
                    },
                },
                ["isError"] = isError,
            });
        }
        catch (ArgumentException ex)
        {
            return CreateToolError(id, name!, ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return CreateToolError(id, name!, ex.Message);
        }
        catch (DirectoryNotFoundException ex)
        {
            return CreateToolError(id, name!, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return CreateToolError(id, name!, ex.Message);
        }
        catch (TimeoutException ex)
        {
            return CreateToolError(id, name!, ex.Message);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[tia-portal-mcp] Tool '{name}' error: {ex.Message}");
            return CreateToolError(id, name!, ex.Message);
        }
    }

    private async Task<(object Payload, bool IsError)> DispatchToolAsync(string name, JObject args, CancellationToken ct)
    {
        switch (name)
        {
            case "tia_check_environment":
            {
                var result = TiaOpennessResolver.CheckEnvironment();
                return (result, false);
            }

            case "tia_list_processes":
            {
                var processes = await _session.ListProcessesAsync(ct).ConfigureAwait(false);
                return (new { ok = true, count = processes.Count, processes }, false);
            }

            case "tia_attach":
            {
                var processId = GetOptionalInt(args, "processId");
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.AttachAsync(processId, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_launch":
            {
                var withUi = GetBool(args, "withUi", true);
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.LaunchAsync(withUi, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_disconnect":
            {
                var confirm = GetBool(args, "confirm", false);
                var dryRun = GetBool(args, "dryRun", false);
                if (!dryRun && _session.WillDisposeLaunchedInstance && !confirm)
                {
                    return (RequireConfirmObject(
                        "tia_disconnect",
                        "Disconnect and dispose the TIA Portal instance launched by this MCP server (unsaved changes will be lost)"), true);
                }

                var result = await _session.DisconnectAsync(dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_status":
            {
                return (_session.GetStatus(), false);
            }

            case "tia_open_project":
            {
                var projectPath = GetRequiredString(args, "projectPath");
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.OpenProjectAsync(projectPath, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_create_project":
            {
                var targetDirectory = GetRequiredString(args, "targetDirectory");
                var projectName = GetRequiredString(args, "projectName");
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.CreateProjectAsync(targetDirectory, projectName, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_archive_project":
            {
                var targetDirectory = GetRequiredString(args, "targetDirectory");
                var archiveName = GetRequiredString(args, "archiveName");
                var mode = GetOptionalString(args, "mode") ?? "Compressed";
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.ArchiveProjectAsync(targetDirectory, archiveName, mode, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_save_project":
            {
                var targetDirectory = GetOptionalString(args, "targetDirectory");
                var confirm = GetBool(args, "confirm", false);
                var dryRun = GetBool(args, "dryRun", false);
                if (!dryRun && !confirm)
                {
                    var action = string.IsNullOrWhiteSpace(targetDirectory)
                        ? "Save current TIA Portal project to disk"
                        : $"SaveAs current TIA Portal project to '{targetDirectory}'";
                    return (RequireConfirmObject("tia_save_project", action), true);
                }

                var result = await _session.SaveProjectAsync(targetDirectory, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_close_project":
            {
                var saveBeforeClose = GetBool(args, "saveBeforeClose", false);
                var confirm = GetBool(args, "confirm", false);
                var dryRun = GetBool(args, "dryRun", false);
                if (!dryRun && !confirm)
                {
                    var action = saveBeforeClose
                        ? "Save and close the active TIA Portal project"
                        : "Close the active TIA Portal project WITHOUT saving";
                    return (RequireConfirmObject("tia_close_project", action), true);
                }

                var result = await _session.CloseProjectAsync(saveBeforeClose, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_list_devices":
            {
                var result = await _session.ListDevicesAsync(ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_list_blocks":
            {
                var plcName = GetOptionalString(args, "plcName");
                var result = await _session.ListBlocksAsync(plcName, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_list_tags_and_types":
            {
                var plcName = GetOptionalString(args, "plcName");
                var tagTableName = GetOptionalString(args, "tagTableName");
                var result = await _session.ListTagsAndTypesAsync(plcName, tagTableName, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_export_block":
            {
                var kind = GetRequiredString(args, "kind");
                var objectName = GetRequiredString(args, "objectName");
                var outputPath = GetRequiredString(args, "outputPath");
                var plcName = GetOptionalString(args, "plcName");
                var exportDefaults = GetBool(args, "exportDefaults", true);
                var exportReadOnly = GetBool(args, "exportReadOnly", false);
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.ExportObjectAsync(kind, objectName, outputPath, plcName, exportDefaults, exportReadOnly, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_import_xml":
            {
                var kind = GetRequiredString(args, "kind");
                var xmlPath = GetRequiredString(args, "xmlPath");
                var plcName = GetOptionalString(args, "plcName");
                var groupPath = GetOptionalString(args, "groupPath");
                var overrideExisting = GetBool(args, "overrideExisting", false);
                var confirm = GetBool(args, "confirm", false);
                var dryRun = GetBool(args, "dryRun", false);

                if (!dryRun && overrideExisting && !confirm)
                {
                    return (RequireConfirmObject(
                        "tia_import_xml",
                        $"Import XML '{xmlPath}' ({kind}) with overrideExisting=true (may overwrite existing PLC objects)"), true);
                }

                var result = await _session.ImportXmlAsync(kind, xmlPath, plcName, groupPath, overrideExisting, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_import_scl_source":
            {
                var sclPath = GetRequiredString(args, "sclPath");
                var sourceName = GetOptionalString(args, "sourceName");
                var plcName = GetOptionalString(args, "plcName");
                var overrideExisting = GetBool(args, "overrideExisting", false);
                var deleteSourceAfterGenerate = GetBool(args, "deleteSourceAfterGenerate", false);
                var confirm = GetBool(args, "confirm", false);
                var dryRun = GetBool(args, "dryRun", false);

                if (!dryRun && overrideExisting && !confirm)
                {
                    return (RequireConfirmObject(
                        "tia_import_scl_source",
                        $"Import SCL external source '{sclPath}' with overrideExisting=true (may replace existing source/blocks)"), true);
                }

                var result = await _session.ImportSclSourceAsync(sclPath, sourceName, plcName, overrideExisting, deleteSourceAfterGenerate, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            case "tia_compile":
            {
                var scope = GetOptionalString(args, "scope") ?? "software";
                var plcName = GetOptionalString(args, "plcName");
                var dryRun = GetBool(args, "dryRun", false);
                var result = await _session.CompileAsync(scope, plcName, dryRun, ct).ConfigureAwait(false);
                return (result, false);
            }

            default:
                throw new ArgumentException($"Unknown tool '{name}'.");
        }
    }

    private static object RequireConfirmObject(string toolName, string action) => new
    {
        ok = false,
        safetyGate = true,
        tool = toolName,
        error = $"Safety interlock: '{toolName}' ({action}) requires confirm=true (or dryRun=true to preview without executing).",
    };

    private static string CreateToolError(JToken id, string toolName, string message)
    {
        var text = JsonConvert.SerializeObject(new { ok = false, tool = toolName, error = message }, Formatting.Indented);
        return CreateResultResponse(id, new JObject
        {
            ["content"] = new JArray
            {
                new JObject
                {
                    ["type"] = "text",
                    ["text"] = text,
                },
            },
            ["isError"] = true,
        });
    }

    private static string CreateResultResponse(JToken id, JObject result) =>
        new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result,
        }.ToString(Formatting.None);

    private static string CreateErrorResponse(JToken? id, int code, string message) =>
        new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToString(Formatting.None);

    private static string? GetOptionalString(JObject args, string key) =>
        args.TryGetValue(key, StringComparison.Ordinal, out var token) && token.Type != JTokenType.Null
            ? token.Value<string>()
            : null;

    private static string GetRequiredString(JObject args, string key)
    {
        var value = GetOptionalString(args, key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Missing required string parameter '{key}'.");
        }

        return value!;
    }

    private static int? GetOptionalInt(JObject args, string key)
    {
        if (!args.TryGetValue(key, StringComparison.Ordinal, out var token) || token.Type == JTokenType.Null)
        {
            return null;
        }

        return token.Value<int>();
    }

    private static bool? GetOptionalBool(JObject args, string key)
    {
        if (!args.TryGetValue(key, StringComparison.Ordinal, out var token) || token.Type == JTokenType.Null)
        {
            return null;
        }

        return token.Value<bool>();
    }

    private static bool GetBool(JObject args, string key, bool defaultValue) =>
        GetOptionalBool(args, key) ?? defaultValue;

    private static JArray BuildToolDefinitions()
    {
        static JObject Prop(string type, string description, JToken? defaultVal = null)
        {
            var obj = new JObject
            {
                ["type"] = type,
                ["description"] = description,
            };
            if (defaultVal is not null)
            {
                obj["default"] = defaultVal;
            }
            return obj;
        }

        static JObject Tool(string name, string description, JObject properties, params string[] required)
        {
            var schema = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties,
            };
            if (required.Length > 0)
            {
                var reqArr = new JArray();
                foreach (var r in required) reqArr.Add(r);
                schema["required"] = reqArr;
            }

            return new JObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = schema,
            };
        }

        return new JArray
        {
            Tool("tia_check_environment", "Check TIA Portal V17 Openness DLL path, version, x64 runtime, running TIA processes, and 'Siemens TIA Openness' group membership.", new JObject()),
            Tool("tia_list_processes", "List currently running TIA Portal V17 processes discovered by Openness.", new JObject()),
            Tool("tia_attach", "Attach to an already running TIA Portal V17 process (by PID or the first running process) and bind its open project.", new JObject
            {
                ["processId"] = Prop("integer", "Optional PID of the running TIA Portal process to attach to."),
                ["dryRun"] = Prop("boolean", "Preview action without attaching.", false),
            }),
            Tool("tia_launch", "Launch a new TIA Portal V17 instance via Openness.", new JObject
            {
                ["withUi"] = Prop("boolean", "Launch with user interface (true) or headless WithoutUserInterface (false).", true),
                ["dryRun"] = Prop("boolean", "Preview action without launching TIA Portal.", false),
            }),
            Tool("tia_disconnect", "Detach from the current TIA Portal session. If the instance was launched by this MCP server, requires confirm=true before disposing it.", new JObject
            {
                ["confirm"] = Prop("boolean", "Must be true when disposing an instance launched by this MCP server.", false),
                ["dryRun"] = Prop("boolean", "Preview action without disconnecting.", false),
            }),
            Tool("tia_status", "Get current TIA Portal MCP session state (connected, mode, project path, last operation/error).", new JObject()),
            Tool("tia_open_project", "Open a TIA Portal V17 project file (.ap17).", new JObject
            {
                ["projectPath"] = Prop("string", "Full path to the .ap17 project file."),
                ["dryRun"] = Prop("boolean", "Validate path and preview action without opening.", false),
            }, "projectPath"),
            Tool("tia_create_project", "Create a new TIA Portal V17 project in the specified target directory.", new JObject
            {
                ["targetDirectory"] = Prop("string", "Directory where the new project folder will be created."),
                ["projectName"] = Prop("string", "Name of the new TIA Portal project."),
                ["dryRun"] = Prop("boolean", "Validate parameters and preview action without creating.", false),
            }, "targetDirectory", "projectName"),
            Tool("tia_archive_project", "Archive the active TIA Portal project (Backup-First recommended before any edits).", new JObject
            {
                ["targetDirectory"] = Prop("string", "Destination folder for the archive (.zap17)."),
                ["archiveName"] = Prop("string", "Archive file name (e.g., 'Line1_Backup.zap17')."),
                ["mode"] = Prop("string", "Archivation mode: None, Compressed, DiscardRestorableData, or DiscardRestorableDataAndCompressed.", "Compressed"),
                ["dryRun"] = Prop("boolean", "Validate parameters and preview action without archiving.", false),
            }, "targetDirectory", "archiveName"),
            Tool("tia_save_project", "Save the active TIA Portal project (or SaveAs when targetDirectory is provided). Requires confirm=true.", new JObject
            {
                ["targetDirectory"] = Prop("string", "Optional directory for SaveAs."),
                ["confirm"] = Prop("boolean", "Must be true to write project changes to disk.", false),
                ["dryRun"] = Prop("boolean", "Preview action without saving.", false),
            }),
            Tool("tia_close_project", "Close the active TIA Portal project (optionally saving first). Requires confirm=true.", new JObject
            {
                ["saveBeforeClose"] = Prop("boolean", "Save the project before closing.", false),
                ["confirm"] = Prop("boolean", "Must be true to close the active project.", false),
                ["dryRun"] = Prop("boolean", "Preview action without closing.", false),
            }),
            Tool("tia_list_devices", "List all devices, device groups, device items, and PLC software containers in the active project.", new JObject()),
            Tool("tia_list_blocks", "List all PLC program blocks (OB/FB/FC/DB) recursively, including number, language, group path, consistency, and memory layout.", new JObject
            {
                ["plcName"] = Prop("string", "Optional PLC software or device name filter (defaults to first PLC if omitted)."),
            }),
            Tool("tia_list_tags_and_types", "List PLC tag tables, UDTs (PlcTypes), and optionally individual tags in a specific tag table.", new JObject
            {
                ["plcName"] = Prop("string", "Optional PLC software or device name filter (defaults to first PLC if omitted)."),
                ["tagTableName"] = Prop("string", "Optional tag table name to expand its PlcTag entries."),
            }),
            Tool("tia_export_block", "Export a PLC block, tag table, or UDT to SimaticML XML file.", new JObject
            {
                ["kind"] = Prop("string", "Object kind: 'block', 'tag_table', or 'udt'."),
                ["objectName"] = Prop("string", "Exact name of the block, tag table, or UDT to export."),
                ["outputPath"] = Prop("string", "Destination XML file path."),
                ["plcName"] = Prop("string", "Optional PLC software or device name filter."),
                ["exportDefaults"] = Prop("boolean", "Include ExportOptions.WithDefaults.", true),
                ["exportReadOnly"] = Prop("boolean", "Include ExportOptions.WithReadOnly.", false),
                ["dryRun"] = Prop("boolean", "Validate parameters and preview action without exporting.", false),
            }, "kind", "objectName", "outputPath"),
            Tool("tia_import_xml", "Import a SimaticML XML file as a PLC block, tag table, or UDT. Requires confirm=true when overrideExisting=true.", new JObject
            {
                ["kind"] = Prop("string", "Object kind: 'block', 'tag_table', or 'udt'."),
                ["xmlPath"] = Prop("string", "Source SimaticML XML file path."),
                ["plcName"] = Prop("string", "Optional PLC software or device name filter."),
                ["groupPath"] = Prop("string", "Optional slash-delimited user group path (e.g., 'Conveyor/Reject')."),
                ["overrideExisting"] = Prop("boolean", "If true, uses ImportOptions.Override (requires confirm=true).", false),
                ["confirm"] = Prop("boolean", "Must be true when overrideExisting=true.", false),
                ["dryRun"] = Prop("boolean", "Validate XML path and preview action without importing.", false),
            }, "kind", "xmlPath"),
            Tool("tia_import_scl_source", "Import an external SCL/AWL/DB source file and generate blocks via GenerateBlocksFromSource(KeepOnError). Requires confirm=true when overrideExisting=true.", new JObject
            {
                ["sclPath"] = Prop("string", "Path to the external source file (.scl, .db, .udt, .awl)."),
                ["sourceName"] = Prop("string", "Optional external source name in TIA Portal (defaults to file name)."),
                ["plcName"] = Prop("string", "Optional PLC software or device name filter."),
                ["overrideExisting"] = Prop("boolean", "If true, deletes existing external source with the same name before importing (requires confirm=true).", false),
                ["deleteSourceAfterGenerate"] = Prop("boolean", "Delete external source entry after generating blocks.", false),
                ["confirm"] = Prop("boolean", "Must be true when overrideExisting=true.", false),
                ["dryRun"] = Prop("boolean", "Validate source path and preview action without importing.", false),
            }, "sclPath"),
            Tool("tia_compile", "Compile PLC software, hardware, or both using ICompilable.Compile and return flattened errors and warnings.", new JObject
            {
                ["scope"] = Prop("string", "Compilation scope: 'software', 'hardware', or 'both'.", "software"),
                ["plcName"] = Prop("string", "Optional PLC software or device name filter."),
                ["dryRun"] = Prop("boolean", "Preview compilation scope without invoking Openness.", false),
            }),
        };
    }
}
