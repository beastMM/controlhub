using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ControlHub
{
    public static class AfterburnerBridge
    {
        private static int _lastAppliedSlot = 0;

        private static string FindInstallDir()
        {
            string[] regPaths =
            {
                @"SOFTWARE\WOW6432Node\MSI\Afterburner",
                @"SOFTWARE\MSI\Afterburner"
            };
            foreach (string sub in regPaths)
            {
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(sub))
                    {
                        if (key != null)
                        {
                            string val = Convert.ToString(key.GetValue("InstallPath"));
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                string dir = File.Exists(val) ? Path.GetDirectoryName(val) : val;
                                if (Directory.Exists(dir)) return dir;
                            }
                        }
                    }
                }
                catch { }
            }

            string def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MSI Afterburner");
            return Directory.Exists(def) ? def : null;
        }

        public static AfterburnerStatus Inspect()
        {
            string dir = FindInstallDir();
            string exe = dir != null ? Path.Combine(dir, "MSIAfterburner.exe") : null;

            var st = new AfterburnerStatus
            {
                Installed = exe != null && File.Exists(exe),
                Running = Process.GetProcessesByName("MSIAfterburner").Length > 0,
                SharedMemoryActive = ShmExists("MAHMSharedMemory"),
                RtssActive = ShmExists("RTSSSharedMemoryV2"),
                LastAppliedSlot = _lastAppliedSlot
            };

            string gpuCfg = dir != null ? FindLatestGpuProfileFile(dir) : null;
            var parsedSlots = ParseProfileSlots(gpuCfg);
            for (int i = 1; i <= 5; i++)
            {
                if (parsedSlots.ContainsKey(i))
                    st.Slots.Add(parsedSlots[i]);
                else
                    st.Slots.Add(new AfterburnerProfileSlot { Slot = i, Configured = false, Summary = "Empty slot" });
            }

            return st;
        }

        public static bool ApplyProfileSlot(int slot, out string message)
        {
            if (slot < 1 || slot > 5)
            {
                message = "Profile slot must be between 1 and 5.";
                return false;
            }
            string dir = FindInstallDir();
            string exe = dir != null ? Path.Combine(dir, "MSIAfterburner.exe") : null;
            if (exe == null || !File.Exists(exe))
            {
                message = "MSI Afterburner executable not found.";
                return false;
            }
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "-Profile" + slot,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psi);
                _lastAppliedSlot = slot;
                message = "Applied MSI Afterburner Profile #" + slot + ".";
                return true;
            }
            catch (Exception ex)
            {
                message = "Failed to invoke MSI Afterburner: " + ex.Message;
                return false;
            }
        }

        private static bool ShmExists(string name)
        {
            try
            {
                using (MemoryMappedFile.OpenExisting(name))
                    return true;
            }
            catch
            {
                return false;
            }
        }

        private static string FindLatestGpuProfileFile(string abDir)
        {
            string profDir = Path.Combine(abDir, "Profiles");
            if (!Directory.Exists(profDir)) return null;
            var files = Directory.GetFiles(profDir, "VEN_*.cfg");
            if (files.Length == 0) return null;
            return files.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
        }

        private static Dictionary<int, AfterburnerProfileSlot> ParseProfileSlots(string cfgPath)
        {
            var result = new Dictionary<int, AfterburnerProfileSlot>();
            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath)) return result;

            try
            {
                int currentSlot = 0;
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                Action flush = () =>
                {
                    if (currentSlot >= 1 && currentSlot <= 5)
                    {
                        var parts = new List<string>();
                        string pl, core, mem, fan;
                        if (fields.TryGetValue("PowerLimit", out pl) && !string.IsNullOrWhiteSpace(pl)) parts.Add("PL " + pl + "%");
                        if (fields.TryGetValue("CoreClkBoost", out core) && !string.IsNullOrWhiteSpace(core)) parts.Add("Core " + FormatKhz(core));
                        if (fields.TryGetValue("MemClkBoost", out mem) && !string.IsNullOrWhiteSpace(mem)) parts.Add("Mem " + FormatKhz(mem));
                        if (fields.TryGetValue("FanSpeed", out fan) && !string.IsNullOrWhiteSpace(fan)) parts.Add("Fan " + fan + "%");
                        bool hasAny = parts.Count > 0 || (fields.ContainsKey("VFCurve") && !string.IsNullOrWhiteSpace(fields["VFCurve"]));
                        if (hasAny && parts.Count == 0) parts.Add("Custom V/F Curve");
                        result[currentSlot] = new AfterburnerProfileSlot
                        {
                            Slot = currentSlot,
                            Configured = hasAny,
                            Summary = hasAny ? string.Join(" · ", parts) : "Empty slot"
                        };
                    }
                    fields.Clear();
                };

                foreach (string rawLine in File.ReadAllLines(cfgPath))
                {
                    string line = rawLine.Trim();
                    var m = Regex.Match(line, @"^\[Profile([1-5])\]$", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        flush();
                        currentSlot = int.Parse(m.Groups[1].Value);
                        continue;
                    }
                    if (line.StartsWith("["))
                    {
                        flush();
                        currentSlot = 0;
                        continue;
                    }
                    if (currentSlot >= 1 && currentSlot <= 5)
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                            fields[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                }
                flush();
            }
            catch { }

            return result;
        }

        private static string FormatKhz(string raw)
        {
            int khz;
            if (int.TryParse(raw, out khz))
            {
                int mhz = khz / 1000;
                return (mhz >= 0 ? "+" : "") + mhz + " MHz";
            }
            return raw;
        }
    }

    public static class PowerPlanHelper
    {
        private static readonly Regex StrictGuidRegex = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);
        private static readonly Regex PlanLineRegex = new Regex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\(([^)]+)\)(\s*\*)?", RegexOptions.Compiled);

        public static List<PowerPlanInfo> ListPlans()
        {
            var list = new List<PowerPlanInfo>();
            try
            {
                string output = RunPowerCfg("/list");
                foreach (string line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var m = PlanLineRegex.Match(line);
                    if (m.Success)
                    {
                        list.Add(new PowerPlanInfo
                        {
                            Guid = m.Groups[1].Value.ToLowerInvariant(),
                            Name = m.Groups[2].Value.Trim(),
                            Active = !string.IsNullOrEmpty(m.Groups[3].Value)
                        });
                    }
                }
            }
            catch { }
            return list;
        }

        public static bool SetPlanByGuid(string guid, out string activeName)
        {
            activeName = "";
            string clean = (guid ?? "").Trim().ToLowerInvariant();
            if (!StrictGuidRegex.IsMatch(clean))
                return false;

            // Only allow GUIDs actually present in the system's powercfg list
            var plans = ListPlans();
            var match = plans.FirstOrDefault(p => string.Equals(p.Guid, clean, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return false;

            try
            {
                RunPowerCfg("/setactive " + match.Guid);
                var updated = ListPlans().FirstOrDefault(p => p.Active);
                activeName = updated != null ? updated.Name : match.Name;
                return updated != null && string.Equals(updated.Guid, match.Guid, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string RunPowerCfg(string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = args,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var p = Process.Start(psi))
            {
                string txt = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);
                return txt;
            }
        }
    }
}
