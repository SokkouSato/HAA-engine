using System.Buffers;
using System.Collections.Concurrent;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Rules;

namespace Haa.Engine.NativeAgent.Vision;

/// <summary>
/// Pure C# zero-external-dependency support list scroll stream tracker, 1D vertical projection
/// NCC delta estimator, avatar fingerprint deduplicator, early brake, and fail-closed sentinel.
/// Mirrors src/agent/utils/support_scroll_stream.py in HAA-exp.
/// </summary>
public static class SupportScrollStream
{
    public const int ViewY0 = 170;
    public const int ViewY1 = 710;
    public const int YStep = 2;
    public const float CenterY = 440.0f;

    public sealed class ScrollFrameSig
    {
        internal ScrollFrameSig(
            int length,
            int channels,
            int step,
            int maxS,
            int nfft,
            float[] fftReal,
            float[] fftImag,
            double[] s1,
            double[] s2,
            byte[] staticSample)
        {
            Length = length;
            Channels = channels;
            Step = step;
            MaxS = maxS;
            Nfft = nfft;
            FftReal = fftReal;
            FftImag = fftImag;
            S1 = s1;
            S2 = s2;
            StaticSample = staticSample;
        }

        public int Length { get; }
        public int Channels { get; }
        public int Step { get; }
        public int MaxS { get; }
        public int Nfft { get; }
        internal float[] FftReal { get; }
        internal float[] FftImag { get; }
        internal double[] S1 { get; }
        internal double[] S2 { get; }
        internal byte[] StaticSample { get; }
    }

    private sealed class FftTwiddlePlan
    {
        public int N { get; }
        public int[] BitReverse { get; }
        public float[] Cos { get; }
        public float[] Sin { get; }

        public FftTwiddlePlan(int n)
        {
            N = n;
            var bits = 0;
            for (var v = n; v > 1; v >>= 1) bits++;
            BitReverse = new int[n];
            for (var i = 0; i < n; i++)
            {
                var r = 0;
                for (var b = 0; b < bits; b++)
                    r = (r << 1) | ((i >> b) & 1);
                BitReverse[i] = r;
            }

            var half = n / 2;
            Cos = new float[half];
            Sin = new float[half];
            for (var k = 0; k < half; k++)
            {
                var angle = -2.0 * Math.PI * k / n;
                Cos[k] = (float)Math.Cos(angle);
                Sin[k] = (float)Math.Sin(angle);
            }
        }
    }

    private static readonly ConcurrentDictionary<int, FftTwiddlePlan> FftPlanCache = new();

    private static FftTwiddlePlan GetFftPlan(int nfft)
        => FftPlanCache.GetOrAdd(nfft, static n => new FftTwiddlePlan(n));

    private static int NextPow2(int value)
    {
        var n = 1;
        while (n < value) n <<= 1;
        return n;
    }

    /// <summary>
    /// Fast 1D vertical projection NCC shift estimator (&lt;1 ms/frame).
    /// Positive <c>Dy</c> means scrolling down (<c>y_curr = y_prev - dy</c>).
    /// </summary>
    public static (float Dy, float Corr) EstimateScrollDy(
        MaaBgrFrame? prev,
        MaaBgrFrame? curr,
        int maxDy = 360,
        float staticDiffThr = 1.2f)
    {
        if (prev is null || curr is null ||
            prev.Channels < 3 || curr.Channels < 3 ||
            prev.Width != curr.Width || prev.Height != curr.Height ||
            prev.Width < 10 || prev.Height < 100)
        {
            return (0f, 0f);
        }

        maxDy = Math.Max(1, maxDy);

        var stPrev = ExtractStaticSample(prev);
        var stCurr = ExtractStaticSample(curr);
        if (ComputeStaticDiff(stPrev, stCurr) < staticDiffThr)
            return (HasTexture(stPrev) && HasTexture(stCurr)) ? (0f, 1f) : (0f, 0f);

        var sigPrev = BuildSig(prev, maxDy, stPrev);
        return EstimateScrollDy(sigPrev, curr, out _, out _, maxDy, staticDiffThr);
    }

