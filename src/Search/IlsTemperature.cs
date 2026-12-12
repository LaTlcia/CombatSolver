namespace CombatSolver;

/// <summary>Temperature in units of route cost. The search RNG never touches combat RNG.</summary>
internal sealed class IlsTemperature(int stallLimit)
{
    private bool calibrated;
    private double positiveSum;
    private int samples;
    private long origin;
    private double workWindow = Math.Max(1, stallLimit);

    public void FinishCalibration(long transitions, int attempts)
    {
        calibrated = true;
        origin = transitions;
        workWindow = Math.Max(1.0, transitions / (double)Math.Max(1, attempts) * stallLimit);
    }

    public bool Accept(double delta, long transitions, Random random)
    {
        if (delta <= 0) return true;
        if (!calibrated && samples < 8)
        {
            // An outlier such as a nearly dead player should not set the heat for the whole run.
            positiveSum += Math.Clamp(delta, 0.25, 8);
            samples++;
        }
        double initial = (samples > 0 ? positiveSum / samples : 1.0) / Math.Log(2);
        double progress = Math.Clamp((transitions - origin) / workWindow, 0, 1);
        double temperature = initial * Math.Pow(0.05, progress);
        return random.NextDouble() < Math.Exp(-delta / temperature);
    }
}
