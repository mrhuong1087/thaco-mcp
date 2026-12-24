using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;

namespace TiaPortalMcpServer;

/// <summary>
/// Resolves Siemens.Engineering.dll from the installed TIA Portal PublicAPI directory
/// without copying Siemens assemblies into the build output folder.
/// Must be initialized before any type referencing Siemens.Engineering is JIT-compiled.
/// </summary>
public static class TiaOpennessResolver
{
    private const string DefaultTiaRoot = @"C:\Program Files\Siemens\Automation";
    private const string DefaultTiaVersion = "V17";
    private const string OpennessGroupName = "Siemens TIA Openness";

    private static bool _initialized;
    private static readonly object InitLock = new();

    public static string TiaPortalRoot { get; private set; } = DefaultTiaRoot;
    public static string TiaPortalVersion { get; private set; } = DefaultTiaVersion;
    public static string OpennessDir { get; private set; } = string.Empty;
    public static string EngineeringDllPath { get; private set; } = string.Empty;

    public static void Initialize()
    {
        lock (InitLock)
        {
            if (_initialized)
            {
                return;
            }

            var envRoot = Environment.GetEnvironmentVariable("TIA_PORTAL_ROOT");
            var envVersion = Environment.GetEnvironmentVariable("TIA_PORTAL_VERSION");
            var envOpennessDir = Environment.GetEnvironmentVariable("TIA_OPENNESS_DIR");

            TiaPortalRoot = string.IsNullOrWhiteSpace(envRoot) ? DefaultTiaRoot : envRoot!.Trim();
            TiaPortalVersion = string.IsNullOrWhiteSpace(envVersion) ? DefaultTiaVersion : envVersion!.Trim();

            OpennessDir = !string.IsNullOrWhiteSpace(envOpennessDir)
                ? envOpennessDir!.Trim()
                : Path.Combine(TiaPortalRoot, $"Portal {TiaPortalVersion}", "PublicAPI", TiaPortalVersion);

            EngineeringDllPath = Path.Combine(OpennessDir, "Siemens.Engineering.dll");

            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            _initialized = true;
        }
    }

    private static Assembly? OnAssemblyResolve(object sender, ResolveEventArgs args)
    {
        var requestedName = new AssemblyName(args.Name).Name;
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            return null;
        }

        if (!requestedName.StartsWith("Siemens.Engineering", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidatePath = Path.Combine(OpennessDir, requestedName + ".dll");
        if (File.Exists(candidatePath))
        {
            return Assembly.LoadFrom(candidatePath);
        }

        return null;
    }

    public static EnvironmentCheckResult CheckEnvironment()
    {
        Initialize();

        var warnings = new List<string>();
        var dllExists = File.Exists(EngineeringDllPath);
        string? dllVersion = null;
        string? dllFullName = null;

        if (dllExists)
        {
            try
            {
                var asmName = AssemblyName.GetAssemblyName(EngineeringDllPath);
                dllVersion = asmName.Version?.ToString();
                dllFullName = asmName.FullName;
            }
            catch (Exception ex)
            {
                warnings.Add($"Failed to inspect Siemens.Engineering.dll metadata: {ex.Message}");
            }
        }
        else
        {
            warnings.Add($"Siemens.Engineering.dll not found at '{EngineeringDllPath}'. Set TIA_PORTAL_ROOT / TIA_PORTAL_VERSION / TIA_OPENNESS_DIR.");
        }

        var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.Name;
        var isInOpennessGroup = IsUserInGroup(identity, OpennessGroupName);

        if (!isInOpennessGroup)
        {
            warnings.Add(
                $"User '{currentUser}' is NOT a member of local Windows group '{OpennessGroupName}'. " +
                $"Add the user via 'net localgroup \"{OpennessGroupName}\" \"{currentUser}\" /add' (Administrator required), then sign out and back in.");
        }

        var runningProcesses = 0;
        try
        {
            runningProcesses = Process.GetProcessesByName("Siemens.Automation.Portal").Length;
        }
        catch
        {
            // Process enumeration may be restricted in some sandboxes.
        }

        var is64Bit = Environment.Is64BitProcess;
        if (!is64Bit)
        {
            warnings.Add("Process is not running as 64-bit. TIA Portal V17 Openness requires x64.");
        }

        var readyForOpenness = dllExists && isInOpennessGroup && is64Bit;

        return new EnvironmentCheckResult
        {
            TiaPortalRoot = TiaPortalRoot,
            TiaPortalVersion = TiaPortalVersion,
            OpennessDir = OpennessDir,
            EngineeringDllPath = EngineeringDllPath,
            EngineeringDllExists = dllExists,
            EngineeringDllVersion = dllVersion,
            EngineeringDllFullName = dllFullName,
            CurrentUser = currentUser,
            IsInOpennessGroup = isInOpennessGroup,
            Is64BitProcess = is64Bit,
            RunningTiaProcessCount = runningProcesses,
            ReadyForOpenness = readyForOpenness,
            Warnings = warnings,
        };
    }

    private static bool IsUserInGroup(WindowsIdentity identity, string groupName)
    {
        try
        {
            var principal = new WindowsPrincipal(identity);
            if (principal.IsInRole(groupName))
            {
                return true;
            }

            if (identity.Groups is not null)
            {
                foreach (var sid in identity.Groups)
                {
                    try
                    {
                        var account = sid.Translate(typeof(NTAccount)).Value;
                        if (account.Equals(groupName, StringComparison.OrdinalIgnoreCase) ||
                            account.EndsWith("\\" + groupName, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    catch
                    {
                        // Ignore unresolvable SIDs.
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }
}

public sealed class EnvironmentCheckResult
{
    public string TiaPortalRoot { get; set; } = string.Empty;
    public string TiaPortalVersion { get; set; } = string.Empty;
    public string OpennessDir { get; set; } = string.Empty;
    public string EngineeringDllPath { get; set; } = string.Empty;
    public bool EngineeringDllExists { get; set; }
    public string? EngineeringDllVersion { get; set; }
    public string? EngineeringDllFullName { get; set; }
    public string CurrentUser { get; set; } = string.Empty;
    public bool IsInOpennessGroup { get; set; }
    public bool Is64BitProcess { get; set; }
    public int RunningTiaProcessCount { get; set; }
    public bool ReadyForOpenness { get; set; }
    public List<string> Warnings { get; set; } = new();
}
