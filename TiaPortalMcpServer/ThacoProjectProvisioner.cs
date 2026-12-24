using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Tags;

namespace TiaPortalMcpServer;

/// <summary>
/// Provisions the THACO AGRI V1.2 TIA Portal V17 project with verified hardware:
///   - CPU 1214C DC/DC/DC (6ES7 214-1AG40-0XB0 V4.5) at 192.168.0.230
///   - SM 1223 DI8/DQ8 x 24VDC (6ES7 223-1BH32-0XB0 V2.0) at Slot 2 (I2.0..I2.7 / Q2.0..Q2.7)
///   - Cognex DataMan DM290 PROFINET (GSDML V2.44 20250709) at 192.168.0.232 ("dm290")
///   - THACO_IO_Tags PLC Tag Table matching THACO.pdf schematic
/// </summary>
public static class ThacoProjectProvisioner
{
    private const string ProjectName = "Thaco_MCP";
    private const string PlcTypeId = "OrderNumber:6ES7 214-1AG40-0XB0/V4.5";
    private const string Sm1223TypeId = "OrderNumber:6ES7 223-1BH32-0XB0/V2.0";
    private const string Dm290TypeId = "GSD:GSDML-V2.44-COGNEX-DATAMAN290-20250709.XML/DAP/DAP57";

