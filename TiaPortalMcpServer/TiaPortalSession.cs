using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;

namespace TiaPortalMcpServer;

/// <summary>
/// Manages the lifecycle and operations of a Siemens TIA Portal V17 Openness session.
/// All Openness calls are serialized through a dedicated STA dispatcher thread.
/// </summary>
public sealed class TiaPortalSession : IDisposable
{
    private readonly TiaStaDispatcher _sta = new("TiaPortalV17STA");
    private readonly int _defaultTimeoutMs;
    private readonly object _stateLock = new();

    private TiaPortal? _tiaPortal;
    private Project? _project;
    private bool _launchedByMcp;
    private int? _attachedProcessId;
    private bool? _withUi;
    private string _lastOperation = "none";
    private string? _lastError;
    private string? _cachedProjectPath;
    private string? _cachedProjectName;

    public TiaPortalSession(int defaultTimeoutMs = 60000)
    {
        _defaultTimeoutMs = defaultTimeoutMs > 0 ? defaultTimeoutMs : 60000;
    }

    public bool WillDisposeLaunchedInstance
    {
        get
        {
            lock (_stateLock)
            {
                return _tiaPortal is not null && _launchedByMcp;
            }
        }
    }

    public object GetStatus()
    {
        lock (_stateLock)
        {
            return new
            {
                ok = true,
                connected = _tiaPortal is not null,
                hasOpenProject = _project is not null,
                launchedByMcp = _launchedByMcp,
                attachedProcessId = _attachedProcessId,
                withUi = _withUi,
                projectName = _cachedProjectName,
                projectPath = _cachedProjectPath,
                tiaPortalVersion = TiaOpennessResolver.TiaPortalVersion,
                opennessDir = TiaOpennessResolver.OpennessDir,
                defaultTimeoutMs = _defaultTimeoutMs,
                lastOperation = _lastOperation,
                lastError = _lastError,
            };
        }
    }

    private void RecordState(string operation, string? error = null)
    {
        lock (_stateLock)
        {
            _lastOperation = operation;
            _lastError = error;
            if (_project is null)
            {
                _cachedProjectName = null;
                _cachedProjectPath = null;
            }
        }
    }

    private void UpdateProjectCache()
    {
        string? name = null;
        string? path = null;
        if (_project is not null)
        {
            try { name = _project.Name; } catch { /* ignore */ }
            try { path = _project.Path?.FullName; } catch { /* ignore */ }
        }

        lock (_stateLock)
        {
            _cachedProjectName = name;
            _cachedProjectPath = path;
        }
    }

