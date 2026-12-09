namespace Reeve.Mobile.Core.BabyMonitor;

public enum AlarmVolumeReach { Silent, BelowLevel, AtLevel }

public static class AlarmVolume
{
    public const int MinPercent = 0;
    public const int MaxPercent = 100;
    public const int DefaultPercent = 25;

    public const int FineLimitPercent = 25;
    public const int CoarseStepPercent = 5;
    public const int MaxPosition = FineLimitPercent + ((MaxPercent - FineLimitPercent) / CoarseStepPercent);

    private const double FallbackRangeDb = 50;

    public static int Normalize(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);

    public static bool IsMuted(int percent) => Normalize(percent) == MinPercent;

    public static int PercentAt(int position)
    {
        var clamped = Math.Clamp(position, 0, MaxPosition);
        return clamped <= FineLimitPercent ? clamped : FineLimitPercent + ((clamped - FineLimitPercent) * CoarseStepPercent);
    }

    public static int PositionOf(int percent)
    {
        var level = Normalize(percent);
        return level <= FineLimitPercent ? level : FineLimitPercent + ((level - FineLimitPercent + (CoarseStepPercent / 2)) / CoarseStepPercent);
    }

    public static AlarmVolumeReach Reach(int percent, int streamIndex, int maxIndex, int lowestStep)
    {
        if (streamIndex <= 0 || maxIndex <= 0)
        {
            return AlarmVolumeReach.Silent;
        }

        var below = streamIndex * 100 < Normalize(percent) * maxIndex || streamIndex < Math.Max(1, lowestStep);
        return below ? AlarmVolumeReach.BelowLevel : AlarmVolumeReach.AtLevel;
    }

    public static int ReachedPercent(int streamIndex, int maxIndex)
        => maxIndex <= 0 ? 0 : (int)Math.Round(Math.Clamp(streamIndex, 0, maxIndex) * 100.0 / maxIndex);

    public static double Gain(int percent, int streamIndex, int maxIndex, int lowestStep, Func<int, double?> decibelsAt)
    {
        if (IsMuted(percent))
        {
            return 0;
        }

        if (Reach(percent, streamIndex, maxIndex, lowestStep) != AlarmVolumeReach.AtLevel)
        {
            return 1;
        }

        var floorIndex = Math.Min(maxIndex, Math.Max(1, lowestStep));
        var target = Normalize(percent) / 100.0 * maxIndex;
        var belowFloor = target < floorIndex;
        var lo = belowFloor ? floorIndex : (int)Math.Floor(target);
        var hi = belowFloor ? floorIndex : (int)Math.Ceiling(target);

        var seen = new Dictionary<int, double?>();
        double? Read(int index)
        {
            if (seen.TryGetValue(index, out var known))
            {
                return known;
            }

            var reading = decibelsAt(index);
            seen[index] = reading;
            return reading;
        }
        var readings = (Lo: Read(lo), Hi: Read(hi), Stream: Read(streamIndex));
        var readable = readings.Lo is { } a && double.IsFinite(a) && readings.Hi is { } b && double.IsFinite(b)
            && readings.Stream is { } c && double.IsFinite(c);
        var (low, high, current) = readable
            ? (readings.Lo!.Value, readings.Hi!.Value, readings.Stream!.Value)
            : (Fallback(lo, maxIndex), Fallback(hi, maxIndex), Fallback(streamIndex, maxIndex));
        var targetDb = belowFloor ? low + (20 * Math.Log10(target / floorIndex)) : low + ((target - lo) * (high - low));
        return Math.Pow(10, Math.Min(0, targetDb - current) / 20);
    }

    private static double Fallback(int index, int maxIndex) => -FallbackRangeDb * (1 - (index / (double)maxIndex));
}
