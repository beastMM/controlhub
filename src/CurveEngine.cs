using System;
using System.Collections.Generic;
using System.Linq;

namespace ControlHub
{
    public sealed class ChannelControlState
    {
        public Queue<double> TempWindow = new Queue<double>();
        public double? EffectiveTempC;
        public double? LastOutputPct;
        public bool HasSeenValidRpm;
        public int ConsecutiveStallTicks;
        public int StallRecoveryTicks;
    }

    public static class CurveEngine
    {
        public const double PumpHardFloorPct = 50.0;
        public const double PumpStallRpmThreshold = 300.0;

        public static double InterpolateCurve(List<CurvePoint> points, double tempC)
        {
            if (points == null || points.Count == 0)
                return 60.0;

            var sorted = points.OrderBy(p => p.Temp).ToList();
            if (tempC <= sorted[0].Temp)
                return sorted[0].Pct;
            if (tempC >= sorted[sorted.Count - 1].Temp)
                return sorted[sorted.Count - 1].Pct;

            for (int i = 0; i < sorted.Count - 1; i++)
            {
                var a = sorted[i];
                var b = sorted[i + 1];
                if (tempC >= a.Temp && tempC <= b.Temp)
                {
                    double span = b.Temp - a.Temp;
                    if (span <= 0.0001) return b.Pct;
                    double ratio = (tempC - a.Temp) / span;
                    return a.Pct + ratio * (b.Pct - a.Pct);
                }
            }
            return sorted[sorted.Count - 1].Pct;
        }

