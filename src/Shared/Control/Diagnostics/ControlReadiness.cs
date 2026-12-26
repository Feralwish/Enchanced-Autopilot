namespace EnhancedAutopilot.Prototype;

internal static class ControlReadiness
{
    internal const string EnginePower = "НЕДОСТАТОЧНО ПИТАНИЯ ДВИГАТЕЛЯ";
    internal const string BallastPower = "НЕДОСТАТОЧНО ПИТАНИЯ БАЛЛАСТНЫХ НАСОСОВ";
    internal const string InsufficientDepth = "НЕДОСТАТОЧНО УПРАВЛЯЕМОЙ ПЛАВУЧЕСТИ";
    internal const string EngineAndBallastPower = "НЕДОСТАТОЧНО ПИТАНИЯ ДВИГАТЕЛЯ И БАЛЛАСТНЫХ НАСОСОВ";
    internal const string CheckingPower = "ПРОВЕРКА ПИТАНИЯ СИСТЕМ ДВИЖЕНИЯ";
    internal const string WaitingForPowerCheck = "ОЖИДАНИЕ БЕЗОПАСНОЙ ПРОВЕРКИ ПИТАНИЯ";

    internal const string CalibrationRetry = "АНАЛИЗ НЕ УДАЛСЯ. ВКЛЮЧИТЕ УДЕРЖАНИЕ ПОЗИЦИИ И СНОВА ВЫБЕРИТЕ МАРШРУТ";
    internal const string CalibrationSettling = "АВТОАНАЛИЗ ПРИОСТАНОВЛЕН. СТАБИЛИЗИРУЙТЕ ЛОДКУ И ПРОВЕРЬТЕ СИГНАЛЫ УПРАВЛЕНИЯ";
    internal const string CalibrationRequired = "ТРЕБУЕТСЯ КАЛИБРОВКА СИСТЕМЫ УПРАВЛЕНИЯ";
    internal const string ClearWaterRequired = "ДЛЯ ПРОВЕРКИ НУЖЕН СВОБОДНЫЙ УЧАСТОК";
    internal const string UndockingRequired = "ОТСТЫКУЙТЕСЬ ПЕРЕД ПРОВЕРКОЙ";
    // The existing status protocol carries canonical text. Clients resolve it
    // using the same translation as the corresponding analysis detail.
    internal static string? BlockedCalibration(string detail) => detail switch
    {
        "AnalysisRequireClearWater" => ClearWaterRequired,
        "AnalysisTrialDocked" => UndockingRequired,
        "Control.RelayClosed" => "ЦЕПЬ УПРАВЛЕНИЯ ПЕРЕКРЫТА РЕЛЕ",
        "AnalysisTrialNoPower" => "НЕТ ПИТАНИЯ НА НАВИГАЦИОННОМ ТЕРМИНАЛЕ",
        "AnalysisTrialControlLost" => "ОПЕРАТОР ПОТЕРЯЛ УПРАВЛЕНИЕ ТЕРМИНАЛОМ",
        "AnalysisSignalMissing" => "НА ВХОДЕ МЕХАНИЗМА НЕТ ОЖИДАЕМОГО СИГНАЛА",
        "AnalysisSecondaryBallast" => "БАЛЛАСТ ЧЕРЕЗ ВТОРОЙ ПУЛЬТ. ОТКЛИК НЕ ПОДТВЕРЖДЁН",
        _ => null
    };
    private const string UnsupportedScheme = "НЕПОДДЕРЖИВАЕМАЯ СХЕМА УПРАВЛЕНИЯ";
    private const string IncompatibleComponentPrefix = "НЕСОВМЕСТИМЫЙ КОМПОНЕНТ (";

    internal static bool IsUnsupportedScheme(string problem) =>
        problem == UnsupportedScheme || problem.StartsWith(IncompatibleComponentPrefix, StringComparison.Ordinal);

