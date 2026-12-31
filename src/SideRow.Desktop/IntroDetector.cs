namespace SideRow.Desktop;

internal sealed record IntroSegment(long StartMs, long EndMs, double Confidence);

/// <summary>
/// Detects recurring opening/intro sequences across episodes in a local season folder using
/// quantized audio energy-delta fingerprints (no cloud database or model required).
/// </summary>
internal static class IntroDetector
{
    public const int StepMs = 200;
    public const int MinIntroMs = 15_000;
    public const int MaxIntroMs = 150_000;
    public const double MinMatchRatio = 0.72;

    /// <summary>Converts mono signed 16-bit PCM samples into coarse normalized log-energy frames.</summary>
    public static sbyte[] ComputeEnvelope(ReadOnlySpan<short> pcmSamples, int sampleRate, int stepMs = StepMs)
    {
        var frameLen = Math.Max(1, sampleRate * stepMs / 1000);
        var frames = pcmSamples.Length / frameLen;
        if (frames < 2)
            return [];

        var db = new double[frames];
        for (var f = 0; f < frames; f++)
        {
            double sumSq = 0;
            var offset = f * frameLen;
            for (var i = 0; i < frameLen; i++)
            {
                var s = pcmSamples[offset + i] / 32768.0;
                sumSq += s * s;
            }
            var rms = Math.Max(1e-6, Math.Sqrt(sumSq / frameLen));
            db[f] = 20.0 * Math.Log10(rms);
        }

        // Quantize frame-to-frame energy deltas into [-127, 127] so overall volume shifts cancel out.
        var deltas = new sbyte[frames - 1];
        for (var i = 0; i < deltas.Length; i++)
        {
            var scaled = Math.Round((db[i + 1] - db[i]) * 4.0);
            deltas[i] = (sbyte)Math.Clamp(scaled, -127, 127);
        }
        return deltas;
    }

    /// <summary>Finds the best matching intro range inside episode A that repeats in episode B.</summary>
    public static IntroSegment? FindSharedIntro(
        sbyte[] episodeA,
        sbyte[] episodeB,
        int stepMs = StepMs)
    {
        var minFrames = Math.Max(1, MinIntroMs / stepMs);
        var maxFrames = Math.Max(minFrames, MaxIntroMs / stepMs);
        if (episodeA.Length < minFrames || episodeB.Length < minFrames)
            return null;

        // Compute best diagonal run over relative shift (offsetB - offsetA).
        var minShift = -(episodeA.Length - minFrames);
        var maxShift = episodeB.Length - minFrames;
        var bestScore = 0.0;
        var bestStartA = -1;
        var bestLen = 0;

        for (var shift = minShift; shift <= maxShift; shift++)
        {
            var startA = Math.Max(0, -shift);
            var startB = Math.Max(0, shift);
            var overlap = Math.Min(episodeA.Length - startA, episodeB.Length - startB);
            if (overlap < minFrames)
                continue;

            var runStart = -1;
            var runLen = 0;
            var matches = 0;
            var gap = 0;
            for (var k = 0; k < overlap; k++)
            {
                var diff = Math.Abs(episodeA[startA + k] - episodeB[startB + k]);
                if (diff <= 10)
                {
                    if (runStart < 0) runStart = startA + k;
                    runLen += 1 + gap;
                    matches++;
                    gap = 0;
                }
                else if (runLen > 0)
                {
                    gap++;
                    if (gap > 2)
                    {
                        EvaluateCandidate(runStart, runLen, matches, minFrames, maxFrames, ref bestScore, ref bestStartA, ref bestLen);
                        runStart = -1;
                        runLen = 0;
                        matches = 0;
                        gap = 0;
                    }
                }
            }
            if (runLen > 0)
                EvaluateCandidate(runStart, runLen, matches, minFrames, maxFrames, ref bestScore, ref bestStartA, ref bestLen);
        }

        if (bestStartA < 0 || bestLen < minFrames)
            return null;

        var startMs = (long)bestStartA * stepMs;
        var endMs = (long)(bestStartA + bestLen) * stepMs;
        return new IntroSegment(startMs, endMs, Math.Clamp(bestScore, 0.0, 1.0));
    }

    private static void EvaluateCandidate(
        int runStart,
        int runLen,
        int matches,
        int minFrames,
        int maxFrames,
        ref double bestScore,
        ref int bestStartA,
        ref int bestLen)
    {
        var capped = Math.Min(runLen, maxFrames);
        if (capped < minFrames)
            return;
        var ratio = (double)matches / runLen;
        if (ratio < MinMatchRatio)
            return;
        if (capped > bestLen || (capped == bestLen && ratio > bestScore))
        {
            bestLen = capped;
            bestStartA = runStart;
            bestScore = ratio;
        }
    }
}
