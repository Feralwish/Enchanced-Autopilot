using System.Globalization;
using System.Xml.Linq;

namespace EnhancedAutopilot.Prototype;

internal enum FlightProfile { Silent = 0, Cruise = 1, Full = 2 }
internal enum MissionOrder { Nearest = 0, Manual = 1 }
internal enum RouteResumption { Confirmation = 0, Automatic = 1 }
internal enum MissionFailure { Wait = 0, Skip = 1 }
internal enum TargetApproach { Minimum = 0, KeepDistance = 1 }
internal enum MissionDockingMode { WhenPossible = 0, ApproachOnly = 1 }
internal enum MissionIceMode { ClearPath = 0, ApproachOnly = 1 }
internal enum DockingMode { Manual = 0, Delayed = 1, Immediate = 2 }
internal enum IceProtocol { AvoidObstacles = 0, ClearRoute = 1, ProactiveClearance = 2 }
internal enum DescentResponse { Early = 0, OnLoss = 1 }
internal enum LandingPolicy { Adaptive = 0, LevelOnly = 1, Brake = 2 }
internal enum DiscoveryPolicy { Ask, Add, Ignore }
internal enum RouteFinish { Destination, Hold }
internal enum OptionKey { Profile, Order, Resumption, Failure, Approach, DepartureDelay, AudioEnabled, AudioVolume, Docking, DockingDelay, IceProtocol, MissionDocking, MissionIce, DescentResponse, LandingPolicy, Discovery, Finish }
internal enum OptionRequestStatus { None, Pending, Accepted, Rejected }