    public Task<List<object>> ListProcessesAsync(CancellationToken ct = default)
    {
        return _sta.InvokeAsync(() =>
        {
            try
            {
                var list = new List<object>();
                foreach (var proc in TiaPortal.GetProcesses())
                {
                    list.Add(new
                    {
                        id = proc.Id,
                        mode = proc.Mode.ToString(),
                        path = proc.Path?.FullName,
                        projectPath = proc.ProjectPath?.FullName,
                        acquisitionTime = proc.AcquisitionTime,
                    });
                }

                RecordState("list_processes");
                return list;
            }
            catch (Exception ex)
            {
                RecordState("list_processes", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> AttachAsync(int? processId, bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "attach",
                requestedProcessId = processId,
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                if (_tiaPortal is not null)
                {
                    throw new InvalidOperationException("Already connected to a TIA Portal instance. Call tia_disconnect first.");
                }

                var processes = TiaPortal.GetProcesses().ToList();
                if (processes.Count == 0)
                {
                    throw new InvalidOperationException("No running TIA Portal V17 processes found. Start TIA Portal or call tia_launch.");
                }

                TiaPortalProcess target = processId.HasValue
                    ? processes.FirstOrDefault(p => p.Id == processId.Value)
                        ?? throw new InvalidOperationException($"TIA Portal process with PID {processId.Value} was not found.")
                    : processes[0];

                _tiaPortal = target.Attach();
                _launchedByMcp = false;
                _attachedProcessId = target.Id;
                _withUi = target.Mode == TiaPortalMode.WithUserInterface;
                _project = _tiaPortal.Projects.FirstOrDefault();
                UpdateProjectCache();
                RecordState("attach");

                return new
                {
                    ok = true,
                    attachedProcessId = _attachedProcessId,
                    mode = target.Mode.ToString(),
                    hasOpenProject = _project is not null,
                    projectName = _cachedProjectName,
                    projectPath = _cachedProjectPath,
                };
            }
            catch (Exception ex)
            {
                RecordState("attach", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> LaunchAsync(bool withUi, bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "launch",
                mode = withUi ? TiaPortalMode.WithUserInterface.ToString() : TiaPortalMode.WithoutUserInterface.ToString(),
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                if (_tiaPortal is not null)
                {
                    throw new InvalidOperationException("Already connected to a TIA Portal instance. Call tia_disconnect first.");
                }

                var mode = withUi ? TiaPortalMode.WithUserInterface : TiaPortalMode.WithoutUserInterface;
                _tiaPortal = new TiaPortal(mode);
                _launchedByMcp = true;
                _attachedProcessId = null;
                _withUi = withUi;
                _project = _tiaPortal.Projects.FirstOrDefault();
                UpdateProjectCache();
                RecordState("launch");

                return new
                {
                    ok = true,
                    launchedByMcp = true,
                    mode = mode.ToString(),
                    hasOpenProject = _project is not null,
                };
            }
            catch (Exception ex)
            {
                RecordState("launch", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 120000), ct);
    }

    public Task<object> DisconnectAsync(bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "disconnect",
                willDisposeLaunchedInstance = WillDisposeLaunchedInstance,
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var wasLaunched = _launchedByMcp;
                var wasConnected = _tiaPortal is not null;

                if (_tiaPortal is not null)
                {
                    _tiaPortal.Dispose();
                    _tiaPortal = null;
                }

                _project = null;
                _launchedByMcp = false;
                _attachedProcessId = null;
                _withUi = null;
                UpdateProjectCache();
                RecordState("disconnect");

                return new
                {
                    ok = true,
                    wasConnected,
                    disposedLaunchedInstance = wasConnected && wasLaunched,
                };
            }
            catch (Exception ex)
            {
                RecordState("disconnect", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> OpenProjectAsync(string projectPath, bool dryRun, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            throw new ArgumentException("projectPath cannot be empty.");
        }

        var fullPath = Path.GetFullPath(projectPath);
        if (!fullPath.EndsWith(".ap17", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Expected a TIA Portal V17 project file (.ap17), got '{fullPath}'.");
        }

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "open_project",
                projectPath = fullPath,
                fileExists = File.Exists(fullPath),
            });
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Project file not found: '{fullPath}'.", fullPath);
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var tia = RequireTiaPortal();
                _project = tia.Projects.Open(new FileInfo(fullPath));
                UpdateProjectCache();
                RecordState("open_project");

                return new
                {
                    ok = true,
                    projectName = _cachedProjectName,
                    projectPath = _cachedProjectPath,
                };
            }
            catch (Exception ex)
            {
                RecordState("open_project", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 120000), ct);
    }

    public Task<object> CreateProjectAsync(string targetDirectory, string projectName, bool dryRun, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("targetDirectory cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(projectName))
        {
            throw new ArgumentException("projectName cannot be empty.");
        }

        var fullDir = Path.GetFullPath(targetDirectory);
        var cleanName = projectName.Trim();

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "create_project",
                targetDirectory = fullDir,
                projectName = cleanName,
                directoryExists = Directory.Exists(fullDir),
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var tia = RequireTiaPortal();
                Directory.CreateDirectory(fullDir);
                _project = tia.Projects.Create(new DirectoryInfo(fullDir), cleanName);
                UpdateProjectCache();
                RecordState("create_project");

                return new
                {
                    ok = true,
                    projectName = _cachedProjectName,
                    projectPath = _cachedProjectPath,
                };
            }
            catch (Exception ex)
            {
                RecordState("create_project", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 120000), ct);
    }

    public Task<object> ArchiveProjectAsync(string targetDirectory, string archiveName, string mode, bool dryRun, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ArgumentException("targetDirectory cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(archiveName))
        {
            throw new ArgumentException("archiveName cannot be empty.");
        }

        var parsedMode = ParseArchivationMode(mode);
        var fullDir = Path.GetFullPath(targetDirectory);
        var cleanArchiveName = archiveName.Trim();
        if (!cleanArchiveName.EndsWith(".zap17", StringComparison.OrdinalIgnoreCase))
        {
            cleanArchiveName += ".zap17";
        }

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "archive_project",
                targetDirectory = fullDir,
                archiveName = cleanArchiveName,
                archivePath = Path.Combine(fullDir, cleanArchiveName),
                mode = parsedMode.ToString(),
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                Directory.CreateDirectory(fullDir);
                project.Archive(new DirectoryInfo(fullDir), cleanArchiveName, parsedMode);
                RecordState("archive_project");

                var outputFile = Path.Combine(fullDir, cleanArchiveName);
                return new
                {
                    ok = true,
                    projectName = _cachedProjectName,
                    archivePath = outputFile,
                    mode = parsedMode.ToString(),
                    archiveExists = File.Exists(outputFile),
                };
            }
            catch (Exception ex)
            {
                RecordState("archive_project", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 180000), ct);
    }

    public Task<object> SaveProjectAsync(string? targetDirectory, bool dryRun, CancellationToken ct = default)
    {
        var fullSaveAsDir = string.IsNullOrWhiteSpace(targetDirectory) ? null : Path.GetFullPath(targetDirectory!);

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = fullSaveAsDir is null ? "save_project" : "save_project_as",
                targetDirectory = fullSaveAsDir,
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                if (fullSaveAsDir is not null)
                {
                    Directory.CreateDirectory(fullSaveAsDir);
                    project.SaveAs(new DirectoryInfo(fullSaveAsDir));
                }
                else
                {
                    project.Save();
                }

                UpdateProjectCache();
                RecordState(fullSaveAsDir is null ? "save_project" : "save_project_as");

                return new
                {
                    ok = true,
                    savedAs = fullSaveAsDir is not null,
                    projectName = _cachedProjectName,
                    projectPath = _cachedProjectPath,
                };
            }
            catch (Exception ex)
            {
                RecordState("save_project", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 120000), ct);
    }

    public Task<object> CloseProjectAsync(bool saveBeforeClose, bool dryRun, CancellationToken ct = default)
    {
        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "close_project",
                saveBeforeClose,
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var closedName = _cachedProjectName;
                if (saveBeforeClose)
                {
                    project.Save();
                }

                project.Close();
                _project = null;
                UpdateProjectCache();
                RecordState("close_project");

                return new
                {
                    ok = true,
                    closedProjectName = closedName,
                    savedBeforeClose = saveBeforeClose,
                };
            }
            catch (Exception ex)
            {
                RecordState("close_project", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ListDevicesAsync(CancellationToken ct = default)
    {
        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var devices = new List<object>();

                CollectDevices(project.Devices, "", devices);
                foreach (var group in project.DeviceGroups)
                {
                    CollectDeviceGroups(group, "", devices);
                }

                RecordState("list_devices");
                return new
                {
                    ok = true,
                    projectName = _cachedProjectName,
                    deviceCount = devices.Count,
                    devices,
                };
            }
            catch (Exception ex)
            {
                RecordState("list_devices", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ListBlocksAsync(string? plcName, CancellationToken ct = default)
    {
        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (deviceName, plcSoftware) = ResolvePlcSoftware(project, plcName);
                var blocks = new List<object>();

                CollectBlocks(plcSoftware.BlockGroup, "", blocks);
                RecordState("list_blocks");

                return new
                {
                    ok = true,
                    deviceName,
                    plcName = plcSoftware.Name,
                    blockCount = blocks.Count,
                    blocks,
                };
            }
            catch (Exception ex)
            {
                RecordState("list_blocks", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ListTagsAndTypesAsync(string? plcName, string? tagTableName, CancellationToken ct = default)
    {
        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (deviceName, plcSoftware) = ResolvePlcSoftware(project, plcName);

                var tagTables = new List<object>();
                var allTagTables = new List<(string GroupPath, PlcTagTable Table)>();
                CollectTagTables(plcSoftware.TagTableGroup, "", allTagTables);

                foreach (var (groupPath, table) in allTagTables)
                {
                    var entry = new Dictionary<string, object?>
                    {
                        ["name"] = table.Name,
                        ["groupPath"] = groupPath,
                        ["isDefault"] = table.IsDefault,
                        ["tagCount"] = table.Tags.Count,
                    };

                    if (!string.IsNullOrWhiteSpace(tagTableName) &&
                        string.Equals(table.Name, tagTableName!.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        var tags = new List<object>();
                        foreach (var tag in table.Tags)
                        {
                            tags.Add(new
                            {
                                name = tag.Name,
                                dataTypeName = tag.DataTypeName,
                                logicalAddress = tag.LogicalAddress,
                                comment = GetMultilingualText(tag.Comment),
                                externalAccessible = tag.ExternalAccessible,
                                externalVisible = tag.ExternalVisible,
                                externalWritable = tag.ExternalWritable,
                            });
                        }
                        entry["tags"] = tags;
                    }

                    tagTables.Add(entry);
                }

                var udts = new List<object>();
                CollectTypes(plcSoftware.TypeGroup, "", udts);

                RecordState("list_tags_and_types");
                return new
                {
                    ok = true,
                    deviceName,
                    plcName = plcSoftware.Name,
                    tagTableCount = tagTables.Count,
                    tagTables,
                    udtCount = udts.Count,
                    udts,
                };
            }
            catch (Exception ex)
            {
                RecordState("list_tags_and_types", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ExportObjectAsync(
        string kind,
        string objectName,
        string outputPath,
        string? plcName,
        bool exportDefaults,
        bool exportReadOnly,
        bool dryRun,
        CancellationToken ct = default)
    {
        var normalizedKind = NormalizeObjectKind(kind);
        if (string.IsNullOrWhiteSpace(objectName)) throw new ArgumentException("objectName cannot be empty.");
        if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("outputPath cannot be empty.");

        var fullOutputPath = Path.GetFullPath(outputPath);
        var options = ExportOptions.None;
        if (exportDefaults) options |= ExportOptions.WithDefaults;
        if (exportReadOnly) options |= ExportOptions.WithReadOnly;

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "export_block",
                kind = normalizedKind,
                objectName = objectName.Trim(),
                outputPath = fullOutputPath,
                plcName,
                exportOptions = options.ToString(),
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (deviceName, plcSoftware) = ResolvePlcSoftware(project, plcName);
                var outDir = Path.GetDirectoryName(fullOutputPath);
                if (!string.IsNullOrWhiteSpace(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }

                var targetFile = new FileInfo(fullOutputPath);
                if (File.Exists(fullOutputPath))
                {
                    File.Delete(fullOutputPath);
                }

                var cleanName = objectName.Trim();
                switch (normalizedKind)
                {
                    case "block":
                    {
                        var block = FindBlockByName(plcSoftware.BlockGroup, cleanName)
                            ?? throw new InvalidOperationException($"Block '{cleanName}' not found in PLC '{plcSoftware.Name}'.");
                        block.Export(targetFile, options);
                        break;
                    }
                    case "tag_table":
                    {
                        var table = FindTagTableByName(plcSoftware.TagTableGroup, cleanName)
                            ?? throw new InvalidOperationException($"Tag table '{cleanName}' not found in PLC '{plcSoftware.Name}'.");
                        table.Export(targetFile, options);
                        break;
                    }
                    case "udt":
                    {
                        var udt = FindTypeByName(plcSoftware.TypeGroup, cleanName)
                            ?? throw new InvalidOperationException($"UDT '{cleanName}' not found in PLC '{plcSoftware.Name}'.");
                        udt.Export(targetFile, options);
                        break;
                    }
                }

                RecordState("export_block");
                return new
                {
                    ok = true,
                    deviceName,
                    plcName = plcSoftware.Name,
                    kind = normalizedKind,
                    objectName = cleanName,
                    outputPath = fullOutputPath,
                    exportOptions = options.ToString(),
                    fileExists = File.Exists(fullOutputPath),
                };
            }
            catch (Exception ex)
            {
                RecordState("export_block", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ImportXmlAsync(
        string kind,
        string xmlPath,
        string? plcName,
        string? groupPath,
        bool overrideExisting,
        bool dryRun,
        CancellationToken ct = default)
    {
        var normalizedKind = NormalizeObjectKind(kind);
        if (string.IsNullOrWhiteSpace(xmlPath)) throw new ArgumentException("xmlPath cannot be empty.");

        var fullXmlPath = Path.GetFullPath(xmlPath);
        var importOptions = overrideExisting ? ImportOptions.Override : ImportOptions.None;

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "import_xml",
                kind = normalizedKind,
                xmlPath = fullXmlPath,
                fileExists = File.Exists(fullXmlPath),
                plcName,
                groupPath,
                importOptions = importOptions.ToString(),
            });
        }

        if (!File.Exists(fullXmlPath))
        {
            throw new FileNotFoundException($"XML file not found: '{fullXmlPath}'.", fullXmlPath);
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (deviceName, plcSoftware) = ResolvePlcSoftware(project, plcName);
                var fileInfo = new FileInfo(fullXmlPath);
                var importedNames = new List<string>();

                switch (normalizedKind)
                {
                    case "block":
                    {
                        var group = ResolveBlockGroup(plcSoftware.BlockGroup, groupPath);
                        var imported = group.Blocks.Import(fileInfo, importOptions);
                        importedNames.AddRange(imported.Select(b => b.Name));
                        break;
                    }
                    case "tag_table":
                    {
                        var group = ResolveTagTableGroup(plcSoftware.TagTableGroup, groupPath);
                        var imported = group.TagTables.Import(fileInfo, importOptions);
                        importedNames.AddRange(imported.Select(t => t.Name));
                        break;
                    }
                    case "udt":
                    {
                        var group = ResolveTypeGroup(plcSoftware.TypeGroup, groupPath);
                        var imported = group.Types.Import(fileInfo, importOptions);
                        importedNames.AddRange(imported.Select(t => t.Name));
                        break;
                    }
                }

                RecordState("import_xml");
                return new
                {
                    ok = true,
                    deviceName,
                    plcName = plcSoftware.Name,
                    kind = normalizedKind,
                    xmlPath = fullXmlPath,
                    groupPath = groupPath ?? "",
                    importOptions = importOptions.ToString(),
                    importedCount = importedNames.Count,
                    importedNames,
                };
            }
            catch (Exception ex)
            {
                RecordState("import_xml", ex.Message);
                throw;
            }
        }, _defaultTimeoutMs, ct);
    }

    public Task<object> ImportSclSourceAsync(
        string sclPath,
        string? sourceName,
        string? plcName,
        bool overrideExisting,
        bool deleteSourceAfterGenerate,
        bool dryRun,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sclPath)) throw new ArgumentException("sclPath cannot be empty.");

        var fullSclPath = Path.GetFullPath(sclPath);
        var effectiveSourceName = string.IsNullOrWhiteSpace(sourceName)
            ? Path.GetFileName(fullSclPath)
            : sourceName!.Trim();

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "import_scl_source",
                sclPath = fullSclPath,
                fileExists = File.Exists(fullSclPath),
                sourceName = effectiveSourceName,
                plcName,
                overrideExisting,
                deleteSourceAfterGenerate,
                generateOption = GenerateBlockOption.KeepOnError.ToString(),
            });
        }

        if (!File.Exists(fullSclPath))
        {
            throw new FileNotFoundException($"External source file not found: '{fullSclPath}'.", fullSclPath);
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (deviceName, plcSoftware) = ResolvePlcSoftware(project, plcName);
                var sources = plcSoftware.ExternalSourceGroup.ExternalSources;

                var existing = sources.Find(effectiveSourceName);
                if (existing is not null)
                {
                    if (!overrideExisting)
                    {
                        throw new InvalidOperationException(
                            $"External source '{effectiveSourceName}' already exists in PLC '{plcSoftware.Name}'. Set overrideExisting=true and confirm=true to replace it.");
                    }

                    existing.Delete();
                }

                var created = sources.CreateFromFile(effectiveSourceName, fullSclPath);
                var generated = created.GenerateBlocksFromSource(GenerateBlockOption.KeepOnError);
                var generatedList = generated.Select(obj => new
                {
                    name = TryGetName(obj),
                    type = obj.GetType().Name,
                }).ToList();

                if (deleteSourceAfterGenerate)
                {
                    created.Delete();
                }

                RecordState("import_scl_source");
                return new
                {
                    ok = true,
                    deviceName,
                    plcName = plcSoftware.Name,
                    sourceName = effectiveSourceName,
                    sclPath = fullSclPath,
                    deletedSourceAfterGenerate = deleteSourceAfterGenerate,
                    generatedCount = generatedList.Count,
                    generatedObjects = generatedList,
                };
            }
            catch (Exception ex)
            {
                RecordState("import_scl_source", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 120000), ct);
    }

    public Task<object> CompileAsync(string scope, string? plcName, bool dryRun, CancellationToken ct = default)
    {
        var normalizedScope = string.IsNullOrWhiteSpace(scope) ? "software" : scope.Trim().ToLowerInvariant();
        if (normalizedScope != "software" && normalizedScope != "hardware" && normalizedScope != "both")
        {
            throw new ArgumentException($"Invalid compile scope '{scope}'. Expected 'software', 'hardware', or 'both'.");
        }

        if (dryRun)
        {
            return Task.FromResult<object>(new
            {
                ok = true,
                dryRun = true,
                action = "compile",
                scope = normalizedScope,
                plcName,
            });
        }

        return _sta.InvokeAsync<object>(() =>
        {
            try
            {
                var project = RequireProject();
                var (device, plcSoftware) = ResolvePlcDeviceAndSoftware(project, plcName);

                var results = new Dictionary<string, object>();
                var totalErrors = 0;
                var totalWarnings = 0;

                if (normalizedScope == "software" || normalizedScope == "both")
                {
                    var compilable = plcSoftware.GetService<ICompilable>()
                        ?? throw new InvalidOperationException($"PLC software '{plcSoftware.Name}' does not expose ICompilable.");
                    var swResult = compilable.Compile();
                    totalErrors += swResult.ErrorCount;
                    totalWarnings += swResult.WarningCount;
                    results["software"] = FormatCompilerResult(swResult);
                }

                if (normalizedScope == "hardware" || normalizedScope == "both")
                {
                    var compilable = device.GetService<ICompilable>()
                        ?? throw new InvalidOperationException($"Device '{device.Name}' does not expose ICompilable.");
                    var hwResult = compilable.Compile();
                    totalErrors += hwResult.ErrorCount;
                    totalWarnings += hwResult.WarningCount;
                    results["hardware"] = FormatCompilerResult(hwResult);
                }

                RecordState("compile");
                return new
                {
                    ok = totalErrors == 0,
                    deviceName = device.Name,
                    plcName = plcSoftware.Name,
                    scope = normalizedScope,
                    totalErrorCount = totalErrors,
                    totalWarningCount = totalWarnings,
                    results,
                };
            }
            catch (Exception ex)
            {
                RecordState("compile", ex.Message);
                throw;
            }
        }, Math.Max(_defaultTimeoutMs, 180000), ct);
    }

    private TiaPortal RequireTiaPortal()
    {
        return _tiaPortal ?? throw new InvalidOperationException(
            "Not connected to TIA Portal V17. Call tia_attach or tia_launch first.");
    }

    private Project RequireProject()
    {
        RequireTiaPortal();
        if (_project is null)
        {
            _project = _tiaPortal!.Projects.FirstOrDefault();
            UpdateProjectCache();
        }

        return _project ?? throw new InvalidOperationException(
            "No open TIA Portal project. Call tia_open_project or tia_create_project first.");
    }

    private static (string DeviceName, PlcSoftware Software) ResolvePlcSoftware(Project project, string? plcName)
    {
        var (device, software) = ResolvePlcDeviceAndSoftware(project, plcName);
        return (device.Name, software);
    }

    private static (Device Device, PlcSoftware Software) ResolvePlcDeviceAndSoftware(Project project, string? plcName)
    {
        var matches = new List<(Device Device, PlcSoftware Software)>();
        FindPlcSoftware(project.Devices, matches);
        foreach (var group in project.DeviceGroups)
        {
            FindPlcSoftwareInGroup(group, matches);
        }

        if (matches.Count == 0)
        {
            throw new InvalidOperationException("No PLC software containers found in the active project.");
        }

        if (string.IsNullOrWhiteSpace(plcName))
        {
            return matches[0];
        }

        var filter = plcName!.Trim();
        var match = matches.FirstOrDefault(m =>
            string.Equals(m.Software.Name, filter, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Device.Name, filter, StringComparison.OrdinalIgnoreCase));

        if (match.Software is null)
        {
            var available = string.Join(", ", matches.Select(m => $"{m.Device.Name}/{m.Software.Name}"));
            throw new InvalidOperationException($"PLC '{filter}' not found. Available PLCs: {available}");
        }

        return match;
    }

    private static void FindPlcSoftware(DeviceComposition devices, List<(Device, PlcSoftware)> output)
    {
        foreach (var device in devices)
        {
            foreach (var item in device.DeviceItems)
            {
                FindPlcSoftwareInItem(device, item, output);
            }
        }
    }

    private static void FindPlcSoftwareInGroup(DeviceUserGroup group, List<(Device, PlcSoftware)> output)
    {
        FindPlcSoftware(group.Devices, output);
        foreach (var sub in group.Groups)
        {
            FindPlcSoftwareInGroup(sub, output);
        }
    }

    private static void FindPlcSoftwareInItem(Device device, DeviceItem item, List<(Device, PlcSoftware)> output)
    {
        var container = item.GetService<SoftwareContainer>();
        if (container?.Software is PlcSoftware plcSoftware)
        {
            output.Add((device, plcSoftware));
        }

        foreach (var child in item.DeviceItems)
        {
            FindPlcSoftwareInItem(device, child, output);
        }
    }

    private static void CollectDevices(DeviceComposition devices, string groupPath, List<object> output)
    {
        foreach (var device in devices)
        {
            var items = new List<object>();
            foreach (var item in device.DeviceItems)
            {
                CollectDeviceItems(item, items);
            }

            output.Add(new
            {
                name = device.Name,
                typeIdentifier = device.TypeIdentifier,
                groupPath,
                itemCount = items.Count,
                items,
            });
        }
    }

    private static void CollectDeviceGroups(DeviceUserGroup group, string parentPath, List<object> output)
    {
        var currentPath = string.IsNullOrEmpty(parentPath) ? group.Name : $"{parentPath}/{group.Name}";
        CollectDevices(group.Devices, currentPath, output);
        foreach (var sub in group.Groups)
        {
            CollectDeviceGroups(sub, currentPath, output);
        }
    }

    private static void CollectDeviceItems(DeviceItem item, List<object> output)
    {
        var softwareName = item.GetService<SoftwareContainer>()?.Software?.Name;
        var softwareType = item.GetService<SoftwareContainer>()?.Software?.GetType().Name;

        output.Add(new
        {
            name = item.Name,
            typeIdentifier = item.TypeIdentifier,
            classification = item.Classification.ToString(),
            softwareName,
            softwareType,
        });

        foreach (var child in item.DeviceItems)
        {
            CollectDeviceItems(child, output);
        }
    }

    private static void CollectBlocks(PlcBlockGroup group, string groupPath, List<object> output)
    {
        foreach (var block in group.Blocks)
        {
            output.Add(new
            {
                name = block.Name,
                number = block.Number,
                type = block.GetType().Name,
                programmingLanguage = block.ProgrammingLanguage.ToString(),
                groupPath,
                isConsistent = block.IsConsistent,
                memoryLayout = block.MemoryLayout.ToString(),
            });
        }

        foreach (var sub in group.Groups)
        {
            var subPath = string.IsNullOrEmpty(groupPath) ? sub.Name : $"{groupPath}/{sub.Name}";
            CollectBlocks(sub, subPath, output);
        }
    }

    private static PlcBlock? FindBlockByName(PlcBlockGroup group, string name)
    {
        var found = group.Blocks.Find(name);
        if (found is not null)
        {
            return found;
        }

        foreach (var sub in group.Groups)
        {
            found = FindBlockByName(sub, name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void CollectTagTables(PlcTagTableGroup group, string groupPath, List<(string, PlcTagTable)> output)
    {
        foreach (var table in group.TagTables)
        {
            output.Add((groupPath, table));
        }

        foreach (var sub in group.Groups)
        {
            var subPath = string.IsNullOrEmpty(groupPath) ? sub.Name : $"{groupPath}/{sub.Name}";
            CollectTagTables(sub, subPath, output);
        }
    }

    private static PlcTagTable? FindTagTableByName(PlcTagTableGroup group, string name)
    {
        var found = group.TagTables.Find(name);
        if (found is not null)
        {
            return found;
        }

        foreach (var sub in group.Groups)
        {
            found = FindTagTableByName(sub, name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void CollectTypes(PlcTypeGroup group, string groupPath, List<object> output)
    {
        foreach (var udt in group.Types)
        {
            output.Add(new
            {
                name = udt.Name,
                groupPath,
                isConsistent = udt.IsConsistent,
            });
        }

        foreach (var sub in group.Groups)
        {
            var subPath = string.IsNullOrEmpty(groupPath) ? sub.Name : $"{groupPath}/{sub.Name}";
            CollectTypes(sub, subPath, output);
        }
    }

    private static PlcType? FindTypeByName(PlcTypeGroup group, string name)
    {
        var found = group.Types.Find(name);
        if (found is not null)
        {
            return found;
        }

        foreach (var sub in group.Groups)
        {
            found = FindTypeByName(sub, name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static PlcBlockGroup ResolveBlockGroup(PlcBlockGroup root, string? groupPath)
    {
        if (string.IsNullOrWhiteSpace(groupPath))
        {
            return root;
        }

        PlcBlockGroup current = root;
        foreach (var segment in groupPath!.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = segment.Trim();
            current = current.Groups.Find(name) ?? current.Groups.Create(name);
        }

        return current;
    }

    private static PlcTagTableGroup ResolveTagTableGroup(PlcTagTableGroup root, string? groupPath)
    {
        if (string.IsNullOrWhiteSpace(groupPath))
        {
            return root;
        }

        PlcTagTableGroup current = root;
        foreach (var segment in groupPath!.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = segment.Trim();
            current = current.Groups.Find(name) ?? current.Groups.Create(name);
        }

        return current;
    }

    private static PlcTypeGroup ResolveTypeGroup(PlcTypeGroup root, string? groupPath)
    {
        if (string.IsNullOrWhiteSpace(groupPath))
        {
            return root;
        }

        PlcTypeGroup current = root;
        foreach (var segment in groupPath!.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = segment.Trim();
            current = current.Groups.Find(name) ?? current.Groups.Create(name);
        }

        return current;
    }

    private static object FormatCompilerResult(CompilerResult result)
    {
        var messages = new List<object>();
        FlattenCompilerMessages(result.Messages, messages);

        return new
        {
            state = result.State.ToString(),
            errorCount = result.ErrorCount,
            warningCount = result.WarningCount,
            messageCount = messages.Count,
            messages,
        };
    }

    private static void FlattenCompilerMessages(CompilerResultMessageComposition composition, List<object> output)
    {
        foreach (var msg in composition)
        {
            output.Add(new
            {
                path = msg.Path,
                description = msg.Description,
                state = msg.State.ToString(),
                errorCount = msg.ErrorCount,
                warningCount = msg.WarningCount,
            });

            if (msg.Messages is not null && msg.Messages.Count > 0)
            {
                FlattenCompilerMessages(msg.Messages, output);
            }
        }
    }

    private static ProjectArchivationMode ParseArchivationMode(string mode)
    {
        if (Enum.TryParse<ProjectArchivationMode>(mode?.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException(
            $"Invalid archivation mode '{mode}'. Valid values: None, Compressed, DiscardRestorableData, DiscardRestorableDataAndCompressed.");
    }

    private static string NormalizeObjectKind(string kind)
    {
        var k = kind?.Trim().ToLowerInvariant();
        return k switch
        {
            "block" => "block",
            "tag_table" => "tag_table",
            "tagtable" => "tag_table",
            "udt" => "udt",
            "type" => "udt",
            _ => throw new ArgumentException($"Invalid object kind '{kind}'. Expected 'block', 'tag_table', or 'udt'."),
        };
    }

    private static string? GetMultilingualText(MultilingualText? text)
    {
        if (text is null)
        {
            return null;
        }

        try
        {
            return text.Items?.FirstOrDefault()?.Text;
        }
        catch
        {
            return null;
        }
    }

    private static string TryGetName(object obj)
    {
        try
        {
            var prop = obj.GetType().GetProperty("Name");
            return prop?.GetValue(obj)?.ToString() ?? obj.ToString() ?? "";
        }
        catch
        {
            return obj.ToString() ?? "";
        }
    }

    public void Dispose()
    {
        try
        {
            if (_tiaPortal is not null && _launchedByMcp)
            {
                _sta.InvokeAsync(() =>
                {
                    _tiaPortal?.Dispose();
                    _tiaPortal = null;
                    _project = null;
                }, 5000).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // Best-effort cleanup during shutdown.
        }
        finally
        {
            _sta.Dispose();
        }
    }
}
