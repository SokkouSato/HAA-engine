using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Actions;

public sealed record FastLocatedSupportRow(
    int BandY0,
    int BandY1,
    MaaRect LvBox,
    MaaRect HpBox,
    MaaRect AtkBox,
    MaaRect ClickBox,
    MaaRect AvatarRoi,
    MaaRect ArRoi);

/// <summary>
/// Wave 3B native parity for Python SelectSupport (src/agent/custom/action/select_support.py),
/// support_fast_scan.py, and support_replay.py.
/// Performs 12-attribute tab zigzag/page scanning with scroll-offset &amp; page-index tracking,
/// AvatarIdentifierV2 + TinyOCR/UtilsOCR stat extraction, SupportRuleEngine filtering &amp; scoring,
/// exact return-to-candidate verification before clicking, optional sanitized support_replay.v1
/// JSONL recording when HAA_REPLAY_DUMP is set, and NativeTimeoutGuard enforcement.
/// </summary>
public sealed class SelectSupportAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "SelectSupport";
    public string Name => HandlerName;

    public const int FastScanPages = 3;
    public const int MaxScanPages = 10;
    public const int ElementTabY = 131;
    public const string ReplayEnvVar = "HAA_REPLAY_DUMP";

    public static readonly MaaRect SupportListOcrRoi = new(40, 165, 960, 545);
    public static readonly MaaRect SupportRankRoi = new(40, 165, 110, 545);
    public static readonly MaaRect ActiveTabLabelRoi = new(10, 90, 95, 75);
    public static readonly MaaRect ActiveTabBottomRoi = new(10, 125, 95, 38);
    public static readonly MaaRect InfoToggleRoi = new(913, 94, 362, 65);
    public static readonly MaaRect InfoToggleButtonRoi = new(915, 98, 102, 58);
    public static readonly MaaRect LoadingRoi = new(1140, 680, 140, 40);
    public static readonly MaaRect QuestTitleRoi = new(920, 40, 355, 70);
    public static readonly MaaRect SupportTabBarRoi = new(110, 93, 799, 72);
    public static readonly MaaRect SwipeListBox = new(45, 190, 400, 530);
    public const int SupportButtonCenterX = 1195;
    private const int ScrollStreamMaxDy = 520;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunTaskTargets: ["Global.GoBackToHomePage"],
        DirectRecognitionHandlers: ["TraverseMatch", "GroupAvatarInfo"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    // 1280x720 top 12 attribute tab icon centers (Y = 131)
    public static readonly IReadOnlyDictionary<string, int> ElementTabX =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = 145,
            ["god"] = 145,
            ["fire"] = 212,
            ["water"] = 278,
            ["wood"] = 344,
            ["light"] = 410,
            ["dark"] = 477,
            ["evil"] = 543,
            ["hero"] = 608,
            ["world"] = 676,
            ["all"] = 742,
            ["zero"] = 808,
            ["infinity"] = 874
        };

    private static readonly string[] MetricKeys =
        ["Level", "Skill", "S.A.Lv", "ATK", "HP", "SLevel", "SSkill", "SATK", "SHP"];

    private static readonly string[] SeedKeys = ["SLevel", "SSkill", "SATK", "SHP"];

    private static readonly object ReplayLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _workspaceRoot;
    private readonly string? _assetsDirectory;
    private readonly NativeSessionStore _sessions;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Func<AvatarIndexV2?> _avatarIndexProvider;
    private readonly Func<TraverseMetadataCatalog> _metadataProvider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<int, int, int>? _randomInt;
    private readonly string? _replayDumpPathOverride;
    private readonly Action<string>? _log;

    public SelectSupportAction(
        string workspaceRoot,
        NativeSessionStore sessions,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<AvatarIndexV2?>? avatarIndexProvider = null,
        Func<TraverseMetadataCatalog>? metadataProvider = null,
        Func<DateTimeOffset>? clock = null,
        Func<int, int, int>? randomInt = null,
        string? replayDumpPathOverride = null,
        Action<string>? log = null,
        string? assetsDirectory = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _workspaceRoot = workspaceRoot ?? "";
        _assetsDirectory = assetsDirectory;
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard(clock);
        _avatarIndexProvider = avatarIndexProvider ?? (() => null);
        _metadataProvider = metadataProvider ?? (() => TraverseMetadataCatalog.Empty);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _randomInt = randomInt;
        _replayDumpPathOverride = replayDumpPathOverride;
        _log = log;
    }

    public static string? NormalizeSupportTab(string? rawElement)
        => SupportRuleVocabulary.NormalizeTabKey(rawElement);

    public static bool IfBottom(IReadOnlyList<string> lastFingerprint, IReadOnlyList<string> currentFingerprint)
    {
        if (currentFingerprint.Count == 0)
            return false;
        if (lastFingerprint.Count == 0)
            return true;
        foreach (var cur in currentFingerprint)
        {
            foreach (var las in lastFingerprint)
            {
                if (string.Equals(cur, las, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    public static bool IsEmptyArSlot(MaaBgrFrame? frame, int bandY0, int bandY1)
    {
        if (frame is null || frame.Channels < 3 || frame.Width <= 706)
            return false;

        var y0 = Math.Clamp(bandY0 + 16, 0, Math.Max(0, frame.Height - 4));
        var y1 = Math.Clamp(bandY1 - 16, Math.Min(frame.Height, y0 + 4), frame.Height);
        if (y1 <= y0)
            return false;

        double sum = 0.0;
        double sumSq = 0.0;
        var count = 0;
        Span<int> chromaHist = stackalloc int[256];
        var pIdx = 0;
        double chromaSum = 0.0;
        double chromaSumSq = 0.0;

        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        for (var y = y0; y < y1; y++)
        {
            var row = y * stride;
            for (var x = 620; x < 706; x++)
            {
                var off = row + x * ch;
                int b = data[off], g = data[off + 1], r = data[off + 2];
                sum += b + g + r;
                sumSq += b * b + g * g + r * r;
                count += 3;
                var mx = Math.Max(b, Math.Max(g, r));
                var mn = Math.Min(b, Math.Min(g, r));
                var c = mx - mn;
                chromaHist[c]++;
                pIdx++;
                chromaSum += c;
                chromaSumSq += c * c;
            }
        }

        if (count == 0 || pIdx == 0)
            return false;

        var mean = sum / count;
        var std = Math.Sqrt(Math.Max(0.0, sumSq / count - mean * mean));
        if (std < 18.0)
            return true;

        var targetRank = Math.Min(pIdx - 1, (int)(0.9 * (pIdx - 1)));
        var seen = 0;
        var p90 = 255;
        for (var v = 0; v < 256; v++)
        {
            seen += chromaHist[v];
            if (seen > targetRank)
            {
                p90 = v;
                break;
            }
        }
        if (p90 < 12)
            return true;

        var cMean = chromaSum / pIdx;
        var cStd = Math.Sqrt(Math.Max(0.0, chromaSumSq / pIdx - cMean * cMean));
        return mean < 75.0 && cStd < 10.0;
    }

    /// <summary>
    /// Pure C# zero-det support row locator mirroring support_fast_scan.locate_card_rows_fast
    /// for 1280x720 support list pages.
    /// </summary>
    public static List<FastLocatedSupportRow> LocateCardRowsFast(MaaBgrFrame? frame)
    {
        var rows = new List<FastLocatedSupportRow>();
        if (frame is null || !frame.IsStandard720pBgr)
            return rows;

        const int listY0 = 165;
        const int listY1 = 715;
        const int lblX0 = 732;
        const int lblX1 = 812;
        const int valX0 = 812;
        const int valX1 = 887;
        const int nRows = listY1 - listY0;

        var data = frame.Data;
        var stride = frame.Stride;
        var lblProf = new int[nRows];
        var valProf = new int[nRows];
        var isDiv = new bool[nRows];
        var bg1d = new int[nRows];
        var sampleCols = new List<int>(40);

        var peak = 0;
        for (var ry = 0; ry < nRows; ry++)
        {
            var y = listY0 + ry;
            var rowOff = y * stride;
            sampleCols.Clear();
            for (var x = lblX0; x < valX1; x += 4)
                sampleCols.Add(data[rowOff + x * 3 + 1]);
            sampleCols.Sort();
            var bg = sampleCols[sampleCols.Count / 4];
            bg1d[ry] = bg;

            var maxLbl = 0;
            var maxVal = 0;
            var divHits = 0;
            var valCount = 0;
            for (var x = lblX0; x < valX1; x += 2)
            {
                var d = Math.Abs(data[rowOff + x * 3 + 1] - bg);
                if (x < lblX1)
                {
                    if (d > maxLbl) maxLbl = d;
                }
                else
                {
                    valCount++;
                    if (d > 25) divHits++;
                    if (d > maxVal) maxVal = d;
                }
            }
            lblProf[ry] = maxLbl;
            var divRow = divHits >= (valCount * 3 / 4);
            isDiv[ry] = divRow;
            var vp = divRow ? 0 : maxVal;
            valProf[ry] = vp;
            if (vp > peak) peak = vp;
        }

        if (peak < 45)
            return rows;

        var thr = Math.Max(40.0, 0.28 * peak);
        var runs = new List<(int A, int B)>();
        var inRun = false;
        var runStart = 0;
        var lastHit = -10;
        for (var ry = 0; ry < nRows; ry++)
        {
            if (valProf[ry] >= thr)
            {
                if (!inRun)
                {
                    runStart = ry;
                    inRun = true;
                }
                else if (ry - lastHit > 3)
                {
                    var len = lastHit - runStart + 1;
                    if (len is >= 8 and <= 26)
                        runs.Add((runStart, lastHit + 1));
                    runStart = ry;
                }
                lastHit = ry;
            }
        }
        if (inRun)
        {
            var len = lastHit - runStart + 1;
            if (len is >= 8 and <= 26)
                runs.Add((runStart, lastHit + 1));
        }
        if (runs.Count == 0)
            return rows;

        var clusters = new List<List<(int A, int B)>> { new() { runs[0] } };
        for (var i = 1; i < runs.Count; i++)
        {
            var r = runs[i];
            var prev = clusters[^1][^1];
            if (0.5 * (r.A + r.B - prev.A - prev.B) <= 45.0)
                clusters[^1].Add(r);
            else
                clusters.Add([r]);
        }

        foreach (var cl in clusters)
        {
            if (cl.Count is not (3 or 4))
                continue;
            var cs = new double[cl.Count];
            for (var i = 0; i < cl.Count; i++)
                cs[i] = 0.5 * (cl[i].A + cl[i].B);
            var minStep = double.MaxValue;
            var maxStep = 0.0;
            for (var i = 0; i < cs.Length - 1; i++)
            {
                var st = cs[i + 1] - cs[i];
                if (st < minStep) minStep = st;
                if (st > maxStep) maxStep = st;
            }
            var span = cs[^1] - cs[0];
            var y0 = cl[0].A + listY0;
            var y1 = cl[^1].B + listY0;
            if (span < 70.0 || span > 115.0 || minStep < 22.0 || maxStep > 1.5 * minStep ||
                (cl.Count == 3 && span < 80.0) || y0 <= listY0 + 3 || y1 >= listY1 - 3)
            {
                continue;
            }

            var lblHits = 0;
            foreach (var (a, b) in cl)
            {
                var segMax = 0;
                for (var ry = a; ry < b; ry++)
                    if (lblProf[ry] > segMax) segMax = lblProf[ry];
                if (segMax >= thr * 0.85)
                    lblHits++;
            }
            var conf = lblHits / (double)cl.Count;
            var ctop = Math.Max(listY0, y0 - 12);
            var cbot = Math.Min(listY1, y1 + 12);
            if (conf < 0.5 || cbot - ctop < 100)
                continue;

            MaaRect MkBox((int A, int B) seg)
            {
                var t = seg.A;
                var b = seg.B;
                var sbg = bg1d[(t + b) / 2];
                while (t > seg.A - 3 && t > 0 && !isDiv[t - 1] && Math.Abs(bg1d[t - 1] - sbg) <= 25) t--;
                while (b < seg.B + 3 && b < nRows && !isDiv[b] && Math.Abs(bg1d[b] - sbg) <= 25) b++;
                var sy0 = Math.Max(ctop, t + listY0);
                var sy1 = Math.Min(cbot, b + listY0);
                return new MaaRect(valX0, sy0, valX1 - valX0, Math.Max(1, sy1 - sy0));
            }

            var lvBox = MkBox(cl[0]);
            var hpBox = MkBox(cl.Count == 4 ? cl[2] : cl[1]);
            var atkBox = MkBox(cl[^1]);
            rows.Add(new FastLocatedSupportRow(
                BandY0: ctop,
                BandY1: cbot,
                LvBox: lvBox,
                HpBox: hpBox,
                AtkBox: atkBox,
                ClickBox: ComputeSafeClickBox(ctop, cbot),
                AvatarRoi: new MaaRect(488, ctop, 104, cbot - ctop),
                ArRoi: new MaaRect(611, ctop, 104, cbot - ctop)));
            if (rows.Count >= 3)
                break;
        }

        return rows;
    }

    public static JsonObject? RecordSupportDecision(
        string? dumpPath,
        NormalizedSupportRule? rule,
        IReadOnlyList<SupportCandidateCard> candidates,
        SupportCandidateCard? selected,
        int pagesScanned,
        JsonObject? backendSummary = null,
        DateTimeOffset? nowUtc = null)
    {
        var path = (dumpPath ?? "").Trim();
        if (string.IsNullOrEmpty(path))
            return null;

        try
        {
            var sanitizedCandidates = new JsonArray();
            var pageSlotCounts = new Dictionary<int, int>();
            JsonObject? sanitizedSelected = null;

            (string Tab, int ScanPage)? curPageKey = null;
            var cumulativePage = 0;

            foreach (var card in candidates)
            {
                var key = (card.Tab ?? "", Math.Max(0, card.ScanPage));
                if (!curPageKey.HasValue)
                {
                    cumulativePage = key.Item2;
                    curPageKey = key;
                }
                else if (key != curPageKey.Value)
                {
                    if (string.Equals(key.Item1, curPageKey.Value.Tab, StringComparison.Ordinal) &&
                        key.Item2 > cumulativePage)
                    {
                        cumulativePage = key.Item2;
                    }
                    else
                    {
                        cumulativePage++;
                    }
                    curPageKey = key;
                }

                var pageIdx = cumulativePage;
                var slotIdx = pageSlotCounts.TryGetValue(pageIdx, out var sCnt) ? sCnt : 0;
                pageSlotCounts[pageIdx] = slotIdx + 1;

                var cleanCard = BuildSanitizedReplayCard(card, pageIdx, slotIdx);
                sanitizedCandidates.Add((JsonNode)cleanCard);
                if (ReferenceEquals(card, selected))
                    sanitizedSelected = cleanCard.DeepClone() as JsonObject;
            }

            if (selected is not null && sanitizedSelected is null)
                sanitizedSelected = BuildSanitizedReplayCard(selected, Math.Max(0, selected.ScanPage), Math.Max(0, selected.SlotIndex));

            var ts = Math.Round((nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() / 1000.0, 6);
            var entry = new JsonObject
            {
                ["schema_version"] = 1,
                ["ts"] = ts,
                ["pages_scanned"] = Math.Max(0, pagesScanned),
                ["rule"] = rule?.RawRuleJson is not null ? rule.RawRuleJson.DeepClone() : new JsonObject(),
                ["candidates"] = sanitizedCandidates,
                ["selected"] = sanitizedSelected,
                ["backend_summary"] = backendSummary is not null ? backendSummary.DeepClone() : new JsonObject()
            };

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var line = entry.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) + "\n";
            lock (ReplayLock)
            {
                File.AppendAllText(path, line, Utf8NoBom);
            }
            return entry;
        }
        catch
        {
            // Never interrupt live automation flow on replay dump I/O errors.
            return null;
        }
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        try
        {
            if (_timeoutGuard.CheckTimeout(param.NodeName))
            {
                SafeGoBackHome(context);
                return false;
            }

            var ok = RunImpl(context, param);
            if (!ok)
                SafeGoBackHome(context);
            return ok;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[SelectSupport] unhandled exception on {param.NodeName}: {ex.Message}");
            SafeGoBackHome(context);
            return false;
        }
        finally
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
        }
    }

    private bool RunImpl(IMaaActionContext context, MaaActionParam param)
    {
        var rawSupport = ResolveSupportConfig(param.CustomActionParam, out var loadFailed);
        if (loadFailed)
            return false;

        var metadata = _metadataProvider();
        var v2Rule = SupportRuleEngine.NormalizeSupportRule(rawSupport);
        if (v2Rule is not null)
            return RunV2Rule(context, param.NodeName, v2Rule, rawSupport, metadata);

        return RunLegacyV1(context, param.NodeName, rawSupport, metadata);
    }

    private JsonObject? ResolveSupportConfig(string? rawArg, out bool failed)
    {
        failed = false;
        if (string.IsNullOrWhiteSpace(rawArg))
            return new JsonObject();

        var trimmed = rawArg.Trim();
        try
        {
            var parsed = JsonNode.Parse(trimmed);
            if (parsed is JsonObject obj)
                return obj;
            if (parsed is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                trimmed = sv.GetValue<string>().Trim();
            else
                return new JsonObject();
        }
        catch
        {
            trimmed = trimmed.Trim('"').Trim();
        }

        if (string.IsNullOrEmpty(trimmed))
            return new JsonObject();

        var fileData = AutoCombatAction.FindCombatConfig(_workspaceRoot, trimmed, _assetsDirectory);
        if (fileData is null)
        {
            _log?.Invoke($"[SelectSupport] combat config not found: {trimmed}");
            failed = true;
            return null;
        }

        if (fileData["team"] is JsonObject teamObj && teamObj["SUPPORT"] is JsonObject supObj)
            return supObj;
        return new JsonObject();
    }

    private bool RunV2Rule(
        IMaaActionContext context,
        string nodeName,
        NormalizedSupportRule rule,
        JsonObject? rawSupport,
        TraverseMetadataCatalog metadata)
    {
        var preferredElement = InferPreferredElement(context, rawSupport, metadata);
        var tabs = PlanRuleTabs(rule, rawSupport, preferredElement, metadata);
        var (needsInfo1, needsInfo2, needsSeed) = SupportRuleEngine.RequiredInfoViews(rule);
        var targetChars = SupportRuleEngine.ExtractTargetCharacters(rule, metadata);
        var identifyChars = SupportRuleEngine.ExtractIdentificationCharacters(rule, metadata);
        var targetArNames = SupportRuleEngine.ResolveArFilterNames(rule, metadata);
        var maxPages = rule.MaxPagesPerTab;
        var matchLogic = rule.MatchLogic;

        var fastOverride = _sessions.Read(context.SessionKey, s => s.SelectSupportFast);
        if (fastOverride)
        {
            tabs = ["default"];
            maxPages = 1;
        }

        var allCandidates = new List<SupportCandidateCard>();
        var pagesScanned = 0;
        string? activeTab = null;
        var scrollDepth = 0;
        var verifiedMode = 0;
        MaaRect? toggleBox = null;

        var referencedFields = SupportRuleEngine.ExtractReferencedFields(rule);
        var needsFullOcr = referencedFields.Contains("Skill") || referencedFields.Contains("S.A.Lv") || referencedFields.Contains("is_friend");
        var needsElement = referencedFields.Contains("element");
        var relocView = needsInfo2 ? 2 : 1;
        var dualView = needsInfo1 && needsInfo2;
        var nonExhaustiveSort = rule.Sort.Mode is "first" or "none" || fastOverride;
        var earlyExitAllTabs = false;

        foreach (var tab in tabs)
        {
            if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                return false;

            if (!ClickSupportTab(context, metadata, tab))
            {
                _log?.Invoke($"[SelectSupport] legacy tab click failed: {tab}");
                continue;
            }
            activeTab = tab;

            // Scrollbar persists across tab switches: zigzag up if at bottom, down if at top
            var scanDown = scrollDepth == 0;
            bool? lastSwipeDir = null;
            var lastFingerprint = new List<string>();
            SupportScrollStream.ScrollFrameSig? prevTabSig = null;
            var scrollY = 0f;
            var seenTabCards = new List<(float YWorld, float[] AvatarFp, SupportCandidateCard Card)>();
            var pageIdx = 0;

            while (pageIdx < maxPages)
            {
                if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                    return false;

                PooledFrameLease currentLease = default;
                List<SupportCandidateCard> cards;
                List<string> curFp;
                var hitStaticBottom = false;

                try
                {
                    if (dualView)
                    {
                        if (!context.TryCaptureScreenPooled(out currentLease) || !IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                            break;

                        if (verifiedMode is not (1 or 2))
                        {
                            var (detMode, detBox) = DetectInfoViewOnFrame(context, currentLease.Frame);
                            if (detBox.HasValue) toggleBox = detBox;
                            if (detMode is 1 or 2)
                            {
                                verifiedMode = detMode;
                            }
                            else
                            {
                                currentLease.Dispose();
                                (verifiedMode, currentLease, detBox) = EnsureInfoViewWithFrame(context, 2);
                                if (detBox.HasValue) toggleBox = detBox;
                                if (!IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                                    break;
                            }
                        }

                        var firstMode = verifiedMode is 1 or 2 ? verifiedMode : 2;
                        if (firstMode == 2)
                        {
                            if (pageIdx > 0 && prevTabSig is not null && CheckStreamScrollStopOrAdvance(currentLease.Frame, ref prevTabSig, ref scrollY))
                            {
                                hitStaticBottom = true;
                                cards = [];
                                curFp = [];
                            }
                            else
                            {
                                (cards, curFp) = ScanLivePageCards(context, currentLease.Frame, needsSeed, needsFullOcr, null, tab, pageIdx * 3, allCandidates.Count);
                                if (pageIdx == 0 && curFp.Count == 0)
                                {
                                    currentLease.Dispose();
                                    WaitSupportReady(context, minDelayMs: 300, maxWaitMs: 3000);
                                    if (!context.TryCaptureScreenPooled(out currentLease) || !IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                                        break;
                                    (cards, curFp) = ScanLivePageCards(context, currentLease.Frame, needsSeed, needsFullOcr, null, tab, pageIdx * 3, allCandidates.Count);
                                }
                                if (cards.Count > 0)
                                {
                                    var (nextMode, info1Lease, detBox) = ToggleInfoViewWithFrame(context, 1, toggleBox);
                                    using (info1Lease)
                                    {
                                        if (detBox.HasValue) toggleBox = detBox;
                                        verifiedMode = nextMode;
                                        if (nextMode == 1 && IsRealImage(info1Lease.Frame) && info1Lease.Frame is not null)
                                        {
                                            var (info1Cards, _) = ScanInfo1Fields(context, info1Lease.Frame, tab, pageIdx * 3, 0, requireOcr: false, readLevel: false);
                                            MergeInfo1OntoInfo2(cards, info1Cards);
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            if (pageIdx > 0 && prevTabSig is not null && CheckStreamScrollStopOrAdvance(currentLease.Frame, ref prevTabSig, ref scrollY))
                            {
                                hitStaticBottom = true;
                                cards = [];
                                curFp = [];
                            }
                            else
                            {
                                var (info1Cards, info1Fp) = ScanInfo1Fields(context, currentLease.Frame, tab, pageIdx * 3, 0, requireOcr: false, readLevel: false);
                                if (pageIdx == 0 && info1Fp.Count == 0)
                                {
                                    currentLease.Dispose();
                                    WaitSupportReady(context, minDelayMs: 300, maxWaitMs: 3000);
                                    if (!context.TryCaptureScreenPooled(out currentLease) || !IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                                        break;
                                    (info1Cards, info1Fp) = ScanInfo1Fields(context, currentLease.Frame, tab, pageIdx * 3, 0, requireOcr: false, readLevel: false);
                                }
                                if (info1Cards.Count == 0)
                                {
                                    cards = [];
                                    curFp = [];
                                }
                                else
                                {
                                    currentLease.Dispose();
                                    var (nextMode, info2Lease, detBox) = ToggleInfoViewWithFrame(context, 2, toggleBox);
                                    if (detBox.HasValue) toggleBox = detBox;
                                    verifiedMode = nextMode;
                                    if (nextMode != 2 || !IsRealImage(info2Lease.Frame) || info2Lease.Frame is null)
                                    {
                                        info2Lease.Dispose();
                                        cards = [];
                                        curFp = [];
                                    }
                                    else
                                    {
                                        currentLease = info2Lease;
                                        (cards, curFp) = ScanLivePageCards(context, currentLease.Frame, needsSeed, needsFullOcr, null, tab, pageIdx * 3, allCandidates.Count);
                                        if (cards.Count > 0)
                                            MergeInfo1OntoInfo2(cards, info1Cards);
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        var targetView = needsInfo2 ? 2 : (needsInfo1 ? 1 : 0);
                        if (targetView is 1 or 2 && verifiedMode != targetView)
                        {
                            (verifiedMode, currentLease, var detBox) = EnsureInfoViewWithFrame(context, targetView);
                            if (detBox.HasValue) toggleBox = detBox;
                        }
                        else
                        {
                            context.TryCaptureScreenPooled(out currentLease);
                        }

                        if (!IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                            break;

                        if (pageIdx > 0 && prevTabSig is not null && CheckStreamScrollStopOrAdvance(currentLease.Frame, ref prevTabSig, ref scrollY))
                        {
                            hitStaticBottom = true;
                            cards = [];
                            curFp = [];
                        }
                        else if (needsInfo2)
                        {
                            (cards, curFp) = ScanLivePageCards(context, currentLease.Frame, needsSeed, needsFullOcr, null, tab, pageIdx * 3, allCandidates.Count);
                            if (pageIdx == 0 && curFp.Count == 0)
                            {
                                currentLease.Dispose();
                                WaitSupportReady(context, minDelayMs: 300, maxWaitMs: 3000);
                                (verifiedMode, currentLease, var detBox) = EnsureInfoViewWithFrame(context, 2);
                                if (detBox.HasValue) toggleBox = detBox;
                                if (!IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                                    break;
                                (cards, curFp) = ScanLivePageCards(context, currentLease.Frame, needsSeed, needsFullOcr, null, tab, pageIdx * 3, allCandidates.Count);
                            }
                        }
                        else
                        {
                            (cards, curFp) = ScanInfo1Fields(context, currentLease.Frame, tab, pageIdx * 3, allCandidates.Count, requireOcr: needsFullOcr, readLevel: true);
                            if (pageIdx == 0 && curFp.Count == 0)
                            {
                                currentLease.Dispose();
                                WaitSupportReady(context, minDelayMs: 300, maxWaitMs: 3000);
                                if (targetView == 1)
                                {
                                    (verifiedMode, currentLease, var detBox) = EnsureInfoViewWithFrame(context, 1);
                                    if (detBox.HasValue) toggleBox = detBox;
                                }
                                else
                                {
                                    context.TryCaptureScreenPooled(out currentLease);
                                }
                                if (!IsRealImage(currentLease.Frame) || currentLease.Frame is null)
                                    break;
                                (cards, curFp) = ScanInfo1Fields(context, currentLease.Frame, tab, pageIdx * 3, allCandidates.Count, requireOcr: needsFullOcr, readLevel: true);
                            }
                        }
                    }

                    if (hitStaticBottom || !IfBottom(lastFingerprint, curFp))
                    {
                        if (lastSwipeDir == true)
                            scrollDepth = Math.Max(0, scrollDepth - 1);
                        else if (lastSwipeDir == false)
                            scrollDepth = 0;
                        break;
                    }

                    if (prevTabSig is null && currentLease.Frame.IsStandard720pBgr && LocateCardRowsFast(currentLease.Frame).Count > 0)
                        prevTabSig = SupportScrollStream.BuildSig(currentLease.Frame, ScrollStreamMaxDy);

                    for (var ci = 0; ci < cards.Count; ci++)
                    {
                        var c = cards[ci];
                        c.Tab = tab;
                        c.ScanPage = scrollDepth;
                        c.SlotIndex = ci;
                        if (c.BandY1 <= c.BandY0 && Wave2ActionHelpers.IsPositiveRect(c.Box))
                        {
                            c.BandY0 = Math.Max(165, c.Box.Y - 22);
                            c.BandY1 = Math.Min(715, c.Box.Y + c.Box.Height + 15);
                        }
                    }

                    cards = DeduplicateScrolledCards(currentLease.Frame!, cards, scrollY, seenTabCards);

                    EnrichCardsWithCharacterAndAr(
                        context,
                        currentLease.Frame!,
                        cards,
                        targetChars,
                        targetArNames,
                        matchLogic,
                        metadata,
                        needsElement,
                        identifyChars);
                }
                finally
                {
                    currentLease.Dispose();
                }

                allCandidates.AddRange(cards);
                lastFingerprint = curFp;
                pageIdx++;
                pagesScanned++;

                if (nonExhaustiveSort)
                {
                    var probeSel = SupportRuleEngine.SelectBestByRule(allCandidates, rule, metadata);
                    if (probeSel.MatchedCount > 0 &&
                        (rule.FriendMode != "prefer_friend" || probeSel.Best?.IsFriend == true))
                    {
                        earlyExitAllTabs = true;
                        break;
                    }
                }

                if (pageIdx < maxPages)
                {
                    SwipeSupportList(context, down: scanDown, prevSig: prevTabSig);
                    lastSwipeDir = scanDown;
                    scrollDepth = scanDown ? scrollDepth + 1 : Math.Max(0, scrollDepth - 1);
                }
            }

            if (earlyExitAllTabs)
                break;
        }

        var selection = SupportRuleEngine.SelectBestByRule(allCandidates, rule, metadata);
        var replayPath = ResolveReplayDumpPath();
        var tabsArr = new JsonArray();
        foreach (var t in tabs) tabsArr.Add((JsonNode?)JsonValue.Create(t));

        if (selection.Best is null)
        {
            RecordSupportDecision(
                replayPath,
                rule,
                allCandidates,
                selected: null,
                pagesScanned,
                new JsonObject { ["fast"] = fastOverride, ["tabs"] = tabsArr },
                _clock());
            _log?.Invoke($"[SelectSupport] failed: {selection.Reason}");
            return false;
        }

        var best = selection.Best;
        var winnerTab = !string.IsNullOrEmpty(best.Tab) ? best.Tab : (activeTab ?? "default");
        var winnerPage = Math.Max(0, best.ScanPage);
        var rawBox = best.Box;

        var needRelocate = scrollDepth > 0 ||
            !string.Equals(winnerTab, activeTab, StringComparison.Ordinal) ||
            winnerPage != 0 ||
            pagesScanned > 1;

        if (!string.Equals(winnerTab, activeTab, StringComparison.Ordinal))
        {
            if (!SwitchAndVerifySupportTab(context, metadata, winnerTab))
            {
                _log?.Invoke($"[SelectSupport] failed to switch back to winner tab [{winnerTab}]; aborting to prevent wrong-slot click.");
                return false;
            }
        }
        else if (needRelocate && !VerifySupportTabActive(context, winnerTab))
        {
            if (!SwitchAndVerifySupportTab(context, metadata, winnerTab))
            {
                _log?.Invoke($"[SelectSupport] failed to verify winner tab [{winnerTab}]; aborting.");
                return false;
            }
        }

        if (needRelocate)
        {
            if (scrollDepth > 0)
            {
                ScrollSupportToTop(context, scrollDepth, verifiedMode != 0 ? verifiedMode : relocView);
                scrollDepth = 0;
            }
            for (var p = 0; p < winnerPage; p++)
            {
                SwipeSupportList(context, down: true);
                scrollDepth++;
            }

            if (verifiedMode != relocView)
            {
                (verifiedMode, var relocLease, var detBox) = ToggleInfoViewWithFrame(context, relocView, toggleBox);
                relocLease.Dispose();
                if (detBox.HasValue) toggleBox = detBox;
            }

            var relocated = RelocateSelectedBox(context, best, relocView);
            if (!relocated.HasValue && winnerPage > 0)
            {
                SwipeSupportList(context, down: false);
                relocated = RelocateSelectedBox(context, best, relocView);
                if (!relocated.HasValue)
                    SwipeSupportList(context, down: true);
            }
            for (var extra = 0; extra < 2 && !relocated.HasValue; extra++)
            {
                SwipeSupportList(context, down: true);
                relocated = RelocateSelectedBox(context, best, relocView);
            }
            if (!relocated.HasValue && (!string.Equals(winnerTab, activeTab, StringComparison.Ordinal) || winnerPage == 0))
            {
                ScrollSupportToTop(context, Math.Max(3, winnerPage + 2), verifiedMode != 0 ? verifiedMode : relocView);
                if (verifiedMode != relocView)
                {
                    (verifiedMode, var relocLease, var detBox) = ToggleInfoViewWithFrame(context, relocView, toggleBox);
                    relocLease.Dispose();
                    if (detBox.HasValue) toggleBox = detBox;
                }
                relocated = RelocateSelectedBox(context, best, relocView);
                for (var s = 0; s < Math.Max(2, winnerPage + 2) && !relocated.HasValue; s++)
                {
                    SwipeSupportList(context, down: true);
                    relocated = RelocateSelectedBox(context, best, relocView);
                }
            }

            if (!relocated.HasValue)
            {
                _log?.Invoke("[SelectSupport] unable to relocate and verify target card on live screen; refusing stale click.");
                return false;
            }
            rawBox = relocated.Value;
        }

        if (!Wave2ActionHelpers.IsPositiveRect(rawBox))
            return false;

        IdentifyWinnerCardIfNeeded(context, best, rawBox);
        if (!ClickSupportCardWithVerify(context, best, rawBox, relocView))
        {
            _log?.Invoke("[SelectSupport] failed to leave support selection screen after click & SUPPORT button retry.");
            return false;
        }

        RecordSupportDecision(
            replayPath,
            rule,
            allCandidates,
            selected: best,
            pagesScanned,
            new JsonObject
            {
                ["fast"] = fastOverride,
                ["tabs"] = tabsArr,
                ["fallback"] = selection.IsFallback
            },
            _clock());

        _log?.Invoke($"[SelectSupport] selected support ({best.Tab}/page {winnerPage + 1}, Lv.{best.Level}, ATK {best.Atk}): {selection.Reason}");
        return true;
    }

    private bool RunLegacyV1(
        IMaaActionContext context,
        string nodeName,
        JsonObject? rawSupport,
        TraverseMetadataCatalog metadata)
    {
        var charName = ReadString(rawSupport?["name"]).ToLowerInvariant();
        var charId = Math.Max(0, (int)Math.Round(SupportRuleEngine.ToNumber(rawSupport?["id"], 0.0)));
        var arName = ReadString(rawSupport?["AR"]);
        var explicitElem = NormalizeSupportTab(ReadString(rawSupport?["element"]));
        var selectMode = ReadString(rawSupport?["select_mode"]).ToLowerInvariant();
        if (string.IsNullOrEmpty(selectMode)) selectMode = "best";

        var useSeed = false;
        var keywords = new List<(string Key, int Threshold)>();
        if (rawSupport is not null)
        {
            foreach (var mk in MetricKeys)
            {
                var v = (int)Math.Round(SupportRuleEngine.ToNumber(rawSupport[mk], 0.0));
                if (v > 0)
                {
                    keywords.Add((mk, v));
                    if (SeedKeys.Contains(mk))
                        useSeed = true;
                }
            }
        }

        var preferredElement = explicitElem ?? InferPreferredElement(context, rawSupport, metadata);
        var fastMode = _sessions.Read(context.SessionKey, s => s.SelectSupportFast);
        var pageLimit = fastMode ? FastScanPages : MaxScanPages;
        var hasCharFilter = !string.IsNullOrEmpty(charName);

        var candidateTabs = new List<string>();
        if (!hasCharFilter && !string.IsNullOrEmpty(preferredElement))
            candidateTabs.Add(preferredElement);
        if (!candidateTabs.Contains("default", StringComparer.Ordinal))
            candidateTabs.Add("default");
        if (hasCharFilter)
        {
            var elems = metadata.GetCharacterElements(charName, charId);
            if (elems.Count > 0)
            {
                var tab = NormalizeSupportTab(elems[0]);
                if (tab is not null && !candidateTabs.Contains(tab, StringComparer.Ordinal))
                    candidateTabs.Add(tab);
            }
        }

        SupportCandidateCard? winner = null;
        var finalScrollDepth = 0;
        var pagesScanned = 0;
        string? activeTab = null;

        foreach (var tab in candidateTabs)
        {
            if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                return false;

            if (!ClickSupportTab(context, metadata, tab))
                continue;
            activeTab = tab;
            if (finalScrollDepth > 0)
            {
                ScrollSupportToTop(context, finalScrollDepth, viewMode: 2);
                finalScrollDepth = 0;
            }

            var tabCandidates = new List<SupportCandidateCard>();
            var lastFp = new List<string>();
            SupportScrollStream.ScrollFrameSig? prevTabSig = null;
            var scrollY = 0f;
            var seenTabCards = new List<(float YWorld, float[] AvatarFp, SupportCandidateCard Card)>();
            for (var p = 0; p < pageLimit; p++)
            {
                if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                    return false;

                if (!context.TryCaptureScreenPooled(out var frameLease))
                    break;

                List<SupportCandidateCard> cards;
                List<string> fp;
                var hitStaticBottom = false;
                using (frameLease)
                {
                    var frame = frameLease.Frame;
                    if (!IsRealImage(frame) || frame is null)
                        break;

                    if (p > 0 && prevTabSig is not null && CheckStreamScrollStopOrAdvance(frame, ref prevTabSig, ref scrollY))
                    {
                        hitStaticBottom = true;
                        cards = [];
                        fp = [];
                    }
                    else
                    {
                        (cards, fp) = ScanLivePageCards(context, frame, useSeed, false, string.IsNullOrEmpty(arName) ? null : arName, tab, p * 3, tabCandidates.Count);
                        _log?.Invoke($"[SelectSupport] legacy scan tab={tab} page={p} cards={cards.Count} fingerprint={fp.Count}");
                    }

                    if (hitStaticBottom || !IfBottom(lastFp, fp))
                    {
                        if (p > 0) finalScrollDepth = Math.Max(0, finalScrollDepth - 1);
                        break;
                    }

                    if (prevTabSig is null && frame.IsStandard720pBgr && LocateCardRowsFast(frame).Count > 0)
                        prevTabSig = SupportScrollStream.BuildSig(frame, ScrollStreamMaxDy);

                    for (var ci = 0; ci < cards.Count; ci++)
                    {
                        cards[ci].Tab = tab;
                        cards[ci].ScanPage = p;
                        cards[ci].SlotIndex = ci;
                    }

                    cards = DeduplicateScrolledCards(frame, cards, scrollY, seenTabCards);

                    if (hasCharFilter)
                    {
                        var targets = new List<SupportTargetCharacter> { new(charName, charId, []) };
                        var ars = string.IsNullOrEmpty(arName) ? new HashSet<string>() : new HashSet<string> { arName };
                        EnrichCardsWithCharacterAndAr(context, frame, cards, targets, ars, "AND", metadata, false);
                        var filtered = new List<SupportCandidateCard>(cards.Count);
                        foreach (var card in cards)
                        {
                            if (string.Equals(card.CharacterName, charName, StringComparison.OrdinalIgnoreCase) &&
                                (charId == 0 || card.CharacterId == 0 || card.CharacterId == charId))
                            {
                                filtered.Add(card);
                            }
                        }
                        cards = filtered;
                    }
                }

                tabCandidates.AddRange(cards);
                lastFp = fp;
                pagesScanned++;

                if (selectMode == "first" &&
                    cards.Any(c => LegacyCardMatchesAllKeywords(c, keywords, !string.IsNullOrEmpty(arName))))
                {
                    break;
                }

                if (p + 1 < pageLimit)
                {
                    SwipeSupportList(context, down: true, prevSig: prevTabSig);
                    finalScrollDepth++;
                }
            }

            _log?.Invoke($"[SelectSupport] legacy tab done: tab={tab} candidates={tabCandidates.Count} pagesScanned={pagesScanned}");
            if (tabCandidates.Count > 0)
            {
                winner = ChooseBestLegacy(tabCandidates, keywords, !string.IsNullOrEmpty(arName), selectMode, preferredElement);
                if (winner is not null)
                {
                    _log?.Invoke($"[SelectSupport] legacy winner: player={winner.PlayerName} lv={winner.Level} hp={winner.Hp} atk={winner.Atk} tab={winner.Tab} page={winner.ScanPage}");
                    break;
                }
            }
        }

        if (winner is null)
        {
            _log?.Invoke("[SelectSupport] legacy mode found no matching support candidate.");
            return false;
        }

        var box = winner.Box;
        var delta = winner.ScanPage - finalScrollDepth;
        _log?.Invoke($"[SelectSupport] legacy relocate begin: winnerPage={winner.ScanPage} scrollDepth={finalScrollDepth} delta={delta} pagesScanned={pagesScanned}");
        if (delta != 0 || pagesScanned > 1)
        {
            if (delta < 0)
            {
                for (var i = 0; i < -delta; i++)
                    SwipeSupportList(context, down: false);
            }
            else if (delta > 0)
            {
                for (var i = 0; i < delta; i++)
                    SwipeSupportList(context, down: true);
            }
            var relocated = RelocateSelectedBox(context, winner, viewMode: 2);
            if (!relocated.HasValue)
            {
                _log?.Invoke("[SelectSupport] legacy mode failed to relocate target card; aborting.");
                return false;
            }
            box = relocated.Value;
        }

        if (!Wave2ActionHelpers.IsPositiveRect(box))
            return false;

        IdentifyWinnerCardIfNeeded(context, winner, box);
        if (!ClickSupportCardWithVerify(context, winner, box, relocView: 2))
        {
            _log?.Invoke("[SelectSupport] legacy mode failed to leave support selection screen after click & SUPPORT button retry.");
            return false;
        }
        return true;
    }

    private static SupportCandidateCard ChooseBestLegacy(
        List<SupportCandidateCard> candidates,
        List<(string Key, int Threshold)> keywords,
        bool requireAr,
        string mode,
        string? preferredElement)
    {
        var highestAtkOnly = mode is "highest_atk" or "fast_highest_atk" or "atk";
        var best = candidates[0];
        var bestTuple = ScoreLegacyTuple(best, keywords, requireAr, highestAtkOnly, mode == "first", preferredElement);

        for (var i = 1; i < candidates.Count; i++)
        {
            var cur = candidates[i];
            var curTuple = ScoreLegacyTuple(cur, keywords, requireAr, highestAtkOnly, mode == "first", preferredElement);
            if (CompareTuples(curTuple, bestTuple) > 0)
            {
                best = cur;
                bestTuple = curTuple;
            }
        }
        return best;
    }

    private static (int ArOk, int Passed, int Tier3, int Tier4, int Tier5) ScoreLegacyTuple(
        SupportCandidateCard c,
        List<(string Key, int Threshold)> keywords,
        bool requireAr,
        bool highestAtkOnly,
        bool firstMode,
        string? preferredElement)
    {
        var arOk = !requireAr || c.ArMatched ? 1 : 0;
        var passed = 0;
        var kwPrimary = 0;
        var kwTotal = 0;
        for (var i = 0; i < keywords.Count; i++)
        {
            var (k, thr) = keywords[i];
            var v = ReadMetricInt(c, k);
            if (i == 0) kwPrimary = v;
            kwTotal += v;
            if (v >= thr) passed++;
        }

        var atk = c.Atk > 0 ? c.Atk : c.SAtk;
        if (highestAtkOnly)
            return (arOk, passed, atk, 0, 0);

        var elemScore = ComputeElementAdvantage(c.Element, preferredElement);
        var lv = c.Level > 0 ? c.Level : c.SLevel;
        var skl = c.Skill > 0 ? c.Skill : c.SSkill;
        var hp = c.Hp > 0 ? c.Hp : c.SHp;
        var power = lv * 100 + atk + skl * 10 + c.SaLv * 200 + (int)(hp * 0.2);

        return firstMode && keywords.Count > 0
            ? (arOk, passed, elemScore, kwPrimary, power)
            : (arOk, passed, elemScore, power, kwTotal);
    }

    private static int CompareTuples(
        (int A, int B, int C, int D, int E) x,
        (int A, int B, int C, int D, int E) y)
    {
        if (x.A != y.A) return x.A.CompareTo(y.A);
        if (x.B != y.B) return x.B.CompareTo(y.B);
        if (x.C != y.C) return x.C.CompareTo(y.C);
        if (x.D != y.D) return x.D.CompareTo(y.D);
        return x.E.CompareTo(y.E);
    }

    private static int ComputeElementAdvantage(string? cardElement, string? preferredElement)
    {
        var elem = (cardElement ?? "").Trim().ToLowerInvariant();
        var pref = (preferredElement ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(elem) || string.IsNullOrEmpty(pref))
            return 0;
        if (elem == pref) return 2;
        if (elem is "all" or "world" or "infinity" or "hero") return 1;
        if ((pref == "water" && elem == "wood") ||
            (pref == "wood" && elem == "fire") ||
            (pref == "fire" && elem == "water"))
            return -1;
        return 0;
    }

    private static int ReadMetricInt(SupportCandidateCard c, string key) => key switch
    {
        "Level" => c.Level,
        "Skill" => c.Skill,
        "S.A.Lv" => c.SaLv,
        "ATK" => c.Atk,
        "HP" => c.Hp,
        "SLevel" => c.SLevel,
        "SSkill" => c.SSkill,
        "SATK" => c.SAtk,
        "SHP" => c.SHp,
        _ => 0
    };

    private List<string> PlanRuleTabs(
        NormalizedSupportRule rule,
        JsonObject? rawSupport,
        string? preferredElement,
        TraverseMetadataCatalog metadata)
    {
        var tabs = SupportRuleEngine.PlanSearchTabs(rule, metadata, preferredElement);
        var targetElem = SupportRuleEngine.ExtractRuleTargetElement(rule, rawSupport, metadata);
        if (string.IsNullOrEmpty(targetElem))
            return tabs;
        if ((rule.SearchLevel == "free" || rule.SearchLevelCount == 1) && tabs.Count == 1 && tabs[0] == "default")
            return tabs;

        var pruned = new List<string> { "default" };
        if (targetElem != "default")
            pruned.Add(targetElem);
        return pruned;
    }

    private string? InferPreferredElement(
        IMaaActionContext context,
        JsonObject? supportData,
        TraverseMetadataCatalog metadata)
    {
        var explicitElem = NormalizeSupportTab(ReadString(supportData?["element"]));
        if (!string.IsNullOrEmpty(explicitElem))
            return explicitElem;

        var name = ReadString(supportData?["name"]).ToLowerInvariant();
        var cid = Math.Max(0, (int)Math.Round(SupportRuleEngine.ToNumber(supportData?["id"], 0.0)));
        if (!string.IsNullOrEmpty(name) && cid > 0)
        {
            var elems = metadata.GetCharacterElements(name, cid);
            if (elems.Count > 0)
                return elems[0];
        }

        var questText = _sessions.Read(context.SessionKey, s => (s.CurrentQuestName ?? "").ToLowerInvariant());
        if (string.IsNullOrEmpty(questText))
        {
            if (context.TryGetCachedImagePooled(out var imgLease))
            {
                using (imgLease)
                {
                    var img = imgLease.Frame;
                    if (IsRealImage(img) && img is not null)
                        questText = ReadQuestTitle(context, img);
                }
            }
        }

        foreach (var (tokens, counter) in SupportRuleVocabulary.QuestCounterElements)
        {
            foreach (var tok in tokens)
            {
                if (questText.Contains(tok, StringComparison.Ordinal))
                    return counter;
            }
        }
        return null;
    }

    private bool ClickSupportTab(IMaaActionContext context, TraverseMetadataCatalog metadata, string tab)
    {
        var tabKey = SupportRuleVocabulary.NormalizeTabKey(tab) ?? tab.Trim().ToLowerInvariant();
        if (ElementTabX.TryGetValue(tabKey, out var tx) &&
            Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var curLease))
        {
            bool isReal;
            bool alreadyActive = false;
            using (curLease)
            {
                var curImg = curLease.Frame;
                isReal = IsRealImage(curImg) && curImg is not null;
                if (isReal)
                {
                    var curLabel = ReadActiveTabLabel(context, curImg!);
                    alreadyActive = SupportRuleVocabulary.ElementTabLabels.TryGetValue(tabKey, out var wanted) &&
                                    wanted.Any(tok => curLabel.Contains(tok, StringComparison.Ordinal));
                }
            }

            if (isReal)
            {
                if (alreadyActive)
                    return true;
                if (context.Click(tx, ElementTabY))
                {
                    WaitSupportReady(context, minDelayMs: 450, maxWaitMs: 3000);
                    return true;
                }
            }
        }

        var tpl = ResolveSupportTabTemplate(metadata, tabKey);
        if (string.IsNullOrEmpty(tpl))
            return false;

        return context.RunTask(
            "UtilsTemplateMatch",
            new JsonObject
            {
                ["UtilsTemplateMatch"] = new JsonObject
                {
                    ["recognition"] = new JsonObject
                    {
                        ["param"] = new JsonObject
                        {
                            ["template"] = tpl,
                            ["threshold"] = 0.8,
                            ["roi"] = Wave2ActionHelpers.ToRectArray(SupportTabBarRoi)
                        }
                    },
                    ["action"] = new JsonObject { ["type"] = "Click" }
                }
            }.ToJsonString());
    }

    private bool VerifySupportTabActive(IMaaActionContext context, string targetTab)
    {
        var tabKey = SupportRuleVocabulary.NormalizeTabKey(targetTab) ?? targetTab.Trim().ToLowerInvariant();
        if (!ElementTabX.ContainsKey(tabKey))
            return true;
        if (!context.TryCaptureScreenPooled(out var curLease))
            return true;
        string curLabel;
        using (curLease)
        {
            var curImg = curLease.Frame;
            if (!IsRealImage(curImg) || curImg is null)
                return true;
            curLabel = ReadActiveTabLabel(context, curImg);
        }
        if (string.IsNullOrWhiteSpace(curLabel))
            return true;
        if (SupportRuleVocabulary.ElementTabLabels.TryGetValue(tabKey, out var wanted) &&
            wanted.Any(tok => curLabel.Contains(tok, StringComparison.Ordinal)))
        {
            return true;
        }
        var detected = DetectTabFromLabel(curLabel);
        return detected is null || string.Equals(detected, tabKey, StringComparison.Ordinal);
    }

    private bool SwitchAndVerifySupportTab(IMaaActionContext context, TraverseMetadataCatalog metadata, string targetTab)
    {
        var tabKey = SupportRuleVocabulary.NormalizeTabKey(targetTab) ?? targetTab.Trim().ToLowerInvariant();
        if (!ClickSupportTab(context, metadata, tabKey))
            return false;
        if (VerifySupportTabActive(context, tabKey))
            return true;
        if (ElementTabX.TryGetValue(tabKey, out var tx))
        {
            context.Click(tx, ElementTabY);
            WaitSupportReady(context, minDelayMs: 450, maxWaitMs: 3000);
            return VerifySupportTabActive(context, tabKey);
        }
        return false;
    }

    private string ReadQuestTitle(IMaaActionContext context, MaaBgrFrame image)
    {
        if (image.Channels == 3 &&
            _tinyOcrProvider?.Invoke() is IHaaTextOcrEngine { IsAvailable: true } haaOcr &&
            TryReadHaaTextRoi(haaOcr, image, QuestTitleRoi, HaaTextLanguage.Any, HaaTextMode.Wide, out var fastText))
        {
            return fastText.ToLowerInvariant();
        }

        var ocr = context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(QuestTitleRoi, [""]));
        if (ocr is null)
            return "";
        var items = ocr.AllResults.Count > 0 ? ocr.AllResults : ocr.FilteredResults;
        var sb = new StringBuilder();
        foreach (var it in items)
            sb.Append(it.Text).Append(' ');
        return sb.ToString().ToLowerInvariant();
    }

    private string ReadActiveTabLabel(IMaaActionContext context, MaaBgrFrame image)
    {
        if (image.Channels == 3 && _tinyOcrProvider?.Invoke() is IHaaTextOcrEngine { IsAvailable: true } haaOcr)
        {
            if (TryReadHaaTextRoi(haaOcr, image, ActiveTabBottomRoi, HaaTextLanguage.Any, HaaTextMode.Auto, out var botText))
            {
                var low = botText.ToLowerInvariant();
                if (DetectTabFromLabel(low) is not null)
                    return low;
            }
            if (TryReadHaaTextRoi(haaOcr, image, ActiveTabLabelRoi, HaaTextLanguage.Any, HaaTextMode.Auto, out var fullText))
            {
                var low = fullText.ToLowerInvariant();
                if (DetectTabFromLabel(low) is not null)
                    return low;
            }
        }

        var res = context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(ActiveTabLabelRoi, [""]));
        if (res is null) return "";
        var items = res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults;
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            if (!string.IsNullOrWhiteSpace(it.Text))
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(it.Text.ToLowerInvariant());
            }
        }
        return sb.ToString();
    }

    private static string? DetectTabFromLabel(string curLabel)
    {
        var low = (curLabel ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(low)) return null;
        foreach (var (tabKey, tokens) in SupportRuleVocabulary.ElementTabLabels)
        {
            foreach (var tok in tokens)
            {
                if (low.Contains(tok, StringComparison.Ordinal))
                    return tabKey;
            }
        }
        return null;
    }

    private bool IsLoadingIndicatorVisible(IMaaActionContext context, MaaBgrFrame image)
    {
        if (image.Channels == 3 &&
            _tinyOcrProvider?.Invoke() is IHaaTextOcrEngine { IsAvailable: true } haaOcr)
        {
            try
            {
                var crop = TinyOcrBridge.SliceFrameRoi(image, LoadingRoi);
                var read = haaOcr.ReadLineBgr(in crop, HaaTextLanguage.En, HaaTextMode.Auto);
                if (read.Accepted)
                    return read.Text.Contains("loading", StringComparison.OrdinalIgnoreCase);
                if (read.Reasons.HasFlag(HaaTextReasons.NonText))
                    return false;
            }
            catch
            {
                // Fall back to UtilsOCR.
            }
        }

        var res = context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(LoadingRoi, [""]));
        if (res is null)
            return false;
        var items = res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults;
        foreach (var it in items)
        {
            if ((it.Text ?? "").Contains("loading", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void WaitSupportReady(IMaaActionContext context, int minDelayMs, int maxWaitMs)
    {
        if (minDelayMs > 0)
            context.SleepMs(minDelayMs);
        var elapsed = 0;
        while (elapsed < maxWaitMs && !context.IsStopping)
        {
            if (!context.TryCaptureScreenPooled(out var imgLease))
                return;
            bool loading;
            using (imgLease)
            {
                var img = imgLease.Frame;
                if (!IsRealImage(img) || img is null)
                    return;
                loading = IsLoadingIndicatorVisible(context, img);
            }
            if (!loading)
                return;
            context.SleepMs(350);
            elapsed += 350;
        }
    }

    private static int ParseInfoViewMode(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var has1 = text.Contains('1', StringComparison.Ordinal);
        var has2 = text.Contains('2', StringComparison.Ordinal);
        if (has1 && !has2) return 1;
        if (has2 && !has1) return 2;
        return 0;
    }

    private (int Mode, MaaRect? ButtonBox) DetectInfoViewOnFrame(IMaaActionContext context, MaaBgrFrame img)
    {
        if (img.Channels == 3 &&
            _tinyOcrProvider?.Invoke() is IHaaTextOcrEngine { IsAvailable: true } haaOcr)
        {
            if (TryReadHaaTextRoi(haaOcr, img, InfoToggleButtonRoi, HaaTextLanguage.Any, HaaTextMode.Auto, out var autoTxt))
            {
                var mode = ParseInfoViewMode(autoTxt);
                if (mode is 1 or 2)
                    return (mode, InfoToggleButtonRoi);
            }
            if (TryReadHaaTextRoi(haaOcr, img, InfoToggleButtonRoi, HaaTextLanguage.Any, HaaTextMode.Wide, out var wideTxt))
            {
                var mode = ParseInfoViewMode(wideTxt);
                if (mode is 1 or 2)
                    return (mode, InfoToggleButtonRoi);
            }
        }

        var res = context.RunRecognition("UtilsOCR", img, Wave2ActionHelpers.BuildUtilsOcrOverride(InfoToggleRoi, [""]));
        if (res is null)
            return (0, null);
        var items = res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults;
        foreach (var it in items)
        {
            var mode = ParseInfoViewMode(it.Text);
            if (mode is 1 or 2)
                return (mode, Wave2ActionHelpers.IsPositiveRect(it.Box) ? it.Box : null);
        }
        return (0, null);
    }

    private (int VerifiedMode, PooledFrameLease FrameLease, MaaRect? ToggleBox) EnsureInfoViewWithFrame(
        IMaaActionContext context,
        int targetMode)
    {
        if (!context.TryCaptureScreenPooled(out var imgLease))
            return (0, default, null);
        try
        {
            if (!IsRealImage(imgLease.Frame) || imgLease.Frame is null)
            {
                imgLease.Dispose();
                return (0, default, null);
            }

            var curMode = 0;
            MaaRect? btnBox = null;
            for (var i = 0; i < 2; i++)
            {
                var (m, detected) = DetectInfoViewOnFrame(context, imgLease.Frame);
                curMode = m;
                if (detected.HasValue) btnBox = detected;
                if (curMode == targetMode)
                    return (curMode, imgLease, btnBox);
                if (btnBox.HasValue)
                {
                    imgLease.Dispose();
                    context.Click(btnBox.Value.X + btnBox.Value.Width / 2, btnBox.Value.Y + btnBox.Value.Height / 2);
                    context.SleepMs(350);
                    if (!context.TryCaptureScreenPooled(out imgLease) || !IsRealImage(imgLease.Frame) || imgLease.Frame is null)
                    {
                        imgLease.Dispose();
                        return (0, default, btnBox);
                    }
                }
                else
                {
                    break;
                }
            }
            if (IsRealImage(imgLease.Frame) && imgLease.Frame is not null)
            {
                var (m, detected) = DetectInfoViewOnFrame(context, imgLease.Frame);
                curMode = m;
                if (detected.HasValue) btnBox = detected;
            }
            return (curMode, imgLease, btnBox);
        }
        catch
        {
            imgLease.Dispose();
            throw;
        }
    }

    private (int VerifiedMode, PooledFrameLease FrameLease, MaaRect? ToggleBox) ToggleInfoViewWithFrame(
        IMaaActionContext context,
        int targetMode,
        MaaRect? toggleBox)
    {
        if (!toggleBox.HasValue || !Wave2ActionHelpers.IsPositiveRect(toggleBox.Value))
            return EnsureInfoViewWithFrame(context, targetMode);

        var box = toggleBox.Value;
        var curMode = 0;
        PooledFrameLease imgLease = default;
        try
        {
            for (var i = 0; i < 2; i++)
            {
                imgLease.Dispose();
                context.Click(box.X + box.Width / 2, box.Y + box.Height / 2);
                context.SleepMs(350);
                if (!context.TryCaptureScreenPooled(out imgLease) || !IsRealImage(imgLease.Frame) || imgLease.Frame is null)
                {
                    imgLease.Dispose();
                    return (0, default, box);
                }
                var (m, detected) = DetectInfoViewOnFrame(context, imgLease.Frame);
                curMode = m;
                if (detected.HasValue) box = detected.Value;
                if (curMode == targetMode)
                    return (curMode, imgLease, box);
                if (curMode == 0 && !detected.HasValue)
                {
                    imgLease.Dispose();
                    return EnsureInfoViewWithFrame(context, targetMode);
                }
            }
            return (curMode, imgLease, box);
        }
        catch
        {
            imgLease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Merges info1-panel AR_Lv and friend flags onto info2 cards with strict identity matching
    /// (parity with the support-and-avatar-baseline rework of the Python reference):
    /// when both sides carry a non-empty player name, merge only on an exact name match;
    /// Y-proximity (center distance &lt;= 35px, one-to-one consumption) is allowed only when
    /// at least one side is unnamed, so AR_Lv/friend flags are never pasted across players.
    /// </summary>
    private static void MergeInfo1OntoInfo2(List<SupportCandidateCard> info2Cards, List<SupportCandidateCard> info1Cards)
    {
        if (info2Cards.Count == 0 || info1Cards.Count == 0)
            return;

        static double CenterY(SupportCandidateCard c) => (c.BandY0 + c.BandY1) / 2.0;

        var used1 = new HashSet<int>();
        var matched2 = new HashSet<int>();

        for (var i2 = 0; i2 < info2Cards.Count; i2++)
        {
            var c2 = info2Cards[i2];
            if (string.IsNullOrEmpty(c2.PlayerName))
                continue;
            var y2 = CenterY(c2);
            var best1 = -1;
            var bestDy = double.MaxValue;
            for (var i1 = 0; i1 < info1Cards.Count; i1++)
            {
                if (used1.Contains(i1) || !string.Equals(info1Cards[i1].PlayerName, c2.PlayerName, StringComparison.Ordinal))
                    continue;
                var dy = Math.Abs(CenterY(info1Cards[i1]) - y2);
                if (best1 < 0 || dy < bestDy)
                {
                    best1 = i1;
                    bestDy = dy;
                }
            }
            if (best1 >= 0)
            {
                c2.ArLv = info1Cards[best1].ArLv;
                if (info1Cards[best1].IsFriend)
                    c2.IsFriend = true;
                used1.Add(best1);
                matched2.Add(i2);
            }
        }

        for (var i2 = 0; i2 < info2Cards.Count; i2++)
        {
            if (matched2.Contains(i2))
                continue;
            var c2 = info2Cards[i2];
            var y2 = CenterY(c2);
            var best1 = -1;
            var bestDy = double.MaxValue;
            for (var i1 = 0; i1 < info1Cards.Count; i1++)
            {
                if (used1.Contains(i1))
                    continue;
                var c1 = info1Cards[i1];
                if (!string.IsNullOrEmpty(c1.PlayerName) && !string.IsNullOrEmpty(c2.PlayerName))
                    continue;
                var dy = Math.Abs(CenterY(c1) - y2);
                if (dy <= 35.0 && (best1 < 0 || dy < bestDy))
                {
                    best1 = i1;
                    bestDy = dy;
                }
            }
            if (best1 >= 0)
            {
                c2.ArLv = info1Cards[best1].ArLv;
                if (info1Cards[best1].IsFriend)
                    c2.IsFriend = true;
                used1.Add(best1);
            }
        }
    }

    private (List<SupportCandidateCard> Cards, List<string> Fingerprints) ScanInfo1Fields(
        IMaaActionContext context,
        MaaBgrFrame frame,
        string? activeElement,
        int pageOffset,
        int globalIdxStart,
        bool requireOcr,
        bool readLevel)
    {
        if (!requireOcr && frame.IsStandard720pBgr)
        {
            var tinyOcr = _tinyOcrProvider?.Invoke();
            if (tinyOcr is { IsAvailable: true } &&
                TryScanInfo1Tiny(frame, tinyOcr, activeElement, pageOffset, readLevel, out var fastCards, out var fastFps))
            {
                return (fastCards, fastFps);
            }
        }

        var res = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(SupportListOcrRoi, [@"\d+"]));
        var allItems = res is null
            ? []
            : (res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults);
        return ParseOcrPageCards(allItems, activeElement, pageOffset, globalIdxStart, info1Mode: true, useTypeB: false, arName: null, context, frame);
    }

    private (List<SupportCandidateCard> Cards, List<string> Fingerprints) ScanLivePageCards(
        IMaaActionContext context,
        MaaBgrFrame frame,
        bool useTypeB,
        bool requireOcr,
        string? arName,
        string? activeElement,
        int pageOffset,
        int globalIdxStart)
    {
        if (!useTypeB && !requireOcr && string.IsNullOrEmpty(arName) && frame.IsStandard720pBgr)
        {
            var tinyOcr = _tinyOcrProvider?.Invoke();
            if (tinyOcr is { IsAvailable: true } &&
                TryScanInfo2Tiny(frame, tinyOcr, activeElement, pageOffset, out var fastCards, out var fastFps))
            {
                return (fastCards, fastFps);
            }
        }

        var res = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(SupportListOcrRoi, [@"\d+"]));
        var allItems = res is null
            ? []
            : (res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults);
        return ParseOcrPageCards(allItems, activeElement, pageOffset, globalIdxStart, info1Mode: false, useTypeB, arName, context, frame);
    }

    private static IReadOnlyList<TinyOcrItemResult> RecognizeSupportCardBatch(
        ITinyOcrEngine tinyOcr,
        List<TinyOcrCrop> crops)
    {
        if (crops.Count > 1 && tinyOcr is IHaaTextOcrEngine { IsMultiHead: true } multi)
        {
            var numericCount = crops.Count - 1;
            var numericCrops = crops.GetRange(0, numericCount);
            var numericReads = multi.ReadBatchBgr(numericCrops, HaaTextLanguage.Any, HaaTextMode.Digits);
            var headerCrop = crops[numericCount];
            var headerRead = multi.ReadLineBgr(in headerCrop, HaaTextLanguage.Any, HaaTextMode.Wide);

            if (numericReads.Count != numericCount)
                return [];

            var combined = new TinyOcrItemResult[crops.Count];
            for (var i = 0; i < numericCount; i++)
            {
                var r = numericReads[i];
                combined[i] = r.Accepted ? new TinyOcrItemResult(r.Text, r.Confidence) : new TinyOcrItemResult("", 0f);
            }
            combined[numericCount] = headerRead.Accepted
                ? new TinyOcrItemResult(headerRead.Text, headerRead.Confidence)
                : new TinyOcrItemResult("", 0f);
            return combined;
        }

        return tinyOcr.RecognizeBatchBgr(crops, targetWidth: 80, digitOnly: false);
    }

    private bool TryScanInfo2Tiny(
        MaaBgrFrame frame,
        ITinyOcrEngine tinyOcr,
        string? activeElement,
        int pageOffset,
        out List<SupportCandidateCard> cards,
        out List<string> fingerprints)
    {
        cards = [];
        fingerprints = [];
        try
        {
            var rows = LocateCardRowsFast(frame);
            if (rows.Count == 0)
                return false;

            var n = rows.Count;
            var crops = new List<TinyOcrCrop>(n * 3 + 1);
            foreach (var r in rows) crops.Add(TinyOcrBridge.SliceFrameRoi(frame, r.AtkBox));
            foreach (var r in rows) crops.Add(TinyOcrBridge.SliceFrameRoi(frame, r.HpBox));
            foreach (var r in rows) crops.Add(TinyOcrBridge.SliceFrameRoi(frame, r.LvBox));
            crops.Add(TinyOcrBridge.SliceFrameRoi(frame, new MaaRect(732, rows[0].AtkBox.Y, 80, rows[0].AtkBox.Height)));

            var ocrOut = RecognizeSupportCardBatch(tinyOcr, crops);
            if (ocrOut.Count != crops.Count)
                return false;

            var lbl = ocrOut[^1];
            var lblLow = (lbl.Text ?? "").Trim().ToLowerInvariant();
            if (lbl.Confidence < 0.50f ||
                !(lblLow.Contains("atk", StringComparison.Ordinal) || lblLow.Contains("attack", StringComparison.Ordinal) ||
                  lblLow.Contains('攻') || lblLow.Contains('击') || lblLow.Contains('撃') || lblLow.Contains('擊')))
            {
                return false;
            }

            for (var i = 0; i < n; i++)
            {
                var atkR = ocrOut[i];
                var hpR = ocrOut[n + i];
                var lvR = ocrOut[2 * n + i];
                if (atkR.Confidence < 0.70f || hpR.Confidence < 0.70f || lvR.Confidence < 0.70f)
                    return false;
                if (!TryParsePureDigits(atkR.Text, 3, 6, out var atkVal) ||
                    !TryParsePureDigits(hpR.Text, 3, 6, out var hpVal) ||
                    !TryParseLevelValue(lvR.Text, out var lvVal))
                {
                    return false;
                }
                if (hpVal <= 150 && atkVal <= 150)
                    return false;

                var row = rows[i];
                var fp = $"F{lvVal}_{hpVal}_{atkVal}_{ComputeAvatarBucket(frame, row.BandY0, row.BandY1)}";
                fingerprints.Add(fp);
                cards.Add(new SupportCandidateCard
                {
                    Level = lvVal,
                    Hp = hpVal,
                    Atk = atkVal,
                    ArMatched = true,
                    Element = activeElement ?? "",
                    Box = row.ClickBox,
                    BandY0 = row.BandY0,
                    BandY1 = row.BandY1,
                    Pos = pageOffset + i,
                    PlayerName = fp
                });
            }
            return cards.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private bool TryScanInfo1Tiny(
        MaaBgrFrame frame,
        ITinyOcrEngine tinyOcr,
        string? activeElement,
        int pageOffset,
        bool readLevel,
        out List<SupportCandidateCard> cards,
        out List<string> fingerprints)
    {
        cards = [];
        fingerprints = [];
        try
        {
            var rows = LocateCardRowsFast(frame);
            if (rows.Count == 0)
                return false;

            var n = rows.Count;
            var crops = new List<TinyOcrCrop>(n * (readLevel ? 2 : 1) + 1);
            foreach (var r in rows) crops.Add(TinyOcrBridge.SliceFrameRoi(frame, r.AtkBox));
            if (readLevel)
                foreach (var r in rows) crops.Add(TinyOcrBridge.SliceFrameRoi(frame, r.LvBox));
            crops.Add(TinyOcrBridge.SliceFrameRoi(frame, new MaaRect(732, rows[0].AtkBox.Y, 80, rows[0].AtkBox.Height)));

            var ocrOut = RecognizeSupportCardBatch(tinyOcr, crops);
            if (ocrOut.Count != crops.Count)
                return false;

            var lbl = ocrOut[^1];
            var lblLow = (lbl.Text ?? "").Trim().ToLowerInvariant();
            if (lbl.Confidence < 0.50f ||
                !(lblLow.Contains("ar", StringComparison.Ordinal) &&
                  (lblLow.Contains("lv", StringComparison.Ordinal) || lblLow.Contains("level", StringComparison.Ordinal) ||
                   lblLow.Contains('等') || lblLow.Contains('级') || lblLow.Contains('級'))))
            {
                return false;
            }

            for (var i = 0; i < n; i++)
            {
                var arR = ocrOut[i];
                if (arR.Confidence < 0.70f || !TryParseLevelValue(arR.Text, out var arVal) || arVal > 150)
                    return false;
                var lvVal = 0;
                if (readLevel)
                {
                    var lvR = ocrOut[n + i];
                    if (lvR.Confidence < 0.70f || !TryParseLevelValue(lvR.Text, out lvVal))
                        return false;
                }

                var row = rows[i];
                var fp = $"I1_{lvVal}_{arVal}_{ComputeAvatarBucket(frame, row.BandY0, row.BandY1)}";
                fingerprints.Add(fp);
                cards.Add(new SupportCandidateCard
                {
                    Level = lvVal,
                    ArLv = arVal,
                    ArMatched = true,
                    Element = activeElement ?? "",
                    Box = row.ClickBox,
                    BandY0 = row.BandY0,
                    BandY1 = row.BandY1,
                    Pos = pageOffset + i,
                    PlayerName = fp
                });
            }
            return cards.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static (List<SupportCandidateCard> Cards, List<string> Fingerprints) ParseOcrPageCards(
        IReadOnlyList<MaaOcrItem> allItems,
        string? activeElement,
        int pageOffset,
        int globalIdxStart,
        bool info1Mode,
        bool useTypeB,
        string? arName,
        IMaaActionContext context,
        MaaBgrFrame frame)
    {
        var cards = new List<SupportCandidateCard>();
        var fingerprints = new List<string>();
        if (allItems.Count == 0)
            return (cards, fingerprints);

        var rankBoxes = new List<MaaRect>();
        foreach (var it in allItems)
        {
            var txt = (it.Text ?? "").Trim();
            if (Wave2ActionHelpers.IsPositiveRect(it.Box) &&
                it.Box.X is >= 40 and <= 135 &&
                txt.Contains("rank", StringComparison.OrdinalIgnoreCase))
            {
                rankBoxes.Add(it.Box);
            }
        }
        rankBoxes.Sort((a, b) => a.Y.CompareTo(b.Y));

        var idx = globalIdxStart;
        foreach (var rbox in rankBoxes)
        {
            var ry = rbox.Y;
            var cardTop = Math.Max(165, ry - 62);
            var cardBottom = Math.Min(715, ry + 72);
            if (cardBottom - cardTop < 85)
                continue;

            var playerName = "";
            int? rankNum = null;
            var hasNo = false;
            var hasMember = false;
            var isFriend = false;
            var labelItems = new List<MaaOcrItem>();
            var valItems = new List<MaaOcrItem>();
            var seedValItems = new List<MaaOcrItem>();

            foreach (var it in allItems)
            {
                if (!Wave2ActionHelpers.IsPositiveRect(it.Box))
                    continue;
                var yc = it.Box.Y + it.Box.Height / 2.0;
                if (yc < cardTop - 4 || yc > cardBottom + 4)
                    continue;

                var txt = (it.Text ?? "").Trim();
                if (string.IsNullOrEmpty(txt))
                    continue;
                var low = txt.ToLowerInvariant();

                if (low.Contains("战友", StringComparison.Ordinal) || low.Contains("戦友", StringComparison.Ordinal) ||
                    low.Contains("friend", StringComparison.Ordinal) || low.Contains("好友", StringComparison.Ordinal) ||
                    low.Contains("フレンド", StringComparison.Ordinal))
                {
                    isFriend = true;
                }

                if (it.Box.X is >= 40 and <= 260 && it.Box.Y < ry - 4 && string.IsNullOrEmpty(playerName))
                {
                    if (!txt.All(char.IsAsciiDigit) && low is not ("rank" or "最后登录" or "last login"))
                        playerName = txt;
                }
                else if (it.Box.X is >= 45 and <= 135 && it.Box.Y >= ry + 5 && !rankNum.HasValue && txt.All(char.IsAsciiDigit))
                {
                    if (int.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rn))
                        rankNum = rn;
                }

                if (it.Box.X is >= 450 and <= 625)
                {
                    if (low.Contains("no", StringComparison.Ordinal) && (low.Contains("member", StringComparison.Ordinal) || txt.Equals("NO", StringComparison.OrdinalIgnoreCase)))
                        hasNo = true;
                    if (low.Contains("member", StringComparison.Ordinal))
                        hasMember = true;
                }

        // Aligned with the Python reference (support-and-avatar-baseline): labels up to x=820,
        // stat values up to x=940 in both info views.
        var maxLabelX = 820;
        var maxValX = 940;
                if (it.Box.X >= 710 && it.Box.X <= maxLabelX && yc >= cardTop && !(it.Box.X >= 795 && txt.Any(char.IsAsciiDigit)))
                    labelItems.Add(it);
                else if (it.Box.X >= 795 && it.Box.X <= maxValX && txt.Any(char.IsAsciiDigit))
                    valItems.Add(it);
                else if (!info1Mode && useTypeB && it.Box.X is >= 915 and <= 1005 && txt.Any(char.IsAsciiDigit))
                    seedValItems.Add(it);
            }

            var fp = !string.IsNullOrEmpty(playerName) ? playerName : (rankNum.HasValue ? $"R{rankNum.Value}" : $"Y{ry}");
            fingerprints.Add(fp);
            if (hasNo && hasMember)
                continue;

            var card = new SupportCandidateCard
            {
                Element = activeElement ?? "",
                IsFriend = isFriend,
                ArName = arName ?? "",
                ArMatched = string.IsNullOrEmpty(arName),
                Box = ComputeSafeClickBox(cardTop, cardBottom),
                BandY0 = cardTop,
                BandY1 = cardBottom,
                Pos = pageOffset + (idx - globalIdxStart),
                PlayerName = playerName,
                Rank = rankNum
            };

            var recognizedAny = false;
            foreach (var litem in labelItems)
            {
                var lbl = litem.Text ?? "";
                var ly = litem.Box.Y + litem.Box.Height / 2.0;
                MaaOcrItem? bestVal = null;
                var bestDist = double.MaxValue;
                foreach (var m in valItems)
                {
                    var d = Math.Abs((m.Box.Y + m.Box.Height / 2.0) - ly);
                    if (d <= 16.0 && d < bestDist)
                    {
                        bestDist = d;
                        bestVal = m;
                    }
                }
                if (bestVal is null)
                    continue;
                var mtxt = bestVal.Text ?? "";
                if (IsStatLabel(lbl, "Level"))
                {
                    var v = ParseFirstInt(mtxt.Split('/')[0]);
                    if (v.HasValue) { card.Level = v.Value; recognizedAny = true; }
                }
                else if (info1Mode && IsStatLabel(lbl, "SkillOnly"))
                {
                    var v = ParseFirstInt(mtxt.Split('/')[0]);
                    if (v.HasValue) { card.Skill = v.Value; recognizedAny = true; }
                }
                else if (info1Mode && IsStatLabel(lbl, "SAOnly"))
                {
                    var v = ParseFirstInt(mtxt.Split('/')[0]);
                    if (v.HasValue) { card.SaLv = v.Value; recognizedAny = true; }
                }
                else if (info1Mode && IsStatLabel(lbl, "AR_Lv"))
                {
                    var v = ParseFirstInt(mtxt.Split('/')[0]);
                    if (v.HasValue) { card.ArLv = v.Value; recognizedAny = true; }
                }
                else if (!info1Mode && IsStatLabel(lbl, "Skill"))
                {
                    var parts = mtxt.Split('/');
                    var sv = ParseFirstInt(parts[0]);
                    if (sv.HasValue) { card.Skill = sv.Value; recognizedAny = true; }
                    if (parts.Length >= 2)
                    {
                        var sav = ParseFirstInt(parts[1]);
                        if (sav.HasValue) card.SaLv = sav.Value;
                    }
                }
                else if (!info1Mode && IsStatLabel(lbl, "HP"))
                {
                    var v = ParseFirstInt(mtxt);
                    if (v.HasValue) { card.Hp = v.Value; recognizedAny = true; }
                }
                else if (!info1Mode && IsStatLabel(lbl, "ATK"))
                {
                    var v = ParseFirstInt(mtxt);
                    if (v.HasValue) { card.Atk = v.Value; recognizedAny = true; }
                }
            }

            if (info1Mode && !recognizedAny && valItems.Count >= 4)
            {
                valItems.Sort((a, b) => a.Box.Y.CompareTo(b.Box.Y));
                card.Level = ParseFirstInt(valItems[0].Text.Split('/')[0]) ?? 0;
                card.Skill = ParseFirstInt(valItems[1].Text.Split('/')[0]) ?? 0;
                card.SaLv = ParseFirstInt(valItems[2].Text.Split('/')[0]) ?? 0;
                card.ArLv = ParseFirstInt(valItems[3].Text.Split('/')[0]) ?? 0;
                recognizedAny = card.Level > 0 || card.Skill > 0 || card.SaLv > 0 || card.ArLv > 0;
            }
            else if (!info1Mode && (card.Hp == 0 || card.Atk == 0) && valItems.Count >= 3)
            {
                valItems.Sort((a, b) => a.Box.Y.CompareTo(b.Box.Y));
                if (card.Level == 0) card.Level = ParseFirstInt(valItems[0].Text.Split('/')[0]) ?? 0;
                if (valItems.Count >= 4)
                {
                    if (card.Skill == 0)
                    {
                        var parts = valItems[1].Text.Split('/');
                        card.Skill = ParseFirstInt(parts[0]) ?? 0;
                        if (parts.Length >= 2 && card.SaLv == 0)
                            card.SaLv = ParseFirstInt(parts[1]) ?? 0;
                    }
                    if (card.Hp == 0) card.Hp = ParseFirstInt(valItems[2].Text) ?? 0;
                    if (card.Atk == 0) card.Atk = ParseFirstInt(valItems[3].Text) ?? 0;
                }
                recognizedAny = card.Level > 0 || card.Hp > 0 || card.Atk > 0;
            }

            if (!recognizedAny)
                continue;

            if (!info1Mode && useTypeB && seedValItems.Count >= 4)
            {
                seedValItems.Sort((a, b) => a.Box.Y.CompareTo(b.Box.Y));
                card.SLevel = ParseFirstInt(seedValItems[0].Text) ?? 0;
                card.SSkill = ParseFirstInt(seedValItems[1].Text) ?? 0;
                card.SHp = ParseFirstInt(seedValItems[2].Text) ?? 0;
                card.SAtk = ParseFirstInt(seedValItems[3].Text) ?? 0;
            }

            if (!info1Mode && !string.IsNullOrEmpty(arName))
            {
                var arRoi = new MaaRect(595, cardTop, 145, Math.Max(40, cardBottom - cardTop));
                var arReco = context.RunRecognition("TraverseMatch", frame, BuildTraverseArOverride(arName, arRoi));
                card.ArMatched = Wave2ActionHelpers.IsRecognitionHit(arReco);
                if (card.ArMatched)
                {
                    if (!card.ArMatchedNames.Contains(arName, StringComparer.Ordinal))
                        card.ArMatchedNames.Add(arName);
                }
                else
                {
                    card.ArName = "";
                }
            }

            cards.Add(card);
            idx++;
        }

        return (cards, fingerprints);
    }

    private void EnrichCardsWithCharacterAndAr(
        IMaaActionContext context,
        MaaBgrFrame frame,
        List<SupportCandidateCard> cards,
        List<SupportTargetCharacter> targetChars,
        HashSet<string> targetArNames,
        string matchLogic,
        TraverseMetadataCatalog metadata,
        bool needsElement,
        List<SupportTargetCharacter>? identifyChars = null)
    {
        var charsToIdentify = identifyChars ?? targetChars;
        if (cards.Count == 0 || (charsToIdentify.Count == 0 && targetArNames.Count == 0))
            return;

        var charFallback = new List<SupportCandidateCard>();
        var arFallback = new List<SupportCandidateCard>();
        var avatarIndex = _avatarIndexProvider();
        var realFrame = IsRealImage(frame);
        var v2CharReady = avatarIndex is not null && avatarIndex.CharCount > 0 && realFrame;
        var v2ArReady = avatarIndex is not null && avatarIndex.ArCount > 0 && realFrame;
        var v2Ready = (charsToIdentify.Count > 0 && v2CharReady) || (targetArNames.Count > 0 && v2ArReady);

        if (v2Ready)
        {
            foreach (var card in cards)
            {
                if (card.BandY1 <= card.BandY0)
                {
                    if (charsToIdentify.Count > 0) charFallback.Add(card);
                    if (targetArNames.Count > 0) arFallback.Add(card);
                    continue;
                }

                if (charsToIdentify.Count > 0)
                {
                    if (!v2CharReady)
                    {
                        charFallback.Add(card);
                    }
                    else if (string.IsNullOrEmpty(card.CharacterName))
                    {
                        var avRoi = new MaaRect(488, card.BandY0, 104, card.BandY1 - card.BandY0);
                        var hit = AvatarIdentifierV2.IdentifyAvatarRegion(frame, avRoi, avatarIndex);
                        if (hit.Matched && !string.IsNullOrEmpty(hit.CharacterName))
                        {
                            card.CharacterName = hit.CharacterName.Trim().ToLowerInvariant();
                            card.CharacterId = hit.CharacterId;
                            if (!string.IsNullOrEmpty(hit.Element) &&
                                (string.IsNullOrEmpty(card.Element) || card.Element is "default" or "god"))
                            {
                                card.Element = hit.Element.Trim().ToLowerInvariant();
                            }
                            if (hit.ElementUnknown && needsElement)
                                charFallback.Add(card);
                        }
                        else
                        {
                            charFallback.Add(card);
                        }
                    }
                }

                if (targetArNames.Count > 0)
                {
                    if (!v2ArReady)
                    {
                        arFallback.Add(card);
                    }
                    else
                    {
                        var arEmpty = IsEmptyArSlot(frame, card.BandY0, card.BandY1);
                        var wantAr = string.IsNullOrEmpty(card.ArName) && !arEmpty;
                        if (arEmpty)
                        {
                            card.ArName = "";
                            card.ArMatched = false;
                        }

                        if (wantAr)
                        {
                            var arRoi = new MaaRect(611, card.BandY0, 104, card.BandY1 - card.BandY0);
                            var arHit = AvatarIdentifierV2.IdentifyArRegion(frame, arRoi, avatarIndex);
                            if (arHit.Matched && !string.IsNullOrEmpty(arHit.ArKey))
                            {
                                card.ArName = arHit.ArKey;
                                card.ArMatched = true;
                                if (!card.ArMatchedNames.Contains(arHit.ArKey, StringComparer.Ordinal))
                                    card.ArMatchedNames.Add(arHit.ArKey);
                            }
                            else
                            {
                                arFallback.Add(card);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            if (charsToIdentify.Count > 0) charFallback.AddRange(cards);
            if (targetArNames.Count > 0) arFallback.AddRange(cards);
        }

        if (charsToIdentify.Count > 0 && charFallback.Count > 0)
        {
            foreach (var tchar in charsToIdentify)
            {
                var variantIds = new List<int>();
                if (tchar.VariantId > 0)
                {
                    variantIds.Add(tchar.VariantId);
                }
                else if (metadata.CharacterEntries.TryGetValue(tchar.Name, out var cmap))
                {
                    var keys = new List<string>(cmap.Keys);
                    keys.Sort(StringComparer.Ordinal);
                    foreach (var k in keys)
                        if (int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv))
                            variantIds.Add(iv);
                }
                if (variantIds.Count == 0)
                    variantIds.Add(1);

                foreach (var curVid in variantIds)
                {
                    var res = context.RunRecognition(
                        "TraverseMatch",
                        frame,
                        BuildTraverseCharOverride(tchar.Name, curVid, new MaaRect(450, 165, 165, 550)));
                    if (!Wave2ActionHelpers.IsRecognitionHit(res) || res is null)
                        continue;

                    var boxes = ExtractTraverseBoxes(res);
                    var charElems = metadata.GetCharacterElements(tchar.Name, curVid);
                    var charElem = charElems.Count > 0 ? charElems[0] : "";

                    foreach (var b in boxes)
                    {
                        var cy = b.Y + b.Height / 2.0;
                        foreach (var card in charFallback)
                        {
                            if (cy >= card.BandY0 - 8 && cy <= card.BandY1 + 8)
                            {
                                card.CharacterName = tchar.Name;
                                card.CharacterId = curVid;
                                if (!string.IsNullOrEmpty(charElem))
                                    card.Element = charElem;
                            }
                        }
                    }
                }
            }
        }

        if (targetArNames.Count > 0 && arFallback.Count > 0)
        {
            var targetCharNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targetChars) targetCharNames.Add(t.Name);
            var sortedArNames = new List<string>(targetArNames);
            sortedArNames.Sort(StringComparer.Ordinal);
            foreach (var card in arFallback)
            {
                if (matchLogic == "AND" && targetCharNames.Count > 0 &&
                    !targetCharNames.Contains(card.CharacterName))
                {
                    continue;
                }
                if (card.BandY1 <= card.BandY0)
                    continue;

                var arRoi = new MaaRect(595, card.BandY0, 145, Math.Max(40, card.BandY1 - card.BandY0));
                var matchedAr = "";
                foreach (var arName in sortedArNames)
                {
                    var arRes = context.RunRecognition("TraverseMatch", frame, BuildTraverseArOverride(arName, arRoi));
                    if (Wave2ActionHelpers.IsRecognitionHit(arRes))
                    {
                        matchedAr = arName;
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(matchedAr))
                {
                    card.ArName = matchedAr;
                    card.ArMatched = true;
                    if (!card.ArMatchedNames.Contains(matchedAr, StringComparer.Ordinal))
                        card.ArMatchedNames.Add(matchedAr);
                }
                else
                {
                    card.ArName = "";
                    card.ArMatched = false;
                }
            }
        }
    }

    private MaaRect? RelocateSelectedBox(IMaaActionContext context, SupportCandidateCard target, int viewMode)
    {
        MaaRect? FindOnScreen(MaaBgrFrame curImg)
        {
            var (liveCards, _) = viewMode == 1
                ? ScanInfo1Fields(context, curImg, null, 0, 0, requireOcr: false, readLevel: true)
                : ScanLivePageCards(context, curImg, false, false, null, null, 0, 0);
            _log?.Invoke($"[SelectSupport] relocate view={viewMode} parsed={liveCards.Count} target=player:{target.PlayerName} lv:{target.Level} hp:{target.Hp} atk:{target.Atk}");
            foreach (var c in liveCards)
            {
                var matched = MatchesTargetIdentity(context, curImg, c, target, viewMode);
                _log?.Invoke($"[SelectSupport] relocate candidate=player:{c.PlayerName} lv:{c.Level} hp:{c.Hp} atk:{c.Atk} matched={matched}");
                if (matched)
                    return c.Box;
            }
            return null;
        }

        if (!context.TryCaptureScreenPooled(out var imgLease))
            return null;
        MaaRect? box;
        using (imgLease)
        {
            var img = imgLease.Frame;
            if (!IsRealImage(img) || img is null)
                return null;
            box = FindOnScreen(img);
        }
        if (box.HasValue)
            return box;

        // Half-page correction swipe in case of slight overscroll
        context.RunAction(
            "UtilsSwipe",
            SwipeListBox,
            "",
            Wave2ActionHelpers.BuildUtilsSwipeOverride(new MaaRect(500, 480, 5, 5), new MaaRect(500, 220, 5, 5)));
        if (!context.TryCaptureScreenPooled(out var img2Lease))
            return null;
        using (img2Lease)
        {
            var img2 = img2Lease.Frame;
            return IsRealImage(img2) && img2 is not null ? FindOnScreen(img2) : null;
        }
    }

    private bool MatchesTargetIdentity(
        IMaaActionContext context,
        MaaBgrFrame curImg,
        SupportCandidateCard candidate,
        SupportCandidateCard target,
        int viewMode)
    {
        var targetPlayer = (target.PlayerName ?? "").Trim();
        var playerMatch = !string.IsNullOrEmpty(targetPlayer) &&
            string.Equals(candidate.PlayerName, targetPlayer, StringComparison.Ordinal);

        bool fullStatMatch;
        if (viewMode == 1)
        {
            fullStatMatch = target.Level > 0 && candidate.Level == target.Level && candidate.ArLv == target.ArLv;
        }
        else
        {
            fullStatMatch = target.Hp > 0 && candidate.Hp == target.Hp &&
                candidate.Atk == target.Atk && candidate.Level == target.Level;
        }

        if (playerMatch)
        {
            if (viewMode == 1)
            {
                if (target.Level > 0 && candidate.Level > 0 && candidate.Level != target.Level) return false;
                if (target.ArLv > 0 && candidate.ArLv > 0 && candidate.ArLv != target.ArLv) return false;
            }
            else
            {
                if (target.Level > 0 && candidate.Level > 0 && candidate.Level != target.Level) return false;
                if (target.Hp > 0 && candidate.Hp > 0 && candidate.Hp != target.Hp) return false;
                if (target.Atk > 0 && candidate.Atk > 0 && candidate.Atk != target.Atk) return false;
            }
        }
        else if (!fullStatMatch)
        {
            return false;
        }

        var targetChar = (target.CharacterName ?? "").Trim().ToLowerInvariant();
        var targetAr = (target.ArName ?? "").Trim();
        if (!string.IsNullOrEmpty(targetChar) || !string.IsNullOrEmpty(targetAr))
        {
            var cChar = (candidate.CharacterName ?? "").Trim().ToLowerInvariant();
            var cCid = candidate.CharacterId;
            var cAr = (candidate.ArName ?? "").Trim();
            var bandY0 = candidate.BandY0 > 0 ? candidate.BandY0 : Math.Max(165, candidate.Box.Y - 22);
            var bandY1 = candidate.BandY1 > bandY0 ? candidate.BandY1 : Math.Min(715, candidate.Box.Y + candidate.Box.Height + 15);

            var avatarIndex = _avatarIndexProvider();
            if (!string.IsNullOrEmpty(targetChar) && string.IsNullOrEmpty(cChar) &&
                avatarIndex is not null && avatarIndex.CharCount > 0 && bandY1 > bandY0)
            {
                var hit = AvatarIdentifierV2.IdentifyAvatarRegion(curImg, new MaaRect(488, bandY0, 104, bandY1 - bandY0), avatarIndex);
                if (hit.Matched && !string.IsNullOrEmpty(hit.CharacterName))
                {
                    cChar = hit.CharacterName.Trim().ToLowerInvariant();
                    cCid = hit.CharacterId;
                }
            }

            if (!string.IsNullOrEmpty(targetAr) && string.IsNullOrEmpty(cAr) &&
                avatarIndex is not null && avatarIndex.ArCount > 0 && bandY1 > bandY0 &&
                !IsEmptyArSlot(curImg, bandY0, bandY1))
            {
                var arHit = AvatarIdentifierV2.IdentifyArRegion(curImg, new MaaRect(611, bandY0, 104, bandY1 - bandY0), avatarIndex);
                if (arHit.Matched && !string.IsNullOrEmpty(arHit.ArKey))
                    cAr = arHit.ArKey;
            }

            var isNonBlank = ComputeFrameStdSampled(curImg) >= 5.0;
            if (!string.IsNullOrEmpty(targetChar) && string.IsNullOrEmpty(cChar) && isNonBlank && bandY1 > bandY0)
            {
                var reco = context.RunRecognition(
                    "TraverseMatch",
                    curImg,
                    BuildTraverseCharOverride(targetChar, target.CharacterId, new MaaRect(450, bandY0, 165, Math.Max(40, bandY1 - bandY0))));
                if (Wave2ActionHelpers.IsRecognitionHit(reco))
                {
                    cChar = targetChar;
                    cCid = target.CharacterId;
                }
            }

            if (!string.IsNullOrEmpty(targetAr) && string.IsNullOrEmpty(cAr) && isNonBlank && bandY1 > bandY0 &&
                !IsEmptyArSlot(curImg, bandY0, bandY1))
            {
                var arReco = context.RunRecognition(
                    "TraverseMatch",
                    curImg,
                    BuildTraverseArOverride(targetAr, new MaaRect(595, bandY0, 145, Math.Max(40, bandY1 - bandY0))));
                if (Wave2ActionHelpers.IsRecognitionHit(arReco))
                    cAr = targetAr;
            }

            if (!string.IsNullOrEmpty(targetChar))
            {
                if (!string.IsNullOrEmpty(cChar))
                {
                    if (!string.Equals(cChar, targetChar, StringComparison.Ordinal))
                        return false;
                    if (target.CharacterId > 0 && cCid > 0 && cCid != target.CharacterId)
                        return false;
                }
                else if (isNonBlank)
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(targetAr))
            {
                if (!string.IsNullOrEmpty(cAr))
                {
                    if (!string.Equals(cAr, targetAr, StringComparison.Ordinal))
                        return false;
                }
                else if (isNonBlank)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void IdentifyWinnerCardIfNeeded(IMaaActionContext context, SupportCandidateCard card, MaaRect rawBox)
    {
        var avatarIndex = _avatarIndexProvider();
        if (avatarIndex is null || (avatarIndex.CharCount == 0 && avatarIndex.ArCount == 0))
            return;
        var needChar = string.IsNullOrEmpty(card.CharacterName);
        var needAr = string.IsNullOrEmpty(card.ArName);
        if (!needChar && !needAr)
            return;

        if (!Wave2ActionHelpers.TryGetCachedOrCaptureScreenPooled(context, out var imgLease))
            return;

        using (imgLease)
        {
            var img = imgLease.Frame;
            if (!IsRealImage(img) || img is null)
                return;

            var bandY0 = card.BandY1 > card.BandY0 ? card.BandY0 : Math.Max(165, rawBox.Y - 22);
            var bandY1 = card.BandY1 > card.BandY0 ? card.BandY1 : Math.Min(715, rawBox.Y + rawBox.Height + 15);
            if (bandY1 <= bandY0)
                return;

            if (needChar && avatarIndex.CharCount > 0)
            {
                var hit = AvatarIdentifierV2.IdentifyAvatarRegion(img, new MaaRect(488, bandY0, 104, bandY1 - bandY0), avatarIndex);
                if (hit.Matched && !string.IsNullOrEmpty(hit.CharacterName))
                {
                    card.CharacterName = hit.CharacterName.Trim().ToLowerInvariant();
                    card.CharacterId = hit.CharacterId;
                }
            }
            if (needAr && avatarIndex.ArCount > 0 && !IsEmptyArSlot(img, bandY0, bandY1))
            {
                var arHit = AvatarIdentifierV2.IdentifyArRegion(img, new MaaRect(611, bandY0, 104, bandY1 - bandY0), avatarIndex);
                if (arHit.Matched && !string.IsNullOrEmpty(arHit.ArKey))
                {
                    card.ArName = arHit.ArKey;
                    card.ArMatched = true;
                }
            }
        }
    }

    private void ScrollSupportToTop(IMaaActionContext context, int swipesHint, int viewMode)
    {
        var steps = Math.Clamp(swipesHint + 1, 1, 10);
        List<string>? prevFp = null;
        for (var i = 0; i < steps; i++)
        {
            if (context.IsStopping)
                return;
            SwipeSupportList(context, down: false);
            if (i >= 1 || steps <= 2)
            {
                if (!context.TryCaptureScreenPooled(out var imgLease))
                    continue;
                List<string> curFp;
                using (imgLease)
                {
                    var img = imgLease.Frame;
                    if (!IsRealImage(img) || img is null)
                        continue;
                    (_, curFp) = viewMode == 1
                        ? ScanInfo1Fields(context, img, null, 0, 0, requireOcr: false, readLevel: true)
                        : ScanLivePageCards(context, img, false, false, null, null, 0, 0);
                }
                if (curFp.Count > 0 && prevFp is not null && curFp.SequenceEqual(prevFp, StringComparer.Ordinal))
                    return;
                prevFp = curFp;
            }
        }
    }

    private static void SwipeSupportList(IMaaActionContext context, bool down, SupportScrollStream.ScrollFrameSig? prevSig = null)
    {
        var begin = down ? new MaaRect(500, 640, 5, 5) : new MaaRect(500, 180, 5, 5);
        var end = down ? new MaaRect(500, 180, 5, 5) : new MaaRect(500, 660, 5, 5);
        context.RunAction(
            "UtilsSwipe",
            SwipeListBox,
            "",
            Wave2ActionHelpers.BuildUtilsSwipeOverride(
                begin,
                end,
                durationMs: 280,
                endHoldMs: 220,
                disablePreWaitFreezes: true));

        if (!Wave2ActionHelpers.SleepStoppableMs(context, 120) || prevSig is null)
            return;

        bool TryCaptureSettleSig(out SupportScrollStream.ScrollFrameSig? sig, out float diff)
        {
            sig = null;
            diff = 0f;
            if (!context.TryCaptureScreenPooled(out var lease))
                return false;
            using (lease)
            {
                var frame = lease.Frame;
                if (frame is null || !frame.IsStandard720pBgr || ComputeFrameStdSampled(frame) < 5.0 || LocateCardRowsFast(frame).Count == 0)
                    return false;
                _ = SupportScrollStream.EstimateScrollDy(prevSig, frame, out sig, out diff, maxDy: ScrollStreamMaxDy);
                return true;
            }
        }

        if (!TryCaptureSettleSig(out var sig1, out var diffFromPrev))
            return;

        if (diffFromPrev < 1.5f)
        {
            if (!Wave2ActionHelpers.SleepStoppableMs(context, 120) ||
                !TryCaptureSettleSig(out sig1, out diffFromPrev) ||
                diffFromPrev < 1.5f)
            {
                return;
            }
        }

        if (!Wave2ActionHelpers.SleepStoppableMs(context, 60) || sig1 is null)
            return;

        if (!context.TryCaptureScreenPooled(out var settleLease2))
            return;
        var stillMoving = false;
        using (settleLease2)
        {
            var f2 = settleLease2.Frame;
            if (f2 is null || !f2.IsStandard720pBgr || ComputeFrameStdSampled(f2) < 5.0)
                return;
            var (dy2, _) = SupportScrollStream.EstimateScrollDy(sig1, f2, out _, out var diff2, maxDy: ScrollStreamMaxDy);
            stillMoving = diff2 >= 1.5f && MathF.Abs(dy2) >= 2.0f;
        }

        if (stillMoving)
            Wave2ActionHelpers.SleepStoppableMs(context, 60);
    }

    private static MaaRect ComputeSafeClickBox(int bandTop, int bandBottom)
    {
        var yMin = Math.Clamp(bandTop + 28, 195, 685);
        var yMax = Math.Clamp(bandBottom - 28, 195, 685);
        if (yMax - yMin < 20)
        {
            var mid = Math.Clamp((bandTop + bandBottom) / 2, 205, 675);
            return new MaaRect(730, mid - 10, 220, 20);
        }
        return new MaaRect(730, yMin, 220, Math.Min(95, yMax - yMin));
    }

    private static bool TryReadHaaTextRoi(
        IHaaTextOcrEngine haaOcr,
        MaaBgrFrame frame,
        MaaRect roi,
        HaaTextLanguage lang,
        HaaTextMode mode,
        out string text)
    {
        text = "";
        try
        {
            var crop = TinyOcrBridge.SliceFrameRoi(frame, roi);
            var read = haaOcr.ReadLineBgr(in crop, lang, mode);
            if (read.Accepted && read.Confidence >= 0.75f && !string.IsNullOrWhiteSpace(read.Text))
            {
                text = read.Text.Trim();
                return true;
            }
        }
        catch
        {
            // Fall through to UtilsOCR.
        }
        return false;
    }

    private static bool CheckStreamScrollStopOrAdvance(
        MaaBgrFrame frame,
        ref SupportScrollStream.ScrollFrameSig? prevSig,
        ref float scrollY)
    {
        if (prevSig is null || !frame.IsStandard720pBgr || ComputeFrameStdSampled(frame) < 5.0 || LocateCardRowsFast(frame).Count == 0)
            return false;

        var (dy, corr) = SupportScrollStream.EstimateScrollDy(prevSig, frame, out var nextSig, out var staticDiff, maxDy: ScrollStreamMaxDy);
        if (staticDiff < 1.2f && corr >= 0.99f && MathF.Abs(dy) < 2.0f)
            return true;

        prevSig = nextSig;
        if (corr >= 0.75f)
            scrollY += dy;
        return false;
    }

    private static List<SupportCandidateCard> DeduplicateScrolledCards(
        MaaBgrFrame frame,
        List<SupportCandidateCard> cards,
        float scrollY,
        List<(float YWorld, float[] AvatarFp, SupportCandidateCard Card)> seen)
    {
        if (cards.Count == 0 || !frame.IsStandard720pBgr || ComputeFrameStdSampled(frame) < 5.0 || LocateCardRowsFast(frame).Count == 0)
            return cards;

        var kept = new List<SupportCandidateCard>(cards.Count);
        foreach (var card in cards)
        {
            if (card.BandY1 <= card.BandY0)
            {
                kept.Add(card);
                continue;
            }

            var avRoi = new MaaRect(488, card.BandY0, 104, card.BandY1 - card.BandY0);
            var fp = SupportScrollStream.ExtractAvatarFingerprint(frame, avRoi);
            var yc = 0.5f * (card.BandY0 + card.BandY1);
            var yWorld = yc + scrollY;

            var duplicate = false;
            foreach (var prev in seen)
            {
                if (MathF.Abs(yWorld - prev.YWorld) <= 55.0f &&
                    SupportScrollStream.DotFingerprint(fp, prev.AvatarFp) >= 0.88f &&
                    card.Level == prev.Card.Level &&
                    card.Hp == prev.Card.Hp &&
                    card.Atk == prev.Card.Atk)
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                seen.Add((yWorld, fp, card));
                kept.Add(card);
            }
        }
        return kept;
    }

    private static bool LegacyCardMatchesAllKeywords(
        SupportCandidateCard card,
        List<(string Key, int Threshold)> keywords,
        bool requireAr)
    {
        if (requireAr && !card.ArMatched)
            return false;
        foreach (var (k, thr) in keywords)
        {
            if (ReadMetricInt(card, k) < thr)
                return false;
        }
        return true;
    }

    private bool IsStillOnSupportScreenAndNotLoading(IMaaActionContext context)
    {
        if (!context.TryCaptureScreenPooled(out var frameLease))
            return false;

        using (frameLease)
        {
            var frame = frameLease.Frame;
            if (!IsRealImage(frame) || frame is null || ComputeFrameStdSampled(frame) < 5.0)
                return false;

            if (IsLoadingIndicatorVisible(context, frame))
                return false;

            return IsStillOnSupportScreen(context, frame);
        }
    }

    private bool ClickSupportCardWithVerify(
        IMaaActionContext context,
        SupportCandidateCard target,
        MaaRect initialBox,
        int relocView)
    {
        ClickSupportCardBox(context, initialBox, preferSupportButton: false);
        if (VerifyLeftSupportScreen(context))
            return true;

        if (!IsStillOnSupportScreenAndNotLoading(context))
            return true;

        _log?.Invoke("[SelectSupport] still on support screen after initial click; re-locating and retrying yellow SUPPORT button.");
        var retryBox = RelocateSelectedBox(context, target, relocView);
        if (!retryBox.HasValue)
        {
            if (!IsStillOnSupportScreenAndNotLoading(context))
                return true;

            _log?.Invoke("[SelectSupport] unable to relocate target card while still on support screen; failing closed instead of clicking stale box.");
            return false;
        }

        ClickSupportCardBox(context, retryBox.Value, preferSupportButton: true);
        return VerifyLeftSupportScreen(context);
    }

    private bool VerifyLeftSupportScreen(IMaaActionContext context)
    {
        for (var poll = 0; poll < 3; poll++)
        {
            if (!Wave2ActionHelpers.SleepStoppableMs(context, 400))
                return false;

            if (!context.TryCaptureScreenPooled(out var frameLease))
                return true;

            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (!IsRealImage(frame) || frame is null || ComputeFrameStdSampled(frame) < 5.0)
                    return true;

                if (IsLoadingIndicatorVisible(context, frame))
                    return true;

                if (!IsStillOnSupportScreen(context, frame))
                    return true;
            }
        }

        return false;
    }

    private bool IsStillOnSupportScreen(IMaaActionContext context, MaaBgrFrame frame)
    {
        if (frame.IsStandard720pBgr && LocateCardRowsFast(frame).Count > 0)
            return true;

        var rankRes = context.RunRecognition(
            "UtilsOCR",
            frame,
            Wave2ActionHelpers.BuildUtilsOcrOverride(SupportRankRoi, ["RANK", "Rank"]));
        if (Wave2ActionHelpers.IsRecognitionHit(rankRes))
            return true;

        return false;
    }

    private void ClickSupportCardBox(IMaaActionContext context, MaaRect rawBox, bool preferSupportButton = false)
    {
        if (preferSupportButton)
        {
            var cy = Math.Clamp(rawBox.Y + rawBox.Height / 2, 195, 685);
            context.Click(SupportButtonCenterX, cy);
            return;
        }

        var rng = _randomInt ?? ((min, max) => Random.Shared.Next(min, max + 1));
        int x1;
        int y1;
        if (rawBox.X >= 650)
        {
            var padX = Math.Max(1, rawBox.Width / 5);
            var padY = Math.Max(1, rawBox.Height / 5);
            x1 = Math.Max(0, rawBox.X + rng(padX, Math.Max(padX, rawBox.Width - padX)));
            y1 = Math.Clamp(rawBox.Y + rng(padY, Math.Max(padY, rawBox.Height - padY)), 195, 685);
        }
        else if (rawBox.Width >= 60)
        {
            x1 = Math.Min(940, Math.Max(730, rawBox.X + rawBox.Width + 150));
            y1 = Math.Clamp(rawBox.Y + rawBox.Height / 2, 195, 685);
        }
        else
        {
            x1 = Math.Max(0, rawBox.X + rng(0, Math.Max(1, rawBox.Width)));
            y1 = Math.Clamp(rawBox.Y + rng(0, Math.Max(1, rawBox.Height)), 195, 685);
        }
        context.Click(x1, y1);
    }

    private string? ResolveReplayDumpPath()
    {
        if (_replayDumpPathOverride is not null)
            return string.IsNullOrWhiteSpace(_replayDumpPathOverride) ? null : _replayDumpPathOverride.Trim();
        var env = Environment.GetEnvironmentVariable(ReplayEnvVar);
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    private static JsonObject BuildSanitizedReplayCard(SupportCandidateCard card, int pageIndex, int slotIndex)
    {
        var cname = (card.CharacterName ?? "").Trim().ToLowerInvariant();
        string charIdStr;
        if (!string.IsNullOrEmpty(cname))
            charIdStr = card.CharacterId > 0 ? $"{cname}_{card.CharacterId:D2}" : cname;
        else
            charIdStr = card.CharacterId > 0 ? card.CharacterId.ToString(CultureInfo.InvariantCulture) : "";

        var arId = !string.IsNullOrWhiteSpace(card.ArName)
            ? card.ArName.Trim()
            : (card.ArMatchedNames.Count > 0 ? card.ArMatchedNames[0].Trim() : "");

        return new JsonObject
        {
            ["character_id"] = charIdStr,
            ["ar_id"] = arId,
            ["element"] = (card.Element ?? "").Trim().ToLowerInvariant(),
            ["Level"] = card.Level > 0 ? card.Level : card.SLevel,
            ["HP"] = card.Hp > 0 ? card.Hp : card.SHp,
            ["ATK"] = card.Atk > 0 ? card.Atk : card.SAtk,
            ["S.A.Lv"] = card.SaLv,
            ["Skill"] = card.Skill > 0 ? card.Skill : card.SSkill,
            ["AR_Lv"] = card.ArLv,
            ["is_friend"] = card.IsFriend,
            ["page_index"] = pageIndex,
            ["slot_index"] = slotIndex
        };
    }

    private static string ResolveSupportTabTemplate(TraverseMetadataCatalog metadata, string tabKey)
    {
        var key = tabKey == "god" ? "default" : tabKey;
        var fromUi = metadata.GetUiTemplate("support", key);
        if (!string.IsNullOrEmpty(fromUi))
            return fromUi;
        return ElementTabX.ContainsKey(key) ? $"fight/support/support_{key}.png" : "";
    }

    private static List<MaaRect> ExtractTraverseBoxes(MaaRecognitionDetail reco)
    {
        var boxes = new List<MaaRect>();
        if (!string.IsNullOrWhiteSpace(reco.RawDetailJson))
        {
            try
            {
                if (JsonNode.Parse(reco.RawDetailJson) is JsonObject obj)
                {
                    foreach (var (k, v) in obj)
                    {
                        if (k.StartsWith("res_", StringComparison.Ordinal) &&
                            v is JsonObject rObj &&
                            rObj["box"] is JsonArray bArr && bArr.Count >= 4)
                        {
                            boxes.Add(new MaaRect(
                                (int)Math.Round(SupportRuleEngine.ToNumber(bArr[0])),
                                (int)Math.Round(SupportRuleEngine.ToNumber(bArr[1])),
                                (int)Math.Round(SupportRuleEngine.ToNumber(bArr[2])),
                                (int)Math.Round(SupportRuleEngine.ToNumber(bArr[3]))));
                        }
                    }
                }
            }
            catch
            {
                // Fall back to top-level box.
            }
        }
        if (boxes.Count == 0 && reco.Box.HasValue && Wave2ActionHelpers.IsPositiveRect(reco.Box.Value))
            boxes.Add(reco.Box.Value);
        return boxes;
    }

    private static string BuildTraverseCharOverride(string charName, int variantId, MaaRect roi)
    {
        var cp = new JsonObject
        {
            ["name"] = charName,
            ["roi"] = Wave2ActionHelpers.ToRectArray(roi)
        };
        if (variantId > 0)
            cp["id"] = variantId;
        return new JsonObject
        {
            ["TraverseMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JsonObject
                    {
                        ["custom_recognition"] = "TraverseMatch",
                        ["custom_recognition_param"] = cp
                    }
                }
            }
        }.ToJsonString();
    }

    private static string BuildTraverseArOverride(string arName, MaaRect roi)
    {
        return new JsonObject
        {
            ["TraverseMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JsonObject
                    {
                        ["custom_recognition"] = "TraverseMatch",
                        ["custom_recognition_param"] = new JsonObject
                        {
                            ["AR"] = new JsonObject { ["name"] = arName },
                            ["roi"] = Wave2ActionHelpers.ToRectArray(roi)
                        }
                    }
                }
            }
        }.ToJsonString();
    }

    private static bool IsStatLabel(string label, string kind)
    {
        var low = (label ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(low)) return false;
        return kind switch
        {
            // "Level" must NOT swallow "Skill/S.A.Lv" or "AR_Lv" labels (they contain "lv" too):
            // the Skill label used to overwrite card.Level with the Skill value, so the same
            // card re-parsed across frames flipped Level (90 vs 100) and RelocateSelectedBox
            // rejected the winner. Keep Level strict: no "skil", no "s.a", no "ar".
            "Level" => (low.Contains("level", StringComparison.Ordinal) || low.Contains("lv", StringComparison.Ordinal)) &&
                       !low.Contains("skil", StringComparison.Ordinal) &&
                       !low.Contains("s.a", StringComparison.Ordinal) &&
                       !low.Contains("ar", StringComparison.Ordinal),
            "Skill" => low.Contains("skil", StringComparison.Ordinal) || low.Contains("s.a", StringComparison.Ordinal) || low.Contains(".a.lv", StringComparison.Ordinal),
            "SkillOnly" => low.Contains("skil", StringComparison.Ordinal) && !low.Contains("s.a", StringComparison.Ordinal),
            "SAOnly" => (low.Contains("s.a", StringComparison.Ordinal) || low.Contains(".a.lv", StringComparison.Ordinal)) && !low.Contains("skil", StringComparison.Ordinal),
            "AR_Lv" => low.Contains("ar", StringComparison.Ordinal) && (low.Contains("lv", StringComparison.Ordinal) || low.Contains("level", StringComparison.Ordinal)),
            "HP" => low.Contains("hp", StringComparison.Ordinal),
            "ATK" => low.Contains("atk", StringComparison.Ordinal),
            _ => false
        };
    }

    private static int? ParseFirstInt(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        var val = 0;
        var found = false;
        foreach (var ch in text)
        {
            if (char.IsAsciiDigit(ch))
            {
                val = val * 10 + (ch - '0');
                found = true;
            }
        }
        return found ? val : null;
    }

    private static bool TryParsePureDigits(string? text, int minLen, int maxLen, out int value)
    {
        value = 0;
        var s = (text ?? "").Trim();
        if (s.Length < minLen || s.Length > maxLen)
            return false;
        foreach (var ch in s)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseLevelValue(string? text, out int value)
    {
        value = 0;
        var s = (text ?? "").Trim();
        if (string.IsNullOrEmpty(s))
            return false;
        var slash = s.IndexOf('/');
        var left = slash >= 0 ? s[..slash] : s;
        if (slash >= 0)
        {
            var right = s[(slash + 1)..];
            if (right.Length is < 1 or > 3 || !right.All(char.IsAsciiDigit))
                return false;
        }
        return TryParsePureDigits(left, 1, 3, out value);
    }

    private static int ComputeAvatarBucket(MaaBgrFrame frame, int ctop, int cbot)
    {
        var y0 = Math.Min(cbot, ctop + 16);
        var y1 = Math.Max(ctop + 16, cbot - 16);
        if (y1 <= y0 || frame.Width < 576)
            return 0;
        long sum = 0;
        var count = 0;
        var data = frame.Data;
        var stride = frame.Stride;
        for (var y = y0; y < y1; y += 8)
        {
            var row = y * stride;
            for (var x = 504; x < 576; x += 8)
            {
                var off = row + x * 3;
                sum += data[off] + data[off + 1] + data[off + 2];
                count += 3;
            }
        }
        return count > 0 ? (int)(sum / count) / 8 : 0;
    }

    private static double ComputeFrameStdSampled(MaaBgrFrame frame)
    {
        double sum = 0.0;
        double sumSq = 0.0;
        var count = 0;
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        for (var y = 0; y < frame.Height; y += 16)
        {
            var row = y * stride;
            for (var x = 0; x < frame.Width; x += 16)
            {
                var off = row + x * ch;
                for (var c = 0; c < 3; c++)
                {
                    var v = data[off + c];
                    sum += v;
                    sumSq += v * v;
                    count++;
                }
            }
        }
        if (count == 0) return 0.0;
        var mean = sum / count;
        return Math.Sqrt(Math.Max(0.0, sumSq / count - mean * mean));
    }

    private static bool IsRealImage(MaaBgrFrame? frame)
        => frame is not null && frame.Width >= 32 && frame.Height >= 32 && frame.Channels >= 3;

    private static void SafeGoBackHome(IMaaActionContext context)
    {
        try
        {
            if (!context.IsStopping)
                context.RunTask("Global.GoBackToHomePage");
        }
        catch
        {
            // Never propagate cleanup errors.
        }
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>().Trim()
            : "";
}
