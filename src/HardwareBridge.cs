using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Web.Script.Serialization;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using Microsoft.Win32;

namespace ControlHub
{
    public sealed class HardwareBridge : IDisposable
    {
        private sealed class UpdateVisitor : IVisitor
        {
            public void VisitComputer(IComputer computer) => computer.Traverse(this);
            public void VisitHardware(IHardware hardware)
            {
                hardware.Update();
                foreach (IHardware sub in hardware.SubHardware)
                    sub.Accept(this);
            }
            public void VisitSensor(ISensor sensor) { }
            public void VisitParameter(IParameter parameter) { }
        }

        private sealed class IdentifyJob
        {
            public string ChannelId;
            public double TestPct;
            public DateTime EndsUtc;
        }

        private readonly object _lock = new object();
        private readonly string _configPath;
        private readonly Computer _computer;
        private readonly UpdateVisitor _visitor = new UpdateVisitor();
        private readonly Dictionary<string, ChannelControlState> _channelStates = new Dictionary<string, ChannelControlState>(StringComparer.OrdinalIgnoreCase);
        private readonly ChannelControlState _gpuFanState = new ChannelControlState();
        private readonly Dictionary<string, ISensor> _controlSensors = new Dictionary<string, ISensor>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ISensor> _fanSensors = new Dictionary<string, ISensor>(StringComparer.OrdinalIgnoreCase);
        private readonly List<HistoryPoint> _history = new List<HistoryPoint>();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

        private ISensor _gpuControlSensor;
        private AppConfig _config;
        private TelemetrySnapshot _latest = new TelemetrySnapshot();
        private IdentifyJob _identifyJob;
        private Timer _pollTimer;
        private DateTime _lastTickUtc = DateTime.UtcNow;
        private DateTime _lastMetaRefreshUtc = DateTime.MinValue;
        private AfterburnerStatus _cachedAb = new AfterburnerStatus();
        private List<PowerPlanInfo> _cachedPowerPlans = new List<PowerPlanInfo>();
        private bool _isAdmin;
        private bool _pawnInstalled;
        private string _pawnVersion = "unknown";
        private bool _disposed;
        private bool _controlTaken;
        private bool _gpuControlTaken;

        public AppConfig Config
        {
            get { lock (_lock) { return _config; } }
        }

        public HardwareBridge(string configPath)
        {
            _configPath = configPath;
            _config = LoadOrCreateConfig(configPath);
            _isAdmin = CheckAdmin();
            try
            {
                _pawnInstalled = PawnIo.IsInstalled;
                if (PawnIo.Version != null) _pawnVersion = PawnIo.Version.ToString();
            }
            catch { }

            _computer = new Computer
            {
                IsMotherboardEnabled = true,
                IsControllerEnabled = true,
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = true,
                IsStorageEnabled = true,
                IsPsuEnabled = false,
                IsBatteryEnabled = false,
                IsNetworkEnabled = false
            };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        public void Start()
        {
            _computer.Open();
            _computer.Accept(_visitor);
            Thread.Sleep(450);
            _computer.Accept(_visitor);

            lock (_lock)
            {
                DiscoverAndSyncChannelsLocked();
            }

            PollOnce();

            int interval = Math.Max(500, Math.Min(5000, _config.PollMs));
            _pollTimer = new Timer(_ => PollOnce(), null, interval, interval);
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                lock (_lock)
                {
                    foreach (var st in _channelStates.Values)
                        st.LastOutputPct = null;
                    _gpuFanState.LastOutputPct = null;
                }
            }
        }

        public TelemetrySnapshot GetLatestSnapshot()
        {
            lock (_lock) { return _latest; }
        }

        public List<HistoryPoint> GetHistory()
        {
            lock (_lock) { return new List<HistoryPoint>(_history); }
        }

        public void RefreshExternalMeta()
        {
            lock (_lock) { _lastMetaRefreshUtc = DateTime.MinValue; }
            PollOnce();
        }