    /// <summary>
    /// Incremental 1D vertical projection NCC shift estimator reusing cached FFT signature from previous frame.
    /// </summary>
    public static (float Dy, float Corr) EstimateScrollDy(
        ScrollFrameSig prevSig,
        MaaBgrFrame? curr,
        out ScrollFrameSig currSig,
        out float staticDiff,
        int maxDy = 360,
        float staticDiffThr = 1.2f)
    {
        ArgumentNullException.ThrowIfNull(prevSig);
        if (curr is null || curr.Channels < 3 || curr.Width < 10 || curr.Height < 100)
        {
            currSig = prevSig;
            staticDiff = 0f;
            return (0f, 0f);
        }

        maxDy = Math.Max(1, maxDy);

        var stCurr = ExtractStaticSample(curr);
        staticDiff = ComputeStaticDiff(prevSig.StaticSample, stCurr);
        if (staticDiff < staticDiffThr)
        {
            if (HasTexture(prevSig.StaticSample) && HasTexture(stCurr))
            {
                currSig = prevSig;
                return (0f, 1f);
            }
            currSig = BuildSig(curr, maxDy, stCurr);
            return (0f, 0f);
        }

        currSig = BuildSig(curr, maxDy, stCurr);
        if (prevSig.Length != currSig.Length || prevSig.Channels != currSig.Channels || prevSig.Step != currSig.Step)
            return (0f, 0f);

        var n = currSig.Length;
        var c = currSig.Channels;
        var ms = Math.Min(prevSig.MaxS, currSig.MaxS);
        var nfft = Math.Max(prevSig.Nfft, currSig.Nfft);
        if (prevSig.Nfft != nfft || currSig.Nfft != nfft)
            return (0f, 0f);

        var ccRe = ArrayPool<float>.Shared.Rent(nfft);
        var ccIm = ArrayPool<float>.Shared.Rent(nfft);
        try
        {
            Array.Clear(ccRe, 0, nfft);
            Array.Clear(ccIm, 0, nfft);

            // Sum F(prev) * conj(F(curr)) across all C channels -> single inverse FFT
            for (var ch = 0; ch < c; ch++)
            {
                var off = ch * nfft;
                var pRe = prevSig.FftReal;
                var pIm = prevSig.FftImag;
                var qRe = currSig.FftReal;
                var qIm = currSig.FftImag;
                for (var k = 0; k < nfft; k++)
                {
                    var pr = pRe[off + k];
                    var pi = pIm[off + k];
                    var qr = qRe[off + k];
                    var qi = qIm[off + k];
                    ccRe[k] += pr * qr + pi * qi;
                    ccIm[k] += pi * qr - pr * qi;
                }
            }

            FftInPlace(ccRe, ccIm, nfft, inverse: true);
            return SolveNcc(ccRe, prevSig.S1, prevSig.S2, currSig.S1, currSig.S2, n, c, currSig.Step, ms, nfft);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(ccRe);
            ArrayPool<float>.Shared.Return(ccIm);
        }
    }

    public static ScrollFrameSig BuildSig(MaaBgrFrame bgr, int maxDy = 360)
    {
        ArgumentNullException.ThrowIfNull(bgr);
        if (bgr.Channels < 3)
            throw new ArgumentException($"BuildSig requires at least 3 channels, got {bgr.Channels}.", nameof(bgr));
        if (bgr.Width < 10)
            throw new ArgumentOutOfRangeException(nameof(bgr), bgr.Width, "BuildSig requires frame Width >= 10.");
        if (bgr.Height < 100)
            throw new ArgumentOutOfRangeException(nameof(bgr), bgr.Height, "BuildSig requires frame Height >= 100.");

        maxDy = Math.Max(1, maxDy);
        return BuildSig(bgr, maxDy, ExtractStaticSample(bgr));
    }

