using System;
using System.Collections.Generic;

namespace ControlHub
{
    public sealed class CurvePoint
    {
        public double Temp { get; set; }
        public double Pct { get; set; }
    }

    public sealed class ChannelConfig
    {
        public string Id { get; set; }          // Stable key = ControlId (e.g. "/lpc/nct6792d/0/control/0")
        public string ControlId { get; set; }
        public string FanId { get; set; }
        public string HardwareName { get; set; }
        public int SensorIndex { get; set; }
        public string Label { get; set; }
        public string Role { get; set; }        // "pump", "radiator", "fan", "unused"
        public string Mode { get; set; }        // "bios", "fixed", "curve"
        public double FixedPct { get; set; }
        public double MinSafePct { get; set; }
        public double MaxSafePct { get; set; }
        public int RpmDivisor { get; set; }     // 1, 2, or 3 (for multi-pulse AIO pumps)
        public string Source { get; set; }      // "cpu_pkg", "cpu_avg", "board_max", "gpu_core", "mix_cpu_gpu"
        public double HysteresisC { get; set; }
        public double RampPctPerSec { get; set; }
        public List<CurvePoint> Curve { get; set; }

        public ChannelConfig()
        {
            Label = "Fan";
            Role = "fan";
            Mode = "bios";
            FixedPct = 55;
            MinSafePct = 25;
            MaxSafePct = 100;
            RpmDivisor = 1;
            Source = "cpu_pkg";
            HysteresisC = 2.5;
            RampPctPerSec = 8.0;
            Curve = new List<CurvePoint>
            {
                new CurvePoint { Temp = 35, Pct = 35 },
                new CurvePoint { Temp = 55, Pct = 55 },
                new CurvePoint { Temp = 70, Pct = 80 },
                new CurvePoint { Temp = 80, Pct = 100 }
            };
        }
    }