        public void SaveConfig(AppConfig updated)
        {
            lock (_lock)
            {
                updated.Port = _config.Port;
                if (updated.PollMs < 500) updated.PollMs = 500;
                if (updated.PollMs > 5000) updated.PollMs = 5000;
                if (updated.MovingAvgSamples < 1) updated.MovingAvgSamples = 1;
                if (updated.MovingAvgSamples > 20) updated.MovingAvgSamples = 20;
                if (updated.CpuEmergencyC < 70) updated.CpuEmergencyC = 70;
                if (updated.BoardEmergencyC < 75) updated.BoardEmergencyC = 75;
                if (updated.GpuEmergencyC < 70) updated.GpuEmergencyC = 70;
                if (updated.GpuFan == null) updated.GpuFan = _config.GpuFan ?? new GpuFanConfig();
                if (updated.Profiles == null || updated.Profiles.Count == 0)
                    updated.Profiles = _config.Profiles ?? AppConfig.BuildUniversalProfiles();

                // Sanitize channel bounds & RPM divisor
                if (updated.Channels != null)
                {
                    foreach (var ch in updated.Channels)
                    {
                        if (ch.RpmDivisor < 1 || ch.RpmDivisor > 4) ch.RpmDivisor = 1;
                        if (ch.MinSafePct < 0) ch.MinSafePct = 0;
                        if (string.Equals(ch.Role, "pump", StringComparison.OrdinalIgnoreCase) && ch.MinSafePct < CurveEngine.PumpHardFloorPct)
                            ch.MinSafePct = CurveEngine.PumpHardFloorPct;
                        if (ch.MaxSafePct > 100 || ch.MaxSafePct <= 0) ch.MaxSafePct = 100;
                    }
                }

                bool wasGpuControlled = _config.GpuFan != null && _config.GpuFan.Enabled;
                _config = updated;
                if (wasGpuControlled && !_config.GpuFan.Enabled)
                    RestoreGpuFanDefaultLocked();

                PersistConfigLocked();
            }
            PollOnce();
        }

        public void SetGpuFanConfig(GpuFanConfig gpuCfg)
        {
            lock (_lock)
            {
                if (gpuCfg == null) return;
                bool wasEnabled = _config.GpuFan != null && _config.GpuFan.Enabled;
                _config.GpuFan = gpuCfg;
                _gpuFanState.LastOutputPct = null;
                if (wasEnabled && !gpuCfg.Enabled)
                    RestoreGpuFanDefaultLocked();
                PersistConfigLocked();
            }
            PollOnce();
        }

        public bool ApplyProfile(string profileKey)
        {
            int abSlotToRun = 0;
            lock (_lock)
            {
                if (_config.Profiles == null || !_config.Profiles.ContainsKey(profileKey))
                    return false;

                var preset = _config.Profiles[profileKey];
                _config.ActiveProfile = profileKey;
                abSlotToRun = preset.AfterburnerProfile;

                foreach (var ch in _config.Channels)
                {
                    if (string.Equals(ch.Role, "unused", StringComparison.OrdinalIgnoreCase))
                    {
                        ch.Mode = "bios";
                        continue;
                    }

                    bool isPump = string.Equals(ch.Role, "pump", StringComparison.OrdinalIgnoreCase);
                    if (isPump)
                    {
                        ch.Mode = preset.PumpMode ?? "bios";
                        if (preset.PumpFixedPct > 0) ch.FixedPct = Math.Max(ch.MinSafePct, preset.PumpFixedPct);
                        if (preset.PumpCurve != null && preset.PumpCurve.Count > 0)
                            ch.Curve = preset.PumpCurve.Select(p => new CurvePoint { Temp = p.Temp, Pct = p.Pct }).ToList();
                    }
                    else
                    {
                        ch.Mode = preset.FanMode ?? "bios";
                        if (preset.FanFixedPct > 0) ch.FixedPct = preset.FanFixedPct;
                        if (!string.IsNullOrEmpty(preset.FanSource)) ch.Source = preset.FanSource;
                        if (preset.FanCurve != null && preset.FanCurve.Count > 0)
                            ch.Curve = preset.FanCurve.Select(p => new CurvePoint { Temp = p.Temp, Pct = p.Pct }).ToList();
                    }

                    if (!_channelStates.ContainsKey(ch.Id))
                        _channelStates[ch.Id] = new ChannelControlState();
                    _channelStates[ch.Id].LastOutputPct = null;
                }

                PersistConfigLocked();
            }

            if (abSlotToRun >= 1 && abSlotToRun <= 5)
            {
                string msg;
                AfterburnerBridge.ApplyProfileSlot(abSlotToRun, out msg);
                lock (_lock) { _lastMetaRefreshUtc = DateTime.MinValue; }
            }

            PollOnce();
            return true;
        }