    internal static string Resolve(PhysicsModel model,int engines,int pumps,bool engineNoPower,bool pumpNoPower,string x,string y,
        string unsupportedX="",string unsupportedY="")
    {
        // A computable trajectory does not guarantee both lift and descent.
        // Cold branches that can restore buoyancy are handled by BallastCoverage first.
        if(model.CanPredict)return model.CanControlDepth() ? "" : InsufficientDepth;
        if(engines==0)return RouteIssue(x,"НЕ РАСПОЗНАНО УПРАВЛЕНИЕ ДВИГАТЕЛЕМ",unsupportedX);
        if(model.HorizontalForce<=0 && !engineNoPower)return "ДВИГАТЕЛЬ НЕДОСТУПЕН";
        if(pumps==0 && model.DirectVertical && engineNoPower)return EnginePower;
        if(pumps==0)return RouteIssue(y,"НЕ РАСПОЗНАНО УПРАВЛЕНИЕ БАЛЛАСТАМИ",unsupportedY);
        if(model.BallastVolume<=0 || model.PumpFlowPerSecond<=0 && !pumpNoPower)return "БАЛЛАСТНЫЕ НАСОСЫ НЕДОСТУПНЫ";
        bool engine = model.HorizontalForce<=0 && engineNoPower;
        bool ballast = model.PumpFlowPerSecond<=0 && pumpNoPower;
        if(engine && ballast)return EngineAndBallastPower;
        if(engine)return EnginePower;
        if(ballast)return BallastPower;
        return "МОДЕЛЬ ДВИЖЕНИЯ НЕДОСТУПНА";
    }
    private static string RouteIssue(string trace,string fallback,string unsupported)
    {
        if(trace.Contains("limit",StringComparison.Ordinal))return "ПРЕВЫШЕН ПРЕДЕЛ АНАЛИЗА СХЕМЫ";
        if(trace.Contains("closed/broken",StringComparison.Ordinal))return "ЦЕПЬ УПРАВЛЕНИЯ ПЕРЕКРЫТА РЕЛЕ";
        if(trace.Contains("no eligible receiver",StringComparison.Ordinal))return "НЕТ СВЯЗИ С ПРИЁМНИКОМ WI-FI";
        if(!string.IsNullOrEmpty(unsupported))return IncompatibleComponentPrefix+unsupported.ToUpperInvariant()+" НЕ ПОДДЕРЖИВАЕТСЯ АВТОПИЛОТОМ)";
        if(trace.Contains("Unsupported endpoint",StringComparison.Ordinal))return UnsupportedScheme;
        return fallback;
    }
}

[Flags]
internal enum StartupProbe { None=0, Drive=1, Lift=2, Pump=4 }

internal sealed class StartupPowerWindow
{
    internal const double CheckSeconds = 5;

    internal static bool BriefInterruption((double Time,System.Numerics.Vector2 Position)? loss,
        double now,System.Numerics.Vector2 position) =>
        loss is {} interrupted && now-interrupted.Time is >=0 and <=CheckSeconds &&
        System.Numerics.Vector2.DistanceSquared(position,interrupted.Position)<=100;
    private const double QuietSeconds = 3;
    private double? deadline, readySince;
    private double lastReadyAt, retryAt, retryEnds;
    private bool usedSupplyRetry;
    internal StartupProbe Pending { get; set; }
    internal bool Started => deadline.HasValue;
    internal bool Due(double now) => deadline is double end && now >= end;

    internal bool CanProbe(double now) => !Due(now) || now < retryEnds || now >= retryAt;

    // A single healthy frame can be the response to our own test load.
    // Keep the original deadline until the drive survives a full quiet interval.
    internal void Interrupt()
    {
        readySince=null;
        Pending=StartupProbe.None;
    }

    internal void ObserveReady(double now)
    {
        if (!Started) return;
        if (readySince == null || now < lastReadyAt || now - lastReadyAt > .5) readySince = now;
        lastReadyAt = now;
        if (now - readySince.Value >= QuietSeconds) Reset();
    }

