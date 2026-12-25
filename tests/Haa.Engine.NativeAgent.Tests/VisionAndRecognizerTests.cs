using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

internal static class VisionAndRecognizerTests
{
    public static Task TestAvatarIndexV2ErrorHandlingAsync()
    {
        using var tmp = new TempDir();

        // 1. Missing file fails closed cleanly
        var missing = AvatarIndexV2.TryLoad(Path.Combine(tmp.Root, "missing.npz"), out var errMissing);
        Assert.True(missing is null);
        Assert.NotNull(errMissing);
        Assert.Contains("not found", errMissing!);

        // 2. Corrupt non-ZIP bytes fail closed cleanly
        var corruptPath = Path.Combine(tmp.Root, "corrupt.npz");
        File.WriteAllBytes(corruptPath, [0x01, 0x02, 0x03, 0x04, 0x05]);
        var corrupt = AvatarIndexV2.TryLoad(corruptPath, out var errCorrupt);
        Assert.True(corrupt is null);
        Assert.NotNull(errCorrupt);

        // 3. Empty ZIP archive fails closed cleanly
        var emptyZipPath = Path.Combine(tmp.Root, "empty.npz");
        using (var zip = ZipFile.Open(emptyZipPath, ZipArchiveMode.Create)) { }
        var emptyZip = AvatarIndexV2.TryLoad(emptyZipPath, out var errEmpty);
        Assert.True(emptyZip is null);
        Assert.Contains("no .npy", errEmpty!);

        // 4. Object dtype (pickle) NPY is strictly rejected
        var objNpy = BuildNpyBytes("|O", [1], new byte[8]);
        var threwPickle = false;
        try { _ = AvatarIndexV2.ParseNpy(objNpy, "evil.npy"); }
        catch (InvalidDataException) { threwPickle = true; }
        Assert.True(threwPickle, "Object dtype NPY must be rejected (allow_pickle=False).");

        // 5. Truncated NPY data is strictly rejected
        var truncNpy = BuildNpyBytes("|u1", [10], new byte[4]);
        var threwTrunc = false;
        try { _ = AvatarIndexV2.ParseNpy(truncNpy, "trunc.npy"); }
        catch (InvalidDataException) { threwTrunc = true; }
        Assert.True(threwTrunc, "Truncated NPY payload must be rejected.");

        // 6. Round-trip synthetic NPZ file via ZipArchive loads cleanly
        var npzPath = Path.Combine(tmp.Root, "synthetic_v2.npz");
        WriteSyntheticNpz(npzPath);
        var loaded = AvatarIndexV2.TryLoad(npzPath, out var loadErr);
        Assert.True(loaded is not null, $"Synthetic NPZ failed to load: {loadErr}");
        Assert.Equal(2, loaded!.FormatVersion);
        Assert.Equal(2, loaded.CharCount);
        Assert.Equal(1, loaded.ArCount);
        Assert.Equal("kyouma", loaded.GetCharName(0));
        Assert.Equal("fire", loaded.GetCharElement(0));
        Assert.Equal("ar_test", loaded.ArKeys[0]);

        return Task.CompletedTask;
    }