    public sealed class GpuFanConfig
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; } // "curve", "fixed"
        public double FixedPct { get; set; }
        public double HysteresisC { get; set; }
        public List<CurvePoint> Curve { get; set; }

        public GpuFanConfig()
        {
            Enabled = false;
            Mode = "curve";
            FixedPct = 45;
            HysteresisC = 3.0;
            Curve = new List<CurvePoint>
            {
                new CurvePoint { Temp = 40, Pct = 0 },
                new CurvePoint { Temp = 52, Pct = 38 },
                new CurvePoint { Temp = 65, Pct = 62 },
                new CurvePoint { Temp = 76, Pct = 85 },
                new CurvePoint { Temp = 82, Pct = 100 }
            };
        }
    }

    public sealed class ProfilePreset
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public int AfterburnerProfile { get; set; } // 0 = leave untouched, 1..5 = apply Afterburner slot
        public string PumpMode { get; set; }        // "bios", "fixed", "curve"
        public double PumpFixedPct { get; set; }
        public List<CurvePoint> PumpCurve { get; set; }
        public string FanMode { get; set; }         // "bios", "fixed", "curve"
        public double FanFixedPct { get; set; }
        public string FanSource { get; set; }
        public List<CurvePoint> FanCurve { get; set; }

        public ProfilePreset()
        {
            AfterburnerProfile = 0;
            PumpMode = "bios";
            PumpFixedPct = 80;
            FanMode = "bios";
            FanFixedPct = 50;
            FanSource = "cpu_pkg";
            PumpCurve = new List<CurvePoint>();
            FanCurve = new List<CurvePoint>();
        }
    }

    public sealed class AppConfig
    {
        public int Port { get; set; }
        public int PollMs { get; set; }
        public int MovingAvgSamples { get; set; }
        public double CpuEmergencyC { get; set; }
        public double BoardEmergencyC { get; set; }
        public double GpuEmergencyC { get; set; }
        public string HardwareSignature { get; set; }
        public string ActiveProfile { get; set; }
        public GpuFanConfig GpuFan { get; set; }
        public List<ChannelConfig> Channels { get; set; }
        public Dictionary<string, ProfilePreset> Profiles { get; set; }

        public AppConfig()
        {
            Port = 5099;
            PollMs = 1000;
            MovingAvgSamples = 4;
            CpuEmergencyC = 85.0;
            BoardEmergencyC = 88.0;
            GpuEmergencyC = 83.0;
            HardwareSignature = "";
            ActiveProfile = "bios_auto";
            GpuFan = new GpuFanConfig();
            Channels = new List<ChannelConfig>();
            Profiles = BuildUniversalProfiles();
        }

        public static Dictionary<string, ProfilePreset> BuildUniversalProfiles()
        {
            var map = new Dictionary<string, ProfilePreset>();

            map["bios_auto"] = new ProfilePreset
            {
                Key = "bios_auto",
                Name = "BIOS Auto",
                Description = "Hands full hardware control back to the motherboard BIOS/EC.",
                PumpMode = "bios",
                FanMode = "bios"
            };

            map["quiet"] = new ProfilePreset
            {
                Key = "quiet",
                Name = "Quiet / Desktop",
                Description = "Low-noise AIO pump (50% with stall guard) and gentle hysteresis fan curve.",
                PumpMode = "fixed",
                PumpFixedPct = 50,
                FanMode = "curve",
                FanSource = "cpu_pkg",
                FanCurve = new List<CurvePoint>
                {
                    new CurvePoint { Temp = 35, Pct = 32 },
                    new CurvePoint { Temp = 52, Pct = 45 },
                    new CurvePoint { Temp = 68, Pct = 70 },
                    new CurvePoint { Temp = 80, Pct = 100 }
                }
            };

            map["balanced"] = new ProfilePreset
            {
                Key = "balanced",
                Name = "Balanced",
                Description = "Progressive AIO pump (50-100% with stall guard) and smooth CPU-driven cooling.",
                PumpMode = "curve",
                PumpCurve = new List<CurvePoint>
                {
                    new CurvePoint { Temp = 35, Pct = 50 },
                    new CurvePoint { Temp = 55, Pct = 70 },
                    new CurvePoint { Temp = 72, Pct = 100 }
                },
                FanMode = "curve",
                FanSource = "cpu_pkg",
                FanCurve = new List<CurvePoint>
                {
                    new CurvePoint { Temp = 35, Pct = 38 },
                    new CurvePoint { Temp = 50, Pct = 52 },
                    new CurvePoint { Temp = 65, Pct = 78 },
                    new CurvePoint { Temp = 76, Pct = 100 }
                }
            };

            map["performance"] = new ProfilePreset
            {
                Key = "performance",
                Name = "Performance / Gaming",
                Description = "Pump at 100% and reactive CPU+GPU mixed fan curve for heavy loads.",
                PumpMode = "fixed",
                PumpFixedPct = 100,
                FanMode = "curve",
                FanSource = "mix_cpu_gpu",
                FanCurve = new List<CurvePoint>
                {
                    new CurvePoint { Temp = 35, Pct = 50 },
                    new CurvePoint { Temp = 50, Pct = 70 },
                    new CurvePoint { Temp = 65, Pct = 90 },
                    new CurvePoint { Temp = 74, Pct = 100 }
                }
            };

            return map;
        }
    }

    public sealed class PowerPlanInfo
    {
        public string Guid { get; set; }
        public string Name { get; set; }
        public bool Active { get; set; }
    }

    public sealed class AfterburnerProfileSlot
    {
        public int Slot { get; set; }
        public bool Configured { get; set; }
        public string Summary { get; set; }
    }

    public sealed class AfterburnerStatus
    {
        public bool Installed { get; set; }
        public bool Running { get; set; }
        public bool SharedMemoryActive { get; set; }
        public bool RtssActive { get; set; }
        public int LastAppliedSlot { get; set; }
        public List<AfterburnerProfileSlot> Slots { get; set; }

        public AfterburnerStatus()
        {
            Slots = new List<AfterburnerProfileSlot>();
        }
    }

    public sealed class NamedSensor
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public double Value { get; set; }
        public string Unit { get; set; }
    }

    public sealed class ChannelTelemetry
    {
        public string Id { get; set; }
        public string HardwareName { get; set; }
        public string Label { get; set; }
        public string Role { get; set; }
        public string Mode { get; set; }
        public string Source { get; set; }
        public double? Rpm { get; set; }
        public int RpmDivisor { get; set; }
        public double? CurrentPct { get; set; }
        public double? TargetPct { get; set; }
        public double? SourceTempC { get; set; }
        public bool HasControl { get; set; }
        public bool Identifying { get; set; }
        public int IdentifySecondsLeft { get; set; }
        public double MinSafePct { get; set; }
        public double MaxSafePct { get; set; }
        public double FixedPct { get; set; }
        public double HysteresisC { get; set; }
        public double RampPctPerSec { get; set; }
        public List<CurvePoint> Curve { get; set; }
    }

    public sealed class CoreTelemetry
    {
        public int Core { get; set; }
        public double? TempC { get; set; }
        public double? ClockMHz { get; set; }
        public double? VoltageV { get; set; }
    }

    public sealed class StorageTelemetry
    {
        public string Name { get; set; }
        public double? TempC { get; set; }
        public double? LifePct { get; set; }
        public double? PowerOnHours { get; set; }
        public double? UsedPct { get; set; }
    }

    public sealed class TelemetrySnapshot
    {
        public string Version { get; set; }
        public string Timestamp { get; set; }
        public bool IsAdmin { get; set; }
        public bool PawnIoInstalled { get; set; }
        public string PawnIoVersion { get; set; }
        public string MotherboardName { get; set; }
        public string SuperIoName { get; set; }
        public string ActiveProfile { get; set; }
        public string PowerPlanGuid { get; set; }
        public string PowerPlanName { get; set; }
        public List<PowerPlanInfo> PowerPlans { get; set; }
        public bool EmergencyActive { get; set; }
        public string EmergencyReason { get; set; }
        public List<string> ConflictingProcesses { get; set; }
        public AfterburnerStatus Afterburner { get; set; }

        // CPU (generic Intel / AMD)
        public string CpuName { get; set; }
        public double? CpuPackageC { get; set; }
        public double? CpuCoreMaxC { get; set; }
        public double? CpuCoreAvgC { get; set; }
        public double? CpuPowerW { get; set; }
        public double? CpuLoadPct { get; set; }
        public double? CpuCoreVoltageV { get; set; }
        public double? CpuAvgClockMHz { get; set; }
        public List<CoreTelemetry> CpuCores { get; set; }

        // Motherboard / Super I/O dynamic sensors
        public double? BoardHighlightTempC { get; set; }
        public string BoardHighlightTempName { get; set; }
        public List<NamedSensor> BoardSensors { get; set; }

        // Primary GPU (generic NVIDIA / AMD / Intel)
        public string GpuName { get; set; }
        public double? GpuCoreC { get; set; }
        public double? GpuHotSpotC { get; set; }
        public double? GpuMemJunctionC { get; set; }
        public double? GpuHotSpotDeltaC { get; set; }
        public double? GpuPowerW { get; set; }
        public double? GpuFanPct { get; set; }
        public double? GpuFanTargetPct { get; set; }
        public double? GpuFanRpm { get; set; }
        public double? GpuCoreClockMHz { get; set; }
        public double? GpuLoadPct { get; set; }
        public bool GpuHasControl { get; set; }
        public bool GpuManagedByAfterburner { get; set; }
        public bool GpuControlEnabled { get; set; }

        // RAM
        public double? RamUsedGb { get; set; }
        public double? RamTotalGb { get; set; }
        public double? RamLoadPct { get; set; }

        // Auto-discovered fan/pump channels & Storage
        public List<ChannelTelemetry> Channels { get; set; }
        public List<StorageTelemetry> Storage { get; set; }

        public TelemetrySnapshot()
        {
            Version = "1.1.0";
            PowerPlans = new List<PowerPlanInfo>();
            ConflictingProcesses = new List<string>();
            CpuCores = new List<CoreTelemetry>();
            BoardSensors = new List<NamedSensor>();
            Channels = new List<ChannelTelemetry>();
            Storage = new List<StorageTelemetry>();
            Afterburner = new AfterburnerStatus();
        }
    }

    public sealed class HistoryPoint
    {
        public string T { get; set; }
        public double? Cpu { get; set; }
        public double? Board { get; set; }
        public double? Gpu { get; set; }
        public double? GpuHot { get; set; }
        public double? CpuW { get; set; }
    }
}
