using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

public sealed record AutoCombatStep(string Character, IReadOnlyList<string> Actions);

public sealed record AutoCombatOptions(bool AutoSkill, bool Speed4x, string Mode);

/// <summary>
/// Wave 3A native parity for Python AutoCombat (src/agent/custom/action/auto_combat.py)
/// and settlement loot/logging helpers from ap_goal.py.
/// Supports battle board stabilization + leader detection (fight/L.png), U/D/L/R/S grid drag
/// simulation &amp; swipe actions, MENU brightness defeat/wipe overlay detection, safe defeat
/// retreat (never spends Transient Stones), settlement loot &amp; AP consumption logging, and
/// auto_combat script/config execution.
/// </summary>
public sealed class AutoCombatAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "AutoCombat";
    public string Name => HandlerName;

    public const int UnitLength = 110;
    public const double MenuBrightMeanMin = 115.0;
    public const double MenuBrightP90Min = 175.0;
    public const int MenuBrightPadPx = 4;
    public const double MenuPatchMadMax = 28.0;
    public const int MenuFastHitsMax = 20;
    public const double MenuGlyphContrastMin = 40.0;
    private const string SafeGoBackPipelineOverrideJson =
        """{"Global.GoBackToHomePage":{"on_error":[]},"Global.RecoverToHomePage":{"on_error":[]}}""";

    public static readonly MaaRect ToolbarRoi = new(0, 0, 640, 66);
    public static readonly MaaRect FightRoi = new(643, 0, 636, 719);
    public static readonly MaaRect LeaderBoardRoi = new(647, 373, 583, 342);
    public static readonly MaaRect SkillRoi = new(649, 25, 629, 693);
    public static readonly MaaRect DefeatPromptRoi = new(120, 80, 1040, 560);
    public static readonly MaaRect QuestReturnRoi = new(120, 120, 1040, 520);
    public static readonly MaaRect TopBackRoi = new(4, 12, 301, 102);
    public static readonly MaaRect RetreatButtonRoi = new(160, 280, 960, 400);
    public static readonly MaaRect ReviveCheckRoi = new(120, 120, 1040, 320);
    public static readonly MaaRect DefeatExitRoi = new(120, 160, 1040, 540);
    public static readonly MaaRect TouchScreenRoi = new(424, 635, 426, 61);
    public static readonly MaaRect SettlementBackRoi = new(1020, 490, 240, 210);
    public static readonly MaaRect SettingsTabRoi = new(500, 70, 220, 65);
    public static readonly MaaRect SettingsBackRoi = new(1050, 85, 190, 65);
    public static readonly MaaRect SettingsSwitchesRoi = new(170, 210, 70, 300);
    public static readonly MaaRect SettlementGetCoinRoi = new(330, 105, 250, 48);

    public static readonly MaaRect[] SettlementItemCellRois = BuildSettlementItemCellRois();

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunTaskTargets: ["Global.AutoCombat.Enable", "Global.GoBackToHomePage"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    private static readonly string[] DefeatExpected =
    [
        @"GAME\s*OVER",
        "DEFEAT",
        @"QUEST\s*FAILED",
        "全队已被打倒",
        "全隊已被打倒",
        "已被打倒",
        "全滅しました",
        @"party.*defeated",
        "败北",
        "敗北",
        "全灭",
        "全滅",
        "任务失败",
        "任務失敗",
        @"是否.*复活",
        @"是否.*復活",
        "复活",
        "復活",
        @"Transient\s*Stone",
        "转光石",
        "轉光石",
        "転光石",
        @"撤退.*失去",
        @"撤退.*[（(].*AP",
        @"Give\s*Up",
        "Retire",
        "リタイア",
        "あきらめる"
    ];

    private static readonly string[] QuestReturnExpected =
    [
        "回任务画面", "返回任务画面", "クエスト一覧へ"
    ];

    private static readonly string[] TopBackExpected =
    [
        "^返回$", "^戻る$", "^Back$"
    ];

    private static readonly string[] RetreatExpected =
    [
        @"撤退.*", @"放弃.*", @"放棄.*", @"リタイア.*",
        @"あきらめる.*", @"Give\s*Up.*", @"Retire.*", @"Quit.*"
    ];

    private static readonly string[] ReviveKeywords =
    [
        "复活", "復活", "转光石", "轉光石", "転光石", "Transient", "Stone"
    ];

    private static readonly string[] ReviveCheckExpected =
    [
        "转光石", "転光石", "复活", "復活", @"Transient\s*Stone"
    ];

    private static readonly string[] DefeatExitBaseExpected =
    [
        "回任务画面", "返回任务画面", "クエスト一覧へ", @"To\s*Quest",
        "TOUCH SCREEN", "TOUCHSCREEN", "TOUCH",
        "继续", "繼續", "Continue",
        "返回", "戻る", "关闭", "閉じる"
    ];

    private static readonly string[] DefeatExitConfirmExpected =
    [
        "^确定$", "^確定$", "^是$", "^はい$", "^YES$", "^OK$"
    ];

    private static readonly string[] TouchScreenExpected =
    [
        "TOUCHSCREEN", "TOUCH", "SCREEN", "TOUCH SCREEN"
    ];

    private static readonly string[] SettlementBackExpected =
    [
        "再突入", "再次挑战", "Play Again", "再次挑戰", "继续", "繼續", "Continue"
    ];

    private static readonly string[] SettingsExpected = ["^设定$", "^設定$", "^Settings$"];
    private static readonly string[] SwitchesExpected = ["^ON$", "^OFF$"];

    private static readonly int[] AutoPollScheduleMs = [1000];
    private static readonly int[] RetreatClickScheduleMs = [800];
    private static readonly int[] RetreatRetryScheduleMs = [600, 800, 1000];

    private static bool TryExtractFirstPositiveCommaInt(ReadOnlySpan<char> s, out int value)
    {
        value = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) continue;
            var start = i;
            while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == ',')) i++;
            var raw = s[start..i].ToString().Replace(",", "", StringComparison.Ordinal);
            return int.TryParse(raw, out value) && value > 0;
        }
        return false;
    }

    private sealed class CombatRunState
    {
        public bool DetectCompleteError;
        public bool IsComplete;
        public bool IsFailed;
        public string FailureReason = "";
        public bool DefeatDetected;
        public int ExitConfirmHits;
        public int MenuVisibleTicks;
        public string CapturedLoot = "";
        public MaaRect? CachedMenuBox;
        public byte[]? CachedMenuLumaPatch;
        public int CachedFrameWidth;
        public int CachedFrameHeight;
        public int FastMenuHits;
    }

    private readonly string _workspaceRoot;
    private readonly string? _assetsDirectory;
    private readonly NativeSessionStore _sessions;
    private readonly AtomicStateStore _stateStore;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<string>? _log;
    private readonly Func<int, int, int>? _randomInt;
    private readonly int _activeDefeatCheckInterval;
    private readonly double _autoModeMaxWaitSec;
    private readonly double _scriptWaitMaxSec;
    private readonly double _optionsDeadlineSec;
    private readonly int _leaderFreezeTimeoutMs;

    public AutoCombatAction(
        string workspaceRoot,
        NativeSessionStore sessions,
        AtomicStateStore stateStore,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<DateTimeOffset>? clock = null,
        Action<string>? log = null,
        Func<int, int, int>? randomInt = null,
        int activeDefeatCheckInterval = 0,
        double autoModeMaxWaitSec = 180.0,
        double scriptWaitMaxSec = 300.0,
        double optionsDeadlineSec = 45.0,
        int leaderFreezeTimeoutMs = 15000,
        string? assetsDirectory = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _workspaceRoot = workspaceRoot ?? "";
        _assetsDirectory = assetsDirectory;
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard(clock);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _randomInt = randomInt;
        _activeDefeatCheckInterval = Math.Max(0, activeDefeatCheckInterval);
        _autoModeMaxWaitSec = autoModeMaxWaitSec > 0 ? autoModeMaxWaitSec : 180.0;
        _scriptWaitMaxSec = scriptWaitMaxSec > 0 ? scriptWaitMaxSec : 300.0;
        _optionsDeadlineSec = optionsDeadlineSec > 0 ? optionsDeadlineSec : 45.0;
        _leaderFreezeTimeoutMs = leaderFreezeTimeoutMs > 0 ? leaderFreezeTimeoutMs : 15000;
    }

    private static MaaRect[] BuildSettlementItemCellRois()
    {
        var rois = new MaaRect[8];
        var idx = 0;
        for (var row = 0; row < 2; row++)
        {
            for (var col = 0; col < 4; col++)
                rois[idx++] = new MaaRect(329 + col * 166, 325 + row * 170, 123, 50);
        }
        return rois;
    }

    /// <summary>
    /// Simulates U/D/L/R/S drag targets in pixel coordinates starting from startPos.
    /// U/D/L/R produce 4-int [x-8, y-8, 15, 15] target boxes; S produces 2-int [x, y] jitter point.
    /// </summary>
    public static List<int[]> BuildMoveEndPoints(
        IReadOnlyList<string> actionList,
        IReadOnlyList<int>? startPos = null,
        Func<int, int, int>? randomInt = null)
    {
        var curX = startPos is { Count: >= 2 } ? startPos[0] : 0;
        var curY = startPos is { Count: >= 2 } ? startPos[1] : 0;
        var rng = randomInt ?? ((min, maxInclusive) => Random.Shared.Next(min, maxInclusive + 1));

        var endPoints = new List<int[]>(actionList.Count);
        foreach (var raw in actionList)
        {
            var action = (raw ?? "").Trim().ToUpperInvariant();
            switch (action)
            {
                case "U":
                    curY -= UnitLength;
                    endPoints.Add([curX - 8, curY - 8, 15, 15]);
                    break;
                case "D":
                    curY += UnitLength;
                    endPoints.Add([curX - 8, curY - 8, 15, 15]);
                    break;
                case "L":
                    curX -= UnitLength;
                    endPoints.Add([curX - 8, curY - 8, 15, 15]);
                    break;
                case "R":
                    curX += UnitLength;
                    endPoints.Add([curX - 8, curY - 8, 15, 15]);
                    break;
                case "S":
                {
                    var (dx, dy) = SampleStayJitter(rng);
                    curX += dx;
                    curY += dy;
                    endPoints.Add([curX, curY]);
                    break;
                }
                default:
                    endPoints.Add([curX - 8, curY - 8, 15, 15]);
                    break;
            }
        }

        return endPoints;
    }

    private static (int Dx, int Dy) SampleStayJitter(Func<int, int, int> rng)
    {
        for (var attempt = 0; attempt < 1024; attempt++)
        {
            var a = rng(-30, 30);
            var b = rng(-30, 30);
            var sq = a * a + b * b;
            if (sq >= 1250 && sq <= 1300 && (Math.Abs(a) - Math.Abs(b)) <= 10)
                return (a, b);
        }
        return (25, 25);
    }

    /// <summary>
    /// Simulates relative grid movement and ally swapping when movedChar steps onto another ally's tile.
    /// </summary>
    public static Dictionary<string, int[]> SimulateGridPositions(
        IReadOnlyDictionary<string, int[]> posData,
        string? movedChar,
        IReadOnlyList<string>? actionList)
    {
        var current = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var (k, v) in posData)
            current[k] = v is { Length: >= 2 } ? [v[0], v[1]] : [];

        if (string.IsNullOrEmpty(movedChar) || actionList is null || actionList.Count == 0)
            return current;

        if (!current.TryGetValue(movedChar, out var movedPos) || movedPos.Length < 2)
            return current;

        var curX = movedPos[0];
        var curY = movedPos[1];

        foreach (var raw in actionList)
        {
            var move = (raw ?? "").Trim().ToUpperInvariant();
            var oldX = curX;
            var oldY = curY;
            var nextX = curX;
            var nextY = curY;

            switch (move)
            {
                case "U": nextY -= 1; break;
                case "D": nextY += 1; break;
                case "L": nextX -= 1; break;
                case "R": nextX += 1; break;
                case "S": break;
            }

            if (nextX != oldX || nextY != oldY)
            {
                string? overlapKey = null;
                foreach (var (charKey, charPos) in current)
                {
                    if (string.Equals(charKey, movedChar, StringComparison.Ordinal))
                        continue;
                    if (charPos.Length >= 2 && charPos[0] == nextX && charPos[1] == nextY)
                    {
                        overlapKey = charKey;
                        break;
                    }
                }

                if (overlapKey is not null)
                    current[overlapKey] = [oldX, oldY];
            }

            curX = nextX;
            curY = nextY;
        }

        current[movedChar] = [curX, curY];
        return current;
    }

    public static MaaRect? ComputeAbsolutePosition(IReadOnlyList<int>? posL, IReadOnlyList<int>? relPos)
    {
        if (posL is null || posL.Count < 2 || relPos is null || relPos.Count < 2)
            return null;
        return new MaaRect(
            posL[0] + relPos[0] * UnitLength,
            posL[1] + relPos[1] * UnitLength,
            15,
            15);
    }

    public static bool IsRealImage(MaaBgrFrame? frame)
        => frame is not null && frame.Width >= 100 && frame.Height >= 100 && frame.Channels >= 3;

    /// <summary>
    /// Checks BT.601 luminance (mean >= 115, p90 >= 175) around the top-left MENU button to
    /// prevent darkened defeat/revive overlays from masking defeat detection.
    /// </summary>
    public static bool IsMenuRegionBright(MaaBgrFrame? frame, MaaRect box)
    {
        if (!IsRealImage(frame) || frame is null)
            return true;
        if (box.Width <= 0 || box.Height <= 0)
            return false;

        var x1 = Math.Max(0, box.X - MenuBrightPadPx);
        var y1 = Math.Max(0, box.Y - MenuBrightPadPx);
        var x2 = Math.Min(frame.Width, box.X + box.Width + MenuBrightPadPx);
        var y2 = Math.Min(frame.Height, box.Y + box.Height + MenuBrightPadPx);
        if (x2 <= x1 || y2 <= y1)
            return false;

        var pixelCount = (x2 - x1) * (y2 - y1);
        var lum = ArrayPool<double>.Shared.Rent(pixelCount);
        try
        {
            var data = frame.Data;
            var stride = frame.Stride;
            var ch = frame.Channels;
            var sum = 0.0;
            var idx = 0;

            for (var y = y1; y < y2; y++)
            {
                var row = y * stride;
                for (var x = x1; x < x2; x++)
                {
                    var off = row + x * ch;
                    var l = 0.114 * data[off] + 0.587 * data[off + 1] + 0.299 * data[off + 2];
                    lum[idx++] = l;
                    sum += l;
                }
            }

            if (idx == 0)
                return false;

            Array.Sort(lum, 0, idx);
            var meanLum = sum / idx;
            var pos = 0.9 * (idx - 1);
            var lo = (int)Math.Floor(pos);
            var hi = (int)Math.Ceiling(pos);
            var frac = pos - lo;
            var p90Lum = lo == hi ? lum[lo] : lum[lo] + frac * (lum[hi] - lum[lo]);

            return meanLum >= MenuBrightMeanMin && p90Lum >= MenuBrightP90Min;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(lum);
        }
    }

    private static bool TryGetClampedBox(MaaBgrFrame frame, MaaRect box, out int x1, out int y1, out int x2, out int y2)
    {
        x1 = Math.Max(0, box.X);
        y1 = Math.Max(0, box.Y);
        x2 = Math.Min(frame.Width, box.X + box.Width);
        y2 = Math.Min(frame.Height, box.Y + box.Height);
        return box.Width > 0 && box.Height > 0 && x2 > x1 && y2 > y1;
    }

    private static byte[]? CaptureMenuLumaPatch(MaaBgrFrame frame, MaaRect box)
    {
        if (!IsRealImage(frame) || !TryGetClampedBox(frame, box, out var x1, out var y1, out var x2, out var y2))
            return null;

        var patch = new byte[(x2 - x1) * (y2 - y1)];
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        var idx = 0;

        for (var y = y1; y < y2; y++)
        {
            var row = y * stride;
            for (var x = x1; x < x2; x++)
            {
                var off = row + x * ch;
                var luma = (29 * data[off] + 150 * data[off + 1] + 77 * data[off + 2] + 128) >> 8;
                patch[idx++] = (byte)Math.Clamp(luma, 0, 255);
            }
        }

        return patch;
    }

    private static bool HasMenuGlyphContrast(byte[] patch, out byte darkCutoff, out byte brightFloor)
    {
        darkCutoff = 0;
        brightFloor = 0;
        if (patch.Length == 0)
            return false;

        Span<int> hist = stackalloc int[256];
        foreach (var v in patch)
            hist[v]++;

        var targetRank = (int)(0.9 * (patch.Length - 1));
        var seen = 0;
        var p90 = 255;
        for (var v = 0; v < 256; v++)
        {
            seen += hist[v];
            if (seen > targetRank)
            {
                p90 = v;
                break;
            }
        }

        if (p90 < MenuBrightP90Min)
            return false;

        var cutoff = Math.Min(150, p90 - 45);
        if (cutoff <= 0)
            return false;

        var floor = Math.Max(0, p90 - 25);
        var minDarkPixels = Math.Max(8, patch.Length / 100);
        var darkCount = 0;
        var brightCount = 0;
        foreach (var v in patch)
        {
            if (v <= cutoff)
                darkCount++;
            else if (v >= floor)
                brightCount++;
        }

        darkCutoff = (byte)cutoff;
        brightFloor = (byte)floor;
        return darkCount >= minDarkPixels && brightCount > 0;
    }

    private static bool MatchesMenuLumaPatch(MaaBgrFrame frame, MaaRect box, byte[] refPatch)
    {
        if (!TryGetClampedBox(frame, box, out var x1, out var y1, out var x2, out var y2))
            return false;

        var expectedCount = (x2 - x1) * (y2 - y1);
        if (expectedCount <= 0 || expectedCount != refPatch.Length)
            return false;

        if (!HasMenuGlyphContrast(refPatch, out var darkCutoff, out var brightFloor))
            return false;

        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        long sumAbs = 0;
        long darkAbs = 0;
        long darkCurSum = 0;
        long brightCurSum = 0;
        var darkCount = 0;
        var brightCount = 0;
        var idx = 0;

        for (var y = y1; y < y2; y++)
        {
            var row = y * stride;
            for (var x = x1; x < x2; x++)
            {
                var off = row + x * ch;
                var luma = (29 * data[off] + 150 * data[off + 1] + 77 * data[off + 2] + 128) >> 8;
                var refVal = refPatch[idx++];
                var diff = Math.Abs(luma - refVal);
                sumAbs += diff;

                if (refVal <= darkCutoff)
                {
                    darkAbs += diff;
                    darkCurSum += luma;
                    darkCount++;
                }
                else if (refVal >= brightFloor)
                {
                    brightCurSum += luma;
                    brightCount++;
                }
            }
        }

        if (darkCount == 0 || brightCount == 0)
            return false;

        var overallMad = (double)sumAbs / expectedCount;
        var darkMad = (double)darkAbs / darkCount;
        var contrast = ((double)brightCurSum / brightCount) - ((double)darkCurSum / darkCount);
        return overallMad <= MenuPatchMadMax &&
               darkMad <= MenuPatchMadMax &&
               contrast >= MenuGlyphContrastMin;
    }

    private static void ClearMenuCache(CombatRunState runState)
    {
        runState.CachedMenuBox = null;
        runState.CachedMenuLumaPatch = null;
        runState.CachedFrameWidth = 0;
        runState.CachedFrameHeight = 0;
        runState.FastMenuHits = 0;
    }

    public static AutoCombatOptions ParseCombatOptions(JsonObject? rawData)
    {
        if (rawData?["combat"] is not JsonObject combatCfg)
            return new AutoCombatOptions(AutoSkill: true, Speed4x: true, Mode: "");

        var autoSkill = ReadBool(combatCfg["auto_skill"], defaultValue: true);
        var speed4x = ReadBool(combatCfg["speed_4x"], defaultValue: true);
        var mode = combatCfg["mode"] is JsonValue mv && mv.GetValueKind() == JsonValueKind.String
            ? mv.GetValue<string>().Trim().ToLowerInvariant()
            : "";

        return new AutoCombatOptions(autoSkill, speed4x, mode);
    }

    public static (List<AutoCombatStep> BaseSteps, List<AutoCombatStep> LoopSteps) AnalyzeActionData(JsonObject? actionObj)
    {
        if (actionObj is null)
            return ([], []);

        var baseSteps = NormalizeActionSteps(actionObj);
        var loopSteps = NormalizeActionSteps(actionObj["loop"] as JsonObject);
        return (baseSteps, loopSteps);
    }

    public static JsonObject? FindCombatConfig(string workspaceRoot, string? targetFile, string? assetsDirectory = null)
    {
        var targetClean = (targetFile ?? "").Trim().Trim('"').Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(targetClean))
            return null;

        if (Path.IsPathRooted(targetClean) ||
            targetClean.StartsWith('/') ||
            targetClean.Contains(':') ||
            targetClean.IndexOfAny(['*', '?']) >= 0 ||
            targetClean.Any(char.IsControl) ||
            targetClean.Split('/').Any(seg => seg == ".."))
        {
            return null;
        }

        var fileName = Path.GetFileName(targetClean);
        if (string.IsNullOrEmpty(fileName) ||
            (string.IsNullOrWhiteSpace(workspaceRoot) && string.IsNullOrWhiteSpace(assetsDirectory)))
        {
            return null;
        }

        var candidates = targetClean.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? new[] { targetClean }
            : new[] { targetClean, targetClean + ".json" };

        var roots = new NativeAssetLocator(workspaceRoot, assetsDirectory).GetCombatConfigRoots();

        string? matchedPath = null;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;

            var resolvedRoot = Path.GetFullPath(root);
            foreach (var candidate in candidates)
            {
                var direct = Path.Combine(resolvedRoot, candidate.Replace('/', Path.DirectorySeparatorChar));
                if (IsContainedFile(direct, resolvedRoot))
                {
                    matchedPath = Path.GetFullPath(direct);
                    break;
                }
            }
            if (matchedPath is not null)
                break;

            if (targetClean.Contains('/', StringComparison.Ordinal))
                continue;

            foreach (var candidate in candidates)
            {
                var candidateFileName = Path.GetFileName(candidate);
                try
                {
                    var found = Directory.GetFiles(resolvedRoot, candidateFileName, SearchOption.AllDirectories)
                        .Where(p => IsContainedFile(p, resolvedRoot))
                        .ToList();
                    if (found.Count == 1)
                    {
                        matchedPath = Path.GetFullPath(found[0]);
                        break;
                    }
                    if (found.Count > 1)
                    {
                        foreach (var cand in found)
                        {
                            var rel = Path.GetRelativePath(resolvedRoot, cand).Replace('\\', '/');
                            if (string.Equals(rel, candidate, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedPath = Path.GetFullPath(cand);
                                break;
                            }
                        }
                        if (matchedPath is not null)
                            break;
                    }
                }
                catch
                {
                    // Ignore directory scan errors and try next candidate/root.
                }
            }
            if (matchedPath is not null)
                break;

            if (targetClean.Contains('/', StringComparison.Ordinal))
                continue;
        }

        if (matchedPath is null)
            return null;

        try
        {
            var info = new FileInfo(matchedPath);
            if (!info.Exists || info.Length == 0)
                return null;
            return JsonNode.Parse(File.ReadAllText(matchedPath, Encoding.UTF8)) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static string ExtractSettlementLoot(
        IMaaActionContext? context,
        MaaBgrFrame? frame,
        ITinyOcrEngine? tinyOcr = null,
        bool allowOcrFallback = false)
    {
        if (!IsValidSettlementBgr(frame) || frame is null)
            return "";

        int? coinVal = null;
        var itemCounts = new List<string>();

        try
        {
            if (tinyOcr is not null && tinyOcr.IsAvailable)
            {
                var coinCrop = TinyOcrBridge.SliceFrameRoi(frame, SettlementGetCoinRoi);
                var coinRes = tinyOcr.RecognizeBatchBgr([coinCrop], targetWidth: 192, digitOnly: false);
                if (coinRes.Count > 0 && coinRes[0].Confidence >= 0.70f)
                {
                    var normCoin = (coinRes[0].Text ?? "").Normalize(NormalizationForm.FormKC);
                    if (TryExtractFirstPositiveCommaInt(normCoin, out var parsedCoin))
                        coinVal = parsedCoin;
                }

                var activeCrops = new List<TinyOcrCrop>();
                foreach (var roi in SettlementItemCellRois)
                {
                    if (CellHasBrightCountText(frame, roi))
                        activeCrops.Add(TinyOcrBridge.SliceFrameRoi(frame, roi));
                }

                if (activeCrops.Count > 0)
                {
                    var batch = tinyOcr.RecognizeBatchBgr(activeCrops, targetWidth: 160, digitOnly: false);
                    foreach (var item in batch)
                    {
                        if (item.Confidence < 0.65f)
                            continue;
                        var normTxt = (item.Text ?? "").Normalize(NormalizationForm.FormKC).Trim();
                        if (TryExtractFirstPositiveCommaInt(normTxt, out var val))
                            itemCounts.Add($"x{val}");
                    }
                }

                var summary = FormatLootSummary(coinVal, itemCounts);
                if (!string.IsNullOrEmpty(summary))
                    return summary;
            }

            if (allowOcrFallback && context is not null && !context.IsStopping)
            {
                var ocrRes = context.RunRecognition(
                    "UtilsOCR",
                    frame,
                    Wave2ActionHelpers.BuildUtilsOcrOverride(SettlementGetCoinRoi, [""]));
                var items = ocrRes is null
                    ? []
                    : (ocrRes.FilteredResults.Count > 0 ? ocrRes.FilteredResults : ocrRes.AllResults);
                foreach (var item in items)
                {
                    var normTxt = (item.Text ?? "").Normalize(NormalizationForm.FormKC);
                    if (TryExtractFirstPositiveCommaInt(normTxt, out var parsedCoin))
                    {
                        coinVal = parsedCoin;
                        break;
                    }
                }
                return FormatLootSummary(coinVal, []);
            }
        }
        catch
        {
            return "";
        }

        return "";
    }

    /// <summary>
    /// Formats a clean Chinese battle settlement summary log (zero middle dots, zero emojis)
    /// matching ap_goal.format_battle_run_log 100%.
    /// </summary>
    public static string FormatBattleRunLog(
        int runIndex,
        int targetRuns = 0,
        int stageCost = 0,
        int consumedAp = 0,
        int targetAp = 0,
        int? remainingAp = null,
        int apUpperLimit = 0,
        string lootSummary = "")
    {
        var safeRun = Math.Max(1, runIndex);
        var safeTargetRuns = Math.Max(0, targetRuns);
        var safeCost = Math.Max(0, stageCost);
        var safeConsumed = Math.Max(0, consumedAp);
        var safeTargetAp = Math.Max(0, targetAp);

        var parts = new List<string>(4);
        if (safeTargetRuns is > 0 and < 999)
            parts.Add($"第 {safeRun}/{safeTargetRuns} 次连战完成");
        else
            parts.Add($"第 {safeRun} 次连战完成");

        if (safeCost > 0)
        {
            if (safeTargetAp > 0)
                parts.Add($"本次消耗 {safeCost} 体力，累计消耗 {safeConsumed}/{safeTargetAp} 体力");
            else
                parts.Add($"本次消耗 {safeCost} 体力，累计消耗 {safeConsumed} 体力");
        }
        else if (safeConsumed > 0)
        {
            parts.Add($"累计消耗 {safeConsumed} 体力");
        }
        else
        {
            parts.Add("本次消耗体力 未识别");
        }

        if (remainingAp.HasValue)
        {
            var safeRem = Math.Max(0, remainingAp.Value);
            var safeUpper = Math.Max(0, apUpperLimit);
            parts.Add(safeUpper > 0 ? $"剩余体力 {safeRem}/{safeUpper}" : $"剩余体力 {safeRem}");
        }
        else
        {
            parts.Add("剩余体力 未获取");
        }

        var cleanLoot = (lootSummary ?? "").Trim();
        parts.Add(!string.IsNullOrEmpty(cleanLoot)
            ? $"获得战利品：{cleanLoot}"
            : "获得战利品：未识别到掉落明细");

        return string.Join("，", parts);
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        // Always clear previous battle leader origin at battle entry.
        _sessions.Update(context.SessionKey, s => s.LeaderPos = []);

        if (_timeoutGuard.CheckTimeout(param.NodeName))
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
            return false;
        }

        // Pre-entry consume_ap & budget.v1 check
        var entrySnap = _sessions.GetSnapshot(context.SessionKey);
        var (goalMode, targetAp) = Wave2ActionHelpers.ResolveChallengeGoal(context, entrySnap);
        var budget = _sessions.GetBudget(context.SessionKey);

        if (budget is not null)
        {
            if (budget.AllowPremium)
            {
                _log?.Invoke("[AutoCombat] budget.v1 allow_premium=true is permanently forbidden.");
                _timeoutGuard.StopMonitoring(param.NodeName);
                return false;
            }
            var sessionRuns = Math.Max(0, Math.Max(entrySnap.SessionCompletedRuns, entrySnap.CompletedRuns));
            if (budget.MaxRuns is int maxRuns && (maxRuns <= 0 || sessionRuns >= maxRuns))
            {
                _log?.Invoke($"[AutoCombat] budget max_runs reached ({sessionRuns}/{maxRuns}); refusing battle entry.");
                _timeoutGuard.StopMonitoring(param.NodeName);
                return false;
            }
            if (budget.MaxSpentAp is int maxSpent)
            {
                if (entrySnap.StageApCost <= 0)
                {
                    _log?.Invoke($"[AutoCombat] hard budget max_spent_ap={maxSpent} active with unknown stage_ap_cost ({entrySnap.StageApCost}); refusing battle entry.");
                    _timeoutGuard.StopMonitoring(param.NodeName);
                    return false;
                }
                var sessionConsumed = Math.Max(0, Math.Max(entrySnap.SessionConsumedAp, entrySnap.ConsumedAp));
                if (CounterAction.ShouldStopConsumeAp(
                    maxSpent,
                    sessionConsumed,
                    entrySnap.StageApCost))
                {
                    _log?.Invoke($"[AutoCombat] budget max_spent_ap reached ({sessionConsumed}/{maxSpent}, cost={entrySnap.StageApCost}); refusing battle entry.");
                    _timeoutGuard.StopMonitoring(param.NodeName);
                    return false;
                }
            }
        }

        if (goalMode == CounterAction.GoalModeConsumeAp)
        {
            if (CounterAction.ShouldStopConsumeAp(
                targetAp,
                Math.Max(0, entrySnap.ConsumedAp),
                Math.Max(0, entrySnap.StageApCost)))
            {
                _log?.Invoke($"[AutoCombat] consume_ap goal reached ({entrySnap.ConsumedAp}/{targetAp}, cost={entrySnap.StageApCost}); refusing battle entry.");
                _timeoutGuard.StopMonitoring(param.NodeName);
                return false;
            }
        }

        // Seed remaining AP from state.json if not yet populated in session
        try
        {
            var resources = _stateStore.ReadAppStateObject("resources");
            if (resources is not null)
            {
                _sessions.Update(context.SessionKey, s =>
                {
                    Wave2ActionHelpers.SeedSessionApFromResources(s, resources, _clock());
                });
            }
        }
        catch
        {
            // Never block battle execution on optional state.json AP seed.
        }

        var runState = new CombatRunState();
        var timedOut = false;

        try
        {
            var mainOk = ExecuteMainBattle(context, param, runState, out timedOut);

            if (runState.DefeatDetected && !context.IsStopping)
            {
                var retreatConfirmed = HandleDefeatRetreat(context, param.NodeName);
                if (retreatConfirmed && !context.IsStopping)
                {
                    try
                    {
                        context.RunTask("Global.GoBackToHomePage", SafeGoBackPipelineOverrideJson);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[AutoCombat] Best-effort Global.GoBackToHomePage after defeat failed: {ex.Message}");
                    }
                }
                else if (!retreatConfirmed)
                {
                    _log?.Invoke("[AutoCombat] Defeat retreat not confirmed; skipping Global.GoBackToHomePage to avoid revive/startup escalation.");
                }
            }

            var succeeded = mainOk && !runState.IsFailed && !runState.DetectCompleteError && !context.IsStopping;
            if (succeeded && runState.IsComplete)
            {
                var lootSummary = (runState.CapturedLoot ?? "").Trim();
                var updatedSnap = _sessions.Update(context.SessionKey, s =>
                {
                    var prevRuns = Math.Max(0, s.CompletedRuns);
                    var runIndex = Math.Max(prevRuns + 1, Math.Max(1, s.Counter));
                    s.CompletedRuns = runIndex;
                    s.SessionCompletedRuns = Math.Max(0, s.SessionCompletedRuns) + 1;

                    var cost = Math.Max(0, s.StageApCost);
                    if (cost > 0)
                    {
                        s.ConsumedAp = Math.Max(0, s.ConsumedAp) + cost;
                        s.SessionConsumedAp = Math.Max(0, s.SessionConsumedAp) + cost;
                        if (s.RemainingAp.HasValue)
                            s.RemainingAp = Math.Max(0, s.RemainingAp.Value - cost);
                    }

                    s.LastLootSummary = lootSummary;
                    s.LastLootRunIndex = runIndex;
                    return s.Clone();
                });

                var (goalModeNow, goalValNow) = Wave2ActionHelpers.ResolveChallengeGoal(context, updatedSnap);
                var targetRuns = goalModeNow == CounterAction.GoalModeChallengeCount ? goalValNow : 0;
                var targetApVal = goalModeNow == CounterAction.GoalModeConsumeAp ? goalValNow : 0;

                var runLog = FormatBattleRunLog(
                    updatedSnap.CompletedRuns,
                    targetRuns: targetRuns,
                    stageCost: updatedSnap.StageApCost,
                    consumedAp: updatedSnap.ConsumedAp,
                    targetAp: targetApVal,
                    remainingAp: updatedSnap.RemainingAp,
                    apUpperLimit: updatedSnap.ApUpperLimit,
                    lootSummary: lootSummary);
                _log?.Invoke(runLog);
            }

            if (succeeded || timedOut || runState.DefeatDetected)
                _timeoutGuard.StopMonitoring(param.NodeName);

            return succeeded;
        }
        finally
        {
            _sessions.Update(context.SessionKey, s => s.LeaderPos = []);
        }
    }

    private bool ExecuteMainBattle(
        IMaaActionContext context,
        MaaActionParam param,
        CombatRunState runState,
        out bool timedOut)
    {
        timedOut = false;

        var rawParam = (param.CustomActionParam ?? "").Trim().Trim('"').Trim();
        var rawData = !string.IsNullOrEmpty(rawParam) ? FindCombatConfig(_workspaceRoot, rawParam, _assetsDirectory) : null;
        var fightData = rawData?["fight"] as JsonObject;
        var posObj = fightData?["pos"] as JsonObject;
        var actionObj = fightData?["action"] as JsonObject;
        var options = ParseCombatOptions(rawData);
        var autoMode = fightData is null || fightData.Count == 0 || options.Mode == "official";

        var combatSet = _sessions.Read(context.SessionKey, s => s.CombatSet);
        var menuGraceExit = false;
        if (!combatSet)
        {
            if (options.AutoSkill)
            {
                var isAutoOn = _sessions.Read(context.SessionKey, s => s.AutoCombatMode);
                if (isAutoOn && !DisableAutoCombat(context))
                    return false;
                if (!EnableOptions(context, param.NodeName, runState, out timedOut, out menuGraceExit))
                    return false;
                if (runState.IsComplete)
                    return true;
            }
            if (options.Speed4x)
                EnsureSpeed4x(context);

            if (!menuGraceExit)
                _sessions.Update(context.SessionKey, s => s.CombatSet = true);
        }

        if (autoMode)
        {
            var isAutoOn = _sessions.Read(context.SessionKey, s => s.AutoCombatMode);
            if (!isAutoOn && !EnableAutoCombat(context))
            {
                _log?.Invoke("[AutoCombat] failed to enable or confirm official auto combat.");
                return false;
            }

            var start = _clock();
            while (!runState.IsComplete && !runState.IsFailed)
            {
                if (_timeoutGuard.CheckTimeout(param.NodeName))
                {
                    timedOut = true;
                    return false;
                }
                DetectComplete(context, runState);
                if (runState.IsFailed || runState.DetectCompleteError || CheckStopping(context, runState))
                    return false;
                if (runState.IsComplete)
                    break;
                if ((_clock() - start).TotalSeconds > _autoModeMaxWaitSec)
                {
                    _log?.Invoke($"[AutoCombat] official auto combat timed out after {_autoModeMaxWaitSec:F0}s.");
                    timedOut = true;
                    return false;
                }
                if (!Wave2ActionHelpers.SleepProbe(context, 0, AutoPollScheduleMs))
                    return false;
            }

            return runState.IsComplete && !runState.IsFailed;
        }

        // Scripted combat mode: ensure official auto mode is OFF first.
        if (_sessions.Read(context.SessionKey, s => s.AutoCombatMode))
        {
            if (!DisableAutoCombat(context))
                return false;
        }

        var battleOrigin = GetLeaderPosition(context, param.NodeName, runState, out timedOut);
        if (battleOrigin is null)
        {
            _log?.Invoke("[AutoCombat] unable to locate leader origin (fight/L.png); aborting scripted battle.");
            return false;
        }

        _sessions.Update(context.SessionKey, s => s.LeaderPos = [battleOrigin[0], battleOrigin[1]]);
        var posData = ParsePosData(posObj);
        var (baseSteps, loopSteps) = AnalyzeActionData(actionObj);

        var currentPosData = baseSteps.Count > 0
            ? ExecuteCombatSequence(context, param.NodeName, baseSteps, battleOrigin, posData, runState, out timedOut, out _)
            : posData;

        if (timedOut || runState.IsFailed || runState.DetectCompleteError || context.IsStopping)
            return false;

        if (loopSteps.Count > 0 && !runState.IsComplete)
        {
            return LoopCombat(context, param.NodeName, currentPosData, loopSteps, battleOrigin, runState, out timedOut);
        }

        if (runState.IsComplete)
            return true;

        return WaitForComplete(context, param.NodeName, runState, out timedOut);
    }

    private int[]? GetLeaderPosition(
        IMaaActionContext context,
        string nodeName,
        CombatRunState runState,
        out bool timedOut)
    {
        timedOut = false;
        if (CheckStopping(context, runState))
            return null;
        if (_timeoutGuard.CheckTimeout(nodeName))
        {
            timedOut = true;
            return null;
        }

        var waitStarted = _clock();
        var waitOverride = new JsonObject
        {
            ["UtilsTemplateMatch"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "DoNothing" },
                ["pre_wait_freezes"] = new JsonObject
                {
                    ["time"] = 1500,
                    ["target"] = Wave2ActionHelpers.ToRectArray(LeaderBoardRoi),
                    ["threshold"] = 0.99,
                    ["timeout"] = _leaderFreezeTimeoutMs,
                    ["rate_limit"] = 250
                },
                ["pre_delay"] = 0,
                ["post_delay"] = 0
            }
        }.ToJsonString();

        var waited = context.RunAction("UtilsTemplateMatch", default, "", waitOverride);
        if (CheckStopping(context, runState) || !waited)
            return null;

        if ((_clock() - waitStarted).TotalMilliseconds >= _leaderFreezeTimeoutMs)
        {
            _log?.Invoke("[AutoCombat] opening board stabilization pre_wait_freezes timed out.");
            return null;
        }

        for (var i = 0; i < 30; i++)
        {
            if (CheckStopping(context, runState))
                return null;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return null;
            }

            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
                return null;

            MaaOcrItem? best;
            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (frame is null)
                    return null;

                var leader = context.RunRecognition(
                    "UtilsTemplateMatch",
                    frame,
                    Wave2ActionHelpers.BuildUtilsTemplateMatchOverride("fight/L.png", 0.8, LeaderBoardRoi));
                best = Wave2ActionHelpers.GetBestResult(leader);
            }
            if (best is not null && Wave2ActionHelpers.IsPositiveRect(best.Box))
                return [best.Box.X + 38, best.Box.Y - 5];

            if (!Wave2ActionHelpers.SleepProbe(context, i))
                return null;
        }

        return null;
    }

    private Dictionary<string, int[]> ExecuteCombatSequence(
        IMaaActionContext context,
        string nodeName,
        IReadOnlyList<AutoCombatStep> steps,
        IReadOnlyList<int> posL,
        Dictionary<string, int[]> posData,
        CombatRunState runState,
        out bool timedOut,
        out bool anyStepExecuted)
    {
        timedOut = false;
        anyStepExecuted = false;
        var currentPos = ClonePosData(posData);

        for (var i = 0; i < steps.Count; i++)
        {
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return currentPos;
            }

            if (i == 0 && DetectComplete(context, runState))
                return currentPos;

            var step = steps[i];
            if (!currentPos.TryGetValue(step.Character, out var relPos))
                break;

            var absPos = ComputeAbsolutePosition(posL, relPos);
            if (!absPos.HasValue)
                break;

            var endPoints = BuildMoveEndPoints(step.Actions, [absPos.Value.X, absPos.Value.Y], _randomInt);

            var skillDisabled = false;
            if (Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
            {
                using (frameLease)
                {
                    var frame = frameLease.Frame;
                    if (frame is not null)
                    {
                        var skillRes = RunOcr(context, frame, SkillRoi, ["SKILL"]);
                        skillDisabled = Wave2ActionHelpers.GetBestResult(skillRes) is not null;
                    }
                }
            }

            if (CheckStopping(context, runState))
                return currentPos;

            var freezeTime = skillDisabled ? 0 : 1000;
            var swipeOverride = BuildCombatSwipeOverride(absPos.Value, endPoints, freezeTime);
            context.RunAction("UtilsSwipe", absPos.Value, "", swipeOverride);
            anyStepExecuted = true;

            if (CheckStopping(context, runState))
                return currentPos;
            if (DetectComplete(context, runState))
                return currentPos;

            currentPos = SimulateGridPositions(currentPos, step.Character, step.Actions);
        }

        return currentPos;
    }

    private bool LoopCombat(
        IMaaActionContext context,
        string nodeName,
        Dictionary<string, int[]> currentPos,
        IReadOnlyList<AutoCombatStep> loopSteps,
        IReadOnlyList<int> posL,
        CombatRunState runState,
        out bool timedOut)
    {
        timedOut = false;
        var start = _clock();
        var probeAttempt = 0;

        while (!runState.IsComplete && !runState.IsFailed)
        {
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }
            if (DetectComplete(context, runState))
                break;
            if (runState.DetectCompleteError || runState.IsFailed || CheckStopping(context, runState))
                return false;

            currentPos = ExecuteCombatSequence(context, nodeName, loopSteps, posL, currentPos, runState, out timedOut, out var anyStepExecuted);
            if (timedOut || runState.IsComplete || runState.IsFailed)
                break;

            if ((_clock() - start).TotalSeconds > _scriptWaitMaxSec)
            {
                timedOut = true;
                return false;
            }

            if (anyStepExecuted)
            {
                probeAttempt = 0;
            }
            else
            {
                if (!Wave2ActionHelpers.SleepProbe(context, probeAttempt))
                    return false;
                probeAttempt++;
            }
        }

        return runState.IsComplete && !runState.IsFailed && !runState.DetectCompleteError && !context.IsStopping;
    }

    private bool WaitForComplete(
        IMaaActionContext context,
        string nodeName,
        CombatRunState runState,
        out bool timedOut)
    {
        timedOut = false;
        var start = _clock();
        var probeAttempt = 0;

        while (!runState.IsComplete && !runState.IsFailed)
        {
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }
            DetectComplete(context, runState);
            if (runState.IsFailed || runState.DetectCompleteError || context.IsStopping)
                return false;
            if (runState.IsComplete)
                return true;
            if ((_clock() - start).TotalSeconds >= _scriptWaitMaxSec)
            {
                timedOut = true;
                return false;
            }
            if (!Wave2ActionHelpers.SleepProbe(context, probeAttempt))
                return false;
            probeAttempt++;
        }

        return runState.IsComplete && !runState.IsFailed && !runState.DetectCompleteError && !context.IsStopping;
    }

    private bool EnableOptions(
        IMaaActionContext context,
        string nodeName,
        CombatRunState runState,
        out bool timedOut,
        out bool usedMenuGraceExit)
    {
        timedOut = false;
        usedMenuGraceExit = false;
        const double OptionRetryCooldownSec = 1.5;
        const int MaxMenuClicksWithoutSettings = 4;
        const double MaxMenuWaitSecWithoutSettings = 6.0;
        var deadline = _clock().AddSeconds(_optionsDeadlineSec);
        var closing = false;
        var settingsOpened = false;
        var clickedOptionsAt = new Dictionary<int, DateTimeOffset>();
        var probeAttempt = 0;
        var menuClicks = 0;
        DateTimeOffset? firstMenuSeenAt = null;
        DateTimeOffset? lastMenuClickAt = null;

        bool Running()
        {
            if (context.IsStopping)
                return false;
            if (_clock() >= deadline)
                return false;
            if (_timeoutGuard.CheckTimeout(nodeName))
                return false;
            return true;
        }

        bool ClickOptionBox(MaaRect box)
        {
            if (!Running())
                return false;
            var ov = new JsonObject
            {
                ["UtilsClick"] = new JsonObject
                {
                    ["pre_wait_freezes"] = 0,
                    ["action"] = new JsonObject
                    {
                        ["param"] = new JsonObject { ["target"] = Wave2ActionHelpers.ToRectArray(box) }
                    }
                }
            }.ToJsonString();
            var ok = context.RunAction("UtilsClick", box, "", ov);
            if (ok)
                probeAttempt = 0;
            return ok;
        }

        while (Running())
        {
            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
                return false;

            var checkComplete = false;
            using (imageLease)
            {
                var image = imageLease.Frame;
                if (image is null)
                    return false;

                var settingsRes = RunOcr(context, image, SettingsTabRoi, SettingsExpected);
                var backRes = RunOcr(context, image, SettingsBackRoi, TopBackExpected);
                if (settingsRes is null || backRes is null)
                    return false;

                var settings = settingsRes.FilteredResults;
                var back = backRes.FilteredResults;

                if (settings.Count > 0 && back.Count > 0)
                {
                    settingsOpened = true;
                    firstMenuSeenAt = null;
                    if (closing)
                    {
                        if (!ClickOptionBox(back[0].Box))
                            return false;
                    }
                    else
                    {
                        var switchesRes = RunOcr(context, image, SettingsSwitchesRoi, SwitchesExpected);
                        if (switchesRes is null)
                            return false;
                        var switches = switchesRes.FilteredResults.OrderBy(r => r.Box.Y).ToList();
                        var complete = switches.Count == 3 &&
                                       switches[0].Box.Y is >= 210 and < 310 &&
                                       switches[1].Box.Y is >= 310 and < 425 &&
                                       switches[2].Box.Y is >= 425 and < 510;
                        if (complete)
                        {
                            var offItems = new List<(int Index, MaaOcrItem Item)>();
                            for (var idx = 0; idx < switches.Count; idx++)
                            {
                                if (string.Equals(switches[idx].Text.Trim(), "OFF", StringComparison.Ordinal))
                                    offItems.Add((idx, switches[idx]));
                            }

                            if (offItems.Count == 0)
                            {
                                closing = true;
                                if (!ClickOptionBox(back[0].Box))
                                    return false;
                            }
                            else
                            {
                                var now = _clock();
                                foreach (var (idx, item) in offItems)
                                {
                                    if (!clickedOptionsAt.TryGetValue(idx, out var lastClickAt) ||
                                        (now - lastClickAt).TotalSeconds >= OptionRetryCooldownSec)
                                    {
                                        clickedOptionsAt[idx] = now;
                                        if (!ClickOptionBox(item.Box))
                                            return false;
                                        break;
                                    }
                                }
                            }
                        }
                        else if (switches.Count == 0)
                        {
                            if (!ClickOptionBox(settings[0].Box))
                                return false;
                        }
                    }
                }
                else if (settings.Count == 0 && back.Count == 0)
                {
                    var menuRes = RunOcr(context, image, ToolbarRoi, ["^MENU$"]);
                    if (menuRes is null)
                        return false;

                    var brightMenu = menuRes.FilteredResults
                        .Where(item => IsMenuRegionBright(image, item.Box))
                        .ToList();

                    if (brightMenu.Count > 0)
                    {
                        if (closing)
                            return Running();

                        var now = _clock();
                        firstMenuSeenAt ??= now;
                        if (menuClicks >= MaxMenuClicksWithoutSettings ||
                            (now - firstMenuSeenAt.Value).TotalSeconds >= MaxMenuWaitSecWithoutSettings)
                        {
                            if (DetectComplete(context, runState))
                            {
                                if (runState.DetectCompleteError || runState.IsFailed || context.IsStopping)
                                    return false;
                                return true;
                            }
                            _log?.Invoke("[AutoCombat] MENU did not open; continuing battle with current in-game options.");
                            usedMenuGraceExit = true;
                            return true;
                        }

                        if (!lastMenuClickAt.HasValue ||
                            (now - lastMenuClickAt.Value).TotalSeconds >= OptionRetryCooldownSec)
                        {
                            if (!ClickOptionBox(brightMenu[0].Box))
                                return false;
                            lastMenuClickAt = now;
                            menuClicks++;
                        }
                    }
                    else if (!closing)
                    {
                        checkComplete = true;
                    }
                }
            }

            if (checkComplete && DetectComplete(context, runState))
            {
                if (runState.DetectCompleteError || runState.IsFailed)
                    return false;
                return true;
            }

            if (!Wave2ActionHelpers.SleepProbe(context, probeAttempt))
                break;
            probeAttempt++;
        }

        if (_timeoutGuard.CheckTimeout(nodeName))
        {
            timedOut = true;
            return false;
        }
        if (context.IsStopping || runState.IsFailed || runState.DetectCompleteError)
            return false;
        if (runState.IsComplete)
            return true;
        if (!settingsOpened && firstMenuSeenAt.HasValue)
        {
            ClearMenuCache(runState);
            if (DetectComplete(context, runState))
            {
                if (runState.DetectCompleteError || runState.IsFailed || context.IsStopping)
                    return false;
                return true;
            }
            if (runState.MenuVisibleTicks > 0 && !IsSettingsScreenOpen(context))
            {
                _log?.Invoke("[AutoCombat] MENU did not open; continuing battle with current in-game options.");
                usedMenuGraceExit = true;
                return true;
            }
        }
        return false;
    }

    private static bool IsSettingsScreenOpen(IMaaActionContext context)
    {
        PooledFrameLease lease = default;
        if (!context.TryGetCachedImagePooled(out lease) &&
            !Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out lease))
        {
            return true;
        }
        using (lease)
        {
            var frame = lease.Frame;
            if (frame is null)
                return true;
            var settingsRes = RunOcr(context, frame, SettingsTabRoi, SettingsExpected);
            var backRes = RunOcr(context, frame, SettingsBackRoi, TopBackExpected);
            if (settingsRes is null || backRes is null)
                return true;
            return settingsRes.FilteredResults.Count > 0 && backRes.FilteredResults.Count > 0;
        }
    }

    private static void EnsureSpeed4x(IMaaActionContext context)
    {
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
            return;

        MaaOcrItem? best;
        int speed;
        using (imageLease)
        {
            var image = imageLease.Frame;
            if (image is null)
                return;

            var speedRes = context.RunRecognition(
                "UtilsTemplateMatch",
                image,
                Wave2ActionHelpers.BuildUtilsTemplateMatchOverride("fight/speed.png", 0.95, ToolbarRoi));
            best = Wave2ActionHelpers.GetBestResult(speedRes);
            if (best is null || !Wave2ActionHelpers.IsPositiveRect(best.Box))
                return;
            speed = Math.Max(1, speedRes!.FilteredResults.Count);
        }

        var clicks = Math.Max(0, 4 - speed);
        for (var i = 0; i < clicks; i++)
            Wave2ActionHelpers.ClickBox(context, best.Box);
    }

    private bool EnableAutoCombat(IMaaActionContext context)
    {
        var ok = context.RunTask("Global.AutoCombat.Enable") && !context.IsStopping;
        _sessions.Update(context.SessionKey, s => s.AutoCombatMode = ok);
        return ok;
    }

    private bool DisableAutoCombat(IMaaActionContext context)
    {
        var ok = context.RunTask(
            "UtilsOCR",
            Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(ToolbarRoi, ["ON"], timeoutMs: 8000));
        if (!ok)
            return false;
        _sessions.Update(context.SessionKey, s => s.AutoCombatMode = false);
        return true;
    }

    private bool DetectComplete(IMaaActionContext context, CombatRunState runState)
    {
        if (runState.IsFailed || runState.IsComplete || runState.DetectCompleteError)
            return true;
        if (CheckStopping(context, runState))
            return true;

        try
        {
            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
            {
                runState.DetectCompleteError = true;
                return true;
            }

            using (imageLease)
            {
                var image = imageLease.Frame;
                if (image is null)
                {
                    runState.DetectCompleteError = true;
                    return true;
                }

                if (IsMenuVisible(context, image, runState))
                {
                    runState.ExitConfirmHits = 0;
                    runState.MenuVisibleTicks++;
                    if (CheckStopping(context, runState))
                        return true;
                    if (_activeDefeatCheckInterval > 0 && runState.MenuVisibleTicks % _activeDefeatCheckInterval == 0)
                    {
                        if (DetectDefeat(context, image, runState))
                            return true;
                        if (CheckStopping(context, runState))
                            return true;
                    }
                    return false;
                }

                runState.MenuVisibleTicks = 0;
                if (CheckStopping(context, runState))
                    return true;

                var completeRes = RunOcr(context, image, TouchScreenRoi, TouchScreenExpected, orderBy: "Expected");
                var backRes = RunOcr(context, image, SettlementBackRoi, SettlementBackExpected, orderBy: "Expected");
                if (CheckStopping(context, runState))
                    return true;

                var bestComplete = Wave2ActionHelpers.GetBestResult(completeRes);
                if (bestComplete is not null && Wave2ActionHelpers.IsPositiveRect(bestComplete.Box))
                {
                    Wave2ActionHelpers.ClickBox(context, bestComplete.Box);
                    runState.IsComplete = true;
                    return true;
                }

                var bestBack = Wave2ActionHelpers.GetBestResult(backRes);
                if (bestBack is not null)
                {
                    var tinyOcr = IsValidSettlementBgr(image) ? _tinyOcrProvider?.Invoke() : null;
                    runState.CapturedLoot = ExtractSettlementLoot(context, image, tinyOcr, allowOcrFallback: true);
                    runState.IsComplete = true;
                    return true;
                }

                if (DetectDefeatOrExit(context, image, runState, menuAbsent: true))
                    return true;

                return false;
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[AutoCombat] DetectComplete exception: {ex.Message}");
            runState.DetectCompleteError = true;
            return true;
        }
    }

    private bool IsMenuVisible(IMaaActionContext context, MaaBgrFrame image, CombatRunState runState)
    {
        if (runState.CachedMenuBox is { } box &&
            runState.CachedMenuLumaPatch is { } refPatch &&
            IsRealImage(image) &&
            runState.CachedFrameWidth == image.Width &&
            runState.CachedFrameHeight == image.Height &&
            runState.FastMenuHits < MenuFastHitsMax &&
            IsMenuRegionBright(image, box) &&
            MatchesMenuLumaPatch(image, box, refPatch))
        {
            runState.FastMenuHits++;
            return true;
        }

        var menuRes = RunOcr(context, image, ToolbarRoi, ["^MENU$"]);
        if (menuRes is null)
            throw new InvalidOperationException("MENU recognition returned null.");
        var best = Wave2ActionHelpers.GetBestResult(menuRes);
        if (best is not null && IsMenuRegionBright(image, best.Box))
        {
            var patch = CaptureMenuLumaPatch(image, best.Box);
            if (patch is not null && HasMenuGlyphContrast(patch, out _, out _))
            {
                runState.CachedMenuBox = best.Box;
                runState.CachedMenuLumaPatch = patch;
                runState.CachedFrameWidth = image.Width;
                runState.CachedFrameHeight = image.Height;
                runState.FastMenuHits = 0;
            }
            else
            {
                ClearMenuCache(runState);
            }
            return true;
        }

        ClearMenuCache(runState);
        return false;
    }

    private bool DetectDefeat(IMaaActionContext context, MaaBgrFrame image, CombatRunState runState)
    {
        var defeatRes = RunOcr(context, image, DefeatPromptRoi, DefeatExpected, orderBy: "Expected");
        var best = Wave2ActionHelpers.GetBestResult(defeatRes);
        if (best is not null && !string.IsNullOrWhiteSpace(best.Text))
        {
            runState.IsFailed = true;
            runState.DefeatDetected = true;
            runState.FailureReason = $"关卡战斗失败（检测到: {best.Text}），终止自动战斗";
            _log?.Invoke($"[AutoCombat] {runState.FailureReason}");
            return true;
        }
        return false;
    }

    private bool DetectDefeatOrExit(IMaaActionContext context, MaaBgrFrame image, CombatRunState runState, bool menuAbsent)
    {
        if (DetectDefeat(context, image, runState))
            return true;

        if (!menuAbsent && IsMenuVisible(context, image, runState))
        {
            runState.ExitConfirmHits = 0;
            return false;
        }

        var questReturn = RunOcr(context, image, QuestReturnRoi, QuestReturnExpected);
        if (Wave2ActionHelpers.GetBestResult(questReturn) is not null)
        {
            runState.IsFailed = true;
            runState.FailureReason = "检测到已退出战斗（回任务画面），终止自动战斗并禁止重进循环";
            _log?.Invoke($"[AutoCombat] {runState.FailureReason}");
            return true;
        }

        var topBack = RunOcr(context, image, TopBackRoi, TopBackExpected);
        if (Wave2ActionHelpers.GetBestResult(topBack) is not null)
        {
            runState.ExitConfirmHits++;
            if (runState.ExitConfirmHits >= 2)
            {
                runState.IsFailed = true;
                runState.FailureReason = "检测到已手动退出战斗并返回选关界面，停止自动战斗与重进";
                _log?.Invoke($"[AutoCombat] {runState.FailureReason}");
                return true;
            }
        }
        else
        {
            runState.ExitConfirmHits = 0;
        }

        return false;
    }

    private bool HandleDefeatRetreat(IMaaActionContext context, string nodeName, int maxSteps = 8)
    {
        if (context.IsStopping)
            return false;

        var clickedAction = false;
        for (var step = 0; step < maxSteps; step++)
        {
            if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                break;

            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imgLease))
                break;

            MaaOcrItem? bestRetreat;
            var verifiedSafeExit = false;
            MaaOcrItem? bestExit = null;
            using (imgLease)
            {
                var img = imgLease.Frame;
                if (img is null)
                    break;

                // 1. Prefer safe retreat / give-up button (NEVER click revive / Transient Stone!)
                var retreatRes = RunOcr(context, img, RetreatButtonRoi, RetreatExpected, orderBy: "Expected");
                bestRetreat = Wave2ActionHelpers.GetBestResult(retreatRes);
                if (bestRetreat is null || !Wave2ActionHelpers.IsPositiveRect(bestRetreat.Box) || ContainsReviveKeyword(bestRetreat.Text))
                {
                    bestRetreat = null;

                    var reviveCheck = RunOcr(context, img, ReviveCheckRoi, ReviveCheckExpected);
                    var hasRevivePrompt = reviveCheck is null || Wave2ActionHelpers.GetBestResult(reviveCheck) is not null;

                    // 2. Check if already back on quest select / non-revive screen
                    var topBack = RunOcr(context, img, TopBackRoi, TopBackExpected);
                    if (!hasRevivePrompt && Wave2ActionHelpers.GetBestResult(topBack) is not null)
                    {
                        verifiedSafeExit = true;
                    }
                    else if (!hasRevivePrompt &&
                        (GoBackAction.IsHomepageFrame(img) ||
                         Wave2ActionHelpers.GetBestResult(RunOcr(context, img, SettlementBackRoi, SettlementBackExpected)) is not null))
                    {
                        verifiedSafeExit = true;
                    }
                    else
                    {
                        // 3. Secondary exit / settlement return buttons (strictly gated when revive modal is present)
                        IReadOnlyList<string> exitExpected = (!hasRevivePrompt && clickedAction)
                            ? [.. DefeatExitBaseExpected, .. DefeatExitConfirmExpected]
                            : DefeatExitBaseExpected;

                        var exitRes = RunOcr(context, img, DefeatExitRoi, exitExpected, orderBy: "Expected");
                        var candExit = Wave2ActionHelpers.GetBestResult(exitRes);
                        if (candExit is not null && Wave2ActionHelpers.IsPositiveRect(candExit.Box) && !ContainsReviveKeyword(candExit.Text))
                            bestExit = candExit;
                    }
                }
            }

            if (bestRetreat is not null)
            {
                Wave2ActionHelpers.ClickBox(context, bestRetreat.Box);
                clickedAction = true;
                if (!Wave2ActionHelpers.SleepProbe(context, 0, RetreatClickScheduleMs))
                    break;
                continue;
            }

            if (verifiedSafeExit)
                return true;

            if (bestExit is not null)
            {
                Wave2ActionHelpers.ClickBox(context, bestExit.Box);
                clickedAction = true;
                if (!Wave2ActionHelpers.SleepProbe(context, 0, RetreatClickScheduleMs))
                    break;
                continue;
            }

            if (!Wave2ActionHelpers.SleepProbe(context, step, RetreatRetryScheduleMs))
                break;
        }

        return false;
    }

    private static bool ContainsReviveKeyword(string? text)
    {
        var s = text ?? "";
        foreach (var kw in ReviveKeywords)
        {
            if (s.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool CheckStopping(IMaaActionContext context, CombatRunState runState)
    {
        if (context.IsStopping)
        {
            runState.IsComplete = true;
            return true;
        }
        return false;
    }

    private static MaaRecognitionDetail? RunOcr(
        IMaaActionContext context,
        MaaBgrFrame image,
        MaaRect roi,
        IReadOnlyList<string> expected,
        string? orderBy = null)
        => context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(roi, expected, orderBy));

    private static string BuildCombatSwipeOverride(MaaRect begin, IReadOnlyList<int[]> endPoints, int freezeTimeMs)
    {
        var endArr = new JsonArray();
        foreach (var pt in endPoints)
        {
            var ptArr = new JsonArray();
            foreach (var v in pt)
                ptArr.Add((JsonNode?)JsonValue.Create(v));
            endArr.Add((JsonNode?)ptArr);
        }

        var root = new JsonObject
        {
            ["UtilsSwipe"] = new JsonObject
            {
                ["pre_wait_freezes"] = new JsonObject
                {
                    ["time"] = freezeTimeMs,
                    ["target"] = Wave2ActionHelpers.ToRectArray(SkillRoi),
                    ["threshold"] = 0.999,
                    ["timeout"] = 15000
                },
                ["post_wait_freezes"] = new JsonObject
                {
                    ["time"] = freezeTimeMs,
                    ["target"] = Wave2ActionHelpers.ToRectArray(SkillRoi),
                    ["threshold"] = 0.999,
                    ["timeout"] = 15000
                },
                ["action"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["begin"] = Wave2ActionHelpers.ToRectArray(begin),
                        ["end"] = endArr,
                        ["duration"] = 100,
                        ["end_hold"] = 0
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    private static List<AutoCombatStep> NormalizeActionSteps(JsonObject? rawObj)
    {
        if (rawObj is null)
            return [];

        var indexed = new List<(int Index, AutoCombatStep Step)>();
        foreach (var (key, value) in rawObj)
        {
            if (!int.TryParse(key, out var idx) || idx < 0)
                continue;
            if (value is not JsonObject stepObj)
                continue;
            var charKey = stepObj["char"]?.ToString()?.Trim() ?? "";
            if (string.IsNullOrEmpty(charKey))
                continue;

            var acts = new List<string>();
            if (stepObj["action"] is JsonArray arr)
            {
                foreach (var el in arr)
                {
                    if (el is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                        acts.Add(jv.GetValue<string>().Trim());
                }
            }
            indexed.Add((idx, new AutoCombatStep(charKey, acts)));
        }

        indexed.Sort((a, b) => a.Index.CompareTo(b.Index));
        return [.. indexed.Select(x => x.Step)];
    }

    private static Dictionary<string, int[]> ParsePosData(JsonObject? posObj)
    {
        var result = new Dictionary<string, int[]>(StringComparer.Ordinal);
        if (posObj is null)
            return result;

        foreach (var (k, v) in posObj)
        {
            if (v is JsonArray arr && arr.Count >= 2 &&
                arr[0] is JsonValue xVal && xVal.TryGetValue<int>(out var x) &&
                arr[1] is JsonValue yVal && yVal.TryGetValue<int>(out var y))
            {
                result[k] = [x, y];
            }
        }
        return result;
    }

    private static Dictionary<string, int[]> ClonePosData(Dictionary<string, int[]> source)
    {
        var clone = new Dictionary<string, int[]>(source.Count, StringComparer.Ordinal);
        foreach (var (k, v) in source)
            clone[k] = [.. v];
        return clone;
    }

    private static bool IsContainedFile(string candidatePath, string resolvedRoot)
    {
        try
        {
            if (!File.Exists(candidatePath))
                return false;
            var fullCandidate = Path.GetFullPath(candidatePath);
            var rel = Path.GetRelativePath(resolvedRoot, fullCandidate);
            return !rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidSettlementBgr(MaaBgrFrame? frame)
    {
        if (frame is null || !frame.IsStandard720pBgr)
            return false;
        return ComputeFrameStdDev(frame) >= 5.0;
    }

    private static double ComputeFrameStdDev(MaaBgrFrame frame)
    {
        var data = frame.Data;
        var stride = frame.Stride;
        var w = frame.Width;
        var h = frame.Height;
        // Sample every 4th pixel for fast, deterministic O(N/16) variance on 720p frame
        double sum = 0.0;
        double sumSq = 0.0;
        long count = 0;
        for (var y = 0; y < h; y += 4)
        {
            var row = y * stride;
            for (var x = 0; x < w; x += 4)
            {
                var off = row + x * 3;
                for (var c = 0; c < 3; c++)
                {
                    double v = data[off + c];
                    sum += v;
                    sumSq += v * v;
                    count++;
                }
            }
        }
        if (count == 0)
            return 0.0;
        var mean = sum / count;
        var variance = Math.Max(0.0, (sumSq / count) - mean * mean);
        return Math.Sqrt(variance);
    }

    private static bool CellHasBrightCountText(MaaBgrFrame frame, MaaRect roi)
    {
        if (roi.X < 0 || roi.Y < 0 || roi.Width <= 0 || roi.Height <= 0 ||
            roi.X + roi.Width > frame.Width || roi.Y + roi.Height > frame.Height)
        {
            return false;
        }

        var data = frame.Data;
        var stride = frame.Stride;
        double sum = 0.0;
        double sumSq = 0.0;
        long chanCount = 0;
        byte minMaxCh = 255;

        for (var y = roi.Y; y < roi.Y + roi.Height; y++)
        {
            var row = y * stride;
            for (var x = roi.X; x < roi.X + roi.Width; x++)
            {
                var off = row + x * 3;
                var b = data[off];
                var g = data[off + 1];
                var r = data[off + 2];
                var maxC = Math.Max(b, Math.Max(g, r));
                if (maxC < minMaxCh) minMaxCh = maxC;

                sum += b + g + r;
                sumSq += (double)b * b + (double)g * g + (double)r * r;
                chanCount += 3;
            }
        }

        if (chanCount == 0)
            return false;

        var mean = sum / chanCount;
        var std = Math.Sqrt(Math.Max(0.0, (sumSq / chanCount) - mean * mean));
        if (std < 15.0)
            return false;

        var threshold = minMaxCh + 70;
        var brightPixels = 0;
        for (var y = roi.Y; y < roi.Y + roi.Height; y++)
        {
            var row = y * stride;
            for (var x = roi.X; x < roi.X + roi.Width; x++)
            {
                var off = row + x * 3;
                var maxC = Math.Max(data[off], Math.Max(data[off + 1], data[off + 2]));
                if (maxC > threshold)
                {
                    brightPixels++;
                    if (brightPixels >= 20)
                        return true;
                }
            }
        }

        return false;
    }

    private static string FormatLootSummary(int? coinVal, IReadOnlyList<string> itemCounts)
    {
        var parts = new List<string>(2);
        if (coinVal is > 0)
            parts.Add($"金币 +{coinVal.Value}");
        if (itemCounts.Count > 0)
        {
            var shown = string.Join("/", itemCounts.Take(6));
            var suffix = itemCounts.Count > 6 ? "..." : "";
            parts.Add($"掉落 {itemCounts.Count} 项 ({shown}{suffix})");
        }
        return string.Join("，", parts);
    }

    private static bool ReadBool(JsonNode? node, bool defaultValue)
    {
        if (node is not JsonValue jv)
            return defaultValue;
        var kind = jv.GetValueKind();
        if (kind == JsonValueKind.True) return true;
        if (kind == JsonValueKind.False) return false;
        if (jv.TryGetValue<double>(out var d)) return d != 0.0;
        if (jv.TryGetValue<string>(out var s))
        {
            var low = s.Trim().ToLowerInvariant();
            if (low is "false" or "0" or "no" or "off") return false;
            if (low is "true" or "1" or "yes" or "on") return true;
        }
        return defaultValue;
    }
}
