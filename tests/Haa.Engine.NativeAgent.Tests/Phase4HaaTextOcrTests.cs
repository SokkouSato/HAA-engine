using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;

namespace Haa.Engine.NativeAgent.Tests;

internal sealed class FakeMultiHeadOcrEngine : IHaaTextOcrEngine
{
    private readonly Func<TinyOcrCrop, HaaTextLanguage, HaaTextMode, string?, HaaTextReadResult> _handler;

    public bool IsAvailable { get; }
    public bool IsMultiHead => true;
    public string DeviceInfo => IsAvailable ? "CPU AVX2/FMA (fake)" : "unavailable";
    public string StatusDetail => IsAvailable ? "fake-haa32-multi-ok" : "fake-haa32-multi-unavailable";
    public List<(HaaTextLanguage Lang, HaaTextMode Mode, string? Expected)> Calls { get; } = [];

    public FakeMultiHeadOcrEngine(
        bool available,
        Func<TinyOcrCrop, HaaTextLanguage, HaaTextMode, string?, HaaTextReadResult>? handler = null)
    {
        IsAvailable = available;
        _handler = handler ?? ((_, _, mode, _) => new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
    }

    public HaaTextReadResult ReadLineBgr(
        in TinyOcrCrop crop,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null)
    {
        Calls.Add((language, mode, expectedLiteral));
        if (!IsAvailable)
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.None, 0);
        return _handler(crop, language, mode, expectedLiteral);
    }

    public IReadOnlyList<HaaTextReadResult> ReadBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null)
    {
        var results = new HaaTextReadResult[crops.Count];
        for (var i = 0; i < crops.Count; i++)
            results[i] = ReadLineBgr(crops[i], language, mode, expectedLiteral);
        return results;
    }

    public IReadOnlyList<HaaTextReadResult> ReadAllHeadsBgr(in TinyOcrCrop crop)
    {
        return
        [
            ReadLineBgr(in crop, HaaTextLanguage.Any, HaaTextMode.Ui),
            ReadLineBgr(in crop, HaaTextLanguage.Any, HaaTextMode.General),
            ReadLineBgr(in crop, HaaTextLanguage.Jp, HaaTextMode.Japanese),
            ReadLineBgr(in crop, HaaTextLanguage.Any, HaaTextMode.Digits),
            ReadLineBgr(in crop, HaaTextLanguage.Any, HaaTextMode.Wide)
        ];
    }

    public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        int targetWidth = 160,
        bool digitOnly = false)
    {
        var mode = digitOnly ? HaaTextMode.Digits : HaaTextMode.Wide;
        var batch = ReadBatchBgr(crops, HaaTextLanguage.Any, mode);
        var items = new TinyOcrItemResult[batch.Count];
        for (var i = 0; i < batch.Count; i++)
            items[i] = batch[i].Accepted ? new TinyOcrItemResult(batch[i].Text, batch[i].Confidence) : new TinyOcrItemResult("", 0f);
        return items;
    }

    public void Dispose() { }
}

internal sealed class StubUtilsOcrContext(string fallbackText, MaaRect fallbackBox) : IMaaActionContext
{
    public string SessionKey { get; set; } = "phase4-session";
    public bool IsStopping { get; set; }
    public MaaBgrFrame? CachedFrame { get; set; }
    public int UtilsOcrCallCount { get; private set; }
    public List<string> Actions { get; } = [];

    public bool RunTask(string entry, string pipelineOverrideJson = "{}") => true;

    public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
    {
        if (string.Equals(entry, "UtilsOCR", StringComparison.Ordinal))
        {
            UtilsOcrCallCount++;
            return new MaaRecognitionDetail(
                RecoId: 400 + UtilsOcrCallCount,
                Name: entry,
                Algorithm: "OCR",
                Hit: true,
                Box: fallbackBox,
                RawDetailJson: "{}",
                FilteredResults: [new MaaOcrItem(fallbackText, fallbackBox, 0.99)],
                AllResults: [new MaaOcrItem(fallbackText, fallbackBox, 0.99)]);
        }
        return null;
    }

    public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
    {
        Actions.Add(entry);
        return true;
    }

