using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Customization;

namespace Haa.Engine.NativeAgent.Tests;

internal static class Phase2CustomizationTests
{
    public static void Register(List<(string Name, Func<Task> Body)> tests)
    {
        tests.Add(("Phase2: LayoutConfigV1 scaling across 720p/1080p/1440p/1600x1000/2560x1080 and clamping", TestLayoutConfigScalingAsync));
        tests.Add(("Phase2: LayoutConfigV1 schema, ROI, threshold, and timeout validation", TestLayoutConfigValidationAsync));
        tests.Add(("Phase2: NativeAssetLocator.ResolveLayoutConfigPath workspace override precedence", TestLayoutConfigLocatorPrecedenceAsync));
        tests.Add(("Phase2: StopConditionVm compilation, evaluation, drops lookup, and bounds enforcement", TestStopConditionVmCompileAndEvaluateAsync));
        tests.Add(("Phase2: StopConditionVm Evaluate hot loop allocates 0 bytes", TestStopConditionVmZeroAllocHotLoopAsync));
    }

    private static Task TestLayoutConfigScalingAsync()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "referenceWidth": 1280,
          "referenceHeight": 720,
          "rois": {
            "full": { "rect": [0.0, 0.0, 1.0, 1.0], "normalized": true },
            "toolbar": [0, 0, 640, 66],
            "center_box": { "x": 320, "y": 180, "width": 640, "height": 360 }
          },
          "thresholds": {
            "match_default": 0.85,
            "strict": 1.0
          },
          "timeoutsMs": {
            "battle_loop": 30000,
            "quick": 50
          }
        }
        """;

        var parsed = LayoutConfigV1.Parse(json);
        Assert.True(parsed.IsValid, parsed.Error);
        var cfg = parsed.Config!;
        Assert.Equal(1, cfg.SchemaVersion);
        Assert.Equal(1280, cfg.ReferenceWidth);
        Assert.Equal(720, cfg.ReferenceHeight);

        // 1280x720 (1:1)
        Assert.Equal(new MaaRect(0, 0, 1280, 720), cfg.ScaleRoi("full", 1280, 720));
        Assert.Equal(new MaaRect(0, 0, 640, 66), cfg.ScaleRoi("toolbar", 1280, 720));
        Assert.Equal(new MaaRect(320, 180, 640, 360), cfg.ScaleRoi("center_box", 1280, 720));

        // 1920x1080 (1.5x)
        Assert.Equal(new MaaRect(0, 0, 1920, 1080), cfg.ScaleRoi("full", 1920, 1080));
        Assert.Equal(new MaaRect(0, 0, 960, 99), cfg.ScaleRoi("toolbar", 1920, 1080));
        Assert.Equal(new MaaRect(480, 270, 960, 540), cfg.ScaleRoi("center_box", 1920, 1080));

        // 2560x1440 (2.0x)
        Assert.Equal(new MaaRect(0, 0, 2560, 1440), cfg.ScaleRoi("full", 2560, 1440));
        Assert.Equal(new MaaRect(0, 0, 1280, 132), cfg.ScaleRoi("toolbar", 2560, 1440));
        Assert.Equal(new MaaRect(640, 360, 1280, 720), cfg.ScaleRoi("center_box", 2560, 1440));

        // 1600x1000 (16:10 -> scale=1.25, active 1600x900, letterbox offsetY=50)
        Assert.Equal(new MaaRect(0, 50, 1600, 900), cfg.ScaleRoi("full", 1600, 1000));
        Assert.Equal(new MaaRect(0, 50, 800, 83), cfg.ScaleRoi("toolbar", 1600, 1000));
        Assert.Equal(new MaaRect(400, 275, 800, 450), cfg.ScaleRoi("center_box", 1600, 1000));

        // 2560x1080 (21:9 -> scale=1.5, active 1920x1080, pillarbox offsetX=320)
        Assert.Equal(new MaaRect(320, 0, 1920, 1080), cfg.ScaleRoi("full", 2560, 1080));
        Assert.Equal(new MaaRect(800, 270, 960, 540), cfg.ScaleRoi("center_box", 2560, 1080));

        // Tiny viewport clamping check: must stay within [0..targetWidth] / [0..targetHeight]
        var tiny = cfg.ScaleRoi("full", 3, 5);
        Assert.True(tiny.X >= 0 && tiny.Y >= 0 && tiny.X + tiny.Width <= 3 && tiny.Y + tiny.Height <= 5);

        Assert.Close(0.85, cfg.GetThreshold("match_default", 0.5), 1e-9);
        Assert.Close(0.75, cfg.GetThreshold("missing", 0.75), 1e-9);
        Assert.Equal(30000, cfg.GetTimeoutMs("battle_loop", 1000));
        Assert.Equal(1234, cfg.GetTimeoutMs("missing", 1234));
        Assert.False(cfg.TryScaleRoi("nonexistent", 1280, 720, out _));

        // Top-level normalized=true and custom referenceWidth/Height (default fallback check too)
        var normTop = LayoutConfigV1.Parse("""
        {
          "schemaVersion": 1,
          "normalized": true,
          "rois": {
            "half": [0.25, 0.25, 0.5, 0.5]
          }
        }
        """);
        Assert.True(normTop.IsValid, normTop.Error);
        Assert.Equal(1280, normTop.Config!.ReferenceWidth);
        Assert.Equal(720, normTop.Config.ReferenceHeight);
        Assert.Equal(new MaaRect(320, 180, 640, 360), normTop.Config.Rois["half"].ScaleToViewport(1280, 720));

        return Task.CompletedTask;
    }

    private static Task TestLayoutConfigValidationAsync()
    {
        // schemaVersion checks
        Assert.False(LayoutConfigV1.Parse("""{}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 2}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1.5}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": "1"}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""not json""").IsValid);

        // referenceWidth / referenceHeight checks
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "referenceWidth": 0}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "referenceHeight": -720}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "referenceWidth": 1280.5}""").IsValid);

        // ROI bounds checks
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "rois": {"bad": [-1, 0, 10, 10]}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "rois": {"bad": [0, 0, 0, 10]}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "rois": {"bad": [1200, 0, 100, 10]}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "normalized": true, "rois": {"bad": [0.5, 0.5, 0.6, 0.1]}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "rois": {"bad": [1, 2, 3]}}""").IsValid);

        // Threshold bounds (0, 1]
        Assert.True(LayoutConfigV1.Parse("""{"schemaVersion": 1, "thresholds": {"a": 0.0001, "b": 1.0}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "thresholds": {"a": 0.0}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "thresholds": {"a": -0.5}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "thresholds": {"a": 1.01}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "thresholds": {"a": "0.8"}}""").IsValid);

        // Timeout bounds [50, 600_000]
        Assert.True(LayoutConfigV1.Parse("""{"schemaVersion": 1, "timeoutsMs": {"min": 50, "max": 600000}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "timeoutsMs": {"low": 49}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "timeoutsMs": {"high": 600001}}""").IsValid);
        Assert.False(LayoutConfigV1.Parse("""{"schemaVersion": 1, "timeoutsMs": {"frac": 100.5}}""").IsValid);

        return Task.CompletedTask;
    }

    private static Task TestLayoutConfigLocatorPrecedenceAsync()
    {
        using var wsTmp = new TempDir();
        using var assetsTmp = new TempDir();

        var locator = new NativeAssetLocator(wsTmp.Root, assetsTmp.Root);
        Assert.Equal((string?)null, locator.ResolveLayoutConfigPath());

        var assetsDataDir = Path.Combine(assetsTmp.Root, "data");
        Directory.CreateDirectory(assetsDataDir);
        var assetsLayout = Path.Combine(assetsDataDir, NativeAssetLocator.LayoutConfigFileName);
        File.WriteAllText(assetsLayout, """{"schemaVersion":1,"thresholds":{"src":0.5}}""");

        Assert.Equal(Path.GetFullPath(assetsLayout), locator.ResolveLayoutConfigPath());

        // Workspace override must win over <assets>/data/layout.v1.json
        var overridesDir = Path.Combine(wsTmp.Root, "overrides");
        Directory.CreateDirectory(overridesDir);
        var overrideLayout = Path.Combine(overridesDir, NativeAssetLocator.LayoutConfigFileName);
        File.WriteAllText(overrideLayout, """{"schemaVersion":1,"thresholds":{"src":0.9}}""");

        var resolved = locator.ResolveLayoutConfigPath();
        Assert.Equal(Path.GetFullPath(overrideLayout), resolved);

        var loaded = LayoutConfigV1.LoadFromFile(resolved!);
        Assert.True(loaded.IsValid, loaded.Error);
        Assert.Close(0.9, loaded.Config!.GetThreshold("src", 0.0), 1e-9);

        return Task.CompletedTask;
    }

    private static Task TestStopConditionVmCompileAndEvaluateAsync()
    {
        var drops = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["dragon_fang"] = 6,
            ["void_dust"] = 2
        };

        var obs = new RunProgressObservation
        {
            SpentAp = 120,
            Runs = 5,
            RemainingAp = 25,
            PotionsUsed = 2,
            ElapsedSec = 312.5,
            Drops = drops
        };

        // Combined arithmetic, comparisons, boolean operators, and indexed drop lookup
        var (ok1, prog1, err1) = StopConditionVm.Compile(
            """(runs >= 5 && spent_ap + potions_used * 10 > 130) or drops["dragon_fang"] == 6""");
        Assert.True(ok1, err1);
        Assert.NotNull(prog1);
        Assert.Equal(StopConditionVm.BytecodeFormatVersion, prog1!.FormatVersion);
        Assert.True(prog1.Evaluate(obs));

        // Precedence & negation
        var (ok2, prog2, err2) = StopConditionVm.Compile(
            """not (remaining_ap < 20) and !(potions_used > 2) and drops['void_dust'] * 3 + 1 == 7""");
        Assert.True(ok2, err2);
        Assert.True(prog2!.Evaluate(obs));

        // Missing drop key returns 0
        var (ok3, prog3, err3) = StopConditionVm.Compile("""drops["missing_item"] == 0 && elapsed_sec >= 312.5""");
        Assert.True(ok3, err3);
        Assert.True(prog3!.Evaluate(obs));

        // Duplicate drop keys interned once in StringPool
        var (ok4, prog4, err4) = StopConditionVm.Compile("""drops["dragon_fang"] >= 1 && drops["dragon_fang"] <= 10""");
        Assert.True(ok4, err4);
        Assert.Equal(1, prog4!.StringPool.Length);
        Assert.Equal("dragon_fang", prog4.StringPool[0]);
        Assert.True(prog4.Evaluate(obs));

        // DropLookup delegate fallback when Drops is null
        var lookupObs = new RunProgressObservation
        {
            Runs = 3,
            DropLookup = static key => key == "medal" ? 12 : 0
        };
        var (ok5, prog5, err5) = StopConditionVm.Compile("""drops["medal"] >= 10 && runs == 3""");
        Assert.True(ok5, err5);
        Assert.True(prog5!.Evaluate(lookupObs));

        // Unary minus and leading-dot decimals
        var (ok6, prog6, err6) = StopConditionVm.Compile("""-runs < -4 && elapsed_sec > .5""");
        Assert.True(ok6, err6);
        Assert.True(prog6!.Evaluate(obs));

        // Malformed expression rejections
        string[] invalidExprs =
        [
            "",
            "   ",
            "runs + 1",
            "42",
            "unknown_field >= 1",
            "runs = 5",
            "runs >= 5 & spent_ap > 0",
            "runs >= 5 | spent_ap > 0",
            "(runs >= 5",
            "runs >= 5)",
            "drops[123] >= 1",
            """drops[""] >= 1""",
            """drops["unclosed >= 1""",
            "!(runs + 1)",
            "(runs >= 5) + 1 >= 1",
            "1 < runs < 10",
            "runs / 2 >= 1"
        ];

        foreach (var bad in invalidExprs)
        {
            var res = StopConditionVm.Compile(bad);
            Assert.False(res.IsValid, $"Expected invalid expression to fail compile: '{bad}'");
            Assert.NotNull(res.Error);
        }

        // MaxExpressionLength = 512
        var ok512 = "runs >= " + new string('1', 512 - "runs >= ".Length);
        Assert.Equal(512, ok512.Length);
        // 512 length is within bound (may overflow double -> choose valid expression of length 512)
        var pad = new string(' ', 512 - "runs >= 1".Length);
        var valid512 = "runs >= 1" + pad;
        // Wait: Compile trims input, so construct non-whitespace 512-char expression
        var expr512 = "(" + new string(' ', 512 - 11) + "runs >= 1)";
        Assert.Equal(512, expr512.Length);
        Assert.True(StopConditionVm.Compile(expr512).IsValid);

        var expr513 = "(" + new string(' ', 513 - 11) + "runs >= 1)";
        Assert.Equal(513, expr513.Length);
        var lenFail = StopConditionVm.Compile(expr513);
        Assert.False(lenFail.IsValid);
        Assert.Contains("512", lenFail.Error!);

        // MaxAstDepth = 32 (root ParseOr is depth 1, so 31 nested parens = depth 32 -> valid; 32 nested parens = depth 33 -> rejected)
        var depth32 = new string('(', 31) + "runs >= 1" + new string(')', 31);
        Assert.True(StopConditionVm.Compile(depth32).IsValid);

        var depth33 = new string('(', 32) + "runs >= 1" + new string(')', 32);
        var depthFail = StopConditionVm.Compile(depth33);
        Assert.False(depthFail.IsValid);
        Assert.Contains("32", depthFail.Error!);

        // MaxInstructions = 128: 33 comparisons joined by && => 33*3 + 32 = 131 instructions > 128 -> rejected
        var tooManyClauses = string.Join(" && ", Enumerable.Repeat("runs>=1", 33));
        Assert.True(tooManyClauses.Length <= StopConditionVm.MaxExpressionLength);
        var instFail = StopConditionVm.Compile(tooManyClauses);
        Assert.False(instFail.IsValid);
        Assert.Contains("128", instFail.Error!);

        return Task.CompletedTask;
    }

    private static Task TestStopConditionVmZeroAllocHotLoopAsync()
    {
        var (ok, prog, err) = StopConditionVm.Compile(
            """(runs >= 10 && spent_ap + potions_used * 5 >= 200) || (drops["dragon_fang"] >= 5 && elapsed_sec > 60.0) || remaining_ap < 15""");
        Assert.True(ok, err);
        Assert.NotNull(prog);

        var drops = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["dragon_fang"] = 3,
            ["other"] = 9
        };

        var dictObs = new RunProgressObservation
        {
            SpentAp = 150,
            Runs = 8,
            RemainingAp = 30,
            PotionsUsed = 1,
            ElapsedSec = 120.0,
            Drops = drops
        };

        var delegateObs = new RunProgressObservation
        {
            SpentAp = 150,
            Runs = 8,
            RemainingAp = 30,
            PotionsUsed = 1,
            ElapsedSec = 120.0,
            DropLookup = static key => key == "dragon_fang" ? 6 : 0
        };

        // Warm up JIT before measuring thread allocations
        _ = prog!.Evaluate(dictObs);
        _ = prog.Evaluate(delegateObs);

        var dictBefore = GC.GetAllocatedBytesForCurrentThread();
        var hits = 0;
        for (var i = 0; i < 10_000; i++)
        {
            if (prog.Evaluate(dictObs))
                hits++;
        }
        var dictAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, hits);
        Assert.Equal(0L, dictAfter - dictBefore, "Expected 0 heap bytes allocated in Evaluate hot loop with Drops dictionary.");

        var delBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++)
        {
            if (prog.Evaluate(delegateObs))
                hits++;
        }
        var delAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(10_000, hits);
        Assert.Equal(0L, delAfter - delBefore, "Expected 0 heap bytes allocated in Evaluate hot loop with DropLookup delegate.");

        return Task.CompletedTask;
    }
}