    // A demand-fed circuit may need a pulse before it reports voltage again.
    // A supply edge can advance one short retry, never renew the five-second load.
    internal void ObserveSupplyRestored(double now)
    {
        if (!Due(now) || usedSupplyRetry) return;
        usedSupplyRetry = true;
        if (now >= retryEnds && now < retryAt) retryAt = now;
    }

    internal void RecordCommand(double now)
    {
        readySince=null;
        if (deadline == null)
        {
            deadline = now + CheckSeconds;
            retryAt = deadline.Value + QuietSeconds;
        }
        else if (Due(now) && now >= retryAt)
        {
            retryEnds = now + 1;
            retryAt = retryEnds + QuietSeconds;
        }
    }

    internal void Reset()
    {
        Pending=StartupProbe.None;
        deadline = readySince = null;
        lastReadyAt = retryAt = retryEnds = 0;
        usedSupplyRetry = false;
    }
}

internal static class HelmPowerBudget
{
    // Power recovery can bypass the normal profile update. Its standby
    // command still shares the same supply as the navigation terminal.
    internal static float Standby(float demand, float profilePercent, float powerFraction)
    {
        if(!float.IsFinite(demand) || !float.IsFinite(profilePercent) || !float.IsFinite(powerFraction))return 0;
        float limit=Math.Clamp(Math.Min(profilePercent,100*powerFraction),0,100);
        return Math.Clamp(demand,-limit,limit);
    }

    // Native engine demand is rated power * |command / 100|^1.5.
    // Account for other consumers on the same supply when the bridge voltage sags.
    internal static float Fraction(float voltage, float minimum, float supply, float load, float engineDraw, float engineRating)
    {
        if (!(minimum > 0 && minimum < 1 && engineRating > 0) || !float.IsFinite(engineRating) ||
            !float.IsFinite(voltage) || !float.IsFinite(supply) || !float.IsFinite(load) || !float.IsFinite(engineDraw))
            return 1;
        float reserve = (1 - minimum) * .7f;
        if (voltage >= minimum + reserve) return 1;
        float otherLoad = Math.Max(0, load - engineDraw);
        float watts = Math.Max(0, supply / (minimum + reserve) - otherLoad);
        return Math.Clamp(MathF.Pow(watts / engineRating, 2f / 3), .12f, 1);
    }


}

internal static class StartupPowerCommand
{
    internal const float RecoveryEnginePercent=5;
    internal static float Engine(float route, float speed) =>
        MathF.CopySign(20, Math.Abs(speed) > .05f ? -speed : route);

    internal static float MotorProbe(float positive,float negative,float route,float drift)
    {
        if(positive>0 && negative>0)return 0;
        // A one-way pair draws no current on the idle branch. Excite only
        // the missing direction. Keep opposing drift while both are cold.
        if(positive<=0 && negative<=0)return Engine(route,drift);
        if(Math.Abs(drift)>.05f && (drift<0 ? positive>0 : negative>0))return 0;
        return positive<=0 ? RecoveryEnginePercent : -RecoveryEnginePercent;
    }

    internal static float BallastTarget(float route, float speed, float fill, float neutral)
    {
        bool moving = Math.Abs(speed) > .05f;
        bool empty = moving ? speed < 0 : route > .25f || Math.Abs(route) <= .25f && fill >= neutral;
        float target = fill + (empty ? -.05f : .05f);
        if (!moving && target is < 0 or > 1) target = fill + (empty ? .05f : -.05f);
        return Math.Clamp(target, 0, 1);
    }

    internal static float Preview(float speed,float direction,float allowance=3,float seconds=3)
    {
        float drift=speed*seconds;
        if(drift*direction<0)return MathF.CopySign(Math.Max(0,Math.Abs(drift)-allowance),drift);
        return drift+MathF.CopySign(allowance,direction);
    }
}
