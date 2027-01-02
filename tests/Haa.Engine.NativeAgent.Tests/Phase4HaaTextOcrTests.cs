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
    public IReadOnlyList<MaaOcrItem>? DetectedItems { get; set; }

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
                AllResults: DetectedItems ?? [new MaaOcrItem(fallbackText, fallbackBox, 0.99)]);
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
        tests.Add(("Phase4: HAA32-multi two-stage multi-line OCR, detector retry, and open-text OutOfVocab retry with no MaaFramework OCR fallback", TestTwoStageMultiLineAndFallbackAsync));
        tests.Add(("Phase4: HaaTextOcr substring expected semantics, fullwidth normalization, literal override, and stem guard", TestSubstringMatchingAndNormalizationAsync));
        tests.Add(("Phase4: HaaTextOcr fails closed on empty/whitespace expected while preserving omitted and [] unconstrained reads", TestEmptyExpectedFailClosedAsync));
        tests.Add(("Phase4: Formation, CombatDrink, QuestSelect, and SelectSupport route multi-lang & Digits head via IHaaTextOcrEngine", TestMultiLanguageAndDigitsActionRoutingAsync));
        tests.Add(("Phase4: HaaTextOcrBridge.IsCudaEnvEnabled parses HAA_OCR_CUDA unconditionally", TestCudaEnvFlagParsingAsync));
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
            var wsGameOcrDir = Path.Combine(ws, "game", "model", "ocr_tiny");
            Directory.CreateDirectory(extOcrDir);
            Directory.CreateDirectory(wsOcrDir);
            Directory.CreateDirectory(wsGameOcrDir);

            // game/model/ocr_tiny fallback resolves when neither explicit nor assets/ has model files
            var gameOnlyWs = Path.Combine(tmp.Root, "game_only_ws");
            var gameOnlyOcrDir = Path.Combine(gameOnlyWs, "game", "model", "ocr_tiny");
            Directory.CreateDirectory(gameOnlyOcrDir);
            File.WriteAllText(Path.Combine(gameOnlyOcrDir, HaaTextOcrBridge.DllFileName), "multi");
            File.WriteAllText(Path.Combine(gameOnlyOcrDir, HaaTextOcrBridge.ModelFileName), "HAMT");
            var gameResolved = new NativeAssetLocator(gameOnlyWs).ResolveTinyOcrAssets();
            Assert.True(gameResolved.Found);
            Assert.Equal(Path.GetFullPath(Path.Combine(gameOnlyOcrDir, HaaTextOcrBridge.DllFileName)), gameResolved.DllPath);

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

        // 1. Literal match via ReadLineBgr (expectedLiteral: null returns "戻る" directly without rescue)
        using var multiOk = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
        {
            if (expected is null && mode == HaaTextMode.Auto)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "戻る", 0.96f, 0.91f, HaaTextMode.Ui, HaaTextReasons.None, 1);
            if (mode == HaaTextMode.Digits)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "12,400", 0.95f, 0.88f, HaaTextMode.Digits, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var reco = new HaaTextOcrRecognizer(sessions, () => multiOk);
        var ctx = new StubUtilsOcrContext("fallback-hit", roi) { CachedFrame = frame };

        var litRes = reco.Analyze(ctx, new MaaRecognitionParam(1, "Global.Back", HaaTextOcrRecognizer.HandlerName, """{"expected":"戻る","lang":"session"}""", frame, roi));
        Assert.True(litRes.Matched);
        Assert.Equal(roi, litRes.Box);
        Assert.Equal(0, ctx.UtilsOcrCallCount);
        Assert.Equal(1, multiOk.Calls.Count);
        Assert.Equal(HaaTextLanguage.Jp, multiOk.Calls[0].Lang);
        Assert.Equal((string?)null, multiOk.Calls[0].Expected);

        // 2. Regex match via SupportRuleVm.CompileSafeRegex (bounded quantifiers <= 2)
        using var multiRx = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null && mode == HaaTextMode.Auto
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "AP 92/120", 0.93f, 0.84f, mode, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var recoRx = new HaaTextOcrRecognizer(sessions, () => multiRx);
        var rxRes = recoRx.Analyze(ctx, new MaaRecognitionParam(2, "Stage.Ap", HaaTextOcrRecognizer.HandlerName, """{"expected":"^AP\\s\\d{1,3}/\\d{1,3}$","mode":"auto"}""", frame, roi));
        Assert.True(rxRes.Matched);
        Assert.Equal(0, ctx.UtilsOcrCallCount);
        Assert.Equal(1, multiRx.Calls.Count);
        Assert.Equal((string?)null, multiRx.Calls[0].Expected);

        // 3. Full-screen ROI (Height > MaxSingleLineHeight) uses the UtilsOCR detector pass and then
        //    recognizes each detected line with the multi-head model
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

        // 5. OutOfVocab no longer falls back to the MaaFramework recognizer
        using var multiOov = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 1));
        var oovRes = new HaaTextOcrRecognizer(sessions, () => multiOov).Analyze(
            ctx,
            new MaaRecognitionParam(5, "Oov.Btn", HaaTextOcrRecognizer.HandlerName, """{"expected":"rare_glyph"}""", frame, roi));
        Assert.False(oovRes.Matched);
        Assert.Equal(1, ctx.UtilsOcrCallCount);

        return Task.CompletedTask;
    }

    private static Task TestTwoStageMultiLineAndFallbackAsync()
    {
        const int width = 1280;
        const int height = 720;
        var frame = new MaaBgrFrame(new byte[width * height * 3], width, height, 3);
        var sessions = new NativeSessionStore();
        var roi = new MaaRect(100, 100, 400, 300);
        var topBox = new MaaRect(120, 112, 200, 40);
        var bottomBox = new MaaRect(120, 208, 200, 40);
        var topOffset = (topBox.Y - 4) * frame.Stride + ((topBox.X - 5) * 3);
        var bottomOffset = (bottomBox.Y - 4) * frame.Stride + ((bottomBox.X - 5) * 3);

        // 1. Two-stage: detector supplies stacked line boxes, the post-trained model reads only the
        //    padded crop that carries the expected literal, and the tighter detected box is returned.
        var ctx = new StubUtilsOcrContext("fallback-text", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems =
            [
                new MaaOcrItem("btn_menu", topBox, 0.98),
                new MaaOcrItem("btn_ok", bottomBox, 0.97)
            ]
        };
        using var engine = new FakeMultiHeadOcrEngine(true, (crop, _, mode, expected) =>
            expected == "OK" && crop.OffsetBytes == bottomOffset
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "OK", 0.94f, 0.90f, mode, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var reco = new HaaTextOcrRecognizer(sessions, () => engine);

        var staged = reco.Analyze(ctx, new MaaRecognitionParam(
            10, "TwoStage.Expected", HaaTextOcrRecognizer.HandlerName, """{"expected":"OK"}""", frame, roi));
        Assert.True(staged.Matched);
        Assert.Equal(bottomBox, staged.Box);
        Assert.Equal(1, ctx.UtilsOcrCallCount);

        // 2. Two-stage without expected returns the highest-confidence detected line.
        var ctxBest = new StubUtilsOcrContext("fallback-text", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems =
            [
                new MaaOcrItem("btn_menu", topBox, 0.98),
                new MaaOcrItem("btn_ok", bottomBox, 0.97)
            ]
        };
        using var engineBest = new FakeMultiHeadOcrEngine(true, (crop, _, mode, _) =>
        {
            if (crop.OffsetBytes == topOffset)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "AP 40/120", 0.91f, 0.80f, mode, HaaTextReasons.None, 1);
            if (crop.OffsetBytes == bottomOffset)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "AP 92/120", 0.96f, 0.90f, mode, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var recoBest = new HaaTextOcrRecognizer(sessions, () => engineBest);
        var best = recoBest.Analyze(ctxBest, new MaaRecognitionParam(
            11, "TwoStage.Best", HaaTextOcrRecognizer.HandlerName, "{}", frame, roi));
        Assert.True(best.Matched);
        Assert.Equal(bottomBox, best.Box);
        var bestDetail = JsonNode.Parse(best.DetailJson)!.AsObject();
        Assert.Equal("AP 92/120", bestDetail["text"]!.GetValue<string>());

        // 3. Single-line ROIs between 64 and 130 px retry through the detector before giving up.
        var stackedRoi = new MaaRect(100, 100, 400, 100);
        var ctxRetry = new StubUtilsOcrContext("fallback-text", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("btn_ok", bottomBox, 0.97)]
        };
        using var engineRetry = new FakeMultiHeadOcrEngine(true, (crop, _, mode, expected) =>
            expected == "OK" && crop.OffsetBytes == bottomOffset
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "OK", 0.95f, 0.91f, mode, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var retry = new HaaTextOcrRecognizer(sessions, () => engineRetry).Analyze(
            ctxRetry,
            new MaaRecognitionParam(12, "Retry.Expected", HaaTextOcrRecognizer.HandlerName, """{"expected":"OK"}""", frame, stackedRoi));
        Assert.True(retry.Matched);
        Assert.Equal(bottomBox, retry.Box);
        Assert.Equal(1, ctxRetry.UtilsOcrCallCount);

        // 4. Out-of-vocabulary readings never fall back to the MaaFramework recognizer.
        var ctxOov = new StubUtilsOcrContext("rare-gem", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("彩蛋", bottomBox, 0.90)]
        };
        using var engineOov = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 1));
        var oov = new HaaTextOcrRecognizer(sessions, () => engineOov).Analyze(
            ctxOov,
            new MaaRecognitionParam(13, "TwoStage.Oov", HaaTextOcrRecognizer.HandlerName, """{"expected":"rare_glyph"}""", frame, roi));
        Assert.False(oov.Matched);
        Assert.Equal(1, ctxOov.UtilsOcrCallCount);

        // 5. Detector texts are never used as recognition output; fallback=false disables the
        //    detector pass entirely so MaaFramework is not consulted at all.
        var ctxText = new StubUtilsOcrContext("fallback-text", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("CONFIRM", bottomBox, 0.93)]
        };
        using var engineText = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var textHit = new HaaTextOcrRecognizer(sessions, () => engineText).Analyze(
            ctxText,
            new MaaRecognitionParam(14, "TwoStage.Text", HaaTextOcrRecognizer.HandlerName, """{"expected":"CONFIRM","fallback":false}""", frame, roi));
        Assert.False(textHit.Matched);
        Assert.Equal(0, ctxText.UtilsOcrCallCount);

        // 6. Out-of-vocabulary readings retry the open-text head before any UtilsOCR fallback.
        var ctxOpen = new StubUtilsOcrContext("fallback-text", bottomBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("彩蛋", bottomBox, 0.90)]
        };
        using var engineOpen = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            mode == HaaTextMode.OpenText
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "確認", 0.95f, 0.90f, mode, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 1));
        var openHit = new HaaTextOcrRecognizer(sessions, () => engineOpen).Analyze(
            ctxOpen,
            new MaaRecognitionParam(15, "TwoStage.OpenText", HaaTextOcrRecognizer.HandlerName, """{"expected":"確認"}""", frame, roi));
        Assert.True(openHit.Matched);
        Assert.Equal(bottomBox, openHit.Box);
        Assert.Equal(1, ctxOpen.UtilsOcrCallCount);

        // 7. Single-line ROIs also resolve out-of-vocabulary strings through the open-text head
        //    without paying for a detector pass at all.
        var singleRoi = new MaaRect(100, 100, 400, 40);
        var ctxOpenSingle = new StubUtilsOcrContext("fallback-text", singleRoi) { CachedFrame = frame };
        using var engineOpenSingle = new FakeMultiHeadOcrEngine(true, (_, _, mode, _) =>
            mode == HaaTextMode.OpenText
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "確認", 0.94f, 0.90f, mode, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 1));
        var singleOpenHit = new HaaTextOcrRecognizer(sessions, () => engineOpenSingle).Analyze(
            ctxOpenSingle,
            new MaaRecognitionParam(16, "Single.OpenText", HaaTextOcrRecognizer.HandlerName, """{"expected":"確認"}""", frame, singleRoi));
        Assert.True(singleOpenHit.Matched);
        Assert.Equal(singleRoi, singleOpenHit.Box);
        Assert.Equal(0, ctxOpenSingle.UtilsOcrCallCount);

        return Task.CompletedTask;
    }

    private static Task TestSubstringMatchingAndNormalizationAsync()
    {
        const int width = 1280;
        const int height = 720;
        var frame = new MaaBgrFrame(new byte[width * height * 3], width, height, 3);
        var sessions = new NativeSessionStore();
        var singleRoi = new MaaRect(224, 312, 252, 36);
        var multiRoi = new MaaRect(100, 100, 600, 360);
        var shinjukuBox = new MaaRect(320, 220, 110, 36);
        var schoolBox = new MaaRect(224, 312, 252, 36);
        var shinjukuOffset = (shinjukuBox.Y - 4) * frame.Stride + ((shinjukuBox.X - 5) * 3);
        var schoolOffset = (schoolBox.Y - 4) * frame.Stride + ((schoolBox.X - 5) * 3);

        // 1. "神宿" matches "神宿学园旧校舍" on single-line ROI in 1 backbone pass (expectedLiteral: null)
        using var singleSchoolEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null && mode == HaaTextMode.Auto
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "神宿学园旧校舍", 0.96f, 0.92f, HaaTextMode.General, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.ExpectedMismatch | HaaTextReasons.LowConfidence, 1));
        var singleSchoolCtx = new StubUtilsOcrContext("unused", singleRoi) { CachedFrame = frame };
        var singleSchoolRes = new HaaTextOcrRecognizer(sessions, () => singleSchoolEngine).Analyze(
            singleSchoolCtx,
            new MaaRecognitionParam(20, "Dungeon.Shinjuku.Choice", HaaTextOcrRecognizer.HandlerName, """{"expected":["神宿"]}""", frame, singleRoi));
        Assert.True(singleSchoolRes.Matched);
        Assert.Equal(singleRoi, singleSchoolRes.Box);
        Assert.Equal(0, singleSchoolCtx.UtilsOcrCallCount);
        Assert.Equal(1, singleSchoolEngine.Calls.Count);
        Assert.Equal((string?)null, singleSchoolEngine.Calls[0].Expected);

        // 2. Detector-assisted multi-line ROI: "神宿" matches "神宿学园旧校舍" and "区" matches "新宿区" (detect=true)
        using var multiMapEngine = new FakeMultiHeadOcrEngine(true, (crop, _, mode, expected) =>
        {
            if (expected is not null)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.ExpectedMismatch | HaaTextReasons.LowConfidence, 1);
            if (crop.OffsetBytes == shinjukuOffset)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "新宿区", 0.97f, 0.91f, HaaTextMode.General, HaaTextReasons.None, 1);
            if (crop.OffsetBytes == schoolOffset)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "神宿学园旧校舍", 0.95f, 0.90f, HaaTextMode.General, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });

        var multiSchoolCtx = new StubUtilsOcrContext("unused", schoolBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("raw", schoolBox, 0.99)]
        };
        var multiSchoolRes = new HaaTextOcrRecognizer(sessions, () => multiMapEngine).Analyze(
            multiSchoolCtx,
            new MaaRecognitionParam(21, "Dungeon.Shinjuku.Multi", HaaTextOcrRecognizer.HandlerName, """{"expected":["神宿"],"detect":true}""", frame, multiRoi));
        Assert.True(multiSchoolRes.Matched);
        Assert.Equal(schoolBox, multiSchoolRes.Box);
        Assert.Equal(1, multiSchoolCtx.UtilsOcrCallCount);
        Assert.Equal(1, multiMapEngine.Calls.Count);
        Assert.Equal((string?)null, multiMapEngine.Calls[0].Expected);

        multiMapEngine.Calls.Clear();
        var shinjukuCtx = new StubUtilsOcrContext("unused", shinjukuBox)
        {
            CachedFrame = frame,
            DetectedItems = [new MaaOcrItem("raw", shinjukuBox, 0.99)]
        };
        var shinjukuRes = new HaaTextOcrRecognizer(sessions, () => multiMapEngine).Analyze(
            shinjukuCtx,
            new MaaRecognitionParam(22, "DailyRes.Go0.1", HaaTextOcrRecognizer.HandlerName, """{"expected":["区"],"detect":true}""", frame, multiRoi));
        Assert.True(shinjukuRes.Matched);
        Assert.Equal(shinjukuBox, shinjukuRes.Box);
        Assert.Equal(1, shinjukuCtx.UtilsOcrCallCount);
        Assert.Equal(1, multiMapEngine.Calls.Count);
        Assert.Equal((string?)null, multiMapEngine.Calls[0].Expected);

        // 3. Fullwidth / whitespace normalization (case-sensitive)
        Assert.Equal("经验 N3", HaaTextOcrRecognizer.NormalizeForExpectedMatch("　经验\t\r\n\u00A0 N3  "));
        Assert.Equal("N3", HaaTextOcrRecognizer.NormalizeForExpectedMatch("Ｎ３"));

        using var normEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "　经验　 N3  ", 0.95f, 0.91f, HaaTextMode.General, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.ExpectedMismatch, 1));
        var normCtx = new StubUtilsOcrContext("unused", singleRoi) { CachedFrame = frame };
        var normHit = new HaaTextOcrRecognizer(sessions, () => normEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(23, "Norm.Fullwidth", HaaTextOcrRecognizer.HandlerName, """{"expected":["Ｎ３"]}""", frame, singleRoi));
        Assert.True(normHit.Matched);

        normEngine.Calls.Clear();
        var normCaseMiss = new HaaTextOcrRecognizer(sessions, () => normEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(24, "Norm.Case", HaaTextOcrRecognizer.HandlerName, """{"expected":["n3"]}""", frame, singleRoi));
        Assert.False(normCaseMiss.Matched);
        Assert.Equal(1, normEngine.Calls.Count);
        Assert.Equal((string?)null, normEngine.Calls[0].Expected);

        // 4. forceLiteral: true STILL rejects "神宿" against "神宿学园旧校舍" while accepting exact "神宿"
        using var literalEngine = new FakeMultiHeadOcrEngine(true, (_, _, _, _) =>
            new HaaTextReadResult(HaaTextStatus.Accepted, "神宿学园旧校舍", 0.96f, 0.92f, HaaTextMode.General, HaaTextReasons.None, 1));
        var litReject = new HaaTextOcrRecognizer(sessions, () => literalEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(25, "Literal.RejectSubstring", HaaTextOcrRecognizer.HandlerName, """{"expected":["神宿"],"literal":true}""", frame, singleRoi));
        Assert.False(litReject.Matched);

        var litExact = new HaaTextOcrRecognizer(sessions, () => literalEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(26, "Literal.Exact", HaaTextOcrRecognizer.HandlerName, """{"expected":["神宿学园旧校舍"],"literal":true}""", frame, singleRoi));
        Assert.True(litExact.Matched);

        // 5. Consecutive I/l stem guard requires MinimumConfidence >= 0.90f when run contains 'I',
        //    while normal English "ll" words ("Skill", "Collect All", "Full", "Challenge") succeed at 0.85f.
        Assert.True(HaaTextOcrRecognizer.HasAmbiguousStemRun("Ill"));
        Assert.True(HaaTextOcrRecognizer.HasAmbiguousStemRun("II"));
        Assert.True(HaaTextOcrRecognizer.HasAmbiguousStemRun("Il"));
        Assert.True(HaaTextOcrRecognizer.HasAmbiguousStemRun("lI"));
        Assert.False(HaaTextOcrRecognizer.HasAmbiguousStemRun("I1"));
        Assert.False(HaaTextOcrRecognizer.HasAmbiguousStemRun("ll"));
        Assert.False(HaaTextOcrRecognizer.HasAmbiguousStemRun("Skill"));
        Assert.False(HaaTextOcrRecognizer.HasAmbiguousStemRun("Collect All"));

        var stemMinConf = 0.85f;
        using var stemEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "Skill III", 0.95f, stemMinConf, HaaTextMode.General, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var stemReject = new HaaTextOcrRecognizer(sessions, () => stemEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(27, "Stem.RejectLowMin", HaaTextOcrRecognizer.HandlerName, """{"expected":["III"]}""", frame, singleRoi));
        Assert.False(stemReject.Matched);
        Assert.Equal(1, stemEngine.Calls.Count);
        Assert.Equal((string?)null, stemEngine.Calls[0].Expected);

        stemMinConf = 0.90f;
        var stemAccept = new HaaTextOcrRecognizer(sessions, () => stemEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(28, "Stem.AcceptHighMin", HaaTextOcrRecognizer.HandlerName, """{"expected":["III"]}""", frame, singleRoi));
        Assert.True(stemAccept.Matched);

        // English "ll" words succeed at MinimumConfidence=0.85f in 1 call; "II" is still rejected in 1 call.
        using var englishLlEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "Skill Collect All", 0.94f, 0.85f, HaaTextMode.General, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var llSkill = new HaaTextOcrRecognizer(sessions, () => englishLlEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(281, "Stem.EnglishLl.Skill", HaaTextOcrRecognizer.HandlerName, """{"expected":["Skill"]}""", frame, singleRoi));
        Assert.True(llSkill.Matched);
        Assert.Equal(1, englishLlEngine.Calls.Count);

        englishLlEngine.Calls.Clear();
        var llCollectAll = new HaaTextOcrRecognizer(sessions, () => englishLlEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(282, "Stem.EnglishLl.CollectAll", HaaTextOcrRecognizer.HandlerName, """{"expected":["Collect All"]}""", frame, singleRoi));
        Assert.True(llCollectAll.Matched);
        Assert.Equal(1, englishLlEngine.Calls.Count);

        using var romanIiEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
            expected is null
                ? new HaaTextReadResult(HaaTextStatus.Accepted, "Phase II", 0.94f, 0.85f, HaaTextMode.General, HaaTextReasons.None, 1)
                : new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1));
        var romanIiReject = new HaaTextOcrRecognizer(sessions, () => romanIiEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(283, "Stem.RomanIi.Reject", HaaTextOcrRecognizer.HandlerName, """{"expected":["II"]}""", frame, singleRoi));
        Assert.False(romanIiReject.Matched);
        Assert.Equal(1, romanIiEngine.Calls.Count);

        // 6. Regex and OpenText fallback for non-lexicon/non-text rejections in Auto mode
        using var openFallbackEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
        {
            if (expected is null && mode == HaaTextMode.Auto)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, HaaTextMode.Auto, HaaTextReasons.NonText | HaaTextReasons.LowConfidence, 1);
            if (expected is null && mode == HaaTextMode.OpenText)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "AP 120/140", 0.92f, 0.86f, HaaTextMode.OpenText, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var rxOpenHit = new HaaTextOcrRecognizer(sessions, () => openFallbackEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(29, "Regex.OpenFallback", HaaTextOcrRecognizer.HandlerName, """{"expected":["120/\\d+"]}""", frame, singleRoi));
        Assert.True(rxOpenHit.Matched);
        Assert.Equal(2, openFallbackEngine.Calls.Count);
        Assert.Equal(HaaTextMode.Auto, openFallbackEngine.Calls[0].Mode);
        Assert.Equal(HaaTextMode.OpenText, openFallbackEngine.Calls[1].Mode);

        // 7. Explicit exact-literal rescue test: Auto with expected=null returns Uncertain, then
        //    rescue with expectedLiteral="戻る" returns Accepted("戻る") in 2 calls total.
        using var rescueEngine = new FakeMultiHeadOcrEngine(true, (_, _, mode, expected) =>
        {
            if (expected is null && mode == HaaTextMode.Auto)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0.62f, 0.55f, HaaTextMode.Auto, HaaTextReasons.LowConfidence, 1);
            if (expected == "戻る")
                return new HaaTextReadResult(HaaTextStatus.Accepted, "戻る", 0.95f, 0.90f, HaaTextMode.Ui, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var rescueRes = new HaaTextOcrRecognizer(sessions, () => rescueEngine).Analyze(
            normCtx,
            new MaaRecognitionParam(30, "Rescue.BorderlineUi", HaaTextOcrRecognizer.HandlerName, """{"expected":"戻る","mode":"auto"}""", frame, singleRoi));
        Assert.True(rescueRes.Matched);
        Assert.Equal(2, rescueEngine.Calls.Count);
        Assert.Equal((string?)null, rescueEngine.Calls[0].Expected);
        Assert.Equal("戻る", rescueEngine.Calls[1].Expected);

        // 8. 8-box multi-box hot-path regression: 7 high-confidence non-matching boxes + 8th matching box
        //    must make strictly 8 ReadLineBgr calls (1 per box), all with expectedLiteral == null.
        var eightRoi = new MaaRect(100, 80, 500, 560);
        var eightBoxes = new MaaRect[8];
        var eightLabels = new[]
        {
            "返回",
            "池袋地下大迷宫",
            "新宿区",
            "设置",
            "编成",
            "任务",
            "商店",
            "神宿学园旧校舍"
        };
        var eightDetected = new MaaOcrItem[8];
        var offsetToLabel = new Dictionary<int, string>();
        for (var i = 0; i < 8; i++)
        {
            eightBoxes[i] = new MaaRect(140, 100 + i * 56, 260, 36);
            eightDetected[i] = new MaaOcrItem("raw", eightBoxes[i], 0.99);
            var off = (eightBoxes[i].Y - 4) * frame.Stride + ((eightBoxes[i].X - 5) * 3);
            offsetToLabel[off] = eightLabels[i];
        }
        using var eightBoxEngine = new FakeMultiHeadOcrEngine(true, (crop, _, mode, expected) =>
        {
            if (expected is null && offsetToLabel.TryGetValue(crop.OffsetBytes, out var label))
                return new HaaTextReadResult(HaaTextStatus.Accepted, label, 0.96f, 0.91f, HaaTextMode.General, HaaTextReasons.None, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var eightCtx = new StubUtilsOcrContext("unused", eightBoxes[7])
        {
            CachedFrame = frame,
            DetectedItems = eightDetected
        };
        var eightRes = new HaaTextOcrRecognizer(sessions, () => eightBoxEngine).Analyze(
            eightCtx,
            new MaaRecognitionParam(31, "MultiBox.HotPath8", HaaTextOcrRecognizer.HandlerName, """{"expected":["神宿"],"detect":true}""", frame, eightRoi));
        Assert.True(eightRes.Matched);
        Assert.Equal(eightBoxes[7], eightRes.Box);
        Assert.Equal(1, eightCtx.UtilsOcrCallCount);
        Assert.Equal(8, eightBoxEngine.Calls.Count);
        foreach (var call in eightBoxEngine.Calls)
            Assert.Equal((string?)null, call.Expected);

        return Task.CompletedTask;
    }

    private static Task TestEmptyExpectedFailClosedAsync()
    {
        const int width = 1280;
        const int height = 720;
        var frame = new MaaBgrFrame(new byte[width * height * 3], width, height, 3);
        var sessions = new NativeSessionStore();
        var singleRoi = new MaaRect(100, 120, 220, 44);
        var multiRoi = new MaaRect(100, 100, 400, 300);
        var detectedBox = new MaaRect(120, 160, 180, 40);

        using var engine = new FakeMultiHeadOcrEngine(true, (_, _, _, _) =>
            new HaaTextReadResult(HaaTextStatus.Accepted, "商店", 0.98f, 0.95f, HaaTextMode.Ui, HaaTextReasons.None, 1));
        var reco = new HaaTextOcrRecognizer(sessions, () => engine);

        // 1. Explicit empty / whitespace expected must fail closed with zero OCR calls
        string[] invalidParams =
        [
            """{"expected":[""]}""",
            """{"expected":""}""",
            """{"expected":["  "]}""",
            """{"expected":"   "}"""
        ];

        foreach (var customParam in invalidParams)
        {
            engine.Calls.Clear();
            var singleCtx = new StubUtilsOcrContext("商店", singleRoi) { CachedFrame = frame };
            var singleRes = reco.Analyze(singleCtx, new MaaRecognitionParam(
                40, "Dungeon.Activity.Choice", HaaTextOcrRecognizer.HandlerName, customParam, frame, singleRoi));
            Assert.False(singleRes.Matched);
            Assert.Equal(0, engine.Calls.Count);
            Assert.Equal(0, singleCtx.UtilsOcrCallCount);

            var multiCtx = new StubUtilsOcrContext("商店", detectedBox)
            {
                CachedFrame = frame,
                DetectedItems = [new MaaOcrItem("商店", detectedBox, 0.99)]
            };
            var multiRes = reco.Analyze(multiCtx, new MaaRecognitionParam(
                41, "Dungeon.Activity.Choice.Multi", HaaTextOcrRecognizer.HandlerName, customParam, frame, multiRoi));
            Assert.False(multiRes.Matched);
            Assert.Equal(0, engine.Calls.Count);
            Assert.Equal(0, multiCtx.UtilsOcrCallCount);
        }

        // 2. Omitted "expected" and explicit empty array [] must preserve unconstrained best read
        string[] unconstrainedParams =
        [
            "{}",
            """{"expected":[]}"""
        ];

        foreach (var customParam in unconstrainedParams)
        {
            engine.Calls.Clear();
            var singleCtx = new StubUtilsOcrContext("商店", singleRoi) { CachedFrame = frame };
            var singleRes = reco.Analyze(singleCtx, new MaaRecognitionParam(
                42, "Unconstrained.Single", HaaTextOcrRecognizer.HandlerName, customParam, frame, singleRoi));
            Assert.True(singleRes.Matched);
            Assert.Equal(1, engine.Calls.Count);
            Assert.Equal("商店", JsonNode.Parse(singleRes.DetailJson)!.AsObject()["text"]!.GetValue<string>());

            engine.Calls.Clear();
            var multiCtx = new StubUtilsOcrContext("商店", detectedBox)
            {
                CachedFrame = frame,
                DetectedItems = [new MaaOcrItem("商店", detectedBox, 0.99)]
            };
            var multiRes = reco.Analyze(multiCtx, new MaaRecognitionParam(
                43, "Unconstrained.Multi", HaaTextOcrRecognizer.HandlerName, customParam, frame, multiRoi));
            Assert.True(multiRes.Matched);
            Assert.Equal(detectedBox, multiRes.Box);
            Assert.Equal(1, engine.Calls.Count);
            Assert.Equal("商店", JsonNode.Parse(multiRes.DetailJson)!.AsObject()["text"]!.GetValue<string>());
        }

        // 3. Mixed array containing empty entry alongside a valid entry still matches the valid entry
        engine.Calls.Clear();
        var mixedCtx = new StubUtilsOcrContext("商店", singleRoi) { CachedFrame = frame };
        var mixedRes = reco.Analyze(mixedCtx, new MaaRecognitionParam(
            44, "Mixed.Expected", HaaTextOcrRecognizer.HandlerName, """{"expected":["","商店"]}""", frame, singleRoi));
        Assert.True(mixedRes.Matched);
        Assert.Equal(1, engine.Calls.Count);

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
        var formCtx = new StubUtilsOcrContext("unused", default) { SessionKey = "s-en", CachedFrame = modalFrame };
        var boxResult = formation.FindActiveModalRowBox(formCtx, modalFrame, "en");
        Assert.True(boxResult.HasValue);
        Assert.Equal(FormationAction.TeamModalRowBtnRois[1], boxResult!.Value);
        Assert.Equal(0, formCtx.UtilsOcrCallCount);

        // 4. SelectSupportAction: auxiliary OCR (QuestTitleRoi, ActiveTabLabelRoi, InfoToggleButtonRoi, LoadingRoi)
        //    routes to IHaaTextOcrEngine first with zero UtilsOCR calls.
        using var tmp = new TempDir();
        var ssSessions = new NativeSessionStore();
        ssSessions.BeginRun("s-ss-cuda", Path.Combine(tmp.Root, "ss_cuda.session.json"));
        using var ssEngine = new FakeMultiHeadOcrEngine(true, (crop, _, mode, _) =>
        {
            var questOff = modalFrame.Stride * SelectSupportAction.QuestTitleRoi.Y + SelectSupportAction.QuestTitleRoi.X * 3;
            var tabBotOff = modalFrame.Stride * SelectSupportAction.ActiveTabBottomRoi.Y + SelectSupportAction.ActiveTabBottomRoi.X * 3;
            var tabOff = modalFrame.Stride * SelectSupportAction.ActiveTabLabelRoi.Y + SelectSupportAction.ActiveTabLabelRoi.X * 3;
            var infoOff = modalFrame.Stride * SelectSupportAction.InfoToggleButtonRoi.Y + SelectSupportAction.InfoToggleButtonRoi.X * 3;
            var loadOff = modalFrame.Stride * SelectSupportAction.LoadingRoi.Y + SelectSupportAction.LoadingRoi.X * 3;
            if (crop.OffsetBytes == questOff)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "火属性超级", 0.96f, 0.91f, mode, HaaTextReasons.None, 1);
            if (crop.OffsetBytes == tabBotOff)
                return new HaaTextReadResult(HaaTextStatus.Accepted, "水", 0.97f, 0.92f, mode, HaaTextReasons.None, 1);
            if (crop.OffsetBytes == tabOff)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
            if (crop.OffsetBytes == infoOff)
            {
                // P2-4: Auto misses the digit ('信息'); must fall through to Wide which returns '信息2'!
                if (mode == HaaTextMode.Auto)
                    return new HaaTextReadResult(HaaTextStatus.Accepted, "信息", 0.91f, 0.88f, mode, HaaTextReasons.None, 1);
                return new HaaTextReadResult(HaaTextStatus.Accepted, "信息2", 0.97f, 0.92f, mode, HaaTextReasons.None, 1);
            }
            if (crop.OffsetBytes == loadOff)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.NonText, 1);
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.LowConfidence, 1);
        });
        var ssAction = new SelectSupportAction(tmp.Root, ssSessions, tinyOcr: ssEngine, replayDumpPathOverride: "");
        var ssCtx = new ScriptedWave2ActionContext { SessionKey = "s-ss-cuda" };
        ssCtx.Frames.Add(modalFrame);
        var utilsOcrCalls = 0;
        var pageItems = Wave3ActionTests.MakeSupportPageOcr("CudaFriend", 100, 240, 80, 12000, 7500, isFriend: true);
        ssCtx.OnRunRecognition = (entry, _, overrideJson) =>
        {
            if (entry == "UtilsOCR")
            {
                // Only SupportListOcrRoi (x=40) should call UtilsOCR; QuestTitle(920), ActiveTab(10), InfoToggle(913), Loading(1140) use HaaTextOcr!
                if (!overrideJson.Contains("[40,", StringComparison.Ordinal))
                    utilsOcrCalls++;
                else if (ssCtx.ClickedPoints.All(p => p.Y <= 165))
                    return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(40, 165, 960, 545), "{}", [], pageItems);
            }
            return null;
        };
        var ssRule = """{"rule":{"search_level":"preferred","max_pages_per_tab":1,"sort":{"mode":"atk","descending":true},"fallback":"fail"}}""";
        Assert.True(ssAction.Run(ssCtx, new MaaActionParam(1, "SelectSupport.CudaAux", "SelectSupport", ssRule, 0, default)));
        Assert.Equal(0, utilsOcrCalls, "SelectSupport auxiliary ROIs must route to IHaaTextOcrEngine without UtilsOCR.");
        Assert.True(ssEngine.Calls.Count >= 3, "Expected QuestTitle, ActiveTabLabel, and InfoToggleButton calls on IHaaTextOcrEngine.");
        ssSessions.EndRun("s-ss-cuda");

        return Task.CompletedTask;
    }

    private static Task TestCudaEnvFlagParsingAsync()
    {
        var prevCuda = Environment.GetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, null);
            Assert.True(HaaTextOcrBridge.IsCudaEnvEnabled(), "Expected HAA_OCR_CUDA unset to default to true.");
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, "");
            Assert.True(HaaTextOcrBridge.IsCudaEnvEnabled(), "Expected empty HAA_OCR_CUDA to default to true.");
            foreach (var offVal in new[] { "0", "false", "FALSE", "off", "no", "cpu" })
            {
                Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, offVal);
                Assert.False(HaaTextOcrBridge.IsCudaEnvEnabled(), $"Expected HAA_OCR_CUDA='{offVal}' to disable CUDA.");
            }
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, "1");
            Assert.True(HaaTextOcrBridge.IsCudaEnvEnabled());
        }
        finally
        {
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, prevCuda);
        }
        return Task.CompletedTask;
    }

    private static Task TestLiveHaaTextOcrBridgeAsync()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Live HaaTextOcrBridge test requires Windows.");

        var liveDir = ResolveLiveHaa32MultiDirectory();
        if (liveDir is null)
            Assert.Skip("Live HAA32-multi directory not found on this host.");

        var prevLegacy = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevOcr = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        var prevCuda = Environment.GetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar);
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        try
        {
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, null);

            using var bridge = new HaaTextOcrBridge(Directory.GetCurrentDirectory(), explicitDirectory: liveDir);
            Assert.True(bridge.IsAvailable, $"Expected haa_text.dll to load from '{liveDir}': {bridge.StatusDetail}");
            Assert.Contains(TinyOcrBridge.VariantHaa32Multi, bridge.StatusDetail);
            Assert.True(
                bridge.DeviceInfo.Contains("CUDA", StringComparison.OrdinalIgnoreCase) ||
                bridge.DeviceInfo.Contains("CPU", StringComparison.OrdinalIgnoreCase),
                $"Expected DeviceInfo to report CUDA or CPU, got '{bridge.DeviceInfo}'.");
            Console.WriteLine($"  [HAA32-multi] Default open device='{bridge.DeviceInfo}', status='{bridge.StatusDetail}'");

            using var cpuBridge = new HaaTextOcrBridge(Directory.GetCurrentDirectory(), explicitDirectory: liveDir, preferCuda: false);
            Assert.True(cpuBridge.IsAvailable);
            Assert.Contains("CPU", cpuBridge.DeviceInfo);

            // Verify NativeAgentCatalog logs StatusDetail (including device=...) when initializing HaaTextOcrBridge
            var regLogs = new List<string>();
            using var reg = NativeAgentCatalog.Default.CreateRegistry(
                Directory.GetCurrentDirectory(),
                "all",
                new NativeAgentOptions(TinyOcrDirectory: liveDir, Log: msg => regLogs.Add(msg)));
            Assert.True(reg.TryGetRecognition(HaaTextOcrRecognizer.HandlerName, out var reco));
            reco!.Analyze(
                new StubUtilsOcrContext("unused", new MaaRect(0, 0, 160, 36)),
                new MaaRecognitionParam(1, "Log.Check", HaaTextOcrRecognizer.HandlerName, "{}", new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3), new MaaRect(0, 0, 160, 36)));
            Assert.True(regLogs.Any(l => l.Contains("device=", StringComparison.Ordinal) && l.Contains(bridge.DeviceInfo, StringComparison.Ordinal)),
                $"Expected NativeAgentCatalog log to include device='{bridge.DeviceInfo}'. Logs: {string.Join(" | ", regLogs)}");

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
            Environment.SetEnvironmentVariable(HaaTextOcrBridge.CudaEnvVar, prevCuda);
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