    private static ScrollFrameSig BuildSig(MaaBgrFrame bgr, int maxDy, byte[] staticSample)
    {
        maxDy = Math.Max(1, maxDy);
        var (proj, c, n, step) = ExtractProjCl(bgr);
        var ms = Math.Min(Math.Max(1, n - 20), (maxDy + step - 1) / step);
        var nfft = NextPow2(n + ms);

        var (s1, s2) = ComputeCumsum12(proj, c, n);
        var fftReal = new float[c * nfft];
        var fftImag = new float[c * nfft];

        for (var ch = 0; ch < c; ch++)
        {
            var dstOff = ch * nfft;
            Array.Copy(proj, ch * n, fftReal, dstOff, n);
            FftInPlace(fftReal.AsSpan(dstOff, nfft), fftImag.AsSpan(dstOff, nfft), nfft, inverse: false);
        }

        return new ScrollFrameSig(n, c, step, ms, nfft, fftReal, fftImag, s1, s2, staticSample);
    }

    private static (float[] Proj, int Channels, int Length, int Step) ExtractProjCl(MaaBgrFrame bgr)
    {
        var data = bgr.Data;
        var stride = bgr.Stride;
        var bpp = bgr.Channels;

        if (bgr.IsStandard720pBgr)
        {
            const int c = 6;
            const int n = (ViewY1 - ViewY0) / YStep; // 270
            var proj = new float[c * n];
            for (var yi = 0; yi < n; yi++)
            {
                var rowOff = (ViewY0 + yi * YStep) * stride;
                for (var ci = 0; ci < c; ci++)
                {
                    var x = 120 + ci * 140;
                    proj[ci * n + yi] = data[rowOff + x * 3 + 1];
                }
            }
            return (proj, c, n, YStep);
        }

        var h = bgr.Height;
        var w = bgr.Width;
        var y0 = (int)(h * 0.236);
        var y1 = (int)(h * 0.986);
        var x0 = (int)(w * 0.09);
        var x1 = (int)(w * 0.70);
        var step = (y1 - y0) >= 240 ? 2 : 1;
        var xStep = Math.Max(1, (x1 - x0) / 6);

        var cols = new List<int>(8);
        for (var x = x0; x < x1; x += xStep)
            cols.Add(x);
        if (cols.Count == 0)
            cols.Add(Math.Clamp(w / 2, 0, w - 1));

        var len = Math.Max(1, (y1 - y0 + step - 1) / step);
        var cCount = cols.Count;
        var fallbackProj = new float[cCount * len];
        for (var yi = 0; yi < len; yi++)
        {
            var y = Math.Min(h - 1, y0 + yi * step);
            var rowOff = y * stride;
            for (var ci = 0; ci < cCount; ci++)
                fallbackProj[ci * len + yi] = data[rowOff + cols[ci] * bpp + 1];
        }
        return (fallbackProj, cCount, len, step);
    }

    private static (double[] S1, double[] S2) ComputeCumsum12(float[] proj, int c, int n)
    {
        var s1 = new double[n + 1];
        var s2 = new double[n + 1];
        double acc1 = 0.0;
        double acc2 = 0.0;
        for (var i = 0; i < n; i++)
        {
            double colSum = 0.0;
            double colSq = 0.0;
            for (var ch = 0; ch < c; ch++)
            {
                double v = proj[ch * n + i];
                colSum += v;
                colSq += v * v;
            }
            acc1 += colSum;
            acc2 += colSq;
            s1[i + 1] = acc1;
            s2[i + 1] = acc2;
        }
        return (s1, s2);
    }

