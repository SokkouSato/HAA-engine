using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 2A native parity for Python WeeklyMission (src/agent/custom/action/weekly_mission.py).
/// Scans weekly mission progress across cn/jp/tw/en templates, updates session.ShowSupport,
/// and persists data/state.json["HAA"]["weekly_missions"] atomically.
/// </summary>
public sealed class WeeklyMissionAction : IMaaCustomAction
{
    public const string HandlerName = "WeeklyMission";
    public string Name => HandlerName;

    public static readonly MaaRect MissionRoi = new(516, 172, 586, 450);
    public static readonly MaaRect LangDetectRoi = new(481, 19, 777, 613);
    public static readonly MaaRect SwipeBegin = new(770, 577, 50, 10);
    public static readonly MaaRect SwipeEnd = new(770, 93, 50, 10);

    public sealed record MissionTemplate(string Title, int Target);

    private static readonly Dictionary<string, MissionTemplate[]> Templates = new(StringComparer.Ordinal)
    {
        ["cn"] =
        [
            new("显示支援者组队画面", 1),
            new("完成攻略3次地城", 3),
            new("累计消耗100点体力", 100),
            new("累计消耗300点体力", 300),
            new("累计消耗450点体力", 450),
            new("累计打倒60个敌人", 60),
            new("累计打倒100个敌人", 100),
            new("完成5次任务", 5),
            new("完成10次任务", 10),
            new("完成每周任务9个", 9)
        ],
        ["jp"] =
        [
            new("サポート編成画面を表示する", 1),
            new("ダンジョンを3回クリアする", 3),
            new("スタミナを累計100消費する", 100),
            new("スタミナを累計300消費する", 300),
            new("スタミナを累計450消費する", 450),
            new("エネミーを累計60体倒す", 60),
            new("エネミーを累計100体倒す", 100),
            new("クエストを5回クリアする", 5),
            new("クエストを10回クリアする", 10),
            new("ウィークリーミッションを9個クリアする", 9)
        ],
        ["tw"] =
        [
            new("顯示協助者編組畫面", 1),
            new("完成攻略3次地城", 3),
            new("累計消費100點體力", 100),
            new("累計消費300點體力", 300),
            new("累計消費450點體力", 450),
            new("累計打倒60個敵人", 60),
            new("累計打倒100個敵人", 100),
            new("完成5次任務", 5),
            new("完成10次任務", 10),
            new("完成每周任務9個", 9)
        ],
        ["en"] =
        [
            new("Display the Change Support Member screen.", 1),
            new("Clear 3 dungeon quests", 3),
            new("Use 100 stamina points", 100),
            new("Use 300 stamina points", 300),
            new("Use 450 stamina points", 450),
            new("Defeat 60 enemies", 60),
            new("Defeat 100 enemies", 100),
            new("Clear 5 quests", 5),
            new("Clear 10 quests", 10),
            new("Clear 9 weekly missions", 9)
        ]
    };