    public string? GetNodeDataJson(string nodeName) => null;
    public MaaBgrFrame? GetCachedImage() => CachedFrame;
    public MaaBgrFrame? CaptureScreen() => CachedFrame;
    public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;
    public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
    public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
    public bool TouchUp(int contact) => true;
    public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
    public void SleepMs(int milliseconds) { }
}

internal static class Phase4HaaTextOcrTests
{
    public static void Register(List<(string Name, Func<Task> Body)> tests)
    {
        tests.Add(("Phase4: NativeAssetLocator prefers haa32_multi over legacy_tiny at equal tier and preserves external --assets precedence", TestAssetLocatorMultiPrecedenceAsync));
        tests.Add(("Phase4: Wave4TextOcrModule keeps auto=17 while all=18 and supports literal, regex, and UtilsOCR fallback", TestWave4ModuleAndRecognizerAsync));
        tests.Add(("Phase4: Formation, CombatDrink, QuestSelect, and SelectSupport route multi-lang & Digits head via IHaaTextOcrEngine", TestMultiLanguageAndDigitsActionRoutingAsync));
        tests.Add(("Phase4: HaaTextOcrBridge live C-ABI smoke, 5-head output, geometry guard, and SafeHandle cleanup", TestLiveHaaTextOcrBridgeAsync));
    }