    public static int Run(string targetParentDir)
    {
        var result = new Dictionary<string, object?>();
        Exception? capturedEx = null;

        var thread = new Thread(() =>
        {
            TiaPortal? tia = null;
            try
            {
                var fullParentDir = Path.GetFullPath(targetParentDir);
                Directory.CreateDirectory(fullParentDir);

                var expectedAp17 = Path.Combine(fullParentDir, ProjectName, ProjectName + ".ap17");
                Console.Error.WriteLine($"[provision-thaco] Launching TIA Portal V17 (WithUserInterface)...");
                tia = new TiaPortal(TiaPortalMode.WithUserInterface);

                Project project;
                if (File.Exists(expectedAp17))
                {
                    Console.Error.WriteLine($"[provision-thaco] Opening existing project: {expectedAp17}");
                    project = tia.Projects.Open(new FileInfo(expectedAp17));
                }
                else
                {
                    Console.Error.WriteLine($"[provision-thaco] Creating project '{ProjectName}' in: {fullParentDir}");
                    project = tia.Projects.Create(new DirectoryInfo(fullParentDir), ProjectName);
                }

                // 1. Create or reuse PLC_THACO (3rd arg of CreateWithItem is the Device name)
                var plcDevice = project.Devices.FirstOrDefault(d =>
                    d.Name.StartsWith("PLC_THACO", StringComparison.OrdinalIgnoreCase));
                if (plcDevice is null)
                {
                    Console.Error.WriteLine($"[provision-thaco] Creating PLC_THACO ({PlcTypeId})...");
                    plcDevice = project.Devices.CreateWithItem(PlcTypeId, "PLC_THACO", "PLC_THACO_Rack");
                }

                // 2. Plug SM 1223 DI8/DQ8 into Slot 2
                var smPlugged = false;
                var smMessage = "Already present";
                if (!HasDeviceItemMatching(plcDevice, "223-1BH32"))
                {
                    var rack = plcDevice.DeviceItems.FirstOrDefault(i => i.CanPlugNew(Sm1223TypeId, "SM_1223_DI8_DQ8", 2))
                               ?? plcDevice.DeviceItems.FirstOrDefault();
                    if (rack is not null && rack.CanPlugNew(Sm1223TypeId, "SM_1223_DI8_DQ8", 2))
                    {
                        var smItem = rack.PlugNew(Sm1223TypeId, "SM_1223_DI8_DQ8", 2);
                        SetStartAddressSafe(smItem, AddressIoType.Input, 2);
                        SetStartAddressSafe(smItem, AddressIoType.Output, 2);
                        smPlugged = true;
                        smMessage = "Plugged SM 1223 in slot 2";
                    }
                    else
                    {
                        smMessage = "Could not plug SM 1223 in slot 2 (trying slot 3/search)";
                        foreach (var item in plcDevice.DeviceItems)
                        {
                            for (int slot = 1; slot <= 5; slot++)
                            {
                                if (item.CanPlugNew(Sm1223TypeId, "SM_1223_DI8_DQ8", slot))
                                {
                                    var smItem = item.PlugNew(Sm1223TypeId, "SM_1223_DI8_DQ8", slot);
                                    SetStartAddressSafe(smItem, AddressIoType.Input, 2);
                                    SetStartAddressSafe(smItem, AddressIoType.Output, 2);
                                    smPlugged = true;
                                    smMessage = $"Plugged SM 1223 in slot {slot} on '{item.Name}'";
                                    break;
                                }
                            }
                            if (smPlugged) break;
                        }
                    }
                }
                else
                {
                    smPlugged = true;
                }

                // 3. Subnet PN/IE_1 & PLC IP 192.168.0.230 + IO-System
                var subnet = project.Subnets.FirstOrDefault(s => s.Name == "PN/IE_1")
                             ?? project.Subnets.Create("System:Subnet.Ethernet", "PN/IE_1");

                var plcNetIf = FindNetworkInterface(plcDevice)
                               ?? throw new InvalidOperationException("Could not find PROFINET NetworkInterface on PLC_THACO.");
                var plcNode = plcNetIf.Nodes.FirstOrDefault()
                              ?? throw new InvalidOperationException("Could not find PROFINET Node on PLC_THACO.");

                TrySetAttribute(plcNode, "Address", "192.168.0.230");
                TrySetAttribute(plcNode, "SubnetMask", "255.255.255.0");
                if (plcNode.ConnectedSubnet is null)
                {
                    plcNode.ConnectToSubnet(subnet);
                }

                var ioController = plcNetIf.IoControllers.FirstOrDefault()
                                   ?? throw new InvalidOperationException("Could not find IoController on PLC_THACO.");
                var ioSystem = ioController.IoSystem ?? ioController.CreateIoSystem("PROFINET IO-System");

                var cpuHwId = TryGetHardwareIdentifier(plcNetIf.Parent as DeviceItem);
                var cpuItem = FindCpuDeviceItem(plcDevice);
                var plcSoftware = cpuItem?.GetService<SoftwareContainer>()?.Software as PlcSoftware
                                  ?? throw new InvalidOperationException("Could not locate PlcSoftware on PLC_THACO.");

                // 4. Create PLC Tag Table THACO_IO_Tags
                var tagTable = plcSoftware.TagTableGroup.TagTables.Find("THACO_IO_Tags")
                               ?? plcSoftware.TagTableGroup.TagTables.Create("THACO_IO_Tags");
                EnsurePhysicalTags(tagTable);

                // 5. Add or reuse Cognex DataMan DM290 PROFINET device
                var dmDevice = project.Devices.FirstOrDefault(d => d.Name == "DM290");
                var dmStatus = "Already present";
                if (dmDevice is null)
                {
                    Console.Error.WriteLine($"[provision-thaco] Creating DM290 ({Dm290TypeId})...");
                    try
                    {
                        dmDevice = project.Devices.CreateWithItem(Dm290TypeId, "DM290", "DM290");
                        dmStatus = "Created";
                    }
                    catch (Exception ex)
                    {
                        dmStatus = $"FAILED: {ex.Message}";
                        Console.Error.WriteLine($"[provision-thaco] DM290 CreateWithItem failed: {ex.Message}");
                    }
                }

                var dmSlots = new List<object>();
                if (dmDevice is not null)
                {
                    var dmNetIf = FindNetworkInterface(dmDevice);
                    if (dmNetIf is not null)
                    {
                        var dmNode = dmNetIf.Nodes.FirstOrDefault();
                        if (dmNode is not null)
                        {
                            if (dmNode.ConnectedSubnet is null)
                            {
                                dmNode.ConnectToSubnet(subnet);
                            }
                            TrySetAttribute(dmNode, "Address", "192.168.0.232");
                            TrySetAttribute(dmNode, "SubnetMask", "255.255.255.0");
                            TrySetAttribute(dmNode, "PnDeviceName", "dm290");
                        }

                        var ioConnector = dmNetIf.IoConnectors.FirstOrDefault();
                        if (ioConnector is not null && ioConnector.ConnectedToIoSystem is null)
                        {
                            ioConnector.ConnectToIoSystem(ioSystem);
                        }

                        // Set PROFINET Device Name on NetworkInterface / Node / Interface item
                        TrySetAttribute(dmNetIf, "PnDeviceName", "dm290");
                        if (dmNetIf.Parent is DeviceItem dmIfItem)
                        {
                            TrySetAttribute(dmIfItem, "PnDeviceName", "dm290");
                        }
                    }

                    // Move DM290 Slots 1..5 off I2/Q2 to I10/Q10 FIRST so SM 1223 can take I2/Q2 (matching THACO.pdf)
                    ReassignDm290Addresses(dmDevice.DeviceItems);
                    CollectDeviceAddresses(dmDevice.DeviceItems, dmSlots);
                }

                // Now set SM 1223 DI8/DQ8 start address to 2 (I2.0..I2.7 / Q2.0..Q2.7 matching THACO.pdf)
                ReassignSm1223Address(plcDevice.DeviceItems, 2);

                var plcSlots = new List<object>();
                CollectDeviceAddresses(plcDevice.DeviceItems, plcSlots);

                // 6. Save project
                project.Save();
                var savedPath = project.Path?.FullName;
                Console.Error.WriteLine($"[provision-thaco] Saved project: {savedPath}");

                result["ok"] = true;
                result["projectPath"] = savedPath;
                result["plcIp"] = "192.168.0.230";
                result["plcPnInterfaceHwId"] = cpuHwId;
                result["sm1223Status"] = smMessage;
                result["sm1223Plugged"] = smPlugged;
                result["dm290Status"] = dmStatus;
                result["plcAddresses"] = plcSlots;
                result["dm290Addresses"] = dmSlots;

                project.Close();
            }
            catch (Exception ex)
            {
                capturedEx = ex;
            }
            finally
            {
                try { tia?.Dispose(); } catch { /* ignore */ }
            }
        })
        {
            Name = "ThacoProvisionSTA",
            IsBackground = false,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (capturedEx is not null)
        {
            Console.WriteLine(JsonConvert.SerializeObject(new
            {
                ok = false,
                error = capturedEx.Message,
                detail = capturedEx.ToString(),
            }, Formatting.Indented));
            return 1;
        }

        Console.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
        return 0;
    }

    private static void EnsurePhysicalTags(PlcTagTable table)
    {
        var tags = new (string Name, string Type, string Address)[]
        {
            // Inputs (CPU 1214C + SM 1223)
            ("I_TRIGGER",        "Bool", "%I0.0"),
            ("I_GOOD_READ",      "Bool", "%I0.1"),
            ("I_BAD_READ",       "Bool", "%I0.2"),
            ("I_VJ_ONLINE",      "Bool", "%I0.3"),
            ("I_VJ_BUSY",        "Bool", "%I0.4"),
            ("I_ESTOP",          "Bool", "%I0.6"),
            ("I_SW1_NO",         "Bool", "%I0.7"),
            ("I_SW1_NC",         "Bool", "%I1.0"),
            ("I_SW2_NO",         "Bool", "%I1.1"),
            ("I_SW2_NC",         "Bool", "%I1.2"),
            ("I_BTN_GREEN",      "Bool", "%I1.3"),
            ("I_BTN_YEL",        "Bool", "%I1.4"),
            ("I_BTN_RED",        "Bool", "%I1.5"),
            // Outputs (CPU 1214C + SM 1223)
            ("Q_VJ_TRIG",        "Bool", "%Q0.0"),
            ("Q_DM_TRIG",        "Bool", "%Q0.1"),
            ("Q_AL_GREEN",       "Bool", "%Q0.2"),
            ("Q_AL_YEL",         "Bool", "%Q0.3"),
            ("Q_AL_RED",         "Bool", "%Q0.4"),
            ("Q_ST_GREEN",       "Bool", "%Q0.5"),
            ("Q_ST_YEL",         "Bool", "%Q0.6"),
            ("Q_ST_RED",         "Bool", "%Q0.7"),
            ("Q_REJECT",         "Bool", "%Q1.0"),
            ("Q_READY",          "Bool", "%Q1.1"),
            ("Q_SPACE1_DM_IN1",  "Bool", "%Q2.0"),
            ("Q_SPACE2_DM_IN3",  "Bool", "%Q2.1"),
        };

        foreach (var (name, type, addr) in tags)
        {
            if (table.Tags.Find(name) is null)
            {
                table.Tags.Create(name, type, addr);
            }
        }
    }

    private static bool HasDeviceItemMatching(Device device, string needle)
    {
        foreach (var item in device.DeviceItems)
        {
            if (ContainsDeviceItemMatching(item, needle)) return true;
        }
        return false;
    }

    private static bool ContainsDeviceItemMatching(DeviceItem item, string needle)
    {
        if ((item.TypeIdentifier?.IndexOf(needle, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0 ||
            (item.Name?.IndexOf(needle, StringComparison.OrdinalIgnoreCase) ?? -1) >= 0)
        {
            return true;
        }
        foreach (var child in item.DeviceItems)
        {
            if (ContainsDeviceItemMatching(child, needle)) return true;
        }
        return false;
    }

    private static DeviceItem? FindCpuDeviceItem(Device device)
    {
        foreach (var item in device.DeviceItems)
        {
            var found = FindCpuDeviceItemRecursive(item);
            if (found is not null) return found;
        }
        return null;
    }

    private static DeviceItem? FindCpuDeviceItemRecursive(DeviceItem item)
    {
        var sc = item.GetService<SoftwareContainer>();
        if (sc?.Software is PlcSoftware) return item;
        foreach (var child in item.DeviceItems)
        {
            var found = FindCpuDeviceItemRecursive(child);
            if (found is not null) return found;
        }
        return null;
    }

    private static NetworkInterface? FindNetworkInterface(Device device)
    {
        foreach (var item in device.DeviceItems)
        {
            var found = FindNetworkInterfaceRecursive(item);
            if (found is not null) return found;
        }
        return null;
    }

    private static NetworkInterface? FindNetworkInterfaceRecursive(DeviceItem item)
    {
        var ni = item.GetService<NetworkInterface>();
        if (ni is not null && ni.InterfaceType == NetType.Ethernet)
        {
            return ni;
        }
        foreach (var child in item.DeviceItems)
        {
            var found = FindNetworkInterfaceRecursive(child);
            if (found is not null) return found;
        }
        return null;
    }

    private static void ReassignDm290Addresses(DeviceItemComposition items)
    {
        foreach (var item in items)
        {
            switch (item.Name)
            {
                case "Acquisition Control":
                    SetStartAddressSafe(item, AddressIoType.Output, 10);
                    break;
                case "Acquisition Status":
                    SetStartAddressSafe(item, AddressIoType.Input, 10);
                    break;
                case "Results Control":
                    SetStartAddressSafe(item, AddressIoType.Output, 11);
                    break;
                case "Results Status":
                    SetStartAddressSafe(item, AddressIoType.Input, 13);
                    break;
                case "Soft Event Control":
                    SetStartAddressSafe(item, AddressIoType.Input, 14);
                    SetStartAddressSafe(item, AddressIoType.Output, 12);
                    break;
            }
            ReassignDm290Addresses(item.DeviceItems);
        }
    }

    private static void ReassignSm1223Address(DeviceItemComposition items, int startByte)
    {
        foreach (var item in items)
        {
            if (item.Name.IndexOf("SM_1223", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                SetStartAddressSafe(item, AddressIoType.Input, startByte);
                SetStartAddressSafe(item, AddressIoType.Output, startByte);
            }
            ReassignSm1223Address(item.DeviceItems, startByte);
        }
    }

    private static void SetStartAddressSafe(DeviceItem item, AddressIoType ioType, int startByte)
    {
        try
        {
            foreach (var addr in item.Addresses)
            {
                if (addr.IoType == ioType)
                {
                    addr.StartAddress = startByte;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[provision-thaco] SetStartAddressSafe warning on '{item.Name}' ({ioType}={startByte}): {ex.Message}");
        }
    }

    private static void CollectDeviceAddresses(DeviceItemComposition items, List<object> output)
    {
        foreach (var item in items)
        {
            var addrs = new List<object>();
            foreach (var addr in item.Addresses)
            {
                addrs.Add(new
                {
                    ioType = addr.IoType.ToString(),
                    startAddress = addr.StartAddress,
                    lengthBits = addr.Length,
                    lengthBytes = addr.Length / 8,
                });
            }

            if (addrs.Count > 0)
            {
                output.Add(new
                {
                    name = item.Name,
                    position = item.PositionNumber,
                    typeIdentifier = item.TypeIdentifier,
                    addresses = addrs,
                });
            }

            CollectDeviceAddresses(item.DeviceItems, output);
        }
    }

    private static void TrySetAttribute(IEngineeringObject obj, string name, object value)
    {
        try
        {
            obj.SetAttribute(name, value);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[provision-thaco] SetAttribute('{name}', '{value}') warning: {ex.Message}");
        }
    }

    private static object? TryGetHardwareIdentifier(DeviceItem? item)
    {
        if (item is null) return null;
        try { return item.GetAttribute("HardwareIdentifier"); } catch { return null; }
    }
}