        public bool StartIdentify(string channelId, double testPct, int durationSeconds)
        {
            lock (_lock)
            {
                var ch = _config.Channels.FirstOrDefault(c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
                if (ch == null) return false;

                double safePct = CurveEngine.ClampSafe(testPct, ch.MinSafePct, ch.MaxSafePct, ch.Role);
                int dur = Math.Max(3, Math.Min(15, durationSeconds));
                _identifyJob = new IdentifyJob
                {
                    ChannelId = ch.Id,
                    TestPct = safePct,
                    EndsUtc = DateTime.UtcNow.AddSeconds(dur)
                };
            }
            PollOnce();
            return true;
        }

        public void CancelIdentify()
        {
            lock (_lock) { _identifyJob = null; }
            PollOnce();
        }

        public void RestoreAllToBios()
        {
            lock (_lock)
            {
                _identifyJob = null;
                _config.ActiveProfile = "bios_auto";
                foreach (var ch in _config.Channels)
                    ch.Mode = "bios";
                if (_config.GpuFan != null)
                    _config.GpuFan.Enabled = false;
                RestoreHardwareDefaultsLocked();
                RestoreGpuFanDefaultLocked();
                PersistConfigLocked();
            }
            PollOnce();
        }

        private void DiscoverAndSyncChannelsLocked()
        {
            var discovered = new List<ChannelConfig>();
            string mbName = "";
            string sioName = "";

            foreach (IHardware hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Motherboard)
                {
                    mbName = hw.Name;
                    CollectControllableChannels(hw, discovered);
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        if (sub.HardwareType == HardwareType.SuperIO || sub.HardwareType == HardwareType.EmbeddedController)
                            sioName = sub.Name;
                        CollectControllableChannels(sub, discovered);
                    }
                }
                else if (hw.HardwareType == HardwareType.Cooler || hw.HardwareType == HardwareType.Psu)
                {
                    CollectControllableChannels(hw, discovered);
                }
            }

            string signature = mbName + "|" + sioName + "|" + string.Join(",", discovered.Select(d => d.Id));
            if (discovered.Count == 0)
                return;

            // If hardware signature changed or config has no channels, merge/auto-populate safely in BIOS mode
            bool changed = false;
            var existingById = (_config.Channels ?? new List<ChannelConfig>())
                .Where(c => !string.IsNullOrEmpty(c.Id))
                .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);

            var merged = new List<ChannelConfig>();
            foreach (var d in discovered)
            {
                ChannelConfig prev;
                if (existingById.TryGetValue(d.Id, out prev))
                {
                    prev.FanId = d.FanId;
                    prev.HardwareName = d.HardwareName;
                    merged.Add(prev);
                }
                else
                {
                    merged.Add(d);
                    changed = true;
                }
            }

            if (_config.HardwareSignature != signature || merged.Count != (_config.Channels != null ? _config.Channels.Count : 0))
            {
                _config.HardwareSignature = signature;
                _config.Channels = merged;
                changed = true;
            }