    private static Task TestAssetLocatorMultiPrecedenceAsync()
    {
        var prevLegacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevOcrTiny = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        var prevEager = Environment.GetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar);
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        Environment.SetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar, null);
        try
        {
            using var tmp = new TempDir();
            var ws = Path.Combine(tmp.Root, "ws");
            var assetsDir = Path.Combine(tmp.Root, "ext_assets");
            var extOcrDir = Path.Combine(assetsDir, "model", "ocr_tiny");
            var wsOcrDir = Path.Combine(ws, "assets", "model", "ocr_tiny");
            Directory.CreateDirectory(extOcrDir);
            Directory.CreateDirectory(wsOcrDir);

            // Both variants in same directory -> haa32_multi wins
            File.WriteAllText(Path.Combine(extOcrDir, TinyOcrBridge.DllFileName), "legacy");
            File.WriteAllText(Path.Combine(extOcrDir, TinyOcrBridge.WeightsFileName), "legacy");
            File.WriteAllText(Path.Combine(extOcrDir, TinyOcrBridge.KeysFileName), "0\n");
            File.WriteAllText(Path.Combine(extOcrDir, HaaTextOcrBridge.DllFileName), "multi");
            File.WriteAllText(Path.Combine(extOcrDir, HaaTextOcrBridge.ModelFileName), "HAMT");

            var locator = new NativeAssetLocator(ws, assetsDir);
            var resolved = locator.ResolveTinyOcrAssets();
            Assert.True(resolved.Found);
            Assert.Equal(TinyOcrBridge.VariantHaa32Multi, resolved.Variant);
            Assert.Equal(Path.GetFullPath(Path.Combine(extOcrDir, HaaTextOcrBridge.DllFileName)), resolved.DllPath);
            Assert.Equal((string?)null, resolved.KeysPath);

            // Even if workspace has haa32_multi, explicit --assets with legacy_tiny wins because higher tier wins
            File.Delete(Path.Combine(extOcrDir, HaaTextOcrBridge.DllFileName));
            File.Delete(Path.Combine(extOcrDir, HaaTextOcrBridge.ModelFileName));
            File.WriteAllText(Path.Combine(wsOcrDir, HaaTextOcrBridge.DllFileName), "multi");
            File.WriteAllText(Path.Combine(wsOcrDir, HaaTextOcrBridge.ModelFileName), "HAMT");

            var extWins = locator.ResolveTinyOcrAssets();
            Assert.True(extWins.Found);
            Assert.Equal(TinyOcrBridge.VariantLegacyTiny, extWins.Variant);
            Assert.Equal(Path.GetFullPath(Path.Combine(extOcrDir, TinyOcrBridge.DllFileName)), extWins.DllPath);

            // Partial haa32_multi directory reports missing multi.bin cleanly in diagnostics
            var emptyWs = Path.Combine(tmp.Root, "empty_ws");
            Directory.CreateDirectory(emptyWs);
            var partialDir = Path.Combine(tmp.Root, "partial_multi");
            Directory.CreateDirectory(partialDir);
            File.WriteAllText(Path.Combine(partialDir, HaaTextOcrBridge.DllFileName), "multi");
            var partialDiag = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                emptyWs,
                tinyOcrDirectory: partialDir,
                eagerLoadOverride: false,
                isWindowsOverride: true);
            Assert.Equal("warn", partialDiag.Status);
            Assert.Contains($"missing_files={HaaTextOcrBridge.ModelFileName}", partialDiag.Detail ?? "");

            // Full haa32_multi directory reports variant=haa32_multi and keys=embedded on Windows
            File.WriteAllText(Path.Combine(partialDir, HaaTextOcrBridge.ModelFileName), "HAMT");
            var multiDiag = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                emptyWs,
                tinyOcrDirectory: partialDir,
                eagerLoadOverride: false,
                isWindowsOverride: true);
            Assert.Equal("ok", multiDiag.Status);
            Assert.Contains($"variant={TinyOcrBridge.VariantHaa32Multi}", multiDiag.Detail ?? "");
            Assert.Contains("keys=embedded", multiDiag.Detail ?? "");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", prevLegacyRepo);
            Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", prevOcrTiny);
            Environment.SetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar, prevEager);
        }

        return Task.CompletedTask;
    }

    private static Task TestWave4ModuleAndRecognizerAsync()
    {
        var (autoMode, autoHandlers) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(17, autoHandlers.Count);
        Assert.False(autoHandlers.Contains(HaaTextOcrRecognizer.HandlerName, StringComparer.Ordinal));

        var (allMode, allHandlers) = NativeAgentCatalog.Default.ParseNativeHandlersMode("all");
        Assert.Equal("all", allMode);
        Assert.Equal(18, allHandlers.Count);
        Assert.True(allHandlers.Contains(HaaTextOcrRecognizer.HandlerName, StringComparer.Ordinal));

        var (_, combined) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto,wave4");
        Assert.Equal(18, combined.Count);

        using var tmp = new TempDir();
        using var registry = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "all");
        Assert.Equal(18, registry.Count);
        Assert.True(registry.TryGetRecognition(HaaTextOcrRecognizer.HandlerName, out _));

        var sessions = new NativeSessionStore();
        sessions.Update("phase4-session", s => s.CurrentLang = "jp");
        var frame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        var roi = new MaaRect(100, 120, 220, 44);

        // 1. Literal match via ReadLineBgr (with expected passed natively)
        using var multiOk = new FakeMultiHeadOcrEngine(true, (_, lang, mode, expected) =>
        {
            if (expected == "戻る")
                return new HaaTextReadResult(HaaTextStatus.Accepted, "戻る", 0.96f, 0.91f, HaaTextMode.Ui, HaaTextReasons.None, 1);
            if (mode == HaaTextMode.Digits)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "12,400", 0.95f, 0.88f, HaaTextMode.Digits, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Accepted, "AP 92/120", 0.93f, 0.84f, mode, HaaTextReasons.None, 1);
        });
        var reco = new HaaTextOcrRecognizer(sessions, () => multiOk);
        var ctx = new StubUtilsOcrContext("fallback-hit", roi) { CachedFrame = frame };

        var litRes = reco.Analyze(ctx, new MaaRecognitionParam(1, "Global.Back", HaaTextOcrRecognizer.HandlerName, """{"expected":"戻る","lang":"session"}""", frame, roi));
        Assert.True(litRes.Matched);
        Assert.Equal(roi, litRes.Box);
        Assert.Equal(0, ctx.UtilsOcrCallCount);
        Assert.Equal(HaaTextLanguage.Jp, multiOk.Calls[^1].Lang);
        Assert.Equal("戻る", multiOk.Calls[^1].Expected);

        // 2. Regex match via SupportRuleVm.CompileSafeRegex (bounded quantifiers <= 2)
        var rxRes = reco.Analyze(ctx, new MaaRecognitionParam(2, "Stage.Ap", HaaTextOcrRecognizer.HandlerName, """{"expected":"^AP\\s\\d{1,3}/\\d{1,3}$","mode":"auto"}""", frame, roi));
        Assert.True(rxRes.Matched);
        Assert.Equal(0, ctx.UtilsOcrCallCount);

        // 3. Full-screen ROI (Height > MaxSingleLineHeight) delegates directly to UtilsOCR fallback
        var fullScreen = reco.Analyze(ctx, new MaaRecognitionParam(3, "Full.Scan", HaaTextOcrRecognizer.HandlerName, """{"expected":"戻る"}""", frame, new MaaRect(0, 0, 1280, 720)));
        Assert.True(fullScreen.Matched);
        Assert.Equal(1, ctx.UtilsOcrCallCount);

        // 4. Non-matching button poll returns Matched=false without calling heavy UtilsOCR unless OutOfVocab or fallback_on_uncertain
        using var multiMiss = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var recoMiss = new HaaTextOcrRecognizer(sessions, () => multiMiss);
        var missRes = recoMiss.Analyze(ctx, new MaaRecognitionParam(4, "Poll.Btn", HaaTextOcrRecognizer.HandlerName, """{"expected":"OK"}""", frame, roi));
        Assert.False(missRes.Matched);
        Assert.Equal(1, ctx.UtilsOcrCallCount);

        // 5. OutOfVocab falls back to UtilsOCR automatically
        using var multiOov = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 1));
        var oovRes = new HaaTextOcrRecognizer(sessions, () => multiOov).Analyze(
            ctx,
            new MaaRecognitionParam(5, "Oov.Btn", HaaTextOcrRecognizer.HandlerName, """{"expected":"rare_glyph"}""", frame, roi));
        Assert.True(oovRes.Matched);
        Assert.Equal(2, ctx.UtilsOcrCallCount);

        return Task.CompletedTask;
    }

    private static Task TestMultiLanguageAndDigitsActionRoutingAsync()
    {
        var frame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);

        // 1. CombatDrink: non-cn ("jp") now uses multi-head fast path when IHaaTextOcrEngine is available
        using var drinkEngine = new FakeMultiHeadOcrEngine(true, (_, _, _, _) =>
            new HaaTextReadResult(HaaTextStatus.Accepted, "消費スタミナ 40", 0.94f, 0.89f, HaaTextMode.Wide, HaaTextReasons.None, 1));
        var jpCost = CombatDrinkAction.TryDetectStageApCostTiny(frame, "jp", drinkEngine);
        Assert.Equal(40, jpCost);
        Assert.True(drinkEngine.Calls.Count == CombatDrinkAction.QuestApTinyRowRois.Length);
        Assert.Equal(HaaTextLanguage.Jp, drinkEngine.Calls[0].Lang);
        Assert.Equal(HaaTextMode.Wide, drinkEngine.Calls[0].Mode);

        // Legacy non-multi engine still returns null for jp
        using var legacyMock = new FakeTinyOcrEngine(true, [new TinyOcrItemResult("消耗体力 40", 0.95f)]);
        Assert.Equal((int?)null, CombatDrinkAction.TryDetectStageApCostTiny(frame, "jp", legacyMock));

        // 2. FormationAction: TEAM COST uses HaaTextMode.Digits when IHaaTextOcrEngine is available
        using var costEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Accepted, "64/82", 0.97f, 0.92f, mode, HaaTextReasons.None, 1));
        var teamCost = FormationAction.TryReadTeamCostTiny(frame, costEngine);
        Assert.True(teamCost.HasValue);
        Assert.Equal((64, 82), teamCost!.Value);
        Assert.Equal(HaaTextMode.Digits, costEngine.Calls[0].Mode);

        // 3. FormationAction: FindActiveModalRowBox handles "en" Selected button natively via IHaaTextOcrEngine
        var modalFrameData = new byte[1280 * 720 * 3];
        for (var idx = 0; idx < modalFrameData.Length; idx++)
            modalFrameData[idx] = (byte)((idx * 17) & 0x7F);
        var modalFrame = new MaaBgrFrame(modalFrameData, 1280, 720, 3);
        var modalSessions = new NativeSessionStore();
        modalSessions.Update("s-en", s => s.CurrentLang = "en");
        using var modalEngine = new FakeMultiHeadOcrEngine(true, (crop, _, mode, _) =>
        {
            // Match second row button (TeamModalRowBtnRois[1])
            var secondOffset = modalFrame.Stride * FormationAction.TeamModalRowBtnRois[1].Y + FormationAction.TeamModalRowBtnRois[1].X * 3;
            var txt = crop.OffsetBytes == secondOffset ? "Selected" : "Switch";
            return new HaaTextReadResult(HaaTextStatus.Accepted, txt, 0.95f, 0.90f, mode, HaaTextReasons.None, 1);
        });
        var formation = new FormationAction(Path.GetTempPath(), modalSessions, tinyOcr: modalEngine);
        var activeBoxMethod = typeof(FormationAction).GetMethod("FindActiveModalRowBox", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(activeBoxMethod);
        var modalCtx = new StubUtilsOcrContext("unused", default) { SessionKey = "s-en", CachedFrame = modalFrame };
        var boxResult = (MaaRect?)activeBoxMethod!.Invoke(formation, [modalCtx, modalFrame, "en"]);
        Assert.True(boxResult.HasValue);
        Assert.Equal(FormationAction.TeamModalRowBtnRois[1], boxResult!.Value);
        Assert.Equal(0, modalCtx.UtilsOcrCallCount);

        return Task.CompletedTask;
    }

    private static Task TestLiveHaaTextOcrBridgeAsync()
    {
        if (!OperatingSystem.IsWindows())
            return Task.CompletedTask;

        var liveDir = ResolveLiveHaa32MultiDirectory();
        if (liveDir is null)
            return Task.CompletedTask;

        var prevLegacy = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevOcr = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        try
        {
            using var bridge = new HaaTextOcrBridge(Directory.GetCurrentDirectory(), explicitDirectory: liveDir);
            Assert.True(bridge.IsAvailable, $"Expected haa_text.dll to load from '{liveDir}': {bridge.StatusDetail}");
            Assert.Contains(TinyOcrBridge.VariantHaa32Multi, bridge.StatusDetail);
            Assert.Contains("CPU", bridge.DeviceInfo);

            // BestAvailable factory picks HaaTextOcrBridge cleanly
            using var best = TinyOcrBridge.CreateBestAvailable(Directory.GetCurrentDirectory(), explicitDirectory: liveDir);
            Assert.True(best is HaaTextOcrBridge);

            // Geometry < 3x3 rejected safely without calling native code
            var tiny2x2 = new TinyOcrCrop(new byte[2 * 2 * 3], 0, 2, 2, 6);
            var invalidRead = bridge.ReadLineBgr(in tiny2x2);
            Assert.Equal(HaaTextStatus.Invalid, invalidRead.Status);

            // Render a crisp synthetic 160x36 BGR bitmap and verify 5-head single-pass C-ABI round-trip
            var blank = new byte[160 * 36 * 3];
            Array.Fill(blank, (byte)240);
            var crop = new TinyOcrCrop(blank, 0, 36, 160, 160 * 3);
            var allHeads = bridge.ReadAllHeadsBgr(in crop);
            Assert.Equal(5, allHeads.Count);
            Assert.Equal(HaaTextMode.Ui, allHeads[0].Head);
            Assert.Equal(HaaTextMode.General, allHeads[1].Head);
            Assert.Equal(HaaTextMode.Japanese, allHeads[2].Head);
            Assert.Equal(HaaTextMode.Digits, allHeads[3].Head);
            Assert.Equal(HaaTextMode.Wide, allHeads[4].Head);
            foreach (var h in allHeads)
                Assert.Equal(1, h.FeaturePasses);

            // ITinyOcrEngine batch routing (both Digits and Wide paths execute cleanly)
            var digitBatch = bridge.RecognizeBatchBgr([crop], digitOnly: true);
            Assert.Equal(1, digitBatch.Count);
            var wideBatch = bridge.RecognizeBatchBgr([crop], digitOnly: false);
            Assert.Equal(1, wideBatch.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", prevLegacy);
            Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", prevOcr);
        }

        return Task.CompletedTask;
    }

    private static string? ResolveLiveHaa32MultiDirectory()
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("HAA_HAA32_MULTI_DIR"),
            @"D:\agywork\HAA-wt-exp-lite\src\native\ocr_text\build",
            @"D:\agywork\haa-experiments\digit-pilot\HAA32-multi\out"
        };

        foreach (var cand in candidates)
        {
            if (string.IsNullOrWhiteSpace(cand))
                continue;
            if (File.Exists(Path.Combine(cand, HaaTextOcrBridge.DllFileName)) &&
                File.Exists(Path.Combine(cand, HaaTextOcrBridge.ModelFileName)))
            {
                return cand;
            }
        }
        return null;
    }
}