    private static bool TryExtractFirstTwoUints(ReadOnlySpan<char> s, out int first, out int second)
    {
        first = 0;
        second = 0;
        var foundFirst = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsAsciiDigit(s[i])) continue;
            var start = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            if (!int.TryParse(s[start..i], out var v))
                return false;
            if (!foundFirst)
            {
                first = v;
                foundFirst = true;
            }
            else
            {
                second = v;
                return true;
            }
        }
        return false;
    }

    private readonly NativeSessionStore _sessions;
    private readonly AtomicStateStore _stateStore;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Action<string>? _log;

    public WeeklyMissionAction(
        NativeSessionStore sessions,
        AtomicStateStore stateStore,
        NativeTimeoutGuard? timeoutGuard = null,
        Action<string>? log = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _log = log;
    }

    public static string ResolveMode(MaaActionParam param)
    {
        if (!string.IsNullOrWhiteSpace(param.CustomActionParam))
        {
            try
            {
                if (JsonNode.Parse(param.CustomActionParam) is JsonObject obj &&
                    obj["mode"] is JsonValue mv &&
                    mv.GetValueKind() == JsonValueKind.String)
                {
                    var mode = mv.GetValue<string>().Trim();
                    if (!string.IsNullOrEmpty(mode))
                        return mode;
                }
            }
            catch
            {
                // Fallback to node name.
            }
        }

        return param.NodeName switch
        {
            "CheckWeeklyMissions.Record" => "record",
            "CheckWeeklyMissions.AllCompleted" => "all_completed",
            _ => ""
        };
    }

    public static string NormalizeOcrText(string? text)
        => (text ?? "").Trim().Trim('"').Trim('\'').Replace(" ", "", StringComparison.Ordinal);

    public static (int Current, int Target)? ExtractProgress(string? text)
    {
        var normalized = NormalizeOcrText(text).Replace('／', '/');
        if (!normalized.Contains('/'))
            return null;
        if (!TryExtractFirstTwoUints(normalized, out var cur, out var tgt))
            return null;
        return (cur, tgt);
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        if (_timeoutGuard.CheckTimeout(param.NodeName))
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
            return false;
        }

        var mode = ResolveMode(param);
        if (string.Equals(mode, "record", StringComparison.Ordinal))
        {
            var missionData = CatchMissionData(context, param.NodeName);
            if (missionData is null)
                return false;
            var written = _stateStore.WriteAppStateSection("weekly_missions", missionData);
            if (written)
                _timeoutGuard.StopMonitoring(param.NodeName);
            return written;
        }

        if (string.Equals(mode, "all_completed", StringComparison.Ordinal))
        {
            var missionData = SetToCompleted(context);
            if (missionData is null)
                return false;
            var written = _stateStore.WriteAppStateSection("weekly_missions", missionData);
            if (written)
                _timeoutGuard.StopMonitoring(param.NodeName);
            return written;
        }

        _timeoutGuard.StopMonitoring(param.NodeName);
        return true;
    }

    private string DetectScreenLang(IMaaActionContext context)
    {
        var cached = _sessions.Read(context.SessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
        if (Templates.ContainsKey(cached))
            return cached;
        return Wave2ActionHelpers.DetectLanguage(context, LangDetectRoi, _sessions);
    }

    private JsonObject? CatchMissionData(IMaaActionContext context, string nodeName)
    {
        var saved = LoadFilteredMissionData();
        var language = DetectScreenLang(context);
        if (!Templates.TryGetValue(language, out var templateList))
        {
            _log?.Invoke("[WeeklyMission] failed to determine weekly mission UI language");
            return null;
        }

        var missionData = CreateDefaultMissionObject(templateList);
        if (saved.Count > 0)
        {
            var savedKeys = saved.Select(kv => kv.Key).ToList();
            var stateLang = Wave2ActionHelpers.ClassifyTextListLanguage(savedKeys);
            if (Templates.TryGetValue(stateLang, out var oldTemplateList))
            {
                var count = Math.Min(oldTemplateList.Length, templateList.Length);
                for (var idx = 0; idx < count; idx++)
                {
                    var oldKey = oldTemplateList[idx].Title;
                    var newKey = templateList[idx].Title;
                    if (saved[oldKey] is JsonObject oldEntry)
                        missionData[newKey] = oldEntry.DeepClone();
                }
            }
            else
            {
                foreach (var tpl in templateList)
                {
                    if (saved[tpl.Title] is JsonObject oldEntry)
                        missionData[tpl.Title] = oldEntry.DeepClone();
                }
            }
        }

        List<string>? lastFingerprint = null;
        var emptyAttempts = 0;

        for (var iter = 0; iter < 30; iter++)
        {
            if (context.IsStopping)
                return null;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                _timeoutGuard.StopMonitoring(nodeName);
                return null;
            }

            MaaRecognitionDetail? missionRes = null;
            if (Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
            {
                using (frameLease)
                {
                    if (frameLease.Frame is not null)
                    {
                        missionRes = context.RunRecognition(
                            "UtilsOCR",
                            frameLease.Frame,
                            Wave2ActionHelpers.BuildUtilsOcrOverride(MissionRoi, expected: null, orderBy: "Vertical"));
                    }
                }
            }
            var ocrResults = missionRes?.AllResults.Count > 0
                ? missionRes.AllResults
                : (missionRes?.FilteredResults ?? []);

            var currentFingerprint = new List<string>();
            foreach (var tpl in templateList)
            {
                var normalizedTitle = NormalizeOcrText(tpl.Title);
                MaaOcrItem? bestMatch = null;
                foreach (var item in ocrResults)
                {
                    var normText = NormalizeOcrText(item.Text);
                    if (normText.Contains(normalizedTitle, StringComparison.Ordinal))
                    {
                        if (bestMatch is null || item.Score > bestMatch.Score)
                            bestMatch = item;
                    }
                }

                if (bestMatch is null)
                    continue;

                currentFingerprint.Add(tpl.Title);
                var progress = PickMissionInfo(bestMatch, ocrResults);
                if (progress.HasValue)
                {
                    var (cur, tgt) = progress.Value;
                    missionData[tpl.Title] = new JsonObject
                    {
                        ["current"] = cur,
                        ["target"] = tgt,
                        ["completed"] = cur >= tgt
                    };
                }
            }

            if (currentFingerprint.Count == 0)
            {
                emptyAttempts++;
                if (emptyAttempts >= 3)
                {
                    _log?.Invoke("[WeeklyMission] consecutive empty OCR scans; preserving existing state");
                    return null;
                }
                if (!Wave2ActionHelpers.SleepProbe(context, emptyAttempts - 1))
                    return null;
                continue;
            }

            emptyAttempts = 0;
            if (lastFingerprint is not null && FingerprintsEqual(currentFingerprint, lastFingerprint))
            {
                var supportKey = templateList[0].Title;
                var completed = missionData[supportKey]?["completed"]?.GetValue<bool>() ?? false;
                _sessions.Update(context.SessionKey, session => session.ShowSupport = completed);
                return missionData;
            }

            lastFingerprint = currentFingerprint;
            var swiped = context.RunAction(
                "UtilsSwipe",
                MissionRoi,
                "",
                Wave2ActionHelpers.BuildUtilsSwipeOverride(SwipeBegin, SwipeEnd, durationMs: 500, endHoldMs: 500));
            if (!swiped)
            {
                _log?.Invoke("[WeeklyMission] swipe failed; preserving existing state");
                return null;
            }
            if (!Wave2ActionHelpers.SleepProbe(context, 0))
                return null;
        }

        _log?.Invoke("[WeeklyMission] scan exceeded max iterations; preserving existing state");
        return null;
    }

    private JsonObject? SetToCompleted(IMaaActionContext context)
    {
        var lang = DetectScreenLang(context);
        if (!Templates.TryGetValue(lang, out var templateList))
        {
            _log?.Invoke("[WeeklyMission] failed to determine weekly mission UI language");
            return null;
        }

        var missionData = new JsonObject();
        foreach (var tpl in templateList)
        {
            missionData[tpl.Title] = new JsonObject
            {
                ["current"] = tpl.Target,
                ["target"] = tpl.Target,
                ["completed"] = true
            };
        }

        _sessions.Update(context.SessionKey, session => session.ShowSupport = true);
        return missionData;
    }

    private JsonObject LoadFilteredMissionData()
    {
        var raw = _stateStore.ReadAppStateObject("weekly_missions");
        var filtered = new JsonObject();
        if (raw is null)
            return filtered;

        foreach (var (k, v) in raw)
        {
            if (v is JsonObject entry &&
                entry.ContainsKey("current") &&
                entry.ContainsKey("target") &&
                entry.ContainsKey("completed"))
            {
                filtered[k] = entry.DeepClone();
            }
        }
        return filtered;
    }

    private static JsonObject CreateDefaultMissionObject(MissionTemplate[] templateList)
    {
        var obj = new JsonObject();
        foreach (var tpl in templateList)
        {
            obj[tpl.Title] = new JsonObject
            {
                ["current"] = 0,
                ["target"] = tpl.Target,
                ["completed"] = false
            };
        }
        return obj;
    }

    private static (int Current, int Target)? PickMissionInfo(MaaOcrItem missionItem, IReadOnlyList<MaaOcrItem> ocrResults)
    {
        var missionX = missionItem.Box.X;
        var missionY = missionItem.Box.Y;
        (int Current, int Target)? bestProgress = null;
        int? bestCost = null;

        foreach (var info in ocrResults)
        {
            if (ReferenceEquals(info, missionItem))
                continue;

            var infoText = NormalizeOcrText(info.Text);
            if (string.IsNullOrEmpty(infoText))
                continue;
            if (infoText is "進行度" or "进行度")
                continue;
            if (infoText.Contains("期限", StringComparison.Ordinal) ||
                infoText.Contains("小时", StringComparison.Ordinal) ||
                infoText.Contains("分鐘", StringComparison.Ordinal) ||
                infoText.Contains("分钟", StringComparison.Ordinal))
            {
                continue;
            }

            var dx = info.Box.X - missionX;
            var dy = info.Box.Y - missionY;
            if (dx < 50 || dx > 420 || dy < -20 || dy > 140)
                continue;

            var progress = ExtractProgress(infoText);
            if (!progress.HasValue)
                continue;

            var cost = Math.Abs(dx - 180) + Math.Abs(dy - 55) * 4;
            if (!bestCost.HasValue || cost < bestCost.Value)
            {
                bestCost = cost;
                bestProgress = progress;
            }
        }

        return bestProgress;
    }

    private static bool FingerprintsEqual(List<string> a, List<string> b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