            if (changed)
                PersistConfigLocked();
        }

        private static void CollectControllableChannels(IHardware hw, List<ChannelConfig> target)
        {
            var controls = hw.Sensors
                .Where(s => s.SensorType == SensorType.Control && s.Control != null)
                .OrderBy(s => s.Index)
                .ToList();
            var fansByIdx = hw.Sensors
                .Where(s => s.SensorType == SensorType.Fan)
                .GroupBy(s => s.Index)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (ISensor ctrl in controls)
            {
                ISensor fan;
                fansByIdx.TryGetValue(ctrl.Index, out fan);
                double rpm = fan != null && fan.Value.HasValue ? fan.Value.Value : 0;

                string role = "unused";
                double minSafe = 25;
                int divisor = 1;
                string label = ctrl.Name;

                if (rpm > 4500)
                {
                    role = "pump";
                    minSafe = 50;
                    divisor = 3;
                    label = ctrl.Name + " (Auto: AIO Pump)";
                }
                else if (rpm > 0)
                {
                    role = "fan";
                    minSafe = 30;
                    label = ctrl.Name + " (" + Math.Round(rpm) + " RPM)";
                }
                else
                {
                    label = ctrl.Name + " (0 RPM)";
                }

                target.Add(new ChannelConfig
                {
                    Id = ctrl.Identifier.ToString(),
                    ControlId = ctrl.Identifier.ToString(),
                    FanId = fan != null ? fan.Identifier.ToString() : "",
                    HardwareName = hw.Name,
                    SensorIndex = ctrl.Index,
                    Label = label,
                    Role = role,
                    Mode = "bios", // Always start safely in BIOS mode for any newly discovered channel
                    FixedPct = 50,
                    MinSafePct = minSafe,
                    MaxSafePct = 100,
                    RpmDivisor = divisor,
                    Source = "cpu_pkg",
                    HysteresisC = role == "pump" ? 3.0 : 2.5,
                    RampPctPerSec = 8.0
                });
            }
        }

        private void RestoreHardwareDefaultsLocked()
        {
            foreach (var kv in _controlSensors)
            {
                try
                {
                    if (kv.Value != null && kv.Value.Control != null)
                        kv.Value.Control.SetDefault();
                }
                catch { }
            }
            _controlTaken = false;
        }

        private void RestoreGpuFanDefaultLocked()
        {
            try
            {
                if (_gpuControlSensor != null && _gpuControlSensor.Control != null)
                    _gpuControlSensor.Control.SetDefault();
            }
            catch { }
            _gpuControlTaken = false;
        }

        private void PollOnce()
        {
            lock (_lock)
            {
                if (_disposed) return;

                try
                {
                    DateTime now = DateTime.UtcNow;
                    double dt = Math.Max(0.2, Math.Min(5.0, (now - _lastTickUtc).TotalSeconds));
                    _lastTickUtc = now;

                    if ((now - _lastMetaRefreshUtc).TotalSeconds >= 10)
                    {
                        _cachedAb = AfterburnerBridge.Inspect();
                        _cachedPowerPlans = PowerPlanHelper.ListPlans();
                        _lastMetaRefreshUtc = now;
                    }

                    _computer.Accept(_visitor);
                    var snap = BuildSnapshotLocked();

                    var reasons = new List<string>();
                    if (snap.CpuPackageC.HasValue && snap.CpuPackageC.Value >= _config.CpuEmergencyC)
                        reasons.Add("CPU " + snap.CpuPackageC.Value.ToString("0.0", CultureInfo.InvariantCulture) + " C >= " + _config.CpuEmergencyC + " C");
                    if (snap.BoardHighlightTempC.HasValue && snap.BoardHighlightTempC.Value >= _config.BoardEmergencyC)
                        reasons.Add("Board/VRM " + snap.BoardHighlightTempC.Value.ToString("0.0", CultureInfo.InvariantCulture) + " C >= " + _config.BoardEmergencyC + " C");
                    if (snap.GpuCoreC.HasValue && snap.GpuCoreC.Value >= _config.GpuEmergencyC)
                        reasons.Add("GPU " + snap.GpuCoreC.Value.ToString("0.0", CultureInfo.InvariantCulture) + " C >= " + _config.GpuEmergencyC + " C");

                    snap.EmergencyActive = reasons.Count > 0;
                    snap.EmergencyReason = string.Join(" | ", reasons);

                    if (_identifyJob != null && now >= _identifyJob.EndsUtc)
                        _identifyJob = null;

                    foreach (var ch in _config.Channels)
                    {
                        if (!_channelStates.ContainsKey(ch.Id))
                            _channelStates[ch.Id] = new ChannelControlState();
                        var st = _channelStates[ch.Id];

                        double? srcTemp = ResolveSourceTemp(ch.Source, snap);
                        ISensor ctrlSensor;
                        _controlSensors.TryGetValue(ch.ControlId ?? ch.Id, out ctrlSensor);
                        ISensor fanSensor = null;
                        if (!string.IsNullOrEmpty(ch.FanId))
                            _fanSensors.TryGetValue(ch.FanId, out fanSensor);

                        double? liveRpm = fanSensor != null && fanSensor.Value.HasValue ? (double?)Math.Round(fanSensor.Value.Value, 0) : null;
                        bool isIdentifying = _identifyJob != null && string.Equals(_identifyJob.ChannelId, ch.Id, StringComparison.OrdinalIgnoreCase);
                        int idSecs = isIdentifying ? Math.Max(1, (int)Math.Ceiling((_identifyJob.EndsUtc - now).TotalSeconds)) : 0;

                        double? targetPct;
                        if (isIdentifying && !snap.EmergencyActive)
                        {
                            targetPct = _identifyJob.TestPct;
                        }
                        else
                        {
                            targetPct = CurveEngine.ComputeTargetPct(
                                ch, st, srcTemp, _config.MovingAvgSamples, dt, snap.EmergencyActive);
                        }

                        // Active Pump Stall Guard: if a tach-monitored pump stalls (<300 RPM for 2 ticks), boost to 100% and auto-raise MinSafePct
                        bool floorRaised;
                        if (CurveEngine.EvaluatePumpStall(ch, st, liveRpm, targetPct, out floorRaised))
                        {
                            targetPct = 100.0;
                            st.LastOutputPct = 100.0;
                            snap.EmergencyActive = true;
                            string stallMsg = "PUMP STALL on " + ch.Label + " -> boosted 100%";
                            if (floorRaised)
                            {
                                PersistConfigLocked();
                                stallMsg += " (Min% raised to " + ch.MinSafePct + "%)";
                            }
                            snap.EmergencyReason = string.IsNullOrEmpty(snap.EmergencyReason)
                                ? stallMsg
                                : snap.EmergencyReason + " | " + stallMsg;
                        }

                        if (_isAdmin && ctrlSensor != null && ctrlSensor.Control != null)
                        {
                            try
                            {
                                if (targetPct.HasValue)
                                {
                                    ctrlSensor.Control.SetSoftware((float)targetPct.Value);
                                    _controlTaken = true;
                                }
                                else if (ctrlSensor.Control.ControlMode == ControlMode.Software)
                                {
                                    ctrlSensor.Control.SetDefault();
                                }
                            }
                            catch { }
                        }

                        snap.Channels.Add(new ChannelTelemetry
                        {
                            Id = ch.Id,
                            HardwareName = ch.HardwareName,
                            Label = ch.Label,
                            Role = ch.Role,
                            Mode = ch.Mode,
                            Source = ch.Source,
                            Rpm = liveRpm,
                            RpmDivisor = ch.RpmDivisor < 1 ? 1 : ch.RpmDivisor,
                            CurrentPct = ctrlSensor != null && ctrlSensor.Value.HasValue ? (double?)Math.Round(ctrlSensor.Value.Value, 1) : null,
                            TargetPct = targetPct,
                            SourceTempC = srcTemp.HasValue ? (double?)Math.Round(srcTemp.Value, 1) : null,
                            HasControl = ctrlSensor != null && ctrlSensor.Control != null,
                            Identifying = isIdentifying,
                            IdentifySecondsLeft = idSecs,
                            MinSafePct = ch.MinSafePct,
                            MaxSafePct = ch.MaxSafePct,
                            FixedPct = ch.FixedPct,
                            HysteresisC = ch.HysteresisC,
                            RampPctPerSec = ch.RampPctPerSec,
                            Curve = ch.Curve
                        });
                    }

                    // Optional GPU fan control (disabled by default to avoid conflicting with Afterburner)
                    snap.GpuHasControl = _gpuControlSensor != null && _gpuControlSensor.Control != null;
                    snap.GpuControlEnabled = _config.GpuFan != null && _config.GpuFan.Enabled;
                    if (snap.GpuControlEnabled && snap.GpuHasControl)
                    {
                        var tempCh = new ChannelConfig
                        {
                            Role = "fan",
                            Mode = _config.GpuFan.Mode == "fixed" ? "fixed" : "curve",
                            FixedPct = _config.GpuFan.FixedPct,
                            MinSafePct = 0,
                            MaxSafePct = 100,
                            HysteresisC = _config.GpuFan.HysteresisC,
                            RampPctPerSec = 10,
                            Curve = _config.GpuFan.Curve
                        };
                        double? gpuTarget = CurveEngine.ComputeTargetPct(
                            tempCh, _gpuFanState, snap.GpuCoreC, _config.MovingAvgSamples, dt, snap.EmergencyActive);
                        snap.GpuFanTargetPct = gpuTarget;
                        if (gpuTarget.HasValue)
                        {
                            try
                            {
                                _gpuControlSensor.Control.SetSoftware((float)gpuTarget.Value);
                                _gpuControlTaken = true;
                            }
                            catch { }
                        }
                    }

                    _latest = snap;

                    _history.Add(new HistoryPoint
                    {
                        T = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        Cpu = snap.CpuPackageC,
                        Board = snap.BoardHighlightTempC,
                        Gpu = snap.GpuCoreC,
                        GpuHot = snap.GpuHotSpotC,
                        CpuW = snap.CpuPowerW
                    });
                    while (_history.Count > 300)
                        _history.RemoveAt(0);
                }
                catch { }
            }
        }

        private double? ResolveSourceTemp(string source, TelemetrySnapshot snap)
        {
            switch ((source ?? "cpu_pkg").ToLowerInvariant())
            {
                case "cpu_avg":
                    return snap.CpuCoreAvgC ?? snap.CpuPackageC;
                case "board_max":
                    return snap.BoardHighlightTempC ?? snap.CpuPackageC;
                case "gpu_core":
                    return snap.GpuCoreC;
                case "mix_cpu_gpu":
                    if (snap.CpuPackageC.HasValue && snap.GpuCoreC.HasValue)
                        return Math.Max(snap.CpuPackageC.Value, snap.GpuCoreC.Value);
                    return snap.CpuPackageC ?? snap.GpuCoreC;
                default:
                    return snap.CpuPackageC ?? snap.CpuCoreMaxC ?? snap.BoardHighlightTempC;
            }
        }

        private TelemetrySnapshot BuildSnapshotLocked()
        {
            var activePlan = _cachedPowerPlans.FirstOrDefault(p => p.Active);
            var snap = new TelemetrySnapshot
            {
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                IsAdmin = _isAdmin,
                PawnIoInstalled = _pawnInstalled,
                PawnIoVersion = _pawnVersion,
                ActiveProfile = _config.ActiveProfile,
                PowerPlanGuid = activePlan != null ? activePlan.Guid : "",
                PowerPlanName = activePlan != null ? activePlan.Name : "",
                PowerPlans = _cachedPowerPlans,
                ConflictingProcesses = DetectConflicts(),
                Afterburner = _cachedAb
            };

            snap.GpuManagedByAfterburner = _cachedAb != null && _cachedAb.Running && !(_config.GpuFan != null && _config.GpuFan.Enabled);

            _controlSensors.Clear();
            _fanSensors.Clear();
            _gpuControlSensor = null;

            foreach (IHardware hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Motherboard)
                {
                    snap.MotherboardName = hw.Name;
                    IndexControlAndFanSensors(hw);
                    foreach (IHardware sub in hw.SubHardware)
                    {
                        if (sub.HardwareType == HardwareType.SuperIO || sub.HardwareType == HardwareType.EmbeddedController)
                            snap.SuperIoName = sub.Name;
                        IndexControlAndFanSensors(sub);
                        CollectBoardSensors(sub, snap);
                    }
                    CollectBoardSensors(hw, snap);
                }
                else if (hw.HardwareType == HardwareType.Cooler || hw.HardwareType == HardwareType.Psu)
                {
                    IndexControlAndFanSensors(hw);
                }
                else if (hw.HardwareType == HardwareType.Cpu)
                {
                    ReadCpuSensors(hw, snap);
                }
                else if ((hw.HardwareType == HardwareType.GpuNvidia || hw.HardwareType == HardwareType.GpuAmd || hw.HardwareType == HardwareType.GpuIntel) && string.IsNullOrEmpty(snap.GpuName))
                {
                    ReadGpuSensors(hw, snap);
                }
                else if (hw.HardwareType == HardwareType.Memory && (hw.Name == "Total Memory" || hw.Name == "Generic Memory"))
                {
                    ReadMemorySensors(hw, snap);
                }
                else if (hw.HardwareType == HardwareType.Storage)
                {
                    ReadStorageSensors(hw, snap);
                }
            }

            // Pick highlight board temperature dynamically (prefer VRM/MOS/Motherboard/Chipset, else highest valid)
            var boardTemps = snap.BoardSensors.Where(s => s.Type == "Temperature").ToList();
            if (boardTemps.Count > 0)
            {
                var preferred = boardTemps.FirstOrDefault(s =>
                    s.Name.IndexOf("VRM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    s.Name.IndexOf("MOS", StringComparison.OrdinalIgnoreCase) >= 0)
                    ?? boardTemps.OrderByDescending(s => s.Value).First();
                snap.BoardHighlightTempC = preferred.Value;
                snap.BoardHighlightTempName = preferred.Name;
            }

            return snap;
        }

        private void IndexControlAndFanSensors(IHardware hw)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Control)
                    _controlSensors[s.Identifier.ToString()] = s;
                else if (s.SensorType == SensorType.Fan)
                    _fanSensors[s.Identifier.ToString()] = s;
            }
        }

        private static void CollectBoardSensors(IHardware hw, TelemetrySnapshot snap)
        {
            foreach (ISensor s in hw.Sensors)
            {
                if (!s.Value.HasValue) continue;
                if (s.SensorType == SensorType.Temperature)
                {
                    double v = Math.Round(s.Value.Value, 1);
                    // Filter out floating / unconnected thermistor pins (<15C or >120C)
                    if (v >= 15.0 && v <= 120.0)
                        snap.BoardSensors.Add(new NamedSensor { Name = s.Name, Type = "Temperature", Value = v, Unit = "°C" });
                }
                else if (s.SensorType == SensorType.Voltage)
                {
                    double v = Math.Round(s.Value.Value, 3);
                    if (v > 0.2 && (
                        s.Name.IndexOf("Vcore", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        s.Name.IndexOf("3.3", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        s.Name.IndexOf("5V", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        s.Name.IndexOf("12V", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        s.Name.IndexOf("AVCC", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        snap.BoardSensors.Add(new NamedSensor { Name = s.Name, Type = "Voltage", Value = v, Unit = "V" });
                    }
                }
            }
        }

        private static void ReadCpuSensors(IHardware hw, TelemetrySnapshot snap)
        {
            snap.CpuName = hw.Name;
            var coreMap = new Dictionary<int, CoreTelemetry>();

            foreach (ISensor s in hw.Sensors)
            {
                if (!s.Value.HasValue) continue;
                double v = s.Value.Value;

                if (s.SensorType == SensorType.Temperature)
                {
                    if (s.Name == "CPU Package" || s.Name == "Core (Tctl/Tdie)" || s.Name == "Tctl/Tdie" || s.Name == "Package")
                        snap.CpuPackageC = Math.Round(v, 1);
                    else if (s.Name == "Core Max")
                        snap.CpuCoreMaxC = Math.Round(v, 1);
                    else if (s.Name == "Core Average")
                        snap.CpuCoreAvgC = Math.Round(v, 1);
                    else if (s.Name.IndexOf("Core #", StringComparison.OrdinalIgnoreCase) >= 0 && s.Name.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        int idx = ParseCoreNum(s.Name);
                        if (idx > 0) GetOrAddCore(coreMap, idx).TempC = Math.Round(v, 1);
                    }
                }
                else if (s.SensorType == SensorType.Clock && s.Name.IndexOf("Core #", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    int idx = ParseCoreNum(s.Name);
                    if (idx > 0) GetOrAddCore(coreMap, idx).ClockMHz = Math.Round(v, 0);
                }
                else if (s.SensorType == SensorType.Voltage)
                {
                    if (s.Name == "CPU Core" || s.Name == "Core (SVI2 TFN)" || s.Name == "Core VID")
                        snap.CpuCoreVoltageV = Math.Round(v, 3);
                    else if (s.Name.IndexOf("Core #", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        int idx = ParseCoreNum(s.Name);
                        if (idx > 0) GetOrAddCore(coreMap, idx).VoltageV = Math.Round(v, 3);
                    }
                }
                else if (s.SensorType == SensorType.Power && (s.Name == "CPU Package" || s.Name == "Package"))
                {
                    snap.CpuPowerW = Math.Round(v, 1);
                }
                else if (s.SensorType == SensorType.Load && s.Name == "CPU Total")
                {
                    snap.CpuLoadPct = Math.Round(v, 1);
                }
            }

            snap.CpuCores = coreMap.OrderBy(k => k.Key).Select(k => k.Value).ToList();
            var clocks = snap.CpuCores.Where(c => c.ClockMHz.HasValue).Select(c => c.ClockMHz.Value).ToList();
            if (clocks.Count > 0)
                snap.CpuAvgClockMHz = Math.Round(clocks.Average(), 0);
            if (!snap.CpuCoreAvgC.HasValue)
            {
                var temps = snap.CpuCores.Where(c => c.TempC.HasValue).Select(c => c.TempC.Value).ToList();
                if (temps.Count > 0) snap.CpuCoreAvgC = Math.Round(temps.Average(), 1);
            }
            if (!snap.CpuPackageC.HasValue)
                snap.CpuPackageC = snap.CpuCoreMaxC ?? snap.CpuCoreAvgC;
        }

        private void ReadGpuSensors(IHardware hw, TelemetrySnapshot snap)
        {
            snap.GpuName = hw.Name;
            foreach (ISensor s in hw.Sensors)
            {
                if (s.SensorType == SensorType.Control && s.Control != null && _gpuControlSensor == null)
                    _gpuControlSensor = s;
                if (!s.Value.HasValue) continue;
                double v = s.Value.Value;
                if (s.SensorType == SensorType.Temperature)
                {
                    if (s.Name == "GPU Core") snap.GpuCoreC = Math.Round(v, 1);
                    else if (s.Name == "GPU Hot Spot") snap.GpuHotSpotC = Math.Round(v, 1);
                    else if (s.Name == "GPU Memory Junction" || s.Name == "GPU Memory") snap.GpuMemJunctionC = Math.Round(v, 1);
                }
                else if (s.SensorType == SensorType.Power && (s.Name == "GPU Package" || s.Name == "GPU Core")) snap.GpuPowerW = Math.Round(v, 1);
                else if (s.SensorType == SensorType.Control && s.Name.IndexOf("Fan", StringComparison.OrdinalIgnoreCase) >= 0 && !snap.GpuFanPct.HasValue) snap.GpuFanPct = Math.Round(v, 0);
                else if (s.SensorType == SensorType.Fan && !snap.GpuFanRpm.HasValue) snap.GpuFanRpm = Math.Round(v, 0);
                else if (s.SensorType == SensorType.Clock && s.Name == "GPU Core") snap.GpuCoreClockMHz = Math.Round(v, 0);
                else if (s.SensorType == SensorType.Load && s.Name == "GPU Core") snap.GpuLoadPct = Math.Round(v, 1);
            }
            if (snap.GpuCoreC.HasValue && snap.GpuHotSpotC.HasValue)
                snap.GpuHotSpotDeltaC = Math.Round(snap.GpuHotSpotC.Value - snap.GpuCoreC.Value, 1);
        }

        private static void ReadMemorySensors(IHardware hw, TelemetrySnapshot snap)
        {
            double? used = null, avail = null;
            foreach (ISensor s in hw.Sensors)
            {
                if (!s.Value.HasValue) continue;
                if (s.SensorType == SensorType.Data && s.Name == "Memory Used") used = s.Value.Value;
                else if (s.SensorType == SensorType.Data && s.Name == "Memory Available") avail = s.Value.Value;
                else if (s.SensorType == SensorType.Load && s.Name == "Memory") snap.RamLoadPct = Math.Round(s.Value.Value, 1);
            }
            if (used.HasValue) snap.RamUsedGb = Math.Round(used.Value, 1);
            if (used.HasValue && avail.HasValue) snap.RamTotalGb = Math.Round(used.Value + avail.Value, 1);
        }

        private static void ReadStorageSensors(IHardware hw, TelemetrySnapshot snap)
        {
            var st = new StorageTelemetry { Name = hw.Name.Trim() };
            foreach (ISensor s in hw.Sensors)
            {
                if (!s.Value.HasValue) continue;
                if (s.SensorType == SensorType.Temperature && (s.Name == "Temperature" || s.Name == "Composite Temperature"))
                    st.TempC = Math.Round(s.Value.Value, 0);
                else if (s.SensorType == SensorType.Level && s.Name == "Life")
                    st.LifePct = Math.Round(s.Value.Value, 0);
                else if (s.SensorType == SensorType.Factor && s.Name == "Power On Hours")
                    st.PowerOnHours = Math.Round(s.Value.Value, 0);
                else if (s.SensorType == SensorType.Load && s.Name == "Used Space")
                    st.UsedPct = Math.Round(s.Value.Value, 1);
            }
            snap.Storage.Add(st);
        }

        private static CoreTelemetry GetOrAddCore(Dictionary<int, CoreTelemetry> map, int idx)
        {
            if (!map.ContainsKey(idx))
                map[idx] = new CoreTelemetry { Core = idx };
            return map[idx];
        }

        private static int ParseCoreNum(string name)
        {
            int pos = name.IndexOf('#');
            if (pos < 0) return -1;
            int end = pos + 1;
            while (end < name.Length && char.IsDigit(name[end])) end++;
            int num;
            return int.TryParse(name.Substring(pos + 1, end - pos - 1), out num) ? num : -1;
        }

        private static List<string> DetectConflicts()
        {
            var watch = new[]
            {
                "MSI.CentralServer", "MSI_Case_Service", "MSI_Central_Service",
                "MSIAfterburner", "ArmouryCrate", "AsusFanControlService", "GCC",
                "FanControl", "SpeedFan", "HWiNFO64"
            };
            return Process.GetProcesses()
                .Select(p => { try { return p.ProcessName; } catch { return null; } })
                .Where(n => n != null && watch.Any(w => string.Equals(w, n, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n)
                .ToList();
        }

        private AppConfig LoadOrCreateConfig(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    string raw = File.ReadAllText(path);
                    var loaded = _json.Deserialize<AppConfig>(raw);
                    if (loaded != null)
                    {
                        if (loaded.GpuFan == null) loaded.GpuFan = new GpuFanConfig();
                        if (loaded.Channels == null) loaded.Channels = new List<ChannelConfig>();
                        if (loaded.Profiles == null || loaded.Profiles.Count == 0 ||
                            (loaded.Channels.Count == 0 && string.IsNullOrEmpty(loaded.HardwareSignature)))
                            loaded.Profiles = AppConfig.BuildUniversalProfiles();
                        return loaded;
                    }
                }
            }
            catch { }

            var def = new AppConfig();
            try { File.WriteAllText(path, _json.Serialize(def)); } catch { }
            return def;
        }

        private void PersistConfigLocked()
        {
            try { File.WriteAllText(_configPath, _json.Serialize(_config)); } catch { }
        }

        private static bool CheckAdmin()
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                try { if (_pollTimer != null) _pollTimer.Dispose(); } catch { }
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
                if (_controlTaken) RestoreHardwareDefaultsLocked();
                if (_gpuControlTaken) RestoreGpuFanDefaultLocked();
                try { _computer.Close(); } catch { }
            }
        }
    }
}
