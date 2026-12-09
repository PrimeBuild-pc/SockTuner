using SockTuner.Services.Diagnosis;

namespace SockTuner.Models;

/// <summary>A short signal reading taken at one named place, so places in the house can be compared.</summary>
public sealed record WifiSpotReading(string Spot, int Samples, int? AverageRssiDbm, int? LowestRssiDbm, uint ReceiveRateKbps)
{
    /// <summary>
    /// English verdict, translated by the view. Judged on the weakest sample: a spike comes from the
    /// worst moment, not the average one.
    /// </summary>
    public string Verdict => LowestRssiDbm switch
    {
        null => "Not reported",
        >= WifiRadioAnalyzer.ComfortableRssiDbm => "Good for gaming",
        >= WifiRadioAnalyzer.WeakRssiDbm => "Usable, may spike",
        _ => "Too weak for gaming"
    };

    public static WifiSpotReading From(string spot, IReadOnlyList<WifiObservationSample> samples)
    {
        var signals = samples.Select(sample => sample.RssiDbm).OfType<int>().ToArray();
        var rates = samples.Select(sample => sample.ReceiveRateKbps).Where(rate => rate > 0).ToArray();
        return new(
            spot,
            samples.Count,
            signals.Length == 0 ? null : (int)Math.Round(signals.Average()),
            signals.Length == 0 ? null : signals.Min(),
            rates.Length == 0 ? 0 : (uint)Math.Round(rates.Average(rate => (double)rate)));
    }

    /// <summary>The best and worst places by their weakest sample; null with fewer than two measured places.</summary>
    public static (WifiSpotReading Best, WifiSpotReading Worst)? Extremes(IEnumerable<WifiSpotReading> spots)
    {
        var measured = spots.Where(spot => spot.LowestRssiDbm is not null).ToArray();
        return measured.Length < 2 ? null : (measured.MaxBy(spot => spot.LowestRssiDbm)!, measured.MinBy(spot => spot.LowestRssiDbm)!);
    }
}
