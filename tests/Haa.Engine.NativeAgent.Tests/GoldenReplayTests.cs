using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Engine;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

internal static class GoldenReplayTests
{
    private static readonly Regex CommitShaRegex = new("^[0-9a-f]{40}$", RegexOptions.Compiled);
    private static readonly Regex LegacyDecoratorRegex = new("""@AgentServer\.custom_(?:action|recognition)\(\s*["']([^"']+)["']\s*\)""", RegexOptions.Compiled);
    private static readonly HashSet<string> SanitizedJsonlCardFields = new(StringComparer.Ordinal)
    {
        "character_id", "ar_id", "element",
        "Level", "HP", "ATK", "S.A.Lv", "Skill", "AR_Lv",
        "is_friend", "page_index", "slot_index"
    };

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tests", "golden", "manifest.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate repository root containing tests/golden/manifest.json.");
    }

    private static bool IsTruthyEnv(string name)
    {
        var raw = (Environment.GetEnvironmentVariable(name) ?? "").Trim().ToLowerInvariant();
        return raw is "1" or "true" or "yes" or "on";
    }

    private static string ComputeSha256Hex(string filePath)
    {
        var raw = File.ReadAllBytes(filePath);
        var normalized = NormalizeLineEndingsToLf(raw);
        return Convert.ToHexString(SHA256.HashData(normalized)).ToLowerInvariant();
    }

    private static byte[] NormalizeLineEndingsToLf(byte[] raw)
    {
        var hasCrlf = false;
        for (var i = 0; i < raw.Length - 1; i++)
        {
            if (raw[i] == (byte)'\r' && raw[i + 1] == (byte)'\n')
            {
                hasCrlf = true;
                break;
            }
        }
        if (!hasCrlf)
            return raw;

        var result = new byte[raw.Length];
        var len = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\r' && i + 1 < raw.Length && raw[i + 1] == (byte)'\n')
                continue;
            result[len++] = raw[i];
        }
        return result[..len];
    }

    public static Task TestManifestAndHandlerParityAsync()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "tests", "golden", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        Assert.Equal("golden_manifest.v1", manifest["schema"]!.GetValue<string>());
        var legacyRepo = manifest["legacy_repo"]!.AsObject();
        var commitSha = legacyRepo["commit_sha"]!.GetValue<string>();
        Assert.True(CommitShaRegex.IsMatch(commitSha), $"Invalid legacy commit_sha in manifest: '{commitSha}'.");

        // Verify shared fixtures exist and match declared SHA-256 digests.
        var shared = manifest["shared_fixtures"]!.AsObject();
        foreach (var key in new[] { "support_rules", "support_replay", "support_replay_jsonl" })
        {
            var entry = shared[key]!.AsObject();
            var rel = entry["path"]!.GetValue<string>();
            var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Shared fixture missing: {rel}");
            Assert.Equal(entry["sha256"]!.GetValue<string>(), ComputeSha256Hex(fullPath), $"SHA-256 mismatch for {rel}");
        }

        // Collect all active wave handlers from manifest and verify fixture digests.
        var manifestHandlers = new List<string>();
        foreach (var waveNode in manifest["waves"]!.AsArray().OfType<JsonObject>())
        {
            if (!string.Equals(waveNode["status"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                continue;
            foreach (var h in waveNode["handlers"]!.AsArray().OfType<JsonObject>())
            {
                var hName = h["name"]!.GetValue<string>();
                var rel = h["fixture"]!.GetValue<string>();
                var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(fullPath), $"Handler fixture missing for '{hName}': {rel}");
                Assert.Equal(h["sha256"]!.GetValue<string>(), ComputeSha256Hex(fullPath), $"SHA-256 mismatch for {rel}");
                manifestHandlers.Add(hName);
            }
        }
        manifestHandlers.Sort(StringComparer.Ordinal);

        using var tmp = new TempDir();
        var reg = Wave1NativeAgentRegistration.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(manifestHandlers.Count, reg.AllRegisteredNames.Count,
            $"Registered native handler count ({reg.AllRegisteredNames.Count}) does not match active manifest count ({manifestHandlers.Count}).");
        for (var i = 0; i < manifestHandlers.Count; i++)
        {
            Assert.Equal(manifestHandlers[i], reg.AllRegisteredNames[i],
                $"Registered native handler mismatch at index {i}.");
        }

        // Environment-configured legacy decorator parity with fail-closed strict mode.
        var strictLegacy = IsTruthyEnv("HAA_STRICT_LEGACY");
        var legacyRepoDir = (Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR") ?? "").Trim();

        if (string.IsNullOrEmpty(legacyRepoDir))
        {
            if (strictLegacy)
                throw new InvalidOperationException("HAA_STRICT_LEGACY is enabled but HAA_LEGACY_REPO_DIR is not set.");
            return Task.CompletedTask;
        }

        var legacyAgentDir = Path.Combine(legacyRepoDir, "src", "agent");
        if (!Directory.Exists(legacyAgentDir))
            throw new DirectoryNotFoundException($"HAA_LEGACY_REPO_DIR is set, but legacy agent directory does not exist: {legacyAgentDir}");

        var pythonRegistered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var py in Directory.EnumerateFiles(legacyAgentDir, "*.py", SearchOption.AllDirectories))
        {
            foreach (Match m in LegacyDecoratorRegex.Matches(File.ReadAllText(py)))
                pythonRegistered.Add(m.Groups[1].Value);
        }

        foreach (var nativeName in reg.AllRegisteredNames)
        {
            Assert.True(pythonRegistered.Contains(nativeName),
                $"Native handler '{nativeName}' not found in HAA_LEGACY_REPO_DIR @AgentServer.custom_action/custom_recognition decorators.");
        }

        return Task.CompletedTask;
    }

    public static Task TestSupportReplayV1GoldenAsync()
    {
        var repoRoot = FindRepoRoot();
        var replayPath = Path.Combine(repoRoot, "tests", "golden", "support_replay_v1.json");
        var root = JsonNode.Parse(File.ReadAllText(replayPath))!.AsObject();
        Assert.Equal("support_replay.v1", root["schema"]!.GetValue<string>());

        var tol = root["tolerance"]!.GetValue<double>();
        var defaultArData = root["default_ar_data"]!.AsObject();
        var episodes = root["episodes"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.True(episodes.Count > 0, "support_replay.v1 must contain at least one episode.");

        var categories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ep in episodes)
        {
            var id = ep["id"]!.GetValue<string>();
            var category = ep["category"]!.GetValue<string>();
            categories.Add(category);

            switch (category)
            {
                case "scoring":
                case "filtering":
                    RunScoringOrFilteringEpisode(id, ep, defaultArData, tol);
                    break;
                case "ocr_fallback":
                    RunOcrFallbackEpisode(id, ep);
                    break;
                case "action_trace":
                    RunActionTraceEpisode(id, ep);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown support_replay.v1 category '{category}' in episode '{id}'.");
            }
        }

        foreach (var required in new[] { "scoring", "filtering", "ocr_fallback", "action_trace" })
            Assert.True(categories.Contains(required), $"support_replay.v1 missing required category '{required}'.");

        // Also replay real support_replay.py schema_version=1 JSONL fixture through SupportRuleVm.
        var jsonlPath = Path.Combine(repoRoot, "tests", "golden", "support_replay_dump_v1.jsonl");
        Assert.True(File.Exists(jsonlPath), "support_replay_dump_v1.jsonl fixture missing.");
        var jsonlLines = File.ReadAllLines(jsonlPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        Assert.True(jsonlLines.Count >= 3, "Expected at least 3 JSONL replay records.");
        for (var i = 0; i < jsonlLines.Count; i++)
        {
            var rec = JsonNode.Parse(jsonlLines[i])!.AsObject();
            Assert.Equal(1, rec["schema_version"]!.GetValue<int>(), $"JSONL line {i}: expected schema_version=1.");
            var rule = rec["rule"]!.AsObject();
            var arData = rule["ar_data"] as JsonObject ?? new JsonObject();
            var filterExpr = rule["filter_expression"]?.GetValue<string>()
                             ?? rule["filter"]?.GetValue<string>()
                             ?? "";
            var sortObj = rule["sort"] as JsonObject;
            var scoreExpr = sortObj?["formula"]?.GetValue<string>()
                            ?? rule["score_formula"]?.GetValue<string>()
                            ?? rule["score_expression"]?.GetValue<string>()
                            ?? rule["score"]?.GetValue<string>()
                            ?? "ATK";

            var compiledFilter = SupportRuleVm.CompileFilterExpression(filterExpr);
            Assert.True(compiledFilter.IsValid, $"JSONL line {i}: filter compile failed: {compiledFilter.Error}");
            var compiledScore = SupportRuleVm.CompileScoreFormula(scoreExpr);
            Assert.True(compiledScore.IsValid, $"JSONL line {i}: score compile failed: {compiledScore.Error}");

            var scored = new List<(int Index, JsonObject Card, double Score)>();
            var candidates = rec["candidates"]!.AsArray().OfType<JsonObject>().ToList();
            for (var cIdx = 0; cIdx < candidates.Count; cIdx++)
            {
                var card = candidates[cIdx];
                var adapted = AdaptJsonlCardToRuleCandidate(card);
                var cand = Program.BuildCandidate(adapted, arData);
                if (!compiledFilter.Program!.Evaluate(cand))
                    continue;
                var eval = compiledScore.Program!.Evaluate(Program.BuildStats(adapted));
                Assert.True(eval.Ok, $"JSONL line {i}: score eval failed: {eval.Error}");
                scored.Add((cIdx, card, eval.Score));
            }

            scored.Sort((a, b) =>
            {
                var cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });

            var actualSelected = scored.Count > 0 ? scored[0].Card : null;
            var expectedSelected = rec["selected"] as JsonObject;
            if (expectedSelected is null)
            {
                Assert.True(actualSelected is null, $"JSONL line {i}: expected null selected card.");
            }
            else
            {
                Assert.NotNull(actualSelected, $"JSONL line {i}: expected selected card but got null.");
                Assert.Equal(expectedSelected["character_id"]!.GetValue<string>(), actualSelected!["character_id"]!.GetValue<string>(), $"JSONL line {i}: character_id");
                Assert.Equal(expectedSelected["ar_id"]!.GetValue<string>(), actualSelected["ar_id"]!.GetValue<string>(), $"JSONL line {i}: ar_id");
                Assert.Equal(expectedSelected["page_index"]!.GetValue<int>(), actualSelected["page_index"]!.GetValue<int>(), $"JSONL line {i}: page_index");
                Assert.Equal(expectedSelected["slot_index"]!.GetValue<int>(), actualSelected["slot_index"]!.GetValue<int>(), $"JSONL line {i}: slot_index");
            }

            // Verify strict PII sanitization on the fixture record itself, then replay end-to-end through SelectSupportAction.
            AssertJsonlRecordSanitized($"JSONL line {i}", rec);
            ReplayJsonlRecordThroughSelectSupportAction(i, rec);
        }

        return Task.CompletedTask;
    }

    private static void AssertJsonlRecordSanitized(string label, JsonObject rec)
    {
        if (rec["candidates"] is JsonArray cands)
        {
            for (var cIdx = 0; cIdx < cands.Count; cIdx++)
            {
                var card = cands[cIdx]!.AsObject();
                foreach (var (key, _) in card)
                    Assert.True(SanitizedJsonlCardFields.Contains(key), $"{label} candidate[{cIdx}]: unsanitized field '{key}' leaked.");
            }
        }
        if (rec["selected"] is JsonObject sel)
        {
            foreach (var (key, _) in sel)
                Assert.True(SanitizedJsonlCardFields.Contains(key), $"{label} selected: unsanitized field '{key}' leaked.");
        }
    }

    private static string MapJsonlElementToSupportTab(string? rawElement)
    {
        var norm = (rawElement ?? "").Trim().ToLowerInvariant();
        return norm switch
        {
            "aether" => "light",
            "shadow" or "nether" => "dark",
            _ => SelectSupportAction.NormalizeSupportTab(norm) ?? "default"
        };
    }

    private static string GetTabLabelText(string tab) => tab switch
    {
        "default" => "FREE",
        "fire" => "火",
        "water" => "水",
        "wood" => "木",
        "light" => "天",
        "dark" => "冥",
        "evil" => "魔",
        "hero" => "英雄",
        "world" => "世界",
        "all" => "全",
        "zero" => "零",
        "infinity" => "无限",
        _ => "FREE"
    };

    private static void ReplayJsonlRecordThroughSelectSupportAction(int lineIdx, JsonObject rec)
    {
        var candidates = rec["candidates"]!.AsArray().OfType<JsonObject>().ToList();
        var expectedSelected = rec["selected"] as JsonObject;
        var origRule = rec["rule"]!.AsObject();

        // Build per-tab pages from JSONL candidates while preserving slot ordering.
        var tabOrder = new List<string>();
        var byTabAndPage = new Dictionary<(string Tab, int Page), List<JsonObject>>();
        var maxPagesPerTab = 1;
        var arKeys = new List<string>();
        var tabSlotMap = new Dictionary<JsonObject, (string Tab, int Page, int Slot)>(ReferenceEqualityComparer.Instance);

        var tabPageCounters = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        foreach (var card in candidates)
        {
            var tab = MapJsonlElementToSupportTab(card["element"]?.GetValue<string>());
            if (!tabOrder.Contains(tab, StringComparer.Ordinal))
                tabOrder.Add(tab);

            var rawPage = Math.Max(0, card["page_index"]?.GetValue<int>() ?? 0);
            if (!tabPageCounters.TryGetValue(tab, out var pageRemap))
            {
                pageRemap = new Dictionary<int, int>();
                tabPageCounters[tab] = pageRemap;
            }
            if (!pageRemap.TryGetValue(rawPage, out var localPage))
            {
                localPage = pageRemap.Count;
                pageRemap[rawPage] = localPage;
            }
            maxPagesPerTab = Math.Max(maxPagesPerTab, localPage + 1);

            var key = (tab, localPage);
            if (!byTabAndPage.TryGetValue(key, out var list))
            {
                list = [];
                byTabAndPage[key] = list;
            }
            var localSlot = list.Count;
            list.Add(card);
            tabSlotMap[card] = (tab, localPage, localSlot);

            var arId = card["ar_id"]?.GetValue<string>() ?? "";
            if (!string.IsNullOrWhiteSpace(arId))
                arKeys.Add(arId);
        }

        if (tabOrder.Count == 0)
            tabOrder.Add("default");

        var (arIndex, arPatches) = GoldenSyntheticVisionFactory.BuildDynamicArIndex(arKeys);
        var pageFrames = new Dictionary<(string Tab, int Page), MaaBgrFrame>();
        foreach (var (key, pageCards) in byTabAndPage)
        {
            var patches = pageCards
                .Select(c =>
                {
                    var arId = c["ar_id"]?.GetValue<string>() ?? "";
                    return !string.IsNullOrWhiteSpace(arId) && arPatches.TryGetValue(arId, out var p) ? p : null;
                })
                .ToList();
            pageFrames[key] = GoldenSyntheticVisionFactory.CreateSupportPageFrameWithArSlots(patches);
        }

        // Adapt JSONL rule for SelectSupportAction V2 execution:
        // map sort.mode "formula" -> "expression" and set fallback="fail" so unmatched records return false.
        var adaptedRule = origRule.DeepClone().AsObject();
        adaptedRule["search_level"] = "custom";
        var searchElemsArr = new JsonArray();
        foreach (var t in tabOrder)
            searchElemsArr.Add((JsonNode?)JsonValue.Create(t));
        adaptedRule["search_elements"] = searchElemsArr;
        adaptedRule["max_pages_per_tab"] = maxPagesPerTab;
        adaptedRule["fallback"] = "fail";
        if (adaptedRule["sort"] is JsonObject sortObj &&
            string.Equals(sortObj["mode"]?.GetValue<string>(), "formula", StringComparison.OrdinalIgnoreCase))
        {
            sortObj["mode"] = "expression";
        }

        var actionParamJson = new JsonObject { ["rule"] = adaptedRule }.ToJsonString();

        using var tmp = new TempDir();
        var dumpFile = Path.Combine(tmp.Root, $"jsonl_e2e_{lineIdx}.jsonl");
        var sessions = new NativeSessionStore();
        var sessionKey = $"jsonl-e2e-{lineIdx}";
        sessions.BeginRun(sessionKey, Path.Combine(tmp.Root, "session.json"));
        var now = new DateTimeOffset(2026, 12, 25, 14, 30, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(() => now);
        var logs = new List<string>();

        var action = new SelectSupportAction(
            tmp.Root,
            sessions,
            tinyOcr: null,
            guard,
            avatarIndexProvider: () => arIndex,
            metadataProvider: () => TraverseMetadataCatalog.Empty,
            clock: () => now,
            randomInt: (min, max) => (min + max) / 2,
            replayDumpPathOverride: dumpFile,
            log: msg => logs.Add(msg));

        var ctx = new JsonlReplayActionContext(sessionKey, tabOrder[0], byTabAndPage, pageFrames, lineIdx);
        var ok = action.Run(ctx, new MaaActionParam(1, "Global.AutoCombat.SelectSupport", "SelectSupport", actionParamJson, 0, default));

        Assert.True(File.Exists(dumpFile), $"JSONL E2E line {lineIdx}: SelectSupportAction did not emit replay dump.");
        var rawDump = File.ReadAllText(dumpFile).Trim();
        Assert.False(rawDump.Contains("ReplaySecretIgn", StringComparison.Ordinal),
            $"JSONL E2E line {lineIdx}: replay dump leaked synthetic player IGN PII.");
        var dumpedRec = JsonNode.Parse(rawDump)!.AsObject();
        AssertJsonlRecordSanitized($"JSONL E2E dump line {lineIdx}", dumpedRec);

        if (expectedSelected is null)
        {
            Assert.False(ok, $"JSONL E2E line {lineIdx}: expected SelectSupportAction to return false when selected is null.");
            Assert.Equal(0, ctx.CardClicks.Count, $"JSONL E2E line {lineIdx}: expected zero card clicks.");
            Assert.True(ctx.ExecutedTasks.Contains("Global.GoBackToHomePage"), $"JSONL E2E line {lineIdx}: expected GoBackToHomePage on failure.");
            Assert.True(dumpedRec["selected"] is null, $"JSONL E2E line {lineIdx}: expected dumped selected=null.");
        }
        else
        {
            Assert.True(ok, $"JSONL E2E line {lineIdx}: expected SelectSupportAction to succeed. Logs: {string.Join(" | ", logs)}");
            Assert.Equal(1, ctx.CardClicks.Count, $"JSONL E2E line {lineIdx}: expected exactly 1 support card click.");

            var expectedCand = candidates.First(c =>
                string.Equals(c["character_id"]!.GetValue<string>(), expectedSelected["character_id"]!.GetValue<string>(), StringComparison.Ordinal) &&
                string.Equals(c["ar_id"]!.GetValue<string>(), expectedSelected["ar_id"]!.GetValue<string>(), StringComparison.Ordinal) &&
                c["page_index"]!.GetValue<int>() == expectedSelected["page_index"]!.GetValue<int>() &&
                c["slot_index"]!.GetValue<int>() == expectedSelected["slot_index"]!.GetValue<int>());
            var (expTab, _, expSlot) = tabSlotMap[expectedCand];
            var expClickBox = JsonlReplayActionContext.SlotClickBox(expSlot);
            var (cx, cy, clickTab) = ctx.CardClicks[0];
            Assert.Equal(expTab, clickTab, $"JSONL E2E line {lineIdx}: clicked on wrong tab.");
            Assert.True(
                cx >= expClickBox.X && cx <= expClickBox.X + expClickBox.Width &&
                cy >= expClickBox.Y && cy <= expClickBox.Y + expClickBox.Height,
                $"JSONL E2E line {lineIdx}: clicked ({cx},{cy}) outside expected slot {expSlot} box [{expClickBox.X},{expClickBox.Y},{expClickBox.Width},{expClickBox.Height}].");

            var dumpedSel = dumpedRec["selected"]!.AsObject();
            Assert.Equal(expectedSelected["Level"]!.GetValue<int>(), dumpedSel["Level"]!.GetValue<int>(), $"JSONL E2E line {lineIdx}: dumped Level");
            Assert.Equal(expectedSelected["HP"]!.GetValue<int>(), dumpedSel["HP"]!.GetValue<int>(), $"JSONL E2E line {lineIdx}: dumped HP");
            Assert.Equal(expectedSelected["ATK"]!.GetValue<int>(), dumpedSel["ATK"]!.GetValue<int>(), $"JSONL E2E line {lineIdx}: dumped ATK");
            Assert.Equal(expectedSelected["S.A.Lv"]!.GetValue<int>(), dumpedSel["S.A.Lv"]!.GetValue<int>(), $"JSONL E2E line {lineIdx}: dumped S.A.Lv");
            Assert.Equal(expectedSelected["Skill"]!.GetValue<int>(), dumpedSel["Skill"]!.GetValue<int>(), $"JSONL E2E line {lineIdx}: dumped Skill");
            Assert.Equal(expectedSelected["is_friend"]!.GetValue<bool>(), dumpedSel["is_friend"]!.GetValue<bool>(), $"JSONL E2E line {lineIdx}: dumped is_friend");
        }

        sessions.EndRun(sessionKey);
    }

    private sealed class JsonlReplayActionContext(
        string sessionKey,
        string initialTab,
        Dictionary<(string Tab, int Page), List<JsonObject>> byTabAndPage,
        Dictionary<(string Tab, int Page), MaaBgrFrame> pageFrames,
        int lineIdx) : IMaaActionContext
    {
        private static readonly MaaBgrFrame FallbackFrame = GoldenSyntheticVisionFactory.CreateSupportPageFrameWithArSlots([]);
        private string _activeTab = initialTab;
        private int _currentPage;
        private int _infoView = 2;
        private MaaBgrFrame? _lastFrame;

        public string SessionKey { get; } = sessionKey;
        public bool IsStopping { get; set; }
        public List<string> ExecutedTasks { get; } = [];
        public List<(int X, int Y, string Tab)> CardClicks { get; } = [];

        public static MaaRect SlotClickBox(int slot)
        {
            var rankY = 232 + slot * 170;
            var cardTop = Math.Max(165, rankY - 62);
            return new MaaRect(730, cardTop + 22, 220, 95);
        }

        public bool RunTask(string entry, string pipelineOverrideJson = "{}")
        {
            ExecutedTasks.Add(entry);
            return true;
        }

        public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
        {
            if (!string.Equals(entry, "UtilsOCR", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "Custom", false, null, "{}", [], []);

            var roiX = TryExtractRoiX(pipelineOverrideJson);
            if (roiX == 10)
            {
                var label = GetTabLabelText(_activeTab);
                var items = new List<MaaOcrItem> { new(label, new MaaRect(18, 108, 70, 32), 0.99) };
                return new MaaRecognitionDetail(1, entry, "OCR", true, items[0].Box, "{}", items, items);
            }
            if (roiX == 913)
            {
                var label = _infoView == 2 ? "信息2" : "信息1";
                var items = new List<MaaOcrItem> { new(label, new MaaRect(1080, 104, 120, 40), 0.99) };
                return new MaaRecognitionDetail(1, entry, "OCR", true, items[0].Box, "{}", items, items);
            }
            if (roiX == 40)
            {
                if (!byTabAndPage.TryGetValue((_activeTab, _currentPage), out var pageCards) || pageCards.Count == 0)
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);

                var allItems = BuildPageOcrItems(pageCards, _infoView, lineIdx, _activeTab, _currentPage);
                return new MaaRecognitionDetail(1, entry, "OCR", true, allItems[0].Box, "{}", [], allItems);
            }

            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        }

        public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
        {
            if (string.Equals(entry, "UtilsSwipe", StringComparison.Ordinal))
            {
                var (beginY, endY) = TryExtractSwipeY(pipelineOverrideJson);
                if (beginY > endY)
                    _currentPage++;
                else if (beginY < endY)
                    _currentPage = Math.Max(0, _currentPage - 1);
            }
            return true;
        }

        public string? GetNodeDataJson(string nodeName) => null;

        public MaaBgrFrame? GetCachedImage() => _lastFrame ?? CaptureScreen();

        public MaaBgrFrame? CaptureScreen()
        {
            _lastFrame = pageFrames.TryGetValue((_activeTab, _currentPage), out var frame) ? frame : FallbackFrame;
            return _lastFrame;
        }

        public bool Click(int x, int y, int contact = 0, int pressure = 1)
        {
            // Element tab bar click (Y == ElementTabY)
            if (Math.Abs(y - SelectSupportAction.ElementTabY) <= 10)
            {
                foreach (var (tab, tx) in SelectSupportAction.ElementTabX)
                {
                    if (tab != "god" && Math.Abs(x - tx) <= 12)
                    {
                        _activeTab = tab;
                        return true;
                    }
                }
            }

            // Info1/Info2 toggle click
            if (x >= 913 && y >= 94 && y <= 165)
            {
                _infoView = _infoView == 2 ? 1 : 2;
                return true;
            }

            CardClicks.Add((x, y, _activeTab));
            return true;
        }

        public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchUp(int contact) => true;
        public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
        public void SleepMs(int milliseconds) { }

        private static List<MaaOcrItem> BuildPageOcrItems(
            List<JsonObject> pageCards,
            int infoView,
            int lineIdx,
            string tab,
            int page)
        {
            var items = new List<MaaOcrItem>();
            for (var s = 0; s < pageCards.Count; s++)
            {
                var card = pageCards[s];
                var rankY = 232 + s * 170;
                var nameY = rankY - 37;
                var lvY = rankY - 47;
                var lv = card["Level"]?.GetValue<int>() ?? 70;
                var hp = card["HP"]?.GetValue<int>() ?? 0;
                var atk = card["ATK"]?.GetValue<int>() ?? 0;
                var skill = card["Skill"]?.GetValue<int>() ?? 100;
                var saLv = card["S.A.Lv"]?.GetValue<int>() ?? 1;
                var arLv = card["AR_Lv"]?.GetValue<int>() ?? 0;
                var isFriend = card["is_friend"]?.GetValue<bool>() ?? false;

                // Synthetic player IGN to prove SelectSupportAction strips PII from replay dumps.
                items.Add(new MaaOcrItem($"ReplaySecretIgn_{lineIdx}_{tab}_{page}_{s}", new MaaRect(60, nameY, 160, 24), 0.98));
                if (isFriend)
                    items.Add(new MaaOcrItem("战友", new MaaRect(225, nameY, 60, 24), 0.98));
                items.Add(new MaaOcrItem("RANK", new MaaRect(60, rankY, 60, 20), 0.99));
                items.Add(new MaaOcrItem((100 + s).ToString(CultureInfo.InvariantCulture), new MaaRect(65, rankY + 24, 45, 20), 0.99));

                if (infoView == 2)
                {
                    items.Add(new MaaOcrItem("Level", new MaaRect(735, lvY, 65, 20), 0.98));
                    items.Add(new MaaOcrItem($"{lv}/{lv}", new MaaRect(820, lvY, 60, 20), 0.98));
                    items.Add(new MaaOcrItem("Skill/S.A.", new MaaRect(735, lvY + 28, 78, 20), 0.98));
                    items.Add(new MaaOcrItem($"{skill}/{saLv}", new MaaRect(820, lvY + 28, 65, 20), 0.98));
                    items.Add(new MaaOcrItem("HP", new MaaRect(735, lvY + 55, 45, 20), 0.98));
                    items.Add(new MaaOcrItem(hp.ToString(CultureInfo.InvariantCulture), new MaaRect(820, lvY + 55, 65, 20), 0.98));
                    items.Add(new MaaOcrItem("ATK", new MaaRect(735, lvY + 83, 50, 20), 0.98));
                    items.Add(new MaaOcrItem(atk.ToString(CultureInfo.InvariantCulture), new MaaRect(820, lvY + 83, 65, 20), 0.98));
                }
                else
                {
                    items.Add(new MaaOcrItem($"{lv}/{lv}", new MaaRect(820, lvY, 60, 20), 0.98));
                    items.Add(new MaaOcrItem($"{skill}/100", new MaaRect(820, lvY + 28, 65, 20), 0.98));
                    items.Add(new MaaOcrItem($"{saLv}/100", new MaaRect(820, lvY + 55, 65, 20), 0.98));
                    items.Add(new MaaOcrItem($"{arLv}/100", new MaaRect(820, lvY + 83, 65, 20), 0.98));
                }
            }
            return items;
        }

        private static int? TryExtractRoiX(string overrideJson)
        {
            if (string.IsNullOrWhiteSpace(overrideJson))
                return null;
            try
            {
                var root = JsonNode.Parse(overrideJson) as JsonObject;
                var roi = root?["UtilsOCR"]?["recognition"]?["param"]?["roi"] as JsonArray;
                if (roi is not null && roi.Count >= 1)
                    return roi[0]!.GetValue<int>();
            }
            catch { }
            return null;
        }

        private static (int BeginY, int EndY) TryExtractSwipeY(string overrideJson)
        {
            try
            {
                var root = JsonNode.Parse(overrideJson) as JsonObject;
                var p = root?["UtilsSwipe"]?["action"]?["param"] as JsonObject;
                var b = p?["begin"] as JsonArray;
                var e = p?["end"] as JsonArray;
                if (b is not null && b.Count >= 2 && e is not null && e.Count >= 2)
                    return (b[1]!.GetValue<int>(), e[1]!.GetValue<int>());
            }
            catch { }
            return (0, 0);
        }
    }

    private static JsonObject AdaptJsonlCardToRuleCandidate(JsonObject card)
    {
        var cid = card["character_id"]?.ToString() ?? "";
        var arId = card["ar_id"]?.GetValue<string>() ?? "";
        var matchedNames = new JsonArray();
        if (!string.IsNullOrWhiteSpace(arId))
            matchedNames.Add((JsonNode?)JsonValue.Create(arId));

        return new JsonObject
        {
            ["character_name"] = cid,
            ["character_id"] = cid,
            ["element"] = card["element"]?.GetValue<string>() ?? "",
            ["Level"] = card["Level"]?.DeepClone(),
            ["HP"] = card["HP"]?.DeepClone(),
            ["ATK"] = card["ATK"]?.DeepClone(),
            ["S.A.Lv"] = card["S.A.Lv"]?.DeepClone(),
            ["Skill"] = card["Skill"]?.DeepClone(),
            ["AR_Lv"] = card["AR_Lv"]?.DeepClone(),
            ["is_friend"] = card["is_friend"]?.DeepClone(),
            ["AR"] = new JsonObject
            {
                ["matched"] = !string.IsNullOrWhiteSpace(arId),
                ["name"] = arId,
                ["matched_names"] = matchedNames
            }
        };
    }

    public static Task TestWave1ActionGoldenFixturesAsync()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "tests", "golden", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        var totalCases = 0;
        foreach (var wave in manifest["waves"]!.AsArray().OfType<JsonObject>())
        {
            if (!string.Equals(wave["status"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                continue;

            foreach (var h in wave["handlers"]!.AsArray().OfType<JsonObject>())
            {
                if (!string.Equals(h["schema"]?.GetValue<string>(), "wave1_action_golden.v1", StringComparison.Ordinal))
                    continue;

                var handlerName = h["name"]!.GetValue<string>();
                var rel = h["fixture"]!.GetValue<string>();
                var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                var fixture = JsonNode.Parse(File.ReadAllText(fullPath))!.AsObject();

                Assert.Equal("wave1_action_golden.v1", fixture["schema"]!.GetValue<string>());
                Assert.Equal(handlerName, fixture["handler_name"]!.GetValue<string>());

                foreach (var testCase in fixture["cases"]!.AsArray().OfType<JsonObject>())
                {
                    var caseId = testCase["id"]!.GetValue<string>();
                    RunActionCase($"wave1/{handlerName}/{caseId}", handlerName, testCase);
                    totalCases++;
                }
            }
        }

        Assert.True(totalCases >= 18, $"Expected at least 18 Wave 1 golden action cases, ran {totalCases}.");
        return Task.CompletedTask;
    }

    public static Task TestWave2ActionGoldenFixturesAsync()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "tests", "golden", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        var totalCases = 0;
        foreach (var wave in manifest["waves"]!.AsArray().OfType<JsonObject>())
        {
            if (!string.Equals(wave["status"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                continue;

            foreach (var h in wave["handlers"]!.AsArray().OfType<JsonObject>())
            {
                if (!string.Equals(h["schema"]?.GetValue<string>(), "wave2_action_golden.v1", StringComparison.Ordinal))
                    continue;

                var handlerName = h["name"]!.GetValue<string>();
                var rel = h["fixture"]!.GetValue<string>();
                var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                var fixture = JsonNode.Parse(File.ReadAllText(fullPath))!.AsObject();

                Assert.Equal("wave2_action_golden.v1", fixture["schema"]!.GetValue<string>());
                Assert.Equal(handlerName, fixture["handler_name"]!.GetValue<string>());

                foreach (var testCase in fixture["cases"]!.AsArray().OfType<JsonObject>())
                {
                    var caseId = testCase["id"]!.GetValue<string>();
                    RunWave2ActionCase($"wave2/{handlerName}/{caseId}", handlerName, testCase);
                    totalCases++;
                }
            }
        }

        Assert.True(totalCases >= 10, $"Expected at least 10 Wave 2A golden action cases, ran {totalCases}.");
        return Task.CompletedTask;
    }

    public static Task TestWave2BRecognizerGoldenFixturesAsync()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "tests", "golden", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        var totalCases = 0;
        foreach (var wave in manifest["waves"]!.AsArray().OfType<JsonObject>())
        {
            if (!string.Equals(wave["status"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                continue;

            foreach (var h in wave["handlers"]!.AsArray().OfType<JsonObject>())
            {
                if (!string.Equals(h["schema"]?.GetValue<string>(), "wave2b_recognizer_golden.v1", StringComparison.Ordinal))
                    continue;

                var handlerName = h["name"]!.GetValue<string>();
                var rel = h["fixture"]!.GetValue<string>();
                var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                var fixture = JsonNode.Parse(File.ReadAllText(fullPath))!.AsObject();

                Assert.Equal("wave2b_recognizer_golden.v1", fixture["schema"]!.GetValue<string>());
                Assert.Equal(handlerName, fixture["handler_name"]!.GetValue<string>());

                foreach (var testCase in fixture["cases"]!.AsArray().OfType<JsonObject>())
                {
                    var caseId = testCase["id"]!.GetValue<string>();
                    RunWave2BRecognizerCase($"wave2b/{handlerName}/{caseId}", handlerName, testCase);
                    totalCases++;
                }
            }
        }

        Assert.True(totalCases >= 8, $"Expected at least 8 Wave 2B golden recognizer cases, ran {totalCases}.");
        return Task.CompletedTask;
    }

    public static Task TestWave3ActionGoldenFixturesAsync()
    {
        var repoRoot = FindRepoRoot();
        var manifestPath = Path.Combine(repoRoot, "tests", "golden", "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();

        var totalCases = 0;
        foreach (var wave in manifest["waves"]!.AsArray().OfType<JsonObject>())
        {
            if (!string.Equals(wave["status"]?.GetValue<string>(), "active", StringComparison.Ordinal))
                continue;

            foreach (var h in wave["handlers"]!.AsArray().OfType<JsonObject>())
            {
                if (!string.Equals(h["schema"]?.GetValue<string>(), "wave3_action_golden.v1", StringComparison.Ordinal))
                    continue;

                var handlerName = h["name"]!.GetValue<string>();
                var rel = h["fixture"]!.GetValue<string>();
                var fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                var fixture = JsonNode.Parse(File.ReadAllText(fullPath))!.AsObject();

                Assert.Equal("wave3_action_golden.v1", fixture["schema"]!.GetValue<string>());
                Assert.Equal(handlerName, fixture["handler_name"]!.GetValue<string>());

                foreach (var testCase in fixture["cases"]!.AsArray().OfType<JsonObject>())
                {
                    var caseId = testCase["id"]!.GetValue<string>();
                    RunWave3ActionCase($"wave3/{handlerName}/{caseId}", handlerName, testCase);
                    totalCases++;
                }
            }
        }

        Assert.True(totalCases >= 12, $"Expected at least 12 Wave 3 golden action cases, ran {totalCases}.");
        return Task.CompletedTask;
    }

    private static void RunWave3ActionCase(string prefix, string handlerName, JsonObject testCase)
    {
        using var tmp = new TempDir();
        SeedInitialState(tmp.Root, testCase["initial_state"] as JsonObject);

        if (testCase["combat_configs"] is JsonObject cfgMap)
        {
            var acDir = Path.Combine(tmp.Root, "data", "auto_combat");
            Directory.CreateDirectory(acDir);
            foreach (var (relName, cfgNode) in cfgMap)
            {
                if (cfgNode is null) continue;
                var fullCfg = Path.Combine(acDir, relName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullCfg)!);
                File.WriteAllText(fullCfg, cfgNode.ToJsonString());
            }
        }

        var now = ParseTimestamp(testCase["timestamp_utc"]?.GetValue<string>());
        BudgetV1Document? budget = null;
        if (testCase["budget"] is JsonObject bObj)
        {
            budget = new BudgetV1Document(
                Schema: "budget.v1",
                IntentId: $"wave3-{prefix}",
                ContentDigest: "golden-digest",
                AllowPremium: bObj["allow_premium"]?.GetValue<bool>() ?? false,
                MaxSpentAp: bObj["max_spent_ap"] is JsonValue msa && msa.TryGetValue<int>(out var msaVal) ? msaVal : null,
                MaxRuns: bObj["max_runs"] is JsonValue mr && mr.TryGetValue<int>(out var mrVal) ? mrVal : null,
                MaxMiniPotions: bObj["max_mini_potions"]?.GetValue<int>() ?? 0,
                MaxHalfPotions: bObj["max_half_potions"]?.GetValue<int>() ?? 0,
                MaxFullPotions: bObj["max_full_potions"]?.GetValue<int>() ?? 0,
                StrictMode: true,
                CloseController: false,
                GeneratedAtUtc: now);
        }

        var sessions = new NativeSessionStore();
        var sessionKey = testCase["session_key"]?.GetValue<string>() ?? $"wave3-{prefix}";
        var sessionFile = Path.Combine(tmp.Root, "wave3.session.json");
        sessions.BeginRun(sessionKey, sessionFile, budget);

        var store = new AtomicStateStore(tmp.Root);
        var logs = new List<string>();
        var guard = new NativeTimeoutGuard(() => now);

        if (testCase["initial_session"] is JsonObject initSess)
            sessions.Update(sessionKey, s => ApplySessionOverrides(s, initSess));

        var ctx = new ScriptedWave2ActionContext { SessionKey = sessionKey };
        var advanceClockOnSleep = testCase["advance_clock_on_sleep"]?.GetValue<bool>() ?? false;
        Func<DateTimeOffset> wave3Clock = () =>
            advanceClockOnSleep ? now.AddMilliseconds(ctx.Sleeps.Sum()) : now;
        guard = new NativeTimeoutGuard(wave3Clock);

        var avatarIndex = GoldenSyntheticVisionFactory.ResolveAvatarIndex(testCase["avatar_index_preset"]?.GetValue<string>());
        var metadata = ParseWave3Metadata(testCase);

        if (testCase["node_data"] is JsonObject ndObj)
        {
            foreach (var (k, v) in ndObj)
            {
                if (v is null) continue;
                ctx.NodeData[k] = v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
                    ? jv.GetValue<string>()
                    : v.ToJsonString();
            }
        }
        if (testCase["frames"] is JsonArray frameArr)
        {
            foreach (var f in frameArr)
            {
                if (f is JsonValue fv && fv.GetValueKind() == JsonValueKind.String)
                    ctx.Frames.Add(GoldenSyntheticVisionFactory.CreateFrame(fv.GetValue<string>()));
            }
        }
        if (testCase["recognition_responses"] is JsonArray recoArr)
        {
            foreach (var r in recoArr.OfType<JsonObject>())
            {
                var entry = r["entry"]!.GetValue<string>();
                int? roiX = r["roi_x"] is JsonValue rxv && rxv.TryGetValue<int>(out var rx) ? rx : null;
                var hit = r["hit"]?.GetValue<bool>() ?? false;
                MaaRect? box = ParseRectOrNull(r["box"] as JsonArray);
                var filtered = ParseOcrItems(r["results"] as JsonArray);
                var all = ParseOcrItems(r["all_results"] as JsonArray);
                var sticky = r["sticky"]?.GetValue<bool>() ?? false;
                ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(entry, roiX, hit, box, filtered, all, sticky));
            }
        }

        IMaaCustomAction action = handlerName switch
        {
            CombatDrinkAction.HandlerName => new CombatDrinkAction(sessions, tinyOcr: null, guard, wave3Clock, msg => logs.Add(msg)),
            AutoCombatAction.HandlerName => new AutoCombatAction(tmp.Root, sessions, store, tinyOcr: null, guard, wave3Clock, msg => logs.Add(msg)),
            FormationAction.HandlerName => new FormationAction(tmp.Root, sessions, tinyOcr: null, guard, avatarIndexProvider: () => avatarIndex, metadataProvider: () => metadata, log: msg => logs.Add(msg)),
            SelectSupportAction.HandlerName => new SelectSupportAction(tmp.Root, sessions, tinyOcr: null, guard, avatarIndexProvider: () => avatarIndex, metadataProvider: () => metadata, clock: wave3Clock, randomInt: (min, max) => (min + max) / 2, replayDumpPathOverride: "", log: msg => logs.Add(msg)),
            _ => throw new InvalidOperationException($"Unsupported Wave 3 action: '{handlerName}'.")
        };

        foreach (var step in testCase["steps"]!.AsArray().OfType<JsonObject>())
        {
            ctx.IsStopping = step["is_stopping"]?.GetValue<bool>() ?? false;
            var ret = action.Run(ctx, BuildActionParam(step, handlerName));
            Assert.Equal(step["expected_return"]!.GetValue<bool>(), ret, $"{prefix}: return mismatch.");
        }

        if (testCase["expected"] is JsonObject expected)
        {
            var finalSession = sessions.GetSnapshot(sessionKey);
            if (expected["session"] is JsonObject expSess)
            {
                foreach (var (k, v) in expSess)
                {
                    switch (k)
                    {
                        case "auto_combat_mode": Assert.Equal(v!.GetValue<bool>(), finalSession.AutoCombatMode, $"{prefix}: session.auto_combat_mode"); break;
                        case "completed_runs": Assert.Equal(v!.GetValue<int>(), finalSession.CompletedRuns, $"{prefix}: session.completed_runs"); break;
                        case "consumed_ap": Assert.Equal(v!.GetValue<int>(), finalSession.ConsumedAp, $"{prefix}: session.consumed_ap"); break;
                        case "remaining_ap": Assert.Equal(v!.GetValue<int>(), finalSession.RemainingAp ?? -1, $"{prefix}: session.remaining_ap"); break;
                        case "ap_upper_limit": Assert.Equal(v!.GetValue<int>(), finalSession.ApUpperLimit, $"{prefix}: session.ap_upper_limit"); break;
                        case "last_loot_summary": Assert.Equal(v!.GetValue<string>(), finalSession.LastLootSummary, $"{prefix}: session.last_loot_summary"); break;
                        case "last_loot_run_index": Assert.Equal(v!.GetValue<int>(), finalSession.LastLootRunIndex, $"{prefix}: session.last_loot_run_index"); break;
                        case "drink_times":
                            foreach (var (dk, dv) in v!.AsObject())
                            {
                                var actualCount = finalSession.DrinkTimes.TryGetValue(dk, out var cnt) ? cnt : 0;
                                Assert.Equal(dv!.GetValue<int>(), actualCount, $"{prefix}: session.drink_times[{dk}]");
                            }
                            break;
                    }
                }
            }

            if (expected["clicked_boxes"] is JsonArray expClicks)
            {
                Assert.Equal(expClicks.Count, ctx.ClickedBoxes.Count, $"{prefix}: clicked_boxes.Count");
                for (var idx = 0; idx < expClicks.Count; idx++)
                {
                    var expRect = ParseRectOrNull(expClicks[idx] as JsonArray)!.Value;
                    Assert.Equal(expRect, ctx.ClickedBoxes[idx], $"{prefix}: clicked_boxes[{idx}]");
                }
            }

            if (expected["clicked_points_in_boxes"] is JsonArray expPtBoxes)
            {
                Assert.Equal(expPtBoxes.Count, ctx.ClickedPoints.Count, $"{prefix}: clicked_points.Count");
                for (var idx = 0; idx < expPtBoxes.Count; idx++)
                {
                    var expRect = ParseRectOrNull(expPtBoxes[idx] as JsonArray)!.Value;
                    var (px, py) = ctx.ClickedPoints[idx];
                    Assert.True(
                        px >= expRect.X && px <= expRect.X + expRect.Width &&
                        py >= expRect.Y && py <= expRect.Y + expRect.Height,
                        $"{prefix}: clicked point ({px},{py}) outside expected box [{expRect.X},{expRect.Y},{expRect.Width},{expRect.Height}].");
                }
            }

            if (expected["executed_tasks"] is JsonArray expTasks)
                AssertStringListEqual(ReadStringArray(expTasks), ctx.ExecutedTasks, $"{prefix}: executed_tasks");

            if (expected["executed_actions"] is JsonArray expActions)
                AssertStringListEqual(ReadStringArray(expActions), ctx.ExecutedActions, $"{prefix}: executed_actions");

            if (expected["log_contains"] is JsonArray expLogs)
            {
                foreach (var needle in ReadStringArray(expLogs))
                    Assert.True(logs.Any(l => l.Contains(needle, StringComparison.Ordinal)),
                        $"{prefix}: callback logs missing '{needle}'.");
                foreach (var line in logs)
                    Assert.False(line.Contains('\u00b7'), $"{prefix}: emitted log must not contain middle dot.");
            }
        }

        sessions.EndRun(sessionKey);
    }

    private static TraverseMetadataCatalog ParseWave3Metadata(JsonObject testCase)
    {
        var arEntriesObj = testCase["ar_entries"] as JsonObject;
        var charEntriesObj = testCase["character_entries"] as JsonObject;
        if ((arEntriesObj is null || arEntriesObj.Count == 0) &&
            (charEntriesObj is null || charEntriesObj.Count == 0))
        {
            return TraverseMetadataCatalog.Empty;
        }

        var arMap = new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal);
        var arLegacy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (arEntriesObj is not null)
        {
            foreach (var (arKey, arNode) in arEntriesObj)
            {
                if (arNode is not JsonObject arObj)
                    continue;
                var arPath = arObj["path"]?.GetValue<string>() ?? "";
                var arRarity = arObj["rarity"]?.GetValue<int>() ?? 0;
                var effects = arObj["effects"] is JsonArray effArr
                    ? effArr.Select(e => e?.GetValue<string>() ?? "").Where(e => !string.IsNullOrEmpty(e)).ToArray()
                    : Array.Empty<string>();
                arMap[arKey] = new TraverseArEntry(arKey, arPath, effects, arRarity);
                arLegacy[arKey] = arPath;
            }
        }

        var charPaths = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var charEntries = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase);
        if (charEntriesObj is not null)
        {
            foreach (var (charName, variantsNode) in charEntriesObj)
            {
                if (variantsNode is not JsonObject variantsObj)
                    continue;
                var pathInner = new Dictionary<string, string>(StringComparer.Ordinal);
                var entryInner = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var (variantId, vNode) in variantsObj)
                {
                    if (vNode is not JsonObject vObj)
                        continue;
                    var path = vObj["path"]?.GetValue<string>() ?? "";
                    var elem = vObj["element"]?.GetValue<string>()?.ToLowerInvariant() ?? "";
                    var rarity = vObj["rarity"]?.GetValue<int>() ?? 0;
                    var weapon = vObj["weapon"]?.GetValue<string>()?.ToLowerInvariant() ?? "";
                    if (!string.IsNullOrEmpty(path))
                        pathInner[variantId] = path;
                    entryInner[variantId] = new TraverseCharacterEntry(charName, variantId, elem, rarity, weapon, path);
                }
                if (pathInner.Count > 0)
                    charPaths[charName] = pathInner;
                if (entryInner.Count > 0)
                    charEntries[charName] = entryInner;
            }
        }

        return new TraverseMetadataCatalog(
            charPaths,
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            arLegacy,
            arEntries: arMap,
            characterEntries: charEntries.Count > 0 ? charEntries : null);
    }

    private static void RunWave2BRecognizerCase(string prefix, string handlerName, JsonObject testCase)
    {
        var framePreset = testCase["frame"]?.GetValue<string>() ?? "blank_720p";
        var frame = GoldenSyntheticVisionFactory.CreateFrame(framePreset);
        var avatarIndex = GoldenSyntheticVisionFactory.ResolveAvatarIndex(testCase["avatar_index_preset"]?.GetValue<string>());
        var customParam = testCase["custom_recognition_param"]?.GetValue<string>() ?? "";

        var responses = new List<JsonObject>();
        if (testCase["recognition_responses"] is JsonArray recoArr)
            responses.AddRange(recoArr.OfType<JsonObject>());
        var consumed = new bool[responses.Count];

        var ctx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entry, _, overrideJson) =>
            {
                for (var i = 0; i < responses.Count; i++)
                {
                    if (consumed[i])
                        continue;
                    var r = responses[i];
                    if (!string.Equals(r["entry"]?.GetValue<string>(), entry, StringComparison.Ordinal))
                        continue;
                    var tplFilter = r["template"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(tplFilter) && !overrideJson.Contains(tplFilter, StringComparison.Ordinal))
                        continue;

                    consumed[i] = true;
                    var hit = r["hit"]?.GetValue<bool>() ?? false;
                    var box = ParseRectOrNull(r["box"] as JsonArray);
                    var rawDetail = r["raw_detail_json"]?.GetValue<string>();

                    if (string.IsNullOrEmpty(rawDetail) && r["filtered"] is JsonArray fArr)
                    {
                        var detailObj = new JsonObject { ["filtered"] = fArr.DeepClone() };
                        if (box.HasValue)
                            detailObj["best"] = new JsonObject { ["box"] = new JsonArray(box.Value.X, box.Value.Y, box.Value.Width, box.Value.Height) };
                        rawDetail = detailObj.ToJsonString();
                    }

                    var filteredItems = ParseOcrItems(r["filtered_results"] as JsonArray);
                    var allItems = ParseOcrItems(r["all_results"] as JsonArray);
                    if (allItems.Count == 0)
                        allItems = filteredItems;

                    return new MaaRecognitionDetail(1, entry, "Custom", hit, box, rawDetail ?? "{}", filteredItems, allItems);
                }
                return new MaaRecognitionDetail(1, entry, "Custom", false, null, "{}", [], []);
            }
        };

        IMaaCustomRecognizer recognizer;
        if (handlerName == TraverseMatchRecognizer.HandlerName)
        {
            var meta = ParseTraverseMetadata(testCase["metadata"] as JsonObject);
            var tplMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (testCase["templates"] is JsonObject tplObj)
            {
                foreach (var (k, v) in tplObj)
                {
                    if (v is JsonArray arr)
                        tplMap[k.Replace('\\', '/')] = [.. arr.Select(x => x!.GetValue<string>())];
                }
            }

            recognizer = new TraverseMatchRecognizer(
                workspaceRoot: "",
                metadata: meta,
                avatarIndexProvider: () => avatarIndex,
                imageBaseDir: "",
                templateEnumerator: path =>
                {
                    var key = path.Replace('\\', '/');
                    return tplMap.TryGetValue(key, out var list) ? list : [];
                },
                pathExistsOverride: _ => true);
        }
        else if (handlerName == GroupAvatarInfoRecognizer.HandlerName)
        {
            recognizer = new GroupAvatarInfoRecognizer(workspaceRoot: "", avatarIndexProvider: () => avatarIndex);
        }
        else
        {
            throw new InvalidOperationException($"Unsupported Wave 2B recognizer: '{handlerName}'.");
        }

        var actual = recognizer.Analyze(ctx, new MaaRecognitionParam(1, handlerName, handlerName, customParam, frame, default));
        var expected = testCase["expected"]!.AsObject();
        var expectedMatched = expected["matched"]!.GetValue<bool>();
        Assert.Equal(expectedMatched, actual.Matched, $"{prefix}: matched mismatch.");
        if (!expectedMatched)
            return;

        var expectedBox = ParseRectOrNull(expected["box"] as JsonArray)!.Value;
        Assert.Equal(expectedBox, actual.Box, $"{prefix}: box mismatch.");

        var actualDetail = JsonNode.Parse(actual.DetailJson);
        AssertJsonEquivalent(expected["detail"], actualDetail, $"{prefix}: detail");
    }

    private static TraverseMetadataCatalog ParseTraverseMetadata(JsonObject? metaObj)
    {
        if (metaObj is null)
            return TraverseMetadataCatalog.Empty;

        var chars = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        if (metaObj["characters"] is JsonObject cObj)
        {
            foreach (var (name, idNode) in cObj)
            {
                if (idNode is not JsonObject idMap) continue;
                var inner = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (idKey, pathNode) in idMap)
                    inner[idKey] = pathNode!.GetValue<string>();
                chars[name] = inner;
            }
        }

        var lowstar = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        if (metaObj["lowstar"] is JsonObject lObj)
        {
            foreach (var (name, elemNode) in lObj)
            {
                if (elemNode is not JsonObject elemMap) continue;
                var inner = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (elemKey, pathNode) in elemMap)
                    inner[elemKey] = pathNode!.GetValue<string>();
                lowstar[name] = inner;
            }
        }

        var ars = new Dictionary<string, string>(StringComparer.Ordinal);
        if (metaObj["ar"] is JsonObject arObj)
        {
            foreach (var (k, v) in arObj)
                ars[k] = v!.GetValue<string>();
        }

        return new TraverseMetadataCatalog(chars, lowstar, ars);
    }

    private static void AssertJsonEquivalent(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected is null)
        {
            Assert.True(actual is null, $"{path}: expected null, got {actual?.ToJsonString()}.");
            return;
        }
        Assert.NotNull(actual, $"{path}: expected {expected.ToJsonString()}, got null.");

        if (expected is JsonObject expObj)
        {
            Assert.True(actual is JsonObject, $"{path}: expected object, got {actual!.ToJsonString()}.");
            var actObj = (JsonObject)actual!;
            Assert.Equal(expObj.Count, actObj.Count, $"{path}: object key count mismatch (expected {expObj.ToJsonString()}, got {actObj.ToJsonString()}).");
            foreach (var (k, v) in expObj)
            {
                Assert.True(actObj.ContainsKey(k), $"{path}: missing key '{k}'.");
                AssertJsonEquivalent(v, actObj[k], $"{path}.{k}");
            }
            return;
        }

        if (expected is JsonArray expArr)
        {
            Assert.True(actual is JsonArray, $"{path}: expected array, got {actual!.ToJsonString()}.");
            var actArr = (JsonArray)actual!;
            Assert.Equal(expArr.Count, actArr.Count, $"{path}: array length mismatch.");
            for (var i = 0; i < expArr.Count; i++)
                AssertJsonEquivalent(expArr[i], actArr[i], $"{path}[{i}]");
            return;
        }

        Assert.Equal(expected.ToJsonString(), actual!.ToJsonString(), $"{path}: value mismatch.");
    }

    private static void RunWave2ActionCase(string prefix, string handlerName, JsonObject testCase)
    {
        using var tmp = new TempDir();
        SeedInitialState(tmp.Root, testCase["initial_state"] as JsonObject);
        var sessions = new NativeSessionStore();
        var sessionKey = testCase["session_key"]?.GetValue<string>() ?? $"wave2-{prefix}";
        var sessionFile = Path.Combine(tmp.Root, "wave2.session.json");
        sessions.BeginRun(sessionKey, sessionFile);

        var store = new AtomicStateStore(tmp.Root);
        var logs = new List<string>();
        var now = ParseTimestamp(testCase["timestamp_utc"]?.GetValue<string>());
        var guard = new NativeTimeoutGuard(() => now);

        var session = sessions.GetOrCreate(sessionKey);
        if (testCase["initial_session"] is JsonObject initSess)
        {
            ApplySessionOverrides(session, initSess);
            sessions.Save(sessionKey);
        }

        var ctx = new ScriptedWave2ActionContext { SessionKey = sessionKey };
        if (testCase["node_data"] is JsonObject ndObj)
        {
            foreach (var (k, v) in ndObj)
            {
                if (v is null) continue;
                ctx.NodeData[k] = v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
                    ? jv.GetValue<string>()
                    : v.ToJsonString();
            }
        }
        if (testCase["frames"] is JsonArray frameArr)
        {
            foreach (var f in frameArr)
            {
                if (f is JsonValue fv && fv.GetValueKind() == JsonValueKind.String)
                    ctx.Frames.Add(ScriptedWave2ActionContext.CreateFrame(fv.GetValue<string>()));
            }
        }
        if (testCase["recognition_responses"] is JsonArray recoArr)
        {
            foreach (var r in recoArr.OfType<JsonObject>())
            {
                var entry = r["entry"]!.GetValue<string>();
                int? roiX = r["roi_x"] is JsonValue rxv && rxv.TryGetValue<int>(out var rx) ? rx : null;
                var hit = r["hit"]?.GetValue<bool>() ?? false;
                MaaRect? box = ParseRectOrNull(r["box"] as JsonArray);
                var filtered = ParseOcrItems(r["results"] as JsonArray);
                var all = ParseOcrItems(r["all_results"] as JsonArray);
                var sticky = r["sticky"]?.GetValue<bool>() ?? false;
                ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(entry, roiX, hit, box, filtered, all, sticky));
            }
        }

        var action = CreateWave2Action(handlerName, sessions, store, guard, logs, now);
        foreach (var step in testCase["steps"]!.AsArray().OfType<JsonObject>())
        {
            ctx.IsStopping = step["is_stopping"]?.GetValue<bool>() ?? false;
            var ret = action.Run(ctx, BuildActionParam(step, handlerName));
            Assert.Equal(step["expected_return"]!.GetValue<bool>(), ret, $"{prefix}: return mismatch.");
        }

        if (testCase["expected"] is JsonObject expected)
        {
            var finalSession = sessions.GetOrCreate(sessionKey);
            if (expected["session"] is JsonObject expSess)
            {
                foreach (var (k, v) in expSess)
                {
                    switch (k)
                    {
                        case "show_support": Assert.Equal(v!.GetValue<bool>(), finalSession.ShowSupport, $"{prefix}: session.show_support"); break;
                        case "current_lang": Assert.Equal(v!.GetValue<string>(), finalSession.CurrentLang, $"{prefix}: session.current_lang"); break;
                        case "stage_ap_cost": Assert.Equal(v!.GetValue<int>(), finalSession.StageApCost, $"{prefix}: session.stage_ap_cost"); break;
                        case "remaining_ap": Assert.Equal(v!.GetValue<int>(), finalSession.RemainingAp ?? -1, $"{prefix}: session.remaining_ap"); break;
                        case "ap_upper_limit": Assert.Equal(v!.GetValue<int>(), finalSession.ApUpperLimit, $"{prefix}: session.ap_upper_limit"); break;
                    }
                }
            }

            if (expected["clicked_boxes"] is JsonArray expClicks)
            {
                Assert.Equal(expClicks.Count, ctx.ClickedBoxes.Count, $"{prefix}: clicked_boxes.Count");
                for (var idx = 0; idx < expClicks.Count; idx++)
                {
                    var expRect = ParseRectOrNull(expClicks[idx] as JsonArray)!.Value;
                    Assert.Equal(expRect, ctx.ClickedBoxes[idx], $"{prefix}: clicked_boxes[{idx}]");
                }
            }

            if (expected["clicked_points_in_boxes"] is JsonArray expPtBoxes)
            {
                Assert.Equal(expPtBoxes.Count, ctx.ClickedPoints.Count, $"{prefix}: clicked_points.Count");
                for (var idx = 0; idx < expPtBoxes.Count; idx++)
                {
                    var expRect = ParseRectOrNull(expPtBoxes[idx] as JsonArray)!.Value;
                    var (px, py) = ctx.ClickedPoints[idx];
                    Assert.True(
                        px >= expRect.X && px <= expRect.X + expRect.Width &&
                        py >= expRect.Y && py <= expRect.Y + expRect.Height,
                        $"{prefix}: clicked point ({px},{py}) outside expected box [{expRect.X},{expRect.Y},{expRect.Width},{expRect.Height}].");
                }
            }

            if (expected["weekly_missions"] is JsonObject expMissions)
            {
                var actualMissions = store.ReadAppStateObject("weekly_missions");
                Assert.NotNull(actualMissions, $"{prefix}: expected weekly_missions in data/state.json.");
                foreach (var (mTitle, mVal) in expMissions)
                {
                    var expEntry = mVal!.AsObject();
                    var actEntry = actualMissions![mTitle]?.AsObject();
                    Assert.NotNull(actEntry, $"{prefix}: missing weekly mission '{mTitle}'.");
                    Assert.Equal(expEntry["current"]!.GetValue<int>(), actEntry!["current"]!.GetValue<int>(), $"{prefix}: mission '{mTitle}'.current");
                    Assert.Equal(expEntry["target"]!.GetValue<int>(), actEntry["target"]!.GetValue<int>(), $"{prefix}: mission '{mTitle}'.target");
                    Assert.Equal(expEntry["completed"]!.GetValue<bool>(), actEntry["completed"]!.GetValue<bool>(), $"{prefix}: mission '{mTitle}'.completed");
                }
            }
        }

        sessions.EndRun(sessionKey);
    }

    private static IMaaCustomAction CreateWave2Action(
        string handlerName,
        NativeSessionStore sessions,
        AtomicStateStore store,
        NativeTimeoutGuard guard,
        List<string> logs,
        DateTimeOffset now) => handlerName switch
    {
        GoBackAction.HandlerName => new GoBackAction(guard, msg => logs.Add(msg)),
        WeeklyMissionAction.HandlerName => new WeeklyMissionAction(sessions, store, guard, msg => logs.Add(msg)),
        TeamSelectAction.HandlerName => new TeamSelectAction(guard, msg => logs.Add(msg)),
        CloseTeamSelectAction.HandlerName => new CloseTeamSelectAction(guard),
        QuestSelectAction.HandlerName => new QuestSelectAction(sessions, store, null, guard, () => now, msg => logs.Add(msg)),
        _ => throw new InvalidOperationException($"Unsupported Wave 2 action: '{handlerName}'.")
    };

    private static MaaRect? ParseRectOrNull(JsonArray? arr)
    {
        if (arr is null || arr.Count < 4)
            return null;
        return new MaaRect(
            arr[0]!.GetValue<int>(),
            arr[1]!.GetValue<int>(),
            arr[2]!.GetValue<int>(),
            arr[3]!.GetValue<int>());
    }

    private static List<MaaOcrItem> ParseOcrItems(JsonArray? arr)
    {
        var list = new List<MaaOcrItem>();
        if (arr is null)
            return list;
        foreach (var item in arr.OfType<JsonObject>())
        {
            var text = item["text"]?.GetValue<string>() ?? "";
            var box = ParseRectOrNull(item["box"] as JsonArray) ?? default;
            var score = item["score"]?.GetValue<double>() ?? 0.95;
            list.Add(new MaaOcrItem(text, box, score));
        }
        return list;
    }

    private static void RunScoringOrFilteringEpisode(string id, JsonObject ep, JsonObject defaultArData, double tol)
    {
        var arData = ep["ar_data"] as JsonObject ?? defaultArData;
        var filterExpr = ep["filter_expression"]?.GetValue<string>() ?? "";
        var scoreExpr = ep["score_expression"]?.GetValue<string>() ?? "";
        var candidates = ep["candidates"]!.AsArray().OfType<JsonObject>().ToList();
        var expected = ep["expected"]!.AsObject();

        var expectFilterValid = expected["filter_valid"]?.GetValue<bool>() ?? true;
        var expectScoreValid = expected["score_valid"]?.GetValue<bool>() ?? true;

        var compiledFilter = SupportRuleVm.CompileFilterExpression(filterExpr);
        Assert.Equal(expectFilterValid, compiledFilter.IsValid, $"Episode '{id}': filter compile validity mismatch.");
        if (!expectFilterValid)
            return;

        var matched = new List<JsonObject>();
        foreach (var candObj in candidates)
        {
            var cand = Program.BuildCandidate(candObj, arData);
            if (compiledFilter.Program!.Evaluate(cand))
                matched.Add(candObj);
        }

        var expectedMatchedIds = ReadStringArray(expected["matched_candidate_ids"]!.AsArray());
        var actualMatchedIds = matched.Select(c => c["id"]!.GetValue<string>()).ToList();
        AssertStringListEqual(expectedMatchedIds, actualMatchedIds, $"Episode '{id}': matched_candidate_ids mismatch.");

        var compiledScore = SupportRuleVm.CompileScoreFormula(scoreExpr);
        if (!expectScoreValid)
        {
            if (compiledScore.IsValid)
            {
                foreach (var candObj in matched)
                {
                    var evalErr = compiledScore.Program!.Evaluate(Program.BuildStats(candObj));
                    Assert.False(evalErr.Ok, $"Episode '{id}': expected score failure but succeeded.");
                }
            }
            return;
        }

        Assert.True(compiledScore.IsValid, $"Episode '{id}': score formula failed compile: {compiledScore.Error}");
        var scored = new List<(int Index, string Id, double Score)>();
        for (var i = 0; i < matched.Count; i++)
        {
            var candObj = matched[i];
            var eval = compiledScore.Program!.Evaluate(Program.BuildStats(candObj));
            Assert.True(eval.Ok, $"Episode '{id}': score eval failed: {eval.Error}");
            scored.Add((i, candObj["id"]!.GetValue<string>(), eval.Score));
        }

        scored.Sort((a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var expectedRankedIds = ReadStringArray(expected["ranked_candidate_ids"]!.AsArray());
        var actualRankedIds = scored.Select(s => s.Id).ToList();
        AssertStringListEqual(expectedRankedIds, actualRankedIds, $"Episode '{id}': ranked_candidate_ids mismatch.");

        var expectedSelected = expected["selected_candidate_id"]?.GetValue<string>();
        var actualSelected = actualRankedIds.Count > 0 ? actualRankedIds[0] : null;
        Assert.Equal(expectedSelected, actualSelected, $"Episode '{id}': selected_candidate_id mismatch.");

        if (expected["scores"] is JsonObject expScores)
        {
            var actualScoreMap = scored.ToDictionary(s => s.Id, s => s.Score, StringComparer.Ordinal);
            foreach (var (cid, scoreNode) in expScores)
            {
                var expVal = scoreNode!.GetValue<double>();
                Assert.True(actualScoreMap.TryGetValue(cid, out var actVal), $"Episode '{id}': missing score for '{cid}'.");
                Assert.Close(expVal, actVal, tol, $"Episode '{id}': score mismatch for '{cid}'.");
            }
        }
    }

    private static void RunOcrFallbackEpisode(string id, JsonObject ep)
    {
        using var tmp = new TempDir();
        SeedInitialState(tmp.Root, ep["initial_state"] as JsonObject);
        var now = ParseTimestamp(ep["timestamp_utc"]?.GetValue<string>());

        var tinyCfg = ep["tiny_ocr"]!.AsObject();
        var (tinyMock, frame) = BuildTinyOcrAndFrame(tinyCfg);
        var store = new AtomicStateStore(tmp.Root);
        var action = new ResourceRecordAction(store, tinyMock, clock: () => now);

        var ctx = new FakeActionContext { CachedFrame = frame };
        var step = ep["step"]!.AsObject();
        var param = BuildActionParam(step, "ResourceRecord");
        var actualRet = action.Run(ctx, param);

        var expected = ep["expected"]!.AsObject();
        Assert.Equal(expected["return_value"]!.GetValue<bool>(), actualRet, $"Episode '{id}': return_value mismatch.");
        Assert.Equal(expected["tiny_ocr_called"]!.GetValue<bool>(), tinyMock.CallCount > 0, $"Episode '{id}': tiny_ocr_called mismatch.");

        VerifyExpectedResourcesAndPreservedKeys($"Episode '{id}'", tmp.Root, now, expected);
    }

    private static void RunActionTraceEpisode(string id, JsonObject ep)
    {
        using var tmp = new TempDir();
        SeedInitialState(tmp.Root, ep["initial_state"] as JsonObject);
        var sessions = new NativeSessionStore();
        var store = new AtomicStateStore(tmp.Root);
        var logs = new List<string>();
        var now = ParseTimestamp(ep["timestamp_utc"]?.GetValue<string>());
        var guard = new NativeTimeoutGuard(() => now);

        var sessionKey = ep["session_key"]?.GetValue<string>() ?? $"trace-{id}";
        var session = sessions.GetOrCreate(sessionKey);
        if (ep["initial_session"] is JsonObject initSess)
            ApplySessionOverrides(session, initSess);

        var ctx = new FakeActionContext { SessionKey = sessionKey };
        PopulateNodeData(ctx, ep["node_data"] as JsonObject);

        var steps = ep["steps"]!.AsArray().OfType<JsonObject>().ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step["session_overrides"] is JsonObject stepOv)
                ApplySessionOverrides(session, stepOv);
            ctx.IsStopping = step["is_stopping"]?.GetValue<bool>() ?? false;
            ctx.ThrowOnRunTask = step["throw_on_run_task"]?.GetValue<bool>() ?? false;

            var actionName = step["action"]!.GetValue<string>();
            var tinyCfg = step["tiny_ocr"] as JsonObject;
            var (tinyMock, frame) = BuildTinyOcrAndFrame(tinyCfg);
            if (frame is not null)
                ctx.CachedFrame = frame;

            var action = CreateAction(actionName, sessions, store, guard, tinyMock, logs, now);
            var ret = action.Run(ctx, BuildActionParam(step, actionName));
            Assert.Equal(step["expected_return"]!.GetValue<bool>(), ret,
                $"Episode '{id}' step[{i}] ({actionName}) return mismatch.");
        }

        VerifyExpectedOutcomes($"Episode '{id}'", tmp.Root, now, session, ctx, logs, ep["expected_final"]!.AsObject());
    }

    private static void RunActionCase(string prefix, string handlerName, JsonObject testCase)
    {
        using var tmp = new TempDir();
        SeedInitialState(tmp.Root, testCase["initial_state"] as JsonObject);
        var sessions = new NativeSessionStore();
        var store = new AtomicStateStore(tmp.Root);
        var logs = new List<string>();
        var now = ParseTimestamp(testCase["timestamp_utc"]?.GetValue<string>());
        var guard = new NativeTimeoutGuard(() => now);

        var sessionKey = testCase["session_key"]?.GetValue<string>() ?? $"case-{prefix}";
        var session = sessions.GetOrCreate(sessionKey);
        if (testCase["initial_session"] is JsonObject initSess)
            ApplySessionOverrides(session, initSess);

        var ctx = new FakeActionContext { SessionKey = sessionKey };
        PopulateNodeData(ctx, testCase["node_data"] as JsonObject);

        var caseTinyCfg = testCase["tiny_ocr"] as JsonObject;
        var steps = testCase["steps"]!.AsArray().OfType<JsonObject>().ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step["session_overrides"] is JsonObject stepOv)
                ApplySessionOverrides(session, stepOv);
            ctx.IsStopping = step["is_stopping"]?.GetValue<bool>() ?? false;
            ctx.ThrowOnRunTask = step["throw_on_run_task"]?.GetValue<bool>() ?? false;

            var tinyCfg = step["tiny_ocr"] as JsonObject ?? caseTinyCfg;
            var (tinyMock, frame) = BuildTinyOcrAndFrame(tinyCfg);
            ctx.CachedFrame = frame;

            var action = CreateAction(handlerName, sessions, store, guard, tinyMock, logs, now);
            var ret = action.Run(ctx, BuildActionParam(step, handlerName));
            Assert.Equal(step["expected_return"]!.GetValue<bool>(), ret,
                $"{prefix} step[{i}] return mismatch.");
        }

        if (testCase["expected"] is JsonObject expected)
            VerifyExpectedOutcomes(prefix, tmp.Root, now, session, ctx, logs, expected);
    }

    private static IMaaCustomAction CreateAction(
        string handlerName,
        NativeSessionStore sessions,
        AtomicStateStore store,
        NativeTimeoutGuard guard,
        ITinyOcrEngine? tinyOcr,
        List<string> logs,
        DateTimeOffset now) => handlerName switch
    {
        CounterAction.HandlerName => new CounterAction(sessions),
        DebugAction.HandlerName => new DebugAction(store, msg => logs.Add(msg)),
        DungeonFailAction.HandlerName => new DungeonFailAction(),
        InfoShareAction.HandlerName => new InfoShareAction(sessions),
        MissionLogicAction.HandlerName => new MissionLogicAction(sessions, guard),
        ResourceRecordAction.HandlerName => new ResourceRecordAction(store, tinyOcr, guard, () => now),
        _ => throw new InvalidOperationException($"Unsupported Wave 1 action: '{handlerName}'.")
    };

    private static (FakeTinyOcrEngine Mock, MaaBgrFrame? Frame) BuildTinyOcrAndFrame(JsonObject? tinyCfg)
    {
        if (tinyCfg is null)
            return (new FakeTinyOcrEngine(false, []), null);

        var available = tinyCfg["available"]?.GetValue<bool>() ?? false;
        var frameValid = tinyCfg["frame_valid_720p"]?.GetValue<bool>() ?? true;
        var items = new List<TinyOcrItemResult>();
        if (tinyCfg["batch_results"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var text = item["text"]?.GetValue<string>() ?? "";
                var conf = (float)(item["confidence"]?.GetValue<double>() ?? 0.0);
                items.Add(new TinyOcrItemResult(text, conf));
            }
        }
        var frame = frameValid ? new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3) : null;
        return (new FakeTinyOcrEngine(available, items), frame);
    }

    private static MaaActionParam BuildActionParam(JsonObject step, string actionName)
    {
        var nodeName = step["node_name"]?.GetValue<string>() ?? "";
        var customParam = step["custom_action_param"]?.GetValue<string>() ?? "";
        MaaRecognitionDetail? recoDetail = null;
        if (step["recognition_detail"] is JsonObject recoObj)
        {
            var algo = recoObj["algorithm"]?.GetValue<string>() ?? "OCR";
            var rawJson = recoObj["raw_detail_json"]?.GetValue<string>() ?? "{}";
            var filtered = new List<MaaOcrItem>();
            if (recoObj["filtered_results"] is JsonArray fArr)
            {
                foreach (var f in fArr.OfType<JsonObject>())
                {
                    var text = f["text"]?.GetValue<string>() ?? "";
                    var score = f["score"]?.GetValue<double>() ?? 0.9;
                    filtered.Add(new MaaOcrItem(text, default, score));
                }
            }
            recoDetail = new MaaRecognitionDetail(1, nodeName, algo, true, default, rawJson, filtered, filtered);
        }
        return new MaaActionParam(1, nodeName, actionName, customParam, recoDetail is not null ? 1 : 0, default, recoDetail);
    }

    private static void SeedInitialState(string workspaceRoot, JsonObject? initialState)
    {
        if (initialState is null || initialState.Count == 0)
            return;
        var statePath = Path.Combine(workspaceRoot, "data", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath, initialState.ToJsonString());
    }

    private static void PopulateNodeData(FakeActionContext ctx, JsonObject? nodeData)
    {
        if (nodeData is null)
            return;
        foreach (var (k, v) in nodeData)
        {
            if (v is null) continue;
            ctx.NodeData[k] = v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
                ? jv.GetValue<string>()
                : v.ToJsonString();
        }
    }

    private static void ApplySessionOverrides(NativeSessionState s, JsonObject obj)
    {
        foreach (var (k, v) in obj)
        {
            if (v is null) continue;
            switch (k)
            {
                case "is_first_run": s.IsFirstRun = v.GetValue<bool>(); break;
                case "combat_set": s.CombatSet = v.GetValue<bool>(); break;
                case "select_support_fast": s.SelectSupportFast = v.GetValue<bool>(); break;
                case "auto_combat_mode": s.AutoCombatMode = v.GetValue<bool>(); break;
                case "show_support": s.ShowSupport = v.GetValue<bool>(); break;
                case "current_lang": s.CurrentLang = v.GetValue<string>(); break;
                case "current_quest_name": s.CurrentQuestName = v.GetValue<string>(); break;
                case "last_loot_summary": s.LastLootSummary = v.GetValue<string>(); break;
                case "challenge_goal_mode": s.ChallengeGoalMode = v.GetValue<string>(); break;
                case "counter": s.Counter = v.GetValue<int>(); break;
                case "completed_runs": s.CompletedRuns = v.GetValue<int>(); break;
                case "stage_ap_cost": s.StageApCost = v.GetValue<int>(); break;
                case "consumed_ap": s.ConsumedAp = v.GetValue<int>(); break;
                case "remaining_ap": s.RemainingAp = v.GetValue<int>(); break;
                case "ap_upper_limit": s.ApUpperLimit = v.GetValue<int>(); break;
                case "last_loot_run_index": s.LastLootRunIndex = v.GetValue<int>(); break;
                case "challenge_goal_value": s.ChallengeGoalValue = v.GetValue<int>(); break;
                case "leader_pos":
                    s.LeaderPos = v.AsArray().Select(n => n!.GetValue<int>()).ToList();
                    break;
                case "drink_times":
                    s.DrinkTimes = v.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<int>(), StringComparer.Ordinal);
                    break;
            }
        }
    }

    private static void VerifyExpectedOutcomes(
        string prefix,
        string workspaceRoot,
        DateTimeOffset now,
        NativeSessionState session,
        FakeActionContext ctx,
        List<string> logs,
        JsonObject expected)
    {
        if (expected["session"] is JsonObject expSess)
        {
            foreach (var (k, v) in expSess)
            {
                switch (k)
                {
                    case "is_first_run": Assert.Equal(v!.GetValue<bool>(), session.IsFirstRun, $"{prefix}: session.is_first_run"); break;
                    case "combat_set": Assert.Equal(v!.GetValue<bool>(), session.CombatSet, $"{prefix}: session.combat_set"); break;
                    case "select_support_fast": Assert.Equal(v!.GetValue<bool>(), session.SelectSupportFast, $"{prefix}: session.select_support_fast"); break;
                    case "auto_combat_mode": Assert.Equal(v!.GetValue<bool>(), session.AutoCombatMode, $"{prefix}: session.auto_combat_mode"); break;
                    case "show_support": Assert.Equal(v!.GetValue<bool>(), session.ShowSupport, $"{prefix}: session.show_support"); break;
                    case "current_lang": Assert.Equal(v!.GetValue<string>(), session.CurrentLang, $"{prefix}: session.current_lang"); break;
                    case "current_quest_name": Assert.Equal(v!.GetValue<string>(), session.CurrentQuestName, $"{prefix}: session.current_quest_name"); break;
                    case "counter": Assert.Equal(v!.GetValue<int>(), session.Counter, $"{prefix}: session.counter"); break;
                    case "completed_runs": Assert.Equal(v!.GetValue<int>(), session.CompletedRuns, $"{prefix}: session.completed_runs"); break;
                    case "stage_ap_cost": Assert.Equal(v!.GetValue<int>(), session.StageApCost, $"{prefix}: session.stage_ap_cost"); break;
                    case "consumed_ap": Assert.Equal(v!.GetValue<int>(), session.ConsumedAp, $"{prefix}: session.consumed_ap"); break;
                    case "leader_pos":
                        var expPos = v!.AsArray().Select(n => n!.GetValue<int>()).ToList();
                        Assert.Equal(expPos.Count, session.LeaderPos.Count, $"{prefix}: session.leader_pos.Count");
                        for (var i = 0; i < expPos.Count; i++)
                            Assert.Equal(expPos[i], session.LeaderPos[i], $"{prefix}: session.leader_pos[{i}]");
                        break;
                    case "drink_times":
                        foreach (var (dk, dv) in v!.AsObject())
                            Assert.Equal(dv!.GetValue<int>(), session.DrinkTimes[dk], $"{prefix}: session.drink_times[{dk}]");
                        break;
                }
            }
        }

        if (expected["run_tasks"] is JsonArray expTasks)
            AssertStringListEqual(ReadStringArray(expTasks), ctx.RunTasks, $"{prefix}: run_tasks");

        if (expected["touch_trace"] is JsonArray expTouch)
            AssertStringListEqual(ReadStringArray(expTouch), ctx.TouchTrace, $"{prefix}: touch_trace");

        if (expected["sleeps"] is JsonArray expSleeps)
        {
            var expectedSleeps = expSleeps.Select(n => n!.GetValue<int>()).ToList();
            Assert.Equal(expectedSleeps.Count, ctx.Sleeps.Count, $"{prefix}: sleeps.Count");
            for (var i = 0; i < expectedSleeps.Count; i++)
                Assert.Equal(expectedSleeps[i], ctx.Sleeps[i], $"{prefix}: sleeps[{i}]");
        }

        if (expected["ocr_debug_log_contains"] is JsonArray expOcrLog)
        {
            var logFile = Path.Combine(workspaceRoot, "debug", "ocr_detail.log");
            Assert.True(File.Exists(logFile), $"{prefix}: expected debug/ocr_detail.log to exist.");
            var content = File.ReadAllText(logFile);
            foreach (var needle in ReadStringArray(expOcrLog))
                Assert.Contains(needle, content, $"{prefix}: ocr_detail.log missing '{needle}'.");
        }

        if (expected["log_contains"] is JsonArray expLogs)
        {
            foreach (var needle in ReadStringArray(expLogs))
                Assert.True(logs.Any(l => l.Contains(needle, StringComparison.Ordinal)),
                    $"{prefix}: callback logs missing '{needle}'.");
        }

        if (expected["resources"] is not null || expected["preserved_keys"] is not null)
            VerifyExpectedResourcesAndPreservedKeys(prefix, workspaceRoot, now, expected);
    }

    private static void VerifyExpectedResourcesAndPreservedKeys(
        string prefix,
        string workspaceRoot,
        DateTimeOffset now,
        JsonObject expected)
    {
        var reader = new AppStateReader();
        var snap = reader.ReadAppState(workspaceRoot, nowUtc: now.AddSeconds(5));
        if (expected["resources"] is JsonObject expRes)
        {
            Assert.True(snap.Exists, $"{prefix}: expected data/state.json to exist.");
            if (expRes["Stone"] is JsonValue stVal)
                Assert.Equal(stVal.GetValue<long>(), snap.Stone ?? -1L, $"{prefix}: Stone mismatch.");
            if (expRes["RF"] is JsonValue rfVal)
                Assert.Equal(rfVal.GetValue<long>(), snap.Rf ?? -1L, $"{prefix}: RF mismatch.");
            if (expRes["Coin"] is JsonValue coinVal)
                Assert.Equal(coinVal.GetValue<long>(), snap.Coin ?? -1L, $"{prefix}: Coin mismatch.");
            if (expRes["AP"] is JsonObject apObj)
            {
                Assert.NotNull(snap.Ap, $"{prefix}: AP expected non-null.");
                Assert.Equal(apObj["value"]!.GetValue<int>(), snap.Ap!.Value, $"{prefix}: AP.value mismatch.");
                Assert.Equal(apObj["upper_limit"]!.GetValue<int>(), snap.Ap.UpperLimit, $"{prefix}: AP.upper_limit mismatch.");
            }
            if (expRes["DP"] is JsonObject dpObj)
            {
                Assert.NotNull(snap.Dp, $"{prefix}: DP expected non-null.");
                Assert.Equal(dpObj["value"]!.GetValue<int>(), snap.Dp!.Value, $"{prefix}: DP.value mismatch.");
            }
        }

        if (expected["absent_resources"] is JsonArray absentArr && absentArr.Count > 0)
        {
            var statePath = Path.Combine(workspaceRoot, "data", "state.json");
            var rawObj = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
            var resObj = rawObj["HAA"]?["resources"] as JsonObject;
            if (resObj is not null)
            {
                foreach (var key in ReadStringArray(absentArr))
                    Assert.False(resObj.ContainsKey(key), $"{prefix}: expected resource '{key}' to remain absent under sparse update.");
            }
        }

        if (expected["preserved_keys"] is JsonObject preserved && preserved.Count > 0)
        {
            var statePath = Path.Combine(workspaceRoot, "data", "state.json");
            var rawObj = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
            var haa = rawObj["HAA"]!.AsObject();
            foreach (var (pk, pv) in preserved)
                Assert.Equal(pv!.GetValue<string>(), haa[pk]!.GetValue<string>(), $"{prefix}: preserved key '{pk}' mismatch.");
        }
    }

    private static DateTimeOffset ParseTimestamp(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }
        return new DateTimeOffset(2026, 12, 25, 14, 30, 0, TimeSpan.Zero);
    }

    private static List<string> ReadStringArray(JsonArray arr)
        => arr.Select(n => n!.GetValue<string>()).ToList();

    private static void AssertStringListEqual(List<string> expected, List<string> actual, string message)
    {
        Assert.Equal(expected.Count, actual.Count, $"{message} (count expected={expected.Count}, actual={actual.Count})");
        for (var i = 0; i < expected.Count; i++)
            Assert.Equal(expected[i], actual[i], $"{message} (index {i})");
    }
}