// Shared validation: clients may request only implemented enum values and bounded delays.
internal sealed record OperatorOptions(
    FlightProfile Profile = FlightProfile.Full,
    MissionOrder Order = MissionOrder.Nearest,
    RouteResumption Resumption = RouteResumption.Confirmation,
    MissionFailure Failure = MissionFailure.Skip,
    TargetApproach Approach = TargetApproach.KeepDistance,
    int DepartureDelay = 10,
    bool AudioEnabled = true,
    int AudioVolume = 100,
    DockingMode Docking = DockingMode.Manual,
    int DockingDelay = 10,
    IceProtocol IceProtocol = IceProtocol.AvoidObstacles)
{
    // Keep the original constructor for integrations that inspect settings via reflection.
    public MissionDockingMode MissionDocking { get; init; } = MissionDockingMode.WhenPossible;
    public MissionIceMode MissionIce { get; init; } = MissionIceMode.ClearPath;
    public DescentResponse DescentResponse { get; init; } = DescentResponse.Early;
    public LandingPolicy LandingPolicy { get; init; } = LandingPolicy.Adaptive;
    public DiscoveryPolicy Discovery { get; init; } = DiscoveryPolicy.Ask;
    public RouteFinish Finish { get; init; } = RouteFinish.Destination;
    internal bool ClearMissionIce => (Profile is FlightProfile.Cruise or FlightProfile.Full) && MissionIce == MissionIceMode.ClearPath;

    internal bool IsValid => IsSupported(OptionKey.Profile, (int)Profile)
        && IsSupported(OptionKey.Order, (int)Order)
        && IsSupported(OptionKey.Resumption, (int)Resumption)
        && IsSupported(OptionKey.Failure, (int)Failure)
        && IsSupported(OptionKey.Discovery, (int)Discovery) && IsSupported(OptionKey.Finish, (int)Finish)
        && IsSupported(OptionKey.Approach, (int)Approach)
        && IsSupported(OptionKey.MissionDocking, (int)MissionDocking)
        && IsSupported(OptionKey.MissionIce, (int)MissionIce)
        && IsSupported(OptionKey.DescentResponse, (int)DescentResponse)
        && IsSupported(OptionKey.LandingPolicy, (int)LandingPolicy)
        && IsSupported(OptionKey.DepartureDelay, DepartureDelay)
        && IsSupported(OptionKey.AudioVolume, AudioVolume)
        && IsSupported(OptionKey.Docking, (int)Docking)
        && IsSupported(OptionKey.DockingDelay, DockingDelay)
        && IsSupported(OptionKey.IceProtocol, (int)IceProtocol);

    internal static bool IsSupported(OptionKey key, int value) => key switch
    {
        OptionKey.Profile => value is (int)FlightProfile.Silent or (int)FlightProfile.Cruise or (int)FlightProfile.Full,
        OptionKey.Order => value is (int)MissionOrder.Nearest or (int)MissionOrder.Manual,
        OptionKey.Resumption => value is (int)RouteResumption.Confirmation or (int)RouteResumption.Automatic,
        OptionKey.Discovery => value is >=0 and <=2,
        OptionKey.Finish => value is 0 or 1,
        OptionKey.Failure => value is (int)MissionFailure.Wait or (int)MissionFailure.Skip,
        OptionKey.Approach => value is (int)TargetApproach.Minimum or (int)TargetApproach.KeepDistance,
        OptionKey.MissionDocking => value is (int)MissionDockingMode.WhenPossible or (int)MissionDockingMode.ApproachOnly,
        OptionKey.MissionIce => value is (int)MissionIceMode.ClearPath or (int)MissionIceMode.ApproachOnly,
        OptionKey.DescentResponse => value is (int)DescentResponse.Early or (int)DescentResponse.OnLoss,
        OptionKey.LandingPolicy => value is (int)LandingPolicy.Adaptive or (int)LandingPolicy.LevelOnly or (int)LandingPolicy.Brake,
        OptionKey.DepartureDelay => value is >= 1 and <= 99,
        OptionKey.AudioEnabled => value is 0 or 1,
        OptionKey.AudioVolume => value is >= 0 and <= 100,
        OptionKey.Docking => value is >= 0 and <= 2,
        OptionKey.DockingDelay => value is >= 1 and <= 99,
        OptionKey.IceProtocol => value is >= 0 and <= 2,
        _ => false
    };

    internal bool TryChange(OptionKey key, int value, out OperatorOptions changed)
    {
        changed = this;
        if (!IsSupported(key, value)) return false;
        changed = key switch
        {
            OptionKey.Profile => this with { Profile = (FlightProfile)value },
            OptionKey.Order => this with { Order = (MissionOrder)value },
            OptionKey.Resumption => this with { Resumption = (RouteResumption)value },
            OptionKey.Discovery => this with { Discovery = (DiscoveryPolicy)value },
            OptionKey.Finish => this with { Finish = (RouteFinish)value },
            OptionKey.Failure => this with { Failure = (MissionFailure)value },
            OptionKey.Approach => this with { Approach = (TargetApproach)value },
            OptionKey.MissionDocking => this with { MissionDocking = (MissionDockingMode)value },
            OptionKey.MissionIce => this with { MissionIce = (MissionIceMode)value },
            OptionKey.DescentResponse => this with { DescentResponse = (DescentResponse)value },
            OptionKey.LandingPolicy => this with { LandingPolicy = (LandingPolicy)value },
            OptionKey.DepartureDelay => this with { DepartureDelay = value },
            OptionKey.AudioEnabled => this with { AudioEnabled = value == 1 },
            OptionKey.AudioVolume => this with { AudioVolume = value },
            OptionKey.Docking => this with { Docking = (DockingMode)value },
            OptionKey.DockingDelay => this with { DockingDelay = value },
            OptionKey.IceProtocol => this with { IceProtocol = (IceProtocol)value },
            _ => this
        };
        return true;
    }

    internal static bool TryParseDelay(string? text, out int seconds)
        => TryParseBounded(text, 1, 99, 10, out seconds);
    internal static bool TryParseAudioVolume(string? text, out int volume)
        => TryParseBounded(text, 0, 100, 100, out volume);
    private static bool TryParseBounded(string? text, int minimum, int maximum, int fallback, out int number)
    {
        number = fallback;
        if (string.IsNullOrWhiteSpace(text) || !double.TryParse(text.Trim().Replace(',', '.'),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value)) return false;
        number = (int)Math.Clamp(Math.Floor(value), minimum, maximum);
        return true;
    }

    internal static OperatorOptions Load(XElement? root)
    {
        var result = new OperatorOptions();
        var stored = root?.Element("OperatorOptions");
        if (stored == null) return result;
        foreach (var key in Enum.GetValues<OptionKey>())
        {
            if(key==OptionKey.Failure)continue; // Obsolete policy retained only in the legacy wire prefix.
            string? text = stored.Element(key.ToString())?.Value;
            int value;
            if (key is OptionKey.DepartureDelay or OptionKey.DockingDelay)
            { if (!TryParseDelay(text, out value)) continue; }
            else if (key == OptionKey.AudioVolume)
            { if (!TryParseAudioVolume(text, out value)) continue; }
            else if (key == OptionKey.AudioEnabled && bool.TryParse(text, out bool enabled)) value = enabled ? 1 : 0;
            else if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) continue;
            if (result.TryChange(key, value, out var changed)) result = changed;
        }
        return result;
    }

    internal void WriteTo(XElement root)
    {
        var stored = root.Element("OperatorOptions");
        if (stored == null) { stored = new XElement("OperatorOptions"); root.Add(stored); }
        stored.SetElementValue(nameof(Profile), (int)Profile);
        stored.SetElementValue(nameof(Order), (int)Order);
        stored.SetElementValue(nameof(Resumption), (int)Resumption);
        stored.SetElementValue(nameof(Failure), null);
        stored.SetElementValue(nameof(Discovery), (int)Discovery);
        stored.SetElementValue(nameof(Finish), (int)Finish);
        stored.SetElementValue(nameof(Approach), (int)Approach);
        stored.SetElementValue(nameof(MissionDocking), (int)MissionDocking);
        stored.SetElementValue(nameof(MissionIce), (int)MissionIce);
        stored.SetElementValue(nameof(DepartureDelay), DepartureDelay);
        stored.SetElementValue(nameof(AudioEnabled), AudioEnabled);
        stored.SetElementValue(nameof(AudioVolume), AudioVolume);
        stored.SetElementValue(nameof(Docking), (int)Docking);
        stored.SetElementValue(nameof(DockingDelay), DockingDelay);
        stored.SetElementValue(nameof(IceProtocol), (int)IceProtocol);
        stored.SetElementValue(nameof(DescentResponse), (int)DescentResponse);
        stored.SetElementValue(nameof(LandingPolicy), (int)LandingPolicy);
    }
}

internal sealed record OperatorView(OperatorOptions Options, uint Revision)
{
    public bool SupportsMissionDocking { get; init; } = true;
    public bool SupportsMissionIce { get; init; } = true;
    public bool SupportsItinerary { get; init; } = true;
    public bool SupportsDescentSettings { get; init; } = true;
}
