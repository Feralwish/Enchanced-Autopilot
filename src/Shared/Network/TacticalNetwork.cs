using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using EnhancedAutopilot.Prototype;
using Microsoft.Xna.Framework;

namespace EnhancedAutopilot
{
    // The extension travels with the corresponding console snapshot, so a client
    // cannot display one mission's name alongside another mission's coordinates.
    internal readonly record struct TacticalState(byte Mode, Vector2 Wire, Vector2? Destination, bool Quiet, int? DockPair)
    {
        // A manual analysis runs while the helm is in hold (mode 0). Append
        // the flag only during a trial, leaving ordinary 2.2 snapshots intact.
        internal bool AnalysisActive { get; init; }
        internal bool Standby { get; init; }

        internal void Write(IWriteMessage message)
        {
            message.WriteByte(Mode);
            message.WriteSingle(Wire.X);
            message.WriteSingle(Wire.Y);
            message.WriteBoolean(Destination.HasValue);
            if (Destination is {} point)
            {
                message.WriteSingle(point.X);
                message.WriteSingle(point.Y);
            }
            message.WriteBoolean(Quiet);
            message.WriteBoolean(DockPair.HasValue);
            if (DockPair is {} pair) message.WriteInt32(pair);
            if (Standby) message.WriteByte(2);
            else if (AnalysisActive) message.WriteByte(1);
        }

        internal static TacticalState Read(IReadMessage message)
        {
            byte mode = message.ReadByte();
            var wire = new Vector2(message.ReadSingle(), message.ReadSingle());
            Vector2? destination = message.ReadBoolean() ? new Vector2(message.ReadSingle(), message.ReadSingle()) : null;
            bool quiet = message.ReadBoolean();
            int? pair = message.ReadBoolean() ? message.ReadInt32() : null;
            if (mode > 3 || !Finite(wire) || Math.Abs(wire.X) > 100 || Math.Abs(wire.Y) > 100 ||
                destination is {} point && !Finite(point))
                throw new InvalidDataException("Invalid Tactical Sonar state");
            int extra=message.LengthBits-message.BitPosition>=8?message.ReadByte():0;
            if(extra>2)throw new InvalidDataException("Invalid Tactical helm state");
            return new(mode,wire,destination,quiet,pair) { AnalysisActive=extra==1,Standby=extra==2 };
        }

        internal static bool Finite(Vector2 point) => float.IsFinite(point.X) && float.IsFinite(point.Y);
    }

    internal static class TacticalNetwork
    {
        private static Level? cachedLevel;
        private static Submarine? cachedStation;
        private static DockingPort? cachedPort;
        private static double nextPortCheck;

        internal static void Initialize() => Reset();

        internal static void Reset()
        {
            cachedLevel = null;
            cachedStation = null;
            cachedPort = null;
            nextPortCheck = double.NegativeInfinity;
        }

        internal static int Mode(Steering helm)
        {
#if CLIENT
            if (GameMain.Client != null) return PrototypeNetwork.ReadTactical(helm)?.Mode ?? 0;
#endif
            return TacticalBridge.LocalMode(helm);
        }

        internal static bool Quiet(Steering helm)
        {
#if CLIENT
            if (GameMain.Client != null) return PrototypeNetwork.ReadTactical(helm)?.Quiet ?? false;
#endif
            return TacticalBridge.LocalMode(helm) > 0 && PrototypeRuntime.QuietSignal(helm) ||
                   helm.ControlledSub is {} vessel && FlightProfiles.IsSilent(vessel);
        }

        internal static bool RequestMode(Steering helm, int mode)
        {
            if (!Mod.Active || !TacticalBridge.IsTactical(helm) || !AutopilotScope.Allows(helm) ||
                helm.ControlledSub == null || Level.Loaded == null || mode is < 0 or > 3) return false;
#if CLIENT
            if (GameMain.Client != null) return PrototypeNetwork.RequestTacticalMode(helm, mode);
#endif
            return TacticalBridge.SetMode(helm,mode);
        }

        internal static bool TryGetWire(Steering helm, out Vector2 wire)
        {
#if CLIENT
            if (GameMain.Client != null)
            {
                if (PrototypeNetwork.ReadTactical(helm) is {} snapshot && (snapshot.Mode > 0 || snapshot.AnalysisActive))
                {
                    wire = snapshot.Wire;
                    return true;
                }
                wire = default;
                return false;
            }
#endif
            wire = TacticalBridge.LastWire(helm);
            return (TacticalBridge.LocalMode(helm) != 0 || PrototypeRuntime.RunningControlTrial(helm)) && TacticalState.Finite(wire);
        }

        internal static bool TryGetDestination(Steering helm, out Vector2 world)
        {
#if CLIENT
            if (GameMain.Client != null)
            {
                if (PrototypeNetwork.ReadTactical(helm)?.Destination is {} point)
                {
                    world = point;
                    return true;
                }
                world = default;
                return false;
            }
#endif
            world = default;
            if (Level.Loaded is not {} level || TacticalBridge.LocalMode(helm) == 0) return false;
            var destination = PrototypeRuntime.TacticalDestination(helm, out bool atLevelEnd);
            if (destination == null && atLevelEnd)
            {
                var station = level.EndOutpost;
                if (cachedLevel != level || cachedStation != station || cachedPort?.Item.Removed == true ||
                    cachedPort == null && Timing.TotalTime >= nextPortCheck)
                {
                    cachedLevel = level;
                    cachedStation = station;
                    nextPortCheck = Timing.TotalTime + 1;
                    cachedPort = station == null ? null : DockingPort.List.Where(p => !p.Item.Removed && p.Item.Submarine == station)
                        .OrderByDescending(p => p.MainDockingPort)
                        .ThenBy(p => Vector2.DistanceSquared(p.Item.WorldPosition, level.EndExitPosition)).FirstOrDefault();
                }
                destination = cachedPort?.Item.WorldPosition ?? level.EndExitPosition;
            }
            if (destination is not {} target || !TacticalState.Finite(target)) return false;
            world = target;
            return true;
        }

        internal static TacticalState Capture(Steering helm) => new((byte)TacticalBridge.LocalMode(helm),
            TacticalBridge.LastWire(helm), TryGetDestination(helm, out var destination) ? destination : null, Quiet(helm),
            PrototypeRuntime.TacticalDockPair(helm)) { AnalysisActive = PrototypeRuntime.RunningControlTrial(helm), Standby=PrototypeRuntime.Standby(helm) };
    }
}