        public static double ClampSafe(double pct, double minSafe, double maxSafe, string role)
        {
            double hardFloor = string.Equals(role, "pump", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(PumpHardFloorPct, minSafe)
                : Math.Max(0.0, minSafe);
            double upper = Math.Min(100.0, Math.Max(hardFloor, maxSafe));
            if (pct < hardFloor) return hardFloor;
            if (pct > upper) return upper;
            return pct;
        }

        /// <summary>
        /// Active pump stall guard: if a pump with a working tachometer drops below 300 RPM
        /// for 2 consecutive ticks while software-controlled, forces 100% recovery for 10 ticks
        /// and auto-raises MinSafePct (+10%, capped at 90%) to prevent stall loops.
        /// </summary>
        public static bool EvaluatePumpStall(ChannelConfig cfg, ChannelControlState state, double? currentRpm, double? activeTargetPct, out bool floorRaised)
        {
            floorRaised = false;
            if (!string.Equals(cfg.Role, "pump", StringComparison.OrdinalIgnoreCase))
            {
                state.ConsecutiveStallTicks = 0;
                state.StallRecoveryTicks = 0;
                return false;
            }

            if (currentRpm.HasValue && currentRpm.Value >= PumpStallRpmThreshold)
            {
                state.HasSeenValidRpm = true;
                state.ConsecutiveStallTicks = 0;
                if (state.StallRecoveryTicks > 0)
                    state.StallRecoveryTicks--;
                return state.StallRecoveryTicks > 0;
            }

            if (state.HasSeenValidRpm && activeTargetPct.HasValue && activeTargetPct.Value > 0 && currentRpm.HasValue && currentRpm.Value < PumpStallRpmThreshold)
            {
                state.ConsecutiveStallTicks++;
                if (state.ConsecutiveStallTicks >= 2)
                {
                    state.StallRecoveryTicks = 10;
                    double bumped = Math.Min(90.0, Math.Max(cfg.MinSafePct, Math.Round((activeTargetPct ?? PumpHardFloorPct) + 10.0)));
                    if (bumped > cfg.MinSafePct)
                    {
                        cfg.MinSafePct = bumped;
                        floorRaised = true;
                    }
                    return true;
                }
            }

            if (state.StallRecoveryTicks > 0)
            {
                state.StallRecoveryTicks--;
                return true;
            }

            return false;
        }

        public static double? ComputeTargetPct(
            ChannelConfig cfg,
            ChannelControlState state,
            double? rawSourceTempC,
            int movingAvgSamples,
            double dtSeconds,
            bool thermalEmergency)
        {
            if (thermalEmergency)
            {
                state.LastOutputPct = 100.0;
                return 100.0;
            }

            if (string.Equals(cfg.Mode, "bios", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cfg.Role, "unused", StringComparison.OrdinalIgnoreCase))
            {
                state.LastOutputPct = null;
                state.EffectiveTempC = rawSourceTempC;
                return null;
            }

            double desired;
            if (string.Equals(cfg.Mode, "fixed", StringComparison.OrdinalIgnoreCase))
            {
                desired = cfg.FixedPct;
            }
            else
            {
                if (!rawSourceTempC.HasValue)
                {
                    // Failsafe: missing sensor in curve mode -> safe high output
                    desired = Math.Max(80.0, cfg.MinSafePct);
                }
                else
                {
                    int win = Math.Max(1, Math.Min(20, movingAvgSamples));
                    state.TempWindow.Enqueue(rawSourceTempC.Value);
                    while (state.TempWindow.Count > win)
                        state.TempWindow.Dequeue();

                    double avgTemp = state.TempWindow.Average();
                    if (!state.EffectiveTempC.HasValue)
                    {
                        state.EffectiveTempC = avgTemp;
                    }
                    else
                    {
                        double hyst = Math.Max(0.0, cfg.HysteresisC);
                        // React immediately on warming; require full hysteresis drop to spin down
                        if (avgTemp > state.EffectiveTempC.Value)
                            state.EffectiveTempC = avgTemp;
                        else if (avgTemp < state.EffectiveTempC.Value - hyst)
                            state.EffectiveTempC = avgTemp;
                    }

                    desired = InterpolateCurve(cfg.Curve, state.EffectiveTempC.Value);
                }
            }

            desired = ClampSafe(desired, cfg.MinSafePct, cfg.MaxSafePct, cfg.Role);

            if (state.LastOutputPct.HasValue && cfg.RampPctPerSec > 0 && dtSeconds > 0)
            {
                double maxStep = cfg.RampPctPerSec * dtSeconds;
                double delta = desired - state.LastOutputPct.Value;
                if (delta > maxStep && delta < 25.0)
                    desired = state.LastOutputPct.Value + maxStep;
                else if (delta < -maxStep)
                    desired = state.LastOutputPct.Value - maxStep;
            }

            desired = Math.Round(ClampSafe(desired, cfg.MinSafePct, cfg.MaxSafePct, cfg.Role), 1);
            state.LastOutputPct = desired;
            return desired;
        }

        public static bool RunSelfTests(out string report)
        {
            var lines = new List<string>();
            bool ok = true;

            void Assert(bool cond, string name)
            {
                lines.Add((cond ? "[PASS] " : "[FAIL] ") + name);
                if (!cond) ok = false;
            }

            var pts = new List<CurvePoint>
            {
                new CurvePoint { Temp = 35, Pct = 35 },
                new CurvePoint { Temp = 55, Pct = 55 },
                new CurvePoint { Temp = 75, Pct = 95 }
            };
            Assert(Math.Abs(InterpolateCurve(pts, 25) - 35) < 0.01, "Curve clamps below min point");
            Assert(Math.Abs(InterpolateCurve(pts, 45) - 45) < 0.01, "Curve linear interpolation 45C -> 45%");
            Assert(Math.Abs(InterpolateCurve(pts, 65) - 75) < 0.01, "Curve upper segment 65C -> 75%");
            Assert(Math.Abs(InterpolateCurve(pts, 90) - 95) < 0.01, "Curve clamps above max point");

            var pumpCfg = new ChannelConfig { Role = "pump", Mode = "fixed", FixedPct = 30, MinSafePct = 35, MaxSafePct = 100 };
            var pumpSt = new ChannelControlState();
            double? pumpOut = ComputeTargetPct(pumpCfg, pumpSt, 40, 1, 1.0, false);
            Assert(pumpOut.HasValue && Math.Abs(pumpOut.Value - 50.0) < 0.01, "Hard AIO pump floor blocks <50%");

            var pumpCfg60 = new ChannelConfig { Role = "pump", Mode = "fixed", FixedPct = 55, MinSafePct = 60, MaxSafePct = 100 };
            var pumpSt60 = new ChannelControlState();
            double? pumpOut60 = ComputeTargetPct(pumpCfg60, pumpSt60, 40, 1, 1.0, false);
            Assert(pumpOut60.HasValue && Math.Abs(pumpOut60.Value - 60.0) < 0.01, "AIO pump honors custom MinSafePct (60%)");

            // Pump stall guard: ignores pump that never had tach RPM
            var noTachSt = new ChannelControlState();
            bool raisedNoTach;
            bool stallNoTach = EvaluatePumpStall(pumpCfg, noTachSt, 0, 50, out raisedNoTach) || EvaluatePumpStall(pumpCfg, noTachSt, 0, 50, out raisedNoTach);
            Assert(!stallNoTach && !raisedNoTach, "Pump stall guard ignores channels without prior tach RPM");

            // Pump stall guard: triggers 100% recovery after 2 consecutive <300 RPM ticks and bumps MinSafePct (+10%)
            var stallCfg = new ChannelConfig { Role = "pump", Mode = "fixed", FixedPct = 50, MinSafePct = 50, MaxSafePct = 100 };
            var livePumpSt = new ChannelControlState();
            bool raisedInit, raised1, raised2;
            EvaluatePumpStall(stallCfg, livePumpSt, 2400, 50, out raisedInit); // establish valid tach
            bool s1 = EvaluatePumpStall(stallCfg, livePumpSt, 0, 50, out raised1); // tick 1
            bool s2 = EvaluatePumpStall(stallCfg, livePumpSt, 0, 50, out raised2); // tick 2 -> triggers recovery & bumps floor
            Assert(!s1 && s2 && raised2 && Math.Abs(stallCfg.MinSafePct - 60.0) < 0.01, "Pump stall guard triggers recovery and auto-raises MinSafePct (+10%)");

            var fanCfg = new ChannelConfig
            {
                Role = "radiator", Mode = "curve", MinSafePct = 30, MaxSafePct = 100,
                HysteresisC = 3.0, RampPctPerSec = 100.0, Curve = pts
            };
            var fanSt = new ChannelControlState();
            double? t1 = ComputeTargetPct(fanCfg, fanSt, 65.0, 1, 1.0, false);
            double? t2 = ComputeTargetPct(fanCfg, fanSt, 63.0, 1, 1.0, false);
            double? t3 = ComputeTargetPct(fanCfg, fanSt, 61.0, 1, 1.0, false);
            Assert(t1 == 75.0 && t2 == 75.0 && t3 < 75.0, "Asymmetric hysteresis prevents 2C cooldown oscillation");

            var biosCfg = new ChannelConfig { Role = "radiator", Mode = "bios" };
            var biosSt = new ChannelControlState();
            double? normalBios = ComputeTargetPct(biosCfg, biosSt, 50.0, 1, 1.0, false);
            double? emergBios = ComputeTargetPct(biosCfg, biosSt, 88.0, 1, 1.0, true);
            Assert(!normalBios.HasValue && emergBios == 100.0, "Thermal emergency overrides BIOS mode to 100%");

            var missSt = new ChannelControlState();
            double? missOut = ComputeTargetPct(fanCfg, missSt, null, 1, 1.0, false);
            Assert(missOut.HasValue && missOut.Value >= 80.0, "Missing sensor failsafe drives >=80%");

            report = string.Join(Environment.NewLine, lines);
            return ok;
        }
    }
}