    private static (float Dy, float Corr) SolveNcc(
        float[] ccFull,
        double[] p1,
        double[] p2,
        double[] q1,
        double[] q2,
        int n,
        int c,
        int step,
        int ms,
        int nfft)
    {
        var count = 2 * ms + 1;
        var ncc = ArrayPool<double>.Shared.Rent(count);
        try
        {
            var anyValid = false;
            var bestIdx = 0;
            var bestVal = double.NegativeInfinity;

            for (var idx = 0; idx < count; idx++)
            {
                var shift = -ms + idx;
                var sPos = shift > 0 ? shift : 0;
                var sNeg = shift < 0 ? -shift : 0;
                var ov = n - Math.Abs(shift);
                var nEl = ov * (double)c;
                if (nEl <= 0.0)
                {
                    ncc[idx] = 0.0;
                    continue;
                }

                var sp1 = p1[n - sNeg] - p1[sPos];
                var sp2 = p2[n - sNeg] - p2[sPos];
                var sq1 = q1[n - sPos] - q1[sNeg];
                var sq2 = q2[n - sPos] - q2[sNeg];
                var vp = sp2 - (sp1 * sp1) / nEl;
                var vq = sq2 - (sq1 * sq1) / nEl;

                double val;
                if (vp > nEl && vq > nEl)
                {
                    anyValid = true;
                    var fftIdx = ((shift % nfft) + nfft) % nfft;
                    val = (ccFull[fftIdx] - (sp1 * sq1) / nEl) / Math.Sqrt(vp * vq);
                }
                else
                {
                    val = 0.0;
                }

                ncc[idx] = val;
                if (val > bestVal)
                {
                    bestVal = val;
                    bestIdx = idx;
                }
            }

            if (!anyValid)
                return (0f, 0f);

            double bs = -ms + bestIdx;
            var bc = bestVal;
            if (bestIdx > 0 && bestIdx < count - 1)
            {
                var y0 = ncc[bestIdx - 1];
                var y1 = ncc[bestIdx];
                var y2 = ncc[bestIdx + 1];
                var dn = y0 - 2.0 * y1 + y2;
                if (Math.Abs(dn) > 1e-9)
                {
                    var delta = 0.5 * (y0 - y2) / dn;
                    if (Math.Abs(delta) < 1.0)
                        bs += delta;
                }
            }

            return ((float)(bs * step), (float)Math.Clamp(bc, -1.0, 1.0));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(ncc);
        }
    }