    public static Task TestAvatarIdentifierV2SyntheticParityAsync()
    {
        var (index, kyoumaFrame, shivaFrame, mobFireFrame, mobWaterFrame, arAlphaFrame) = BuildSyntheticIndexAndFrames();

        // 1. High-star direct fast path
        var resKyouma = AvatarIdentifierV2.IdentifyAvatar(kyoumaFrame, index);
        Assert.True(resKyouma.Matched, $"Expected kyouma match, got reason={resKyouma.Reason} score={resKyouma.Score}");
        Assert.Equal("kyouma", resKyouma.CharacterName);
        Assert.Equal(2, resKyouma.CharacterId);
        Assert.Equal("fire", resKyouma.Element);
        Assert.Equal("direct", resKyouma.MatchMode);
        Assert.False(resKyouma.IsLowstar);
        Assert.False(resKyouma.ElementUnknown);
        Assert.True(resKyouma.Score >= 0.99f, $"Expected score >= 0.99, got {resKyouma.Score}");

        // 2. 2px shifted portrait still matches via 11 alignment variants
        var shiftedKyouma = ShiftFrame(kyoumaFrame, dx: 2, dy: -2);
        var resShifted = AvatarIdentifierV2.IdentifyAvatar(shiftedKyouma, index);
        Assert.True(resShifted.Matched, $"Shifted portrait failed: {resShifted.Reason} score={resShifted.Score}");
        Assert.Equal("kyouma", resShifted.CharacterName);
        Assert.True(resShifted.Score >= 0.95f);

        // 3. Second high-star family
        var resShiva = AvatarIdentifierV2.IdentifyAvatar(shivaFrame, index);
        Assert.True(resShiva.Matched);
        Assert.Equal("shiva", resShiva.CharacterName);
        Assert.Equal("water", resShiva.Element);

        // 4. Low-star mob: Stage 3 local chroma patch RMS disambiguation selects fire vs water!
        var resMobFire = AvatarIdentifierV2.IdentifyAvatar(mobFireFrame, index);
        Assert.True(resMobFire.Matched, $"Mob fire failed: {resMobFire.Reason}");
        Assert.Equal("agent", resMobFire.CharacterName);
        Assert.Equal("fire", resMobFire.Element);
        Assert.True(resMobFire.IsLowstar);
        Assert.False(resMobFire.ElementUnknown);
        Assert.Equal("chroma_patch", resMobFire.MatchMode);

        var resMobWater = AvatarIdentifierV2.IdentifyAvatar(mobWaterFrame, index);
        Assert.True(resMobWater.Matched, $"Mob water failed: {resMobWater.Reason}");
        Assert.Equal("agent", resMobWater.CharacterName);
        Assert.Equal("water", resMobWater.Element);
        Assert.Equal("chroma_patch", resMobWater.MatchMode);

        // 5. Low-star desaturated grayscale crop -> safe family_only degradation (low_chroma)
        var grayMob = DesaturateFrame(mobFireFrame);
        var resGray = AvatarIdentifierV2.IdentifyAvatar(grayMob, index);
        Assert.True(resGray.Matched);
        Assert.Equal("agent", resGray.CharacterName);
        Assert.True(resGray.ElementUnknown);
        Assert.True(resGray.Element is null);
        Assert.Equal("family_only", resGray.MatchMode);

        // 5b. Low-star extreme over-saturated chroma -> safe family_only degradation (color_gain)
        var overSatMob = ScaleChromaFrame(mobFireFrame, 2.5f);
        var resOverSat = AvatarIdentifierV2.IdentifyAvatar(overSatMob, index);
        Assert.True(resOverSat.Matched);
        Assert.Equal("agent", resOverSat.CharacterName);
        Assert.True(resOverSat.ElementUnknown);
        Assert.Equal("family_only", resOverSat.MatchMode);
        Assert.Equal("color_gain", resOverSat.Reason);

        // 6. Low-star weak/ambiguous midpoint chroma -> safe family_only degradation (chroma_weak)
        var midMob = BlendFrames(mobFireFrame, mobWaterFrame, 0.5f);
        var resMid = AvatarIdentifierV2.IdentifyAvatar(midMob, index);
        Assert.True(resMid.Matched);
        Assert.Equal("agent", resMid.CharacterName);
        Assert.True(resMid.ElementUnknown);
        Assert.Equal("family_only", resMid.MatchMode);
        Assert.Equal("chroma_weak", resMid.Reason);

        // 7. Invalid tiny crop & blank/unrelated noise rejected cleanly
        var tiny = new MaaBgrFrame(new byte[4 * 4 * 3], 4, 4, 3);
        var resTiny = AvatarIdentifierV2.IdentifyAvatar(tiny, index);
        Assert.False(resTiny.Matched);
        Assert.Equal("invalid_crop", resTiny.Reason);

        var noise = CreateNoiseFrame(96, 96, seed: 42);
        var resNoise = AvatarIdentifierV2.IdentifyAvatar(noise, index);
        Assert.False(resNoise.Matched);
        Assert.Equal("rejected", resNoise.MatchMode);

        // 8. AR identification
        var resAr = AvatarIdentifierV2.IdentifyAr(arAlphaFrame, index);
        Assert.True(resAr.Matched, $"AR match failed: score={resAr.Score} margin={resAr.Margin}");
        Assert.Equal("ar_alpha", resAr.ArKey);
        Assert.True(resAr.Score >= 0.99f);

        var resArNoise = AvatarIdentifierV2.IdentifyAr(noise, index);
        Assert.False(resArNoise.Matched);

        // 9. VerifyCharacterPortrait: accepts matching portrait, rejects mismatched portrait, fails open on blank/null
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(kyoumaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.False(AvatarIdentifierV2.VerifyCharacterPortrait(shivaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(new MaaBgrFrame(new byte[96 * 96 * 3], 96, 96, 3), new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(shivaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index: null));

        return Task.CompletedTask;
    }

    public static Task TestAvatarIdentifierV2RealIndexAndBenchmarkAsync()
    {
        var npzPath = ResolveLocalRealIndexPath();
        if (npzPath is null)
        {
            Console.WriteLine("  [SKIP] Real avatar_descriptors_v2.npz not found (sibling repo absent on CI); skipping real-index parity benchmark.");
            return Task.CompletedTask;
        }

        var loadSw = Stopwatch.StartNew();
        var index = AvatarIndexV2.Load(npzPath);
        loadSw.Stop();

        Assert.Equal(4091, index.CharCount);
        Assert.Equal(294, index.ArCount);
        Assert.Equal(48, index.CharSvdDim);
        Assert.Equal(32, index.ArSvdDim);
        Assert.Equal(89, index.BankByGroup.Count);

        // Reconstruct a real high-star portrait (index 0: aegipan #01) and a real AR card (index 0)
        // from the stored Y24/C8 planes to verify full-bank 4,091-entry search + exact top-1 recall!
        var highIdx = 0;
        for (var i = 0; i < index.CharCount; i++)
        {
            if (!index.CharIsLowstar[i]) { highIdx = i; break; }
        }
        var highCrop = ReconstructBgrFromY24C8(
            index.CharY24.AsSpan(highIdx * 576, 576),
            index.CharC8.AsSpan(highIdx * 128, 128),
            96, 96);

        var highHit = AvatarIdentifierV2.IdentifyAvatar(highCrop, index);
        Assert.True(highHit.Matched, $"Real index high-star match failed: reason={highHit.Reason} score={highHit.Score}");
        Assert.Equal(index.GetCharName(highIdx), highHit.CharacterName);
        Assert.Equal(index.CharIds[highIdx], highHit.CharacterId);
        Assert.Equal("direct", highHit.MatchMode);
        Assert.True(highHit.Score >= 0.96f, $"Expected real high-star score >= 0.96, got {highHit.Score}");

        // Verify a second high-star portrait further down the bank
        var midHighIdx = 1500;
        while (midHighIdx < index.CharCount && index.CharIsLowstar[midHighIdx])
            midHighIdx++;
        var midHighCrop = ReconstructBgrFromY24C8(
            index.CharY24.AsSpan(midHighIdx * 576, 576),
            index.CharC8.AsSpan(midHighIdx * 128, 128),
            96, 96);
        var midHit = AvatarIdentifierV2.IdentifyAvatar(midHighCrop, index);
        Assert.True(midHit.Matched, $"Real index mid high-star match failed: reason={midHit.Reason}");
        Assert.Equal(index.GetCharName(midHighIdx), midHit.CharacterName);
        Assert.Equal(index.CharIds[midHighIdx], midHit.CharacterId);

        // Verify AR identification against real 294-entry AR bank
        var arCrop = ReconstructBgrFromY24C8(
            index.ArY24.AsSpan(0, 576),
            index.ArC8.AsSpan(0, 128),
            96, 96);
        var arHit = AvatarIdentifierV2.IdentifyAr(arCrop, index);
        Assert.True(arHit.Matched, $"Real index AR match failed: score={arHit.Score} margin={arHit.Margin}");
        Assert.Equal(index.ArKeys[0], arHit.ArKey);

        // Benchmark real matching latency (50 warmup calls so Tier 1 JIT SIMD is active + 100 timed calls against 4,091 chars)
        for (var w = 0; w < 50; w++)
            _ = AvatarIdentifierV2.IdentifyAvatar(w % 2 == 0 ? highCrop : midHighCrop, index);

        const int runs = 100;
        var latenciesMs = new double[runs];
        var sw = new Stopwatch();
        for (var r = 0; r < runs; r++)
        {
            sw.Restart();
            var res = AvatarIdentifierV2.IdentifyAvatar(r % 2 == 0 ? highCrop : midHighCrop, index);
            sw.Stop();
            Assert.True(res.Matched);
            latenciesMs[r] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(latenciesMs);
        var p50 = latenciesMs[runs / 2];
        var p95 = latenciesMs[(int)(runs * 0.95)];
        var mean = latenciesMs.Average();
        Console.WriteLine(
            $"  [BENCH] AvatarIdentifierV2 real index (4,091 chars, 294 ARs, load={loadSw.Elapsed.TotalMilliseconds:F1}ms): " +
            $"p50={p50:F3}ms, mean={mean:F3}ms, p95={p95:F3}ms");
        Assert.True(p50 < 15.0, $"Expected AvatarIdentifierV2 p50 < 15ms, got {p50:F3}ms");

        return Task.CompletedTask;
    }

    public static Task TestTraverseMatchRecognizerUnitAsync()
    {
        // 1. Skin extraction parity
        Assert.Equal("skin2", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/skin2/icon_kyouma02_skin2.png"));
        Assert.Equal("default", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/default/icon_kyouma02_default.png"));
        Assert.Equal("skin1", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/icon_skin1_extra.png"));
        Assert.Equal("icon_plain", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/icon_plain.png"));

        // 2. Single-target early stop (count >= 40 skips remaining templates) & dominance pass
        var meta = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
            {
                ["kyouma"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["02"] = "character/kyouma/02" }
            },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["ar_x"] = "ar/ar_x.png" });

        var callCount = 0;
        var ctx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (_, _, overrideJson) =>
            {
                callCount++;
                if (overrideJson.Contains("t1.png", StringComparison.Ordinal))
                {
                    return new MaaRecognitionDetail(1, "UtilsFeatureMatch", "FeatureMatch", true,
                        new MaaRect(480, 150, 96, 96),
                        """{"filtered":[{"box":[480,150,96,96],"count":45}]}""", [], []);
                }
                return new MaaRecognitionDetail(2, "UtilsFeatureMatch", "FeatureMatch", false, null, "{}", [], []);
            }
        };

        var reco = new TraverseMatchRecognizer(
            workspaceRoot: "",
            metadata: meta,
            imageBaseDir: "",
            templateEnumerator: _ => ["character/kyouma/02/default/t1.png", "character/kyouma/02/skin1/t2.png"],
            pathExistsOverride: _ => true);

        var frame = ScriptedWave2ActionContext.CreateFrame("blank_720p");
        var res = reco.Analyze(ctx, new MaaRecognitionParam(1, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2,"single_target":true}""", frame, default));
        Assert.True(res.Matched);
        Assert.Equal(1, callCount, "single_target with count >= 40 must early-stop after first template.");
        Assert.Equal(new MaaRect(480, 150, 96, 96), res.Box);

        // 3. Single-target weak hit (count < 32) rejected by AvatarIdentifierV2 portrait verification
        var (index, _, shivaFrame, _, _, _) = BuildSyntheticIndexAndFrames();
        var ctxWeak = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (_, _, _) => new MaaRecognitionDetail(1, "UtilsFeatureMatch", "FeatureMatch", true,
                new MaaRect(10, 10, 96, 96),
                """{"filtered":[{"box":[10,10,96,96],"count":22}]}""", [], [])
        };
        var bigWithShiva = BlitIntoFrame(1280, 720, shivaFrame, 10, 10);
        var recoWithV2 = new TraverseMatchRecognizer(
            workspaceRoot: "",
            metadata: meta,
            avatarIndexProvider: () => index,
            imageBaseDir: "",
            templateEnumerator: _ => ["character/kyouma/02/default/t1.png"],
            pathExistsOverride: _ => true);

        var rejectedWeak = recoWithV2.Analyze(ctxWeak, new MaaRecognitionParam(2, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2,"single_target":true}""", bigWithShiva, default));
        Assert.False(rejectedWeak.Matched, "Weak border-only FeatureMatch on wrong portrait must be rejected by AvatarIdentifierV2.");

        // 4. .png -> .jpg fallback on disk
        using var tmp = new TempDir();
        var imgRoot = Path.Combine(tmp.Root, "assets", "resource", "base", "image");
        Directory.CreateDirectory(Path.Combine(imgRoot, "ar"));
        var jpgFile = Path.Combine(imgRoot, "ar", "ar_x.jpg");
        File.WriteAllBytes(jpgFile, [0xFF, 0xD8, 0xFF]);

        var recoDisk = new TraverseMatchRecognizer(tmp.Root, metadata: meta);
        var resolved = recoDisk.ResolveImagePath("assets/resource/base/image/ar/ar_x.png", imgRoot);
        Assert.Equal(jpgFile, resolved);

        // 5. Invalid lowstar element rejected fail-closed
        var badLow = reco.Analyze(ctx, new MaaRecognitionParam(3, "TraverseMatch", "TraverseMatch",
            """{"name":"agent","element":"invalid_elem"}""", frame, default));
        Assert.False(badLow.Matched);

        return Task.CompletedTask;
    }

    public static Task TestGroupAvatarInfoRecognizerUnitAsync()
    {
        // 1. SequenceMatcher fuzzy ratio parity
        Assert.True(GroupAvatarInfoRecognizer.FuzzyMatch("SkilI/S.A.Lv", "Skill/S.A.Lv", 0.8));
        Assert.True(GroupAvatarInfoRecognizer.FuzzyMatch("Level", "Level", 0.8));
        Assert.False(GroupAvatarInfoRecognizer.FuzzyMatch("Random", "Level", 0.8));

        // 2. AvatarIdentifierV2 fast path via slot_boxes (0 TraverseMatch calls for BOTH character and AR!)
        var (index, kyoumaFrame, _, _, _, _) = BuildSyntheticIndexAndFrames();
        var screen = BlitIntoFrame(1280, 720, kyoumaFrame, 490, 120);
        // Place AR card matching exact clamped AR ROI (x=606, y=114, w=128, h=124)
        var arAlphaRoiFrame = CreatePatternFrame(128, 124, mode: 2);
        BlitInPlace(screen, arAlphaRoiFrame, 606, 114);

        var traverseCalls = 0;
        var ctx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entry, _, _) =>
            {
                if (entry == "TraverseMatch")
                {
                    traverseCalls++;
                    return new MaaRecognitionDetail(1, entry, "Custom", false, null, "{}", [], []);
                }
                if (entry == "UtilsOCR")
                {
                    return new MaaRecognitionDetail(2, entry, "OCR", true, null, "{}",
                        FilteredResults:
                        [
                            new MaaOcrItem("75/80", new MaaRect(860, 112, 60, 20), 0.96),
                            new MaaOcrItem("90/4", new MaaRect(860, 142, 60, 20), 0.95),
                            new MaaOcrItem("5400", new MaaRect(860, 172, 60, 20), 0.97),
                            new MaaOcrItem("3900", new MaaRect(860, 202, 60, 20), 0.97)
                        ],
                        AllResults:
                        [
                            new MaaOcrItem("Level", new MaaRect(760, 110, 60, 22), 0.98),
                            new MaaOcrItem("SkilI/S.A.Lv", new MaaRect(760, 140, 100, 22), 0.96),
                            new MaaOcrItem("HP", new MaaRect(760, 170, 40, 22), 0.98),
                            new MaaOcrItem("ATK", new MaaRect(760, 200, 48, 22), 0.98)
                        ]);
                }
                return null;
            }
        };

        var reco = new GroupAvatarInfoRecognizer(workspaceRoot: "", avatarIndexProvider: () => index);
        var res = reco.Analyze(ctx, new MaaRecognitionParam(1, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"kyouma","id":2,"Level":70,"AR":{"name":"ar_alpha"},"slot_boxes":[[490,120,96,96]]}""",
            screen, default));

        Assert.True(res.Matched);
        Assert.Equal(0, traverseCalls, "AvatarIdentifierV2 fast path should identify both avatar and AR with 0 TraverseMatch calls.");
        Assert.Equal(new MaaRect(34, 99, 965, 155), res.Box);

        var detail = JsonNode.Parse(res.DetailJson)!.AsObject();
        var entry = detail["kyouma"]!["2"]!["res_0"]!.AsObject();
        Assert.Equal(75, entry["Level"]!.GetValue<int>());
        Assert.Equal(90, entry["Skill"]!.GetValue<int>());
        Assert.Equal(4, entry["S.A.Lv"]!.GetValue<int>());
        Assert.Equal(5400, entry["HP"]!.GetValue<int>());
        Assert.Equal(3900, entry["ATK"]!.GetValue<int>());
        Assert.True(entry["AR"]!["matched"]!.GetValue<bool>());
        Assert.Equal("ar_alpha", entry["AR"]!["name"]!.GetValue<string>());

        // 3. Template B partial OCR (< 4 items) never throws
        var ctxPartialB = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, _) =>
            {
                if (entryName == "TraverseMatch")
                {
                    return new MaaRecognitionDetail(1, entryName, "Custom", true, new MaaRect(490, 120, 96, 96),
                        """{"best":{"box":[490,120,96,96],"detail":{"path":"character/kyouma/02/default/a.png"}}}""", [], []);
                }
                return new MaaRecognitionDetail(2, entryName, "OCR", true, null, "{}",
                    [new MaaOcrItem("12", new MaaRect(950, 120, 40, 20), 0.96)], []);
            }
        };
        var recoFallback = new GroupAvatarInfoRecognizer(workspaceRoot: "", avatarIndexProvider: () => null);
        var resB = recoFallback.Analyze(ctxPartialB, new MaaRecognitionParam(2, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"kyouma","id":2,"SLevel":1}""",
            ScriptedWave2ActionContext.CreateFrame("blank_720p"), default));
        Assert.True(resB.Matched);
        var entryB = JsonNode.Parse(resB.DetailJson)!["kyouma"]!["2"]!["res_0"]!.AsObject();
        Assert.Equal(12, entryB["SLevel"]!.GetValue<int>());
        Assert.Equal(0, entryB["SSkill"]!.GetValue<int>());

        return Task.CompletedTask;
    }

    public static Task TestWave2BModuleAnd13HandlerCatalogAsync()
    {
        using var tmp = new TempDir();

        var (autoMode, autoSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(13, autoSelected.Count);

        var (_, wave2bSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave2b");
        Assert.Equal(2, wave2bSelected.Count);
        Assert.Equal("GroupAvatarInfo", wave2bSelected[0]);
        Assert.Equal("TraverseMatch", wave2bSelected[1]);

        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(13, reg.Count);
        Assert.Equal(11, reg.RegisteredActionNames.Count);
        Assert.Equal(2, reg.RegisteredRecognitionNames.Count);
        Assert.True(reg.TryGetRecognition("TraverseMatch", out _));
        Assert.True(reg.TryGetRecognition("GroupAvatarInfo", out _));
        Assert.Contains("GroupAvatarInfo", reg.BuildSkipHandlersEnvValue());
        Assert.Contains("TraverseMatch", reg.BuildSkipHandlersEnvValue());

        var diag = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root);
        Assert.Equal("ok", diag.Status);
        Assert.Contains("actions=11, recognizers=2", diag.Message);
        Assert.Contains("modules=wave1,wave2,wave2b", diag.Message);

        // Verify C-ABI attachment & cleanup covers all 11 actions + 2 recognizers = 13 pins
        var regActions = new List<string>();
        var regRecos = new List<string>();
        var unregActions = new List<string>();
        var unregRecos = new List<string>();

        var binding = reg.AttachToResource(
            resourceHandle: new nint(0x2B2B),
            registerAction: (_, name, cb, arg) => { Assert.True(cb != nint.Zero && arg != nint.Zero); regActions.Add(name); return true; },
            unregisterAction: (_, name) => { unregActions.Add(name); return true; },
            registerRecognition: (_, name, cb, arg) => { Assert.True(cb != nint.Zero && arg != nint.Zero); regRecos.Add(name); return true; },
            unregisterRecognition: (_, name) => { unregRecos.Add(name); return true; });

        Assert.Equal(11, binding.RegisteredActionCount);
        Assert.Equal(2, binding.RegisteredRecognitionCount);
        Assert.Equal(13, binding.ActivePinCount);
        Assert.Equal(11, regActions.Count);
        Assert.Equal(2, regRecos.Count);

        binding.Dispose();
        Assert.Equal(0, binding.ActivePinCount);
        Assert.Equal(11, unregActions.Count);
        Assert.Equal(2, unregRecos.Count);

        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------------
    // Synthetic test builders & helpers
    // -----------------------------------------------------------------------

    private static string? ResolveLocalRealIndexPath()
    {
        var fromEnv = AvatarIndexV2.ResolveIndexPath();
        if (fromEnv is not null)
            return fromEnv;

        const string defaultSibling = @"D:\agywork\HAA-wt-exp-lite\assets\index\avatar_descriptors_v2.npz";
        return File.Exists(defaultSibling) ? defaultSibling : null;
    }

    private static (
        AvatarIndexV2 Index,
        MaaBgrFrame KyoumaFrame,
        MaaBgrFrame ShivaFrame,
        MaaBgrFrame MobFireFrame,
        MaaBgrFrame MobWaterFrame,
        MaaBgrFrame ArAlphaFrame) BuildSyntheticIndexAndFrames()
    {
        var kyouma = CreatePatternFrame(96, 96, mode: 0);
        var shiva = CreatePatternFrame(96, 96, mode: 1);
        var mobFire = CreateLowstarMobFrame(96, 96, isFire: true);
        var mobWater = CreateLowstarMobFrame(96, 96, isFire: false);
        var arAlpha = CreatePatternFrame(96, 96, mode: 2);
        var arBeta = CreatePatternFrame(96, 96, mode: 3);

        var charFrames = new[] { kyouma, shiva, mobFire, mobWater };
        var charY24 = new byte[4 * 576];
        var charC8 = new sbyte[4 * 128];
        var charVecs = new float[4][];

        for (var i = 0; i < 4; i++)
        {
            ExtractRawY24C8(charFrames[i], charY24.AsSpan(i * 576, 576), charC8.AsSpan(i * 128, 128));
            charVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                charY24.AsSpan(i * 576, 576),
                charC8.AsSpan(i * 128, 128),
                masked: true,
                charVecs[i]);
        }

        var arFrames = new[] { arAlpha, arBeta };
        var arY24 = new byte[2 * 576];
        var arC8 = new sbyte[2 * 128];
        var arVecs = new float[2][];
        for (var i = 0; i < 2; i++)
        {
            ExtractRawY24C8(arFrames[i], arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128));
            arVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                arY24.AsSpan(i * 576, 576),
                arC8.AsSpan(i * 128, 128),
                masked: false,
                arVecs[i]);
        }

        // Build an orthonormal-like 8-D SVD basis directly from the 4 character vectors + 2 AR vectors
        const int svdDim = 8;
        var svdBasis = new float[704 * svdDim];
        for (var k = 0; k < 4; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + k] = charVecs[k][d];
        for (var k = 0; k < 2; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + (4 + k)] = arVecs[k][d];

        var (charProj, charProjScale) = QuantizeProjections(charVecs, svdBasis, svdDim);
        var (arProj, arProjScale) = QuantizeProjections(arVecs, svdBasis, svdDim);

        // Chroma bank for group 2 (mobFire idx=2, mobWater idx=3) sampling 2x2 points inside the colored badge region (y=6..7, x=9..10)
        var bankYs = new byte[] { 6, 6, 7, 7 };
        var bankXs = new byte[] { 9, 10, 9, 10 };
        var fireC16 = ComputeChroma16(mobFire);
        var waterC16 = ComputeChroma16(mobWater);
        var bankProtos = new sbyte[2 * 4 * 2];
        for (var p = 0; p < 4; p++)
        {
            var idx16 = (bankYs[p] * 16 + bankXs[p]) * 2;
            bankProtos[p * 2] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16]), -127, 127);
            bankProtos[p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16 + 1]), -127, 127);
            bankProtos[8 + p * 2] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16]), -127, 127);
            bankProtos[8 + p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16 + 1]), -127, 127);
        }

        var banks = new Dictionary<int, AvatarChromaBank>
        {
            [2] = new AvatarChromaBank(bankYs, bankXs, [2, 3], bankProtos)
        };

        // Colorcheck masks for mobFire (idx 2) and mobWater (idx 3) on the 4 badge points
        var ccCharToPos = new short[] { -1, -1, 0, 1 };
        var ccMaskBits = new byte[2 * 32];
        var ccRefEnergy = new float[2];
        for (var m = 0; m < 2; m++)
        {
            var c16 = m == 0 ? fireC16 : waterC16;
            var energy = 0.0f;
            for (var p = 0; p < 4; p++)
            {
                var bitIdx = bankYs[p] * 16 + bankXs[p];
                ccMaskBits[m * 32 + (bitIdx >> 3)] |= (byte)(1 << (7 - (bitIdx & 7)));
                var cb = c16[bitIdx * 2];
                var cr = c16[bitIdx * 2 + 1];
                energy += cb * cb + cr * cr;
            }
            ccRefEnergy[m] = energy;
        }

        var index = new AvatarIndexV2(
            sourcePath: "<synthetic>",
            formatVersion: 2,
            charY24: charY24,
            charC8: charC8,
            svdBasisRowMajor: svdBasis,
            charSvdDim: svdDim,
            arSvdBasisRowMajor: svdBasis,
            arSvdDim: svdDim,
            charProj: charProj,
            charProjScale: charProjScale,
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: ["kyouma", "shiva", "agent"],
            charNameIdx: [0, 1, 2, 2],
            charIds: [2, 1, 0, 0],
            charElemVocab: ["fire", "water"],
            charElemIdx: [0, 1, 0, 1],
            charSkinVocab: ["default"],
            charSkinIdx: [0, 0, 0, 0],
            charIsLowstar: [false, false, true, true],
            charTemplates:
            [
                "character/kyouma/02/default/icon_kyouma02.png",
                "character/shiva/01/default/icon_shiva01.png",
                "character/agent/fire/default/icon_agentfire01.png",
                "character/agent/water/default/icon_agentwater01.png"
            ],
            charGroupIds: [0, 1, 2, 2],
            charFamilyIds: [0, 1, 2, 2],
            charIdentityIds: [0, 1, 2, 3],
            groupMemberOffsets: [0, 1, 2, 4],
            groupMemberIndices: [0, 1, 2, 3],
            groupKeys: ["kyouma:2", "shiva:1", "agent:default"],
            familyKeys: ["kyouma:2", "shiva:1", "agent"],
            bankByGroup: banks,
            colorcheckCharToPos: ccCharToPos,
            colorcheckMaskBits: ccMaskBits,
            colorcheckRefEnergy: ccRefEnergy,
            arY24: arY24,
            arC8: arC8,
            arKeys: ["ar_alpha", "ar_beta"],
            arTemplates: ["ar/ar_alpha.png", "ar/ar_beta.png"]);

        return (index, kyouma, shiva, mobFire, mobWater, arAlpha);
    }

    private static (sbyte[] Proj, float[] Scale) QuantizeProjections(float[][] vecs, float[] basis, int svdDim)
    {
        var proj = new sbyte[vecs.Length * svdDim];
        var scale = new float[vecs.Length];
        for (var i = 0; i < vecs.Length; i++)
        {
            var raw = new float[svdDim];
            var maxAbs = 0.0f;
            for (var k = 0; k < svdDim; k++)
            {
                var dot = 0.0f;
                for (var d = 0; d < 704; d++)
                    dot += vecs[i][d] * basis[d * svdDim + k];
                raw[k] = dot;
                maxAbs = MathF.Max(maxAbs, MathF.Abs(dot));
            }
            var s = maxAbs > 1e-6f ? maxAbs / 127.0f : 1.0f;
            scale[i] = s;
            for (var k = 0; k < svdDim; k++)
                proj[i * svdDim + k] = (sbyte)Math.Clamp((int)Math.Round(raw[k] / s), -127, 127);
        }
        return (proj, scale);
    }

    private static MaaBgrFrame CreatePatternFrame(int w, int h, int mode)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var ny = y * 96.0 / h;
            for (var x = 0; x < w; x++)
            {
                var nx = x * 96.0 / w;
                var idx = (y * w + x) * 3;
                double r, g, b;
                switch (mode)
                {
                    case 0: // kyouma: warm diagonal stripes + bright center blob
                        r = 160 + 80 * Math.Sin(nx * 0.12 + ny * 0.08);
                        g = 90 + 60 * Math.Cos(nx * 0.07 - ny * 0.11);
                        b = 50 + 40 * Math.Sin((nx + ny) * 0.05);
                        break;
                    case 1: // shiva: cool checkerboard-wave
                        r = 45 + 35 * Math.Cos(ny * 0.15);
                        g = 130 + 70 * Math.Sin(nx * 0.18);
                        b = 180 + 65 * Math.Cos((nx - ny) * 0.10);
                        break;
                    case 2: // ar_alpha: concentric golden rings (scale-invariant normalized coords)
                        var dx2 = nx - 48.0;
                        var dy2 = ny - 48.0;
                        var rad = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                        r = 175 + 70 * Math.Sin(rad * 0.25);
                        g = 140 + 70 * Math.Cos(rad * 0.20);
                        b = 60 + 40 * Math.Sin(nx * 0.09);
                        break;
                    default: // ar_beta: purple vertical gradient + horizontal bands
                        r = 140 + 80 * Math.Sin(ny * 0.22);
                        g = 50 + 40 * Math.Cos(nx * 0.10);
                        b = 185 + 60 * Math.Cos(ny * 0.14);
                        break;
                }
                data[idx] = (byte)Math.Clamp((int)b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)r, 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame CreateLowstarMobFrame(int w, int h, bool isFire)
    {
        // Shared high-contrast luminance + warm background so Y24+C8 cosine between fire and water is > 0.995
        // (id_margin < 0.01 -> forces Stage 3 local chroma patch RMS disambiguation!), while a small
        // localized colored emblem at x=[56..64], y=[38..46] (16x16 coords y=6..7, x=9..10) cleanly separates elements.
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 3;
                var luma = 128.0 + 95.0 * Math.Sin(x * 0.16) * Math.Cos(y * 0.14) + 35.0 * Math.Cos((x - y) * 0.09);
                var r = Math.Min(255, luma + 8);
                var g = luma;
                var b = Math.Max(0, luma - 8);

                if (x >= 56 && x < 64 && y >= 38 && y < 46)
                {
                    if (isFire)
                    {
                        r = Math.Min(255, luma + 28);
                        g = Math.Max(0, luma - 8);
                        b = Math.Max(0, luma - 18);
                    }
                    else
                    {
                        r = Math.Max(0, luma - 18);
                        g = Math.Max(0, luma - 6);
                        b = Math.Min(255, luma + 28);
                    }
                }

                data[idx] = (byte)Math.Clamp((int)b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)r, 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame ScaleChromaFrame(MaaBgrFrame src, float gain)
    {
        var dst = new byte[src.Data.Length];
        for (var i = 0; i < src.Data.Length; i += 3)
        {
            double b = src.Data[i], g = src.Data[i + 1], r = src.Data[i + 2];
            var luma = 0.299 * r + 0.587 * g + 0.114 * b;
            dst[i] = (byte)Math.Clamp((int)Math.Round(luma + (b - luma) * gain), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)Math.Round(luma + (g - luma) * gain), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)Math.Round(luma + (r - luma) * gain), 0, 255);
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
    }

    private static void ExtractRawY24C8(MaaBgrFrame frame, Span<byte> y24Out, Span<sbyte> c8Out)
    {
        var w = frame.Width;
        var h = frame.Height;
        var yPlane = new float[w * h];
        var cbPlane = new float[w * h];
        var crPlane = new float[w * h];

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = (y * w + x) * 3;
                float b = frame.Data[p], g = frame.Data[p + 1], r = frame.Data[p + 2];
                yPlane[y * w + x] = 0.299000f * r + 0.587000f * g + 0.114000f * b;
                cbPlane[y * w + x] = -0.168736f * r - 0.331264f * g + 0.500000f * b;
                crPlane[y * w + x] = 0.500000f * r - 0.418688f * g - 0.081312f * b;
            }
        }

        var y24f = ResizeSimple(yPlane, h, w, 24, 24);
        var cb8f = ResizeSimple(cbPlane, h, w, 8, 8);
        var cr8f = ResizeSimple(crPlane, h, w, 8, 8);

        for (var i = 0; i < 576; i++)
            y24Out[i] = (byte)Math.Clamp((int)Math.Round(y24f[i]), 0, 255);
        for (var i = 0; i < 64; i++)
            c8Out[i] = (sbyte)Math.Clamp((int)Math.Round(cb8f[i]), -127, 127);
        for (var i = 0; i < 64; i++)
            c8Out[64 + i] = (sbyte)Math.Clamp((int)Math.Round(cr8f[i]), -127, 127);
    }

    private static float[] ComputeChroma16(MaaBgrFrame frame)
    {
        var w = frame.Width;
        var h = frame.Height;
        var rP = new float[w * h];
        var gP = new float[w * h];
        var bP = new float[w * h];
        for (var i = 0; i < w * h; i++)
        {
            bP[i] = frame.Data[i * 3];
            gP[i] = frame.Data[i * 3 + 1];
            rP[i] = frame.Data[i * 3 + 2];
        }
        var r16 = ResizeSimple(rP, h, w, 16, 16);
        var g16 = ResizeSimple(gP, h, w, 16, 16);
        var b16 = ResizeSimple(bP, h, w, 16, 16);
        var c16 = new float[256 * 2];
        for (var i = 0; i < 256; i++)
        {
            c16[i * 2] = -0.168736f * r16[i] - 0.331264f * g16[i] + 0.500000f * b16[i];
            c16[i * 2 + 1] = 0.500000f * r16[i] - 0.418688f * g16[i] - 0.081312f * b16[i];
        }
        return c16;
    }

    private static float[] ResizeSimple(float[] src, int srcH, int srcW, int dstH, int dstW)
    {
        var wy = AvatarIdentifierV2.GetBilinearWeights(srcH, dstH);
        var wx = AvatarIdentifierV2.GetBilinearWeights(srcW, dstW);
        var tmp = new float[dstH * srcW];
        for (var dy = 0; dy < dstH; dy++)
            for (var x = 0; x < srcW; x++)
            {
                var acc = 0.0f;
                for (var sy = 0; sy < srcH; sy++)
                    acc += wy[dy * srcH + sy] * src[sy * srcW + x];
                tmp[dy * srcW + x] = acc;
            }
        var dst = new float[dstH * dstW];
        for (var dy = 0; dy < dstH; dy++)
            for (var dx = 0; dx < dstW; dx++)
            {
                var acc = 0.0f;
                for (var sx = 0; sx < srcW; sx++)
                    acc += tmp[dy * srcW + sx] * wx[dx * srcW + sx];
                dst[dy * dstW + dx] = acc;
            }
        return dst;
    }

    private static MaaBgrFrame ReconstructBgrFromY24C8(ReadOnlySpan<byte> y24, ReadOnlySpan<sbyte> c8, int w, int h)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var yy = Math.Min(23, y * 24 / h);
            var cy = Math.Min(7, y * 8 / h);
            for (var x = 0; x < w; x++)
            {
                var yx = Math.Min(23, x * 24 / w);
                var cx = Math.Min(7, x * 8 / w);
                float yv = y24[yy * 24 + yx];
                float cb = c8[cy * 8 + cx];
                float cr = c8[64 + cy * 8 + cx];

                var r = yv + 1.402f * cr;
                var g = yv - 0.344136f * cb - 0.714136f * cr;
                var b = yv + 1.772f * cb;

                var idx = (y * w + x) * 3;
                data[idx] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame ShiftFrame(MaaBgrFrame src, int dx, int dy)
    {
        var dst = new byte[src.Width * src.Height * 3];
        for (var y = 0; y < src.Height; y++)
        {
            var sy = Math.Clamp(y - dy, 0, src.Height - 1);
            for (var x = 0; x < src.Width; x++)
            {
                var sx = Math.Clamp(x - dx, 0, src.Width - 1);
                var s = (sy * src.Width + sx) * 3;
                var d = (y * src.Width + x) * 3;
                dst[d] = src.Data[s];
                dst[d + 1] = src.Data[s + 1];
                dst[d + 2] = src.Data[s + 2];
            }
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
    }

    private static MaaBgrFrame DesaturateFrame(MaaBgrFrame src)
    {
        var dst = new byte[src.Data.Length];
        for (var i = 0; i < src.Data.Length; i += 3)
        {
            var gray = (byte)Math.Clamp((int)Math.Round(0.114 * src.Data[i] + 0.587 * src.Data[i + 1] + 0.299 * src.Data[i + 2]), 0, 255);
            dst[i] = gray;
            dst[i + 1] = gray;
            dst[i + 2] = gray;
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
    }

    private static MaaBgrFrame BlendFrames(MaaBgrFrame a, MaaBgrFrame b, float alpha)
    {
        var dst = new byte[a.Data.Length];
        for (var i = 0; i < dst.Length; i++)
            dst[i] = (byte)Math.Clamp((int)Math.Round(a.Data[i] * (1.0f - alpha) + b.Data[i] * alpha), 0, 255);
        return new MaaBgrFrame(dst, a.Width, a.Height, 3);
    }

    private static MaaBgrFrame CreateNoiseFrame(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var dst = new byte[w * h * 3];
        rng.NextBytes(dst);
        return new MaaBgrFrame(dst, w, h, 3);
    }

    private static MaaBgrFrame BlitIntoFrame(int width, int height, MaaBgrFrame patch, int dstX, int dstY)
    {
        var frame = new MaaBgrFrame(new byte[width * height * 3], width, height, 3);
        BlitInPlace(frame, patch, dstX, dstY);
        return frame;
    }

    private static void BlitInPlace(MaaBgrFrame target, MaaBgrFrame patch, int dstX, int dstY)
    {
        for (var y = 0; y < patch.Height && dstY + y < target.Height; y++)
        {
            for (var x = 0; x < patch.Width && dstX + x < target.Width; x++)
            {
                var srcIdx = (y * patch.Width + x) * 3;
                var dstIdx = ((dstY + y) * target.Width + (dstX + x)) * 3;
                target.Data[dstIdx] = patch.Data[srcIdx];
                target.Data[dstIdx + 1] = patch.Data[srcIdx + 1];
                target.Data[dstIdx + 2] = patch.Data[srcIdx + 2];
            }
        }
    }

    private static byte[] BuildNpyBytes(string descr, int[] shape, byte[] payload)
    {
        var shapeStr = shape.Length == 1 ? $"({shape[0]},)" : $"({string.Join(", ", shape)})";
        var dict = $"{{'descr': '{descr}', 'fortran_order': False, 'shape': {shapeStr}, }}";
        var headerBytes = Encoding.Latin1.GetBytes(dict + "\n");
        var totalHeader = 10 + headerBytes.Length;
        var pad = (16 - (totalHeader % 16)) % 16;
        var fullHeaderLen = headerBytes.Length + pad;

        var buf = new byte[10 + fullHeaderLen + payload.Length];
        buf[0] = 0x93;
        buf[1] = (byte)'N';
        buf[2] = (byte)'U';
        buf[3] = (byte)'M';
        buf[4] = (byte)'P';
        buf[5] = (byte)'Y';
        buf[6] = 1;
        buf[7] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), (ushort)fullHeaderLen);
        Buffer.BlockCopy(headerBytes, 0, buf, 10, headerBytes.Length - 1);
        for (var i = 0; i < pad; i++)
            buf[10 + headerBytes.Length - 1 + i] = (byte)' ';
        buf[10 + fullHeaderLen - 1] = (byte)'\n';
        Buffer.BlockCopy(payload, 0, buf, 10 + fullHeaderLen, payload.Length);
        return buf;
    }

    private static void WriteSyntheticNpz(string path)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        void Add(string name, string descr, int[] shape, byte[] payload)
        {
            var entry = zip.CreateEntry(name + ".npy", CompressionLevel.NoCompression);
            using var s = entry.Open();
            var bytes = BuildNpyBytes(descr, shape, payload);
            s.Write(bytes, 0, bytes.Length);
        }

        byte[] Int16Bytes(params short[] vals)
        {
            var b = new byte[vals.Length * 2];
            for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 2, 2), vals[i]);
            return b;
        }
        byte[] UInt16Bytes(params ushort[] vals)
        {
            var b = new byte[vals.Length * 2];
            for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i * 2, 2), vals[i]);
            return b;
        }
        byte[] Int32Bytes(params int[] vals)
        {
            var b = new byte[vals.Length * 4];
            for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i * 4, 4), vals[i]);
            return b;
        }
        byte[] Float32Bytes(params float[] vals)
        {
            var b = new byte[vals.Length * 4];
            for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(i * 4, 4), vals[i]);
            return b;
        }
        byte[] FixedStrBytes(int width, params string[] vals)
        {
            var b = new byte[vals.Length * width];
            for (var i = 0; i < vals.Length; i++)
            {
                var utf8 = Encoding.UTF8.GetBytes(vals[i]);
                Buffer.BlockCopy(utf8, 0, b, i * width, Math.Min(width, utf8.Length));
            }
            return b;
        }

        Add("format_version", "<i2", [1], Int16Bytes(2));
        Add("char_y24", "|u1", [2, 576], new byte[2 * 576]);
        Add("char_c8", "|i1", [2, 128], new byte[2 * 128]);
        Add("svd_basis", "<f2", [704, 4], new byte[704 * 4 * 2]);
        Add("ar_svd_basis", "<f2", [704, 4], new byte[704 * 4 * 2]);
        Add("char_proj", "|i1", [2, 4], new byte[2 * 4]);
        Add("char_proj_scale", "<f4", [2], Float32Bytes(1.0f, 1.0f));
        Add("ar_proj", "|i1", [1, 4], new byte[4]);
        Add("ar_proj_scale", "<f4", [1], Float32Bytes(1.0f));
        Add("char_name_vocab", "|S8", [2], FixedStrBytes(8, "kyouma", "shiva"));
        Add("char_name_idx", "<u2", [2], UInt16Bytes(0, 1));
        Add("char_ids", "<i2", [2], Int16Bytes(2, 1));
        Add("char_elem_vocab", "|S6", [2], FixedStrBytes(6, "fire", "water"));
        Add("char_elem_idx", "|u1", [2], [0, 1]);
        Add("char_skin_vocab", "|S8", [1], FixedStrBytes(8, "default"));
        Add("char_skin_idx", "|u1", [2], [0, 0]);
        Add("char_is_lowstar", "|b1", [2], [0, 0]);
        Add("char_templates", "|S16", [2], FixedStrBytes(16, "a.png", "b.png"));
        Add("char_group_ids", "<i2", [2], Int16Bytes(0, 1));
        Add("char_family_ids", "<i2", [2], Int16Bytes(0, 1));
        Add("char_identity_ids", "<i2", [2], Int16Bytes(0, 1));
        Add("group_member_offsets", "<i4", [3], Int32Bytes(0, 1, 2));
        Add("group_member_indices", "<i4", [2], Int32Bytes(0, 1));
        Add("group_keys", "|S8", [2], FixedStrBytes(8, "k:2", "s:1"));
        Add("family_keys", "|S8", [2], FixedStrBytes(8, "k:2", "s:1"));
        Add("bank_group_ids", "<i4", [0], []);
        Add("bank_yx", "|u1", [0, 8, 2], []);
        Add("bank_n_pts", "|u1", [0], []);
        Add("bank_member_offsets", "<i4", [1], Int32Bytes(0));
        Add("bank_member_char_idx", "<i4", [0], []);
        Add("bank_member_protos", "|i1", [0, 8, 2], []);
        Add("colorcheck_char_idx", "<i4", [0], []);
        Add("colorcheck_mask_bits", "|u1", [0, 32], []);
        Add("colorcheck_ref_energy", "<f4", [0], []);
        Add("ar_y24", "|u1", [1, 576], new byte[576]);
        Add("ar_c8", "|i1", [1, 128], new byte[128]);
        Add("ar_keys", "|S8", [1], FixedStrBytes(8, "ar_test"));
        Add("ar_templates", "|S12", [1], FixedStrBytes(12, "ar/test.png"));
    }
}
