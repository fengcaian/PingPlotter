using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Diagnostics;

namespace PingPlotter
{
    public static class SharpPcapDiagnostics
    {
        private static readonly string _logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sharpcap_diagnostics.log");

        public static void Dump()
        {
            try
            {
                using var sw = new StreamWriter(File.Open(_logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
                void Out(string s)
                {
                    var line = $"{DateTime.Now:O} {s}";
                    Debug.WriteLine(line);
                    sw.WriteLine(line);
                }

                Out($"--- SharpPcap diagnostics start ---");

                // 1) 列出当前已加载相关程序集（可能为空）
                var loaded = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !string.IsNullOrEmpty(a.GetName().Name) &&
                                (a.GetName().Name.StartsWith("SharpPcap", StringComparison.OrdinalIgnoreCase)
                                 || a.GetName().Name.StartsWith("PacketDotNet", StringComparison.OrdinalIgnoreCase)))
                    .ToArray();
                if (!loaded.Any())
                {
                    Out("No SharpPcap/PacketDotNet assemblies currently loaded in AppDomain.");
                }
                else
                {
                    Out($"Already loaded assemblies: {string.Join(", ", loaded.Select(a => a.GetName().Name))}");
                }

                // 2) 尝试显式加载可能的程序集名（容错）
                var tryNames = new[] { "SharpPcap", "SharpPcap.LibPcap", "PacketDotNet", "SharpPcap.WinPcap" };
                foreach (var name in tryNames)
                {
                    try
                    {
                        Out($"Try Assembly.Load('{name}') ...");
                        try
                        {
                            var asm = Assembly.Load(new AssemblyName(name));
                            Out($"  Loaded: {asm.GetName().FullName}");
                        }
                        catch (Exception ex)
                        {
                            Out($"  Load failed: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                    catch (Exception ex) { Out($"  Unexpected: {ex}"); }
                }

                // 3) 再次收集已加载的相关程序集并枚举类型/成员（如果有）
                var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !string.IsNullOrEmpty(a.GetName().Name) &&
                                (a.GetName().Name.StartsWith("SharpPcap", StringComparison.OrdinalIgnoreCase)
                                 || a.GetName().Name.StartsWith("PacketDotNet", StringComparison.OrdinalIgnoreCase)))
                    .ToArray();

                if (!assemblies.Any())
                {
                    Out("Still no SharpPcap/PacketDotNet assemblies loaded after explicit load attempts.");
                }
                else
                {
                    foreach (var asm in assemblies)
                    {
                        Out($"Assembly: {asm.FullName}");
                        try
                        {
                            foreach (var t in asm.GetTypes()
                                                 .Where(t => t.Name.IndexOf("Device", StringComparison.OrdinalIgnoreCase) >= 0
                                                           || t.Name.IndexOf("Capture", StringComparison.OrdinalIgnoreCase) >= 0
                                                           || t.Name.IndexOf("Packet", StringComparison.OrdinalIgnoreCase) >= 0)
                                                 .Take(80))
                            {
                                Out($"  Type: {t.FullName}");
                                var members = t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                                               .Select(mi => mi.MemberType + " " + mi.Name)
                                               .Distinct()
                                               .Take(40);
                                Out("    Members: " + string.Join(", ", members));
                            }
                        }
                        catch (ReflectionTypeLoadException ex)
                        {
                            Out($"  (type load exception) {ex.Message}");
                            if (ex.LoaderExceptions != null)
                                foreach (var le in ex.LoaderExceptions.Take(5))
                                    Out($"    loaderEx: {le.GetType().Name}: {le.Message}");
                        }
                        catch (Exception ex)
                        {
                            Out($"  (enumeration error) {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }

                // 4) 尝试找到并调用常见静态入口（例如 CaptureDeviceList.Instance / LibPcapLiveDeviceList.Instance 等）
                var allTypes = AppDomain.CurrentDomain.GetAssemblies().SelectMany(a =>
                {
                    try { return a.GetTypes(); } catch { return Array.Empty<Type>(); }
                });

                string[] candidateTypeNames = new[]
                {
                    "SharpPcap.CaptureDeviceList",
                    "SharpPcap.LibPcap.LibPcapLiveDeviceList",
                    "SharpPcap.LibPcap.LivePcapDeviceList",
                    "SharpPcap.LivePacketDeviceList",
                    "SharpPcap.LiveDeviceList",
                    "PacketDotNet.Packet"
                };

                foreach (var tname in candidateTypeNames)
                {
                    try
                    {
                        var t = allTypes.FirstOrDefault(x => x.FullName != null && x.FullName.IndexOf(tname, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (t == null) { Out($"Candidate type not found: {tname}"); continue; }

                        Out($"Found candidate type: {t.FullName}");
                        // 查找静态 Instance 或 GetInstance 类似成员
                        var instProp = t.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                                    ?? t.GetProperty("GetInstance", BindingFlags.Public | BindingFlags.Static)
                                    ?? t.GetProperty("Default", BindingFlags.Public | BindingFlags.Static);

                        if (instProp != null)
                        {
                            try
                            {
                                var val = instProp.GetValue(null);
                                Out($"  Invoked static property '{instProp.Name}', value type: {val?.GetType().FullName ?? "null"}");
                            }
                            catch (Exception ex) { Out($"  Invoking static property failed: {ex.GetType().Name}: {ex.Message}"); }
                        }
                        else
                        {
                            // 尝试静态方法
                            var m = t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                                     .FirstOrDefault(mi => mi.GetParameters().Length == 0 && (mi.Name.IndexOf("Get", StringComparison.OrdinalIgnoreCase) >= 0 || mi.Name.IndexOf("Instance", StringComparison.OrdinalIgnoreCase) >= 0));
                            if (m != null)
                            {
                                try
                                {
                                    var val = m.Invoke(null, null);
                                    Out($"  Invoked static method '{m.Name}', value type: {val?.GetType().FullName ?? "null"}");
                                }
                                catch (Exception ex) { Out($"  Invoking static method failed: {ex.GetType().Name}: {ex.Message}"); }
                            }
                            else
                            {
                                Out("  No static Instance/Get method found on candidate type.");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Out($"  Candidate inspect failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }

                Out("Diagnostics finished.");
                sw.Flush();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SharpPcapDiagnostics.Dump failed: {ex}");
            }
        }
    }
}