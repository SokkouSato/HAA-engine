namespace Haa.Engine.Planner;

/// <summary>
/// Housamo AP regeneration and potion recovery calculator.
/// - Natural AP regen rate: 1 AP per 8 minutes (480 seconds).
/// - Unknown regen phase delta is modeled honestly over (0, 480] seconds.
/// - Half potion recovery uses exact ceiling division: (maxAp + 1) / 2.
/// </summary>
public static class ApRegenCalculator
{
    public const int RegenMinutesPerAp = 8;
    public const int RegenSecondsPerAp = 480;
    public const int DefaultMiniPotionAp = 10;

    /// <summary>
    /// Exact Housamo half stamina drink recovery: ceil(maxAp / 2).
    /// Example: maxAp=101 -> 51 (not floor 50), maxAp=130 -> 65.
    /// </summary>
    public static int HalfPotionRecovery(int maxAp)
    {
        if (maxAp <= 0)
            return 0;
        return (maxAp + 1) / 2;
    }

    /// <summary>
    /// Exact Housamo full stamina drink recovery: 100% of maxAp.
    /// </summary>
    public static int FullPotionRecovery(int maxAp)
        => maxAp <= 0 ? 0 : maxAp;

    /// <summary>
    /// Projects current AP and time-to-full bounds under an unknown tick phase delta in (0, 8] minutes.
    /// Rejects future ObservedAtUtc with an explicit warning and clamps elapsed time to 0.
    /// </summary>
    public static ApRegenProjection Project(
        int observedAp,
        int maxAp,
        DateTimeOffset? observedAtUtc,
        DateTimeOffset nowUtc,
        int horizonMinutes = 0)
    {
        var warnings = new List<string>();
        var safeObservedAp = Math.Max(0, observedAp);
        var safeMaxAp = Math.Max(0, maxAp);
        var safeHorizonMinutes = Math.Max(0, horizonMinutes);

        var isFuture = false;
        double elapsedSeconds = 0;

        if (observedAtUtc.HasValue)
        {
            var rawElapsed = (nowUtc - observedAtUtc.Value).TotalSeconds;
            if (rawElapsed < 0)
            {
                isFuture = true;
                elapsedSeconds = 0;
                warnings.Add(
                    $"OBSERVED_AT_IN_FUTURE: ObservedAtUtc ({observedAtUtc.Value:O}) is {-rawElapsed:F1}s ahead of NowUtc ({nowUtc:O}); elapsed natural regen clamped to 0.");
            }
            else
            {
                elapsedSeconds = rawElapsed;
            }
        }

        if (safeMaxAp <= 0 || safeObservedAp >= safeMaxAp)
        {
            return new ApRegenProjection(
                ObservedAp: safeObservedAp,
                MaxAp: safeMaxAp,
                EstimatedApMin: safeObservedAp,
                EstimatedApMax: safeObservedAp,
                HorizonApMin: safeObservedAp,
                HorizonApMax: safeObservedAp,
                MinutesToFullMin: 0,
                MinutesToFullMax: 0,
                IsFutureTimestamp: isFuture,
                Warnings: warnings);
        }

        var gainedMinNow = ComputeMinTicks(elapsedSeconds);
        var gainedMaxNow = ComputeMaxTicks(elapsedSeconds);

        var estApMin = Math.Min(safeMaxAp, safeObservedAp + gainedMinNow);
        var estApMax = Math.Min(safeMaxAp, safeObservedAp + gainedMaxNow);

        var horizonSeconds = elapsedSeconds + (safeHorizonMinutes * 60.0);
        var gainedMinHorizon = ComputeMinTicks(horizonSeconds);
        var gainedMaxHorizon = ComputeMaxTicks(horizonSeconds);

        var horizonApMin = Math.Min(safeMaxAp, safeObservedAp + gainedMinHorizon);
        var horizonApMax = Math.Min(safeMaxAp, safeObservedAp + gainedMaxHorizon);

        var missingAtObservation = safeMaxAp - safeObservedAp;
        var minSecondsToFull = Math.Max(0.0, ((missingAtObservation - 1) * (double)RegenSecondsPerAp) - elapsedSeconds);
        var maxSecondsToFull = Math.Max(0.0, (missingAtObservation * (double)RegenSecondsPerAp) - elapsedSeconds);

        var minutesToFullMin = (int)Math.Floor(minSecondsToFull / 60.0);
        var minutesToFullMax = (int)Math.Ceiling(maxSecondsToFull / 60.0);

        return new ApRegenProjection(
            ObservedAp: safeObservedAp,
            MaxAp: safeMaxAp,
            EstimatedApMin: estApMin,
            EstimatedApMax: estApMax,
            HorizonApMin: horizonApMin,
            HorizonApMax: horizonApMax,
            MinutesToFullMin: minutesToFullMin,
            MinutesToFullMax: minutesToFullMax,
            IsFutureTimestamp: isFuture,
            Warnings: warnings);
    }

    private static int ComputeMinTicks(double elapsedSeconds)
    {
        if (elapsedSeconds <= 0)
            return 0;
        var ticks = Math.Floor((elapsedSeconds + 1e-9) / RegenSecondsPerAp);
        return ticks >= int.MaxValue ? int.MaxValue : (int)ticks;
    }

    private static int ComputeMaxTicks(double elapsedSeconds)
    {
        if (elapsedSeconds <= 0)
            return 0;
        var ticks = Math.Ceiling((elapsedSeconds - 1e-9) / RegenSecondsPerAp);
        if (ticks < 0)
            return 0;
        return ticks >= int.MaxValue ? int.MaxValue : (int)ticks;
    }
}