    private static void FftInPlace(Span<float> re, Span<float> im, int n, bool inverse)
    {
        var plan = GetFftPlan(n);
        var rev = plan.BitReverse;
        for (var i = 0; i < n; i++)
        {
            var j = rev[i];
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        var cos = plan.Cos;
        var sin = plan.Sin;
        var sign = inverse ? -1.0f : 1.0f;

        for (var len = 2; len <= n; len <<= 1)
        {
            var half = len >> 1;
            var step = n / len;
            for (var start = 0; start < n; start += len)
            {
                for (var k = 0; k < half; k++)
                {
                    var twIdx = k * step;
                    var wr = cos[twIdx];
                    var wi = sign * sin[twIdx];
                    var even = start + k;
                    var odd = even + half;

                    var tr = wr * re[odd] - wi * im[odd];
                    var ti = wr * im[odd] + wi * re[odd];
                    re[odd] = re[even] - tr;
                    im[odd] = im[even] - ti;
                    re[even] += tr;
                    im[even] += ti;
                }
            }
        }

        if (inverse)
        {
            var invN = 1.0f / n;
            for (var i = 0; i < n; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
    }

    internal static byte[] ExtractStaticSample(MaaBgrFrame bgr)
    {
        var data = bgr.Data;
        var stride = bgr.Stride;
        var ch = bgr.Channels;
        if (bgr.IsStandard720pBgr)
        {
            const int rows = 33; // 180..692 step 16
            const int cols = 24; // 120..856 step 32
            var buf = new byte[rows * cols];
            var idx = 0;
            for (var y = 180; y < 700; y += 16)
            {
                var rowOff = y * stride;
                for (var x = 120; x < 880; x += 32)
                    buf[idx++] = data[rowOff + x * 3 + 1];
            }
            return buf;
        }

        var h = bgr.Height;
        var w = bgr.Width;
        var y0 = (int)(h * 0.25);
        var y1 = (int)(h * 0.97);
        var x0 = (int)(w * 0.10);
        var x1 = (int)(w * 0.70);
        var ys = Math.Max(1, (y1 - y0) / 32);
        var xs = Math.Max(1, (x1 - x0) / 24);
        var list = new List<byte>(32 * 24);
        for (var y = y0; y < y1; y += ys)
        {
            var rowOff = y * stride;
            for (var x = x0; x < x1; x += xs)
                list.Add(data[rowOff + x * ch + 1]);
        }
        return [.. list];
    }

    internal static bool HasTexture(byte[] sample)
    {
        if (sample.Length == 0)
            return false;
        byte mn = 255;
        byte mx = 0;
        foreach (var v in sample)
        {
            if (v < mn) mn = v;
            if (v > mx) mx = v;
        }
        return (mx - mn) >= 4;
    }

    internal static float ComputeStaticDiff(byte[] prev, byte[] curr)
    {
        var len = Math.Min(prev.Length, curr.Length);
        if (len == 0)
            return 0f;
        long sum = 0;
        for (var i = 0; i < len; i++)
            sum += Math.Abs(prev[i] - curr[i]);
        return sum / (float)len;
    }

    /// <summary>
    /// Zero-mean L2-normalized 8x8x3 inner avatar feature vector (192 floats)
    /// for cross-frame tracking &amp; boundary deduplication.
    /// </summary>
    public static float[] ExtractAvatarFingerprint(MaaBgrFrame bgr, MaaRect avatarRoi)
    {
        var feat = new float[192];
        if (bgr is null || bgr.Channels < 3)
            return feat;

        var x = avatarRoi.X;
        var y = avatarRoi.Y;
        var w = avatarRoi.Width;
        var h = avatarRoi.Height;
        var padX = Math.Min(8, w / 6);

        var y0 = Math.Max(0, y + Math.Max(4, (h - 88) / 2));
        var y1 = Math.Min(bgr.Height, y + Math.Min(h - 4, (h + 88) / 2));
        var x0 = Math.Max(0, x + padX);
        var x1 = Math.Min(bgr.Width, x + w - padX);
        var ph = y1 - y0;
        var pw = x1 - x0;
        if (ph < 8 || pw < 8)
            return feat;

        var bh = ph / 8;
        var bw = pw / 8;
        var blockArea = (float)(bh * bw);
        var data = bgr.Data;
        var stride = bgr.Stride;
        var ch = bgr.Channels;
        double totalMean = 0.0;

        for (var gy = 0; gy < 8; gy++)
        {
            var by0 = y0 + gy * bh;
            for (var gx = 0; gx < 8; gx++)
            {
                var bx0 = x0 + gx * bw;
                float sb = 0f, sg = 0f, sr = 0f;
                for (var py = 0; py < bh; py++)
                {
                    var rowOff = (by0 + py) * stride + bx0 * ch;
                    for (var px = 0; px < bw; px++)
                    {
                        var off = rowOff + px * ch;
                        sb += data[off];
                        sg += data[off + 1];
                        sr += data[off + 2];
                    }
                }

                var fIdx = (gy * 8 + gx) * 3;
                feat[fIdx] = sb / blockArea;
                feat[fIdx + 1] = sg / blockArea;
                feat[fIdx + 2] = sr / blockArea;
                totalMean += feat[fIdx] + feat[fIdx + 1] + feat[fIdx + 2];
            }
        }

        var mean = (float)(totalMean / 192.0);
        double normSq = 0.0;
        for (var i = 0; i < 192; i++)
        {
            feat[i] -= mean;
            normSq += feat[i] * feat[i];
        }

        var norm = MathF.Sqrt((float)normSq);
        if (norm > 1e-6f)
        {
            var inv = 1.0f / norm;
            for (var i = 0; i < 192; i++)
                feat[i] *= inv;
        }
        return feat;
    }

    public static float DotFingerprint(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        => AvatarIdentifierV2.DotSimd(a, b);
}

public sealed record ScrollIngestResult(
    int FrameIndex,
    float DyPx,
    float Corr,
    double DtMs,
    bool StaticSkipped,
    IReadOnlyList<SupportCandidateCard> NewCards,
    int TrackedCount,
    int TotalUniqueCards,
    bool NeedsFallback,
    string? FallbackReason,
    string? FrameFallbackReason,
    bool ShouldBrake,
    SupportCandidateCard? BrakeCard,
    MaaRect? BrakeBox,
    (int X, int Y)? BrakeCenter);

public sealed record ScrollStreamSummary(
    int Frames,
    int StaticSkipped,
    int ScanCalls,
    int UniqueCards,
    int DuplicateScans,
    double DuplicateRate,
    bool NeedsFallback,
    string? FallbackReason,
    int FallbackCount);

/// <summary>
/// Track scrolling support cards, scan each once near peak center, brake early when a target
/// matches, and fail-closed on tracking anomalies (low correlation, frame gap, jump).
/// </summary>
public sealed class ScrollStreamCollector
{
    private sealed class CardTrack(
        int trackId,
        float yc,
        float yWorld,
        float[] fp,
        float bestCenterDist,
        int lastSeen)
    {
        public int TrackId { get; } = trackId;
        public float Yc { get; set; } = yc;
        public float YWorld { get; set; } = yWorld;
        public float[] Fp { get; set; } = fp;
        public float BestCenterDist { get; set; } = bestCenterDist;
        public int LastSeen { get; set; } = lastSeen;
        public bool Scanned { get; set; }
        public int Attempts { get; set; }
        public SupportCandidateCard? Card { get; set; }
    }

    private readonly float _maxDyPx;
    private readonly float _minCorr;
    private readonly double _maxDtMs;
    private readonly float _staticDyPx;
    private readonly float _staticDiffThr;
    private readonly float _centerY;
    private readonly float _yMatchTol;
    private readonly float _avatarSimThr;
    private readonly float _reentrySimThr;
    private readonly float _reentryWorldTol;
    private readonly int _maxScanAttempts;
    private readonly Func<MaaBgrFrame, List<FastLocatedSupportRow>> _rowLocator;

    private int _frameIdx;
    private SupportScrollStream.ScrollFrameSig? _prevSig;
    private double? _prevTsMs;
    private float _scrollY;
    private readonly List<CardTrack> _tracks = [];
    private int _nextId;
    private int _scanCalls;
    private int _staticSkipped;
    private readonly List<SupportCandidateCard> _cards = [];
    private readonly List<(int FrameIdx, string Reason)> _fallbackReasons = [];

    public IReadOnlyList<SupportCandidateCard> Cards => _cards;
    public bool NeedsFallback { get; private set; }
    public string? FallbackReason { get; private set; }
    public float ScrollY => _scrollY;

    public ScrollStreamCollector(
        float maxDyPx = 320.0f,
        float minCorr = 0.75f,
        double maxDtMs = 180.0,
        float staticDyPx = 2.0f,
        float staticDiffThr = 1.2f,
        float centerY = SupportScrollStream.CenterY,
        float yMatchTol = 42.0f,
        float avatarSimThr = 0.70f,
        float reentrySimThr = 0.88f,
        float reentryWorldTol = 55.0f,
        int maxScanAttempts = 3,
        Func<MaaBgrFrame, List<FastLocatedSupportRow>>? rowLocator = null)
    {
        _maxDyPx = maxDyPx;
        _minCorr = minCorr;
        _maxDtMs = maxDtMs;
        _staticDyPx = staticDyPx;
        _staticDiffThr = staticDiffThr;
        _centerY = centerY;
        _yMatchTol = yMatchTol;
        _avatarSimThr = avatarSimThr;
        _reentrySimThr = reentrySimThr;
        _reentryWorldTol = reentryWorldTol;
        _maxScanAttempts = maxScanAttempts;
        _rowLocator = rowLocator ?? SelectSupportAction.LocateCardRowsFast;
    }

    public void Reset()
    {
        _frameIdx = 0;
        _prevSig = null;
        _prevTsMs = null;
        _scrollY = 0f;
        _tracks.Clear();
        _nextId = 0;
        _scanCalls = 0;
        _staticSkipped = 0;
        _cards.Clear();
        NeedsFallback = false;
        FallbackReason = null;
        _fallbackReasons.Clear();
    }

    private string TriggerFallback(int fi, string reason)
    {
        NeedsFallback = true;
        FallbackReason ??= reason;
        _fallbackReasons.Add((fi, reason));
        return reason;
    }

    private CardTrack? MatchTrack(float yc, float yWorld, float dy, float[] fp, int fi, HashSet<int> used)
    {
        CardTrack? best = null;
        var bestScore = float.NegativeInfinity;
        foreach (var tr in _tracks)
        {
            if (used.Contains(tr.TrackId) || (fi - tr.LastSeen) > 3)
                continue;
            var yErr = MathF.Abs(yc - (tr.Yc - dy));
            if (yErr <= _yMatchTol)
            {
                var sim = SupportScrollStream.DotFingerprint(fp, tr.Fp);
                var score = sim - yErr * 0.01f;
                if (sim >= _avatarSimThr && score > bestScore)
                {
                    bestScore = score;
                    best = tr;
                }
            }
        }
        if (best is not null)
            return best;

        foreach (var tr in _tracks)
        {
            if (used.Contains(tr.TrackId))
                continue;
            if (MathF.Abs(yWorld - tr.YWorld) <= _reentryWorldTol &&
                SupportScrollStream.DotFingerprint(fp, tr.Fp) >= _reentrySimThr)
            {
                return tr;
            }
        }
        return null;
    }

    public ScrollIngestResult Ingest(
        MaaBgrFrame bgr,
        double tsMs,
        Func<MaaBgrFrame, FastLocatedSupportRow, SupportCandidateCard?>? scanFn = null,
        Func<SupportCandidateCard, bool>? brakePredicate = null)
    {
        ArgumentNullException.ThrowIfNull(bgr);

        var fi = _frameIdx++;
        var dy = 0f;
        var corr = 1f;
        var dtMs = 0.0;
        var staticFast = false;
        string? frameFb = null;
        var maxDyCap = Math.Max(360, (int)_maxDyPx + 40);

        if (_prevSig is not null && _prevTsMs.HasValue)
        {
            dtMs = tsMs - _prevTsMs.Value;
            (dy, corr) = SupportScrollStream.EstimateScrollDy(_prevSig, bgr, out var nextSig, out var staticDiff, maxDyCap, _staticDiffThr);
            _prevSig = nextSig;
            _prevTsMs = tsMs;

            if (staticDiff < _staticDiffThr && corr >= 0.99f)
                staticFast = true;

            if (corr < _minCorr)
            {
                frameFb = TriggerFallback(fi, $"low_corr:{corr:F3}<{_minCorr:F3}");
                return new ScrollIngestResult(fi, dy, corr, dtMs, false, [], 0, _cards.Count, NeedsFallback, FallbackReason, frameFb, false, null, null, null);
            }
            if (dtMs > _maxDtMs)
                frameFb = TriggerFallback(fi, $"dt_exceeded:{dtMs:F1}ms>{_maxDtMs:F1}ms");
            if (MathF.Abs(dy) > _maxDyPx)
                frameFb = TriggerFallback(fi, $"dy_exceeded:{MathF.Abs(dy):F1}px>{_maxDyPx:F1}px");

            _scrollY += dy;
        }
        else
        {
            _prevSig = SupportScrollStream.BuildSig(bgr, maxDyCap);
            _prevTsMs = tsMs;
        }

        if (fi > 0 && staticFast && MathF.Abs(dy) < _staticDyPx)
        {
            var anyPending = false;
            foreach (var t in _tracks)
            {
                if (!t.Scanned && t.Attempts < _maxScanAttempts && (fi - t.LastSeen) <= 2)
                {
                    anyPending = true;
                    break;
                }
            }
            if (!anyPending)
            {
                _staticSkipped++;
                return new ScrollIngestResult(fi, 0f, 1f, dtMs, true, [], 0, _cards.Count, NeedsFallback, FallbackReason, frameFb, false, null, null, null);
            }
        }

        var rows = _rowLocator(bgr);
        var used = new HashSet<int>();
        var newCards = new List<SupportCandidateCard>();
        var shouldBrake = false;
        SupportCandidateCard? brakeCard = null;
        MaaRect? brakeBox = null;
        (int X, int Y)? brakeCenter = null;

        foreach (var row in rows)
        {
            var yc = 0.5f * (row.BandY0 + row.BandY1);
            var yWorld = yc + _scrollY;
            var distNow = MathF.Abs(yc - _centerY);
            var fp = SupportScrollStream.ExtractAvatarFingerprint(bgr, row.AvatarRoi);

            var tr = MatchTrack(yc, yWorld, dy, fp, fi, used);
            if (tr is null)
            {
                tr = new CardTrack(_nextId++, yc, yWorld, fp, distNow, fi);
                _tracks.Add(tr);
            }
            else
            {
                tr.Yc = yc;
                tr.YWorld = yWorld;
                tr.LastSeen = fi;
                if (distNow <= tr.BestCenterDist + 8.0f)
                {
                    tr.Fp = fp;
                    tr.BestCenterDist = MathF.Min(tr.BestCenterDist, distNow);
                }
            }

            used.Add(tr.TrackId);
            if (!tr.Scanned && tr.Attempts < _maxScanAttempts)
            {
                var ycNext = yc - dy;
                if (fi == 0 ||
                    MathF.Abs(dy) < _staticDyPx ||
                    distNow <= MathF.Abs(ycNext - _centerY) ||
                    distNow <= 20.0f ||
                    (dy > 0f && ycNext < 245.0f) ||
                    (dy < 0f && ycNext > 635.0f))
                {
                    _scanCalls++;
                    tr.Attempts++;
                    var card = scanFn?.Invoke(bgr, row);
                    if (card is not null)
                    {
                        card.Box = row.ClickBox;
                        card.BandY0 = row.BandY0;
                        card.BandY1 = row.BandY1;
                        tr.Scanned = true;
                        tr.Card = card;
                        _cards.Add(card);
                        newCards.Add(card);
                    }
                }
            }

            if (tr.Scanned && tr.Card is not null && brakePredicate is not null && brakePredicate(tr.Card))
            {
                tr.Card.Box = row.ClickBox;
                tr.Card.BandY0 = row.BandY0;
                tr.Card.BandY1 = row.BandY1;
                shouldBrake = true;
                brakeCard = tr.Card;
                brakeBox = row.ClickBox;
                brakeCenter = (row.ClickBox.X + row.ClickBox.Width / 2, row.ClickBox.Y + row.ClickBox.Height / 2);
                break;
            }
        }

        return new ScrollIngestResult(
            fi, dy, corr, dtMs, false, newCards, rows.Count, _cards.Count,
            NeedsFallback, FallbackReason, frameFb, shouldBrake, brakeCard, brakeBox, brakeCenter);
    }

    public ScrollStreamSummary GetSummary()
    {
        var uniq = _cards.Count;
        var dup = Math.Max(0, _scanCalls - uniq);
        return new ScrollStreamSummary(
            Frames: _frameIdx,
            StaticSkipped: _staticSkipped,
            ScanCalls: _scanCalls,
            UniqueCards: uniq,
            DuplicateScans: dup,
            DuplicateRate: Math.Round(dup / (double)Math.Max(1, _scanCalls), 4),
            NeedsFallback: NeedsFallback,
            FallbackReason: FallbackReason,
            FallbackCount: _fallbackReasons.Count);
    }
}
