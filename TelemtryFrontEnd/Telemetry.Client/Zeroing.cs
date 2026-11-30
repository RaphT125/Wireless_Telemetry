using Telemetry.Contracts;

namespace Telemetry.Client;

public static class Zeroing
{
    private const double WindowMs = 2000;
    private const double GapMs = 5000;

    private static readonly Dictionary<string, double> Zeroable = new()
    {
        ["LATERAL_ACC"] = 0, ["INLINE_ACC"] = 0, ["VERTICAL_ACC"] = 1,
        ["YAWRATE"] = 0, ["ROLLRATE"] = 0, ["PITCHRATE"] = 0,
        ["FL_SP"] = 0, ["FR_SP"] = 0, ["RL_SP"] = 0, ["RR_SP"] = 0
    };

    public static bool Enabled { get; set; } = true;

    public static SessionData? Apply(SessionData? data) =>
        data is null ? null : data with { Signals = data.Signals.Select(Apply).ToArray() };

    public static SignalSeries Apply(SignalSeries s)
    {
        if (!Enabled || !Zeroable.TryGetValue(s.Signal, out var target) || s.Values.Length == 0)
            return s;

        var values = new double[s.Values.Length];
        var offset = 0.0;

        for (var i = 0; i < values.Length; i++)
        {
            if (i == 0 || s.TimesMs[i] - s.TimesMs[i - 1] > GapMs)
                offset = Baseline(s, i) - target;

            values[i] = s.Values[i] - offset;
        }

        return s with { Values = values };
    }

    private static double Baseline(SignalSeries s, int start)
    {
        var sum = 0.0;
        var count = 0;
        for (var j = start; j < s.Values.Length && s.TimesMs[j] - s.TimesMs[start] <= WindowMs; j++)
        {
            if (j > start && s.TimesMs[j] - s.TimesMs[j - 1] > GapMs)
                break;

            sum += s.Values[j];
            count++;
        }

        return sum / count;
    }
}
