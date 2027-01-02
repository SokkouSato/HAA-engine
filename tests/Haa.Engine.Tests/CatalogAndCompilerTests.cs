using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Tests;

public static class CatalogAndCompilerTests
{
    public static string CreateSyntheticAssets(string root)
    {
        var assets = Path.Combine(root, "assets");
        Directory.CreateDirectory(Path.Combine(assets, "data"));
        Directory.CreateDirectory(Path.Combine(assets, "resource", "base"));
        Directory.CreateDirectory(Path.Combine(assets, "resource", "en"));

        File.WriteAllText(Path.Combine(assets, "resource", "base", "i18n_zh.json"), """
        {
          "ap_combat": "体力作战",
          "stage_coin": "金币关卡",
          "stage_exp": "经验关卡"
        }
        """);

        File.WriteAllText(Path.Combine(assets, "resource", "en", "i18n_en.json"), """
        {
          "ap_combat": "AP Combat",
          "stage_coin": "Coin Stage",
          "stage_exp": "EXP Stage"
        }
        """);

        File.WriteAllText(Path.Combine(assets, "interface.json"), """
        {
          "interface_version": 2,
          "name": "HAA",
          "version": "v1.0.22-test",
          "languages": {
            "zh_cn": "resource/base/i18n_zh.json",
            "en_us": "resource/en/i18n_en.json"
          },
          "task": [
            {
              "name": "体力作战",
              "label": "$ap_combat",
              "entry": "Combat.Entry",
              "stable_id": "task.combat.ap",
              "default_check": true,
              "option": ["choose_stage_AP", "challenge_goal"]
            }
          ],
          "option": {
            "choose_stage_AP": {
              "type": "select",
              "label": "Stage",
              "cases": [
                {
                  "name": "金币n3",
                  "label": "$stage_coin",
                  "stable_id": "stage.coin.n3",
                  "pipeline_override": {
                    "Combat.Select": { "next": "DailyRes.Coin.Entry" }
                  }
                },
                {
                  "name": "经验本",
                  "label": "$stage_exp",
                  "stable_id": "stage.exp.n3",
                  "pipeline_override": {
                    "Combat.Select": { "next": "DailyRes.Exp.Entry" }
                  }
                }
              ]
            },
            "challenge_goal": {
              "type": "select",
              "label": "Goal",
              "default_case": "consume_ap",
              "cases": [
                {
                  "name": "consume_ap",
                  "option": ["challenge_goal_ap_value"],
                  "pipeline_override": {
                    "Global.AutoCombat.Count": { "action": { "param": { "custom_action_param": 999 } } }
                  }
                },
                {
                  "name": "challenge_count",
                  "option": ["challenge_goal_count_value"]
                }
              ]
            },
            "challenge_goal_ap_value": {
              "type": "input",
              "label": "AP Target",
              "inputs": [
                {
                  "name": "challenge_goal_value",
                  "label": "AP",
                  "default": "100",
                  "pipeline_type": "int",
                  "verify": "^(0|[1-9]\\d*)$"
                }
              ],
              "pipeline_override": {
                "Global.AutoCombat.PreDrink": {
                  "action": {
                    "param": {
                      "custom_action_param": {
                        "challenge_goal_mode": "consume_ap",
                        "challenge_goal_value": "{challenge_goal_value}",
                        "target_ap": "{challenge_goal_value}"
                      }
                    }
                  }
                }
              }
            },
            "challenge_goal_count_value": {
              "type": "input",
              "label": "Count Target",
              "inputs": [
                {
                  "name": "challenge_goal_value",
                  "label": "Count",
                  "default": "5",
                  "pipeline_type": "int",
                  "verify": "^[1-9]\\d*$"
                }
              ],
              "pipeline_override": {
                "Global.AutoCombat.Count": {
                  "action": { "param": { "custom_action_param": "{challenge_goal_value}" } }
                }
              }
            },
            "orphan_option": {
              "type": "input",
              "label": "Orphan",
              "inputs": []
            }
          }
        }
        """);

        File.WriteAllText(Path.Combine(assets, "data", "task_capabilities.json"), """
        {
          "schemaVersion": 1,
          "tasks": {
            "Combat.Entry": {
              "supportsFormation": true,
              "formationTargetNode": "Global.AutoCombat.Formation",
              "supportTargetNode": "Global.AutoCombat.SelectSupport",
              "supportsCombatScript": true,
              "combatScriptTargetNode": "Global.AutoCombat"
            }
          }
        }
        """);

        return assets;
    }

    public static void Register(TestRunner runner)
    {
        runner.Add("Catalog: real HAA-wt-exp-lite assets cross-language load and strict compile", () =>
        {
            var legacyRoot = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
            var realAssets = !string.IsNullOrWhiteSpace(legacyRoot)
                ? Path.Combine(legacyRoot, "assets")
                : @"D:\agywork\HAA-wt-exp-lite\assets";
            if (!Directory.Exists(realAssets))
                Assert.Skip($"Sibling assets directory not found: '{realAssets}'.");

            var loader = new CatalogLoader();
            var langs = new[] { "zh_cn", "en_us", "ja_jp", "zh_tw" };
            var labels = new HashSet<string>(StringComparer.Ordinal);

            foreach (var lang in langs)
            {
                var doc = loader.Load(realAssets, lang);
                Assert.True(doc.Tasks.Count >= 5, $"Expected >=5 tasks for {lang}");
                Assert.True(doc.Options.ContainsKey("choose_stage_AP"), $"Missing choose_stage_AP in {lang}");
                Assert.True(doc.Options.ContainsKey("challenge_goal"), $"Missing challenge_goal in {lang}");
                Assert.True(doc.Capabilities.Diagnostics.All(d => d.Severity != TaskCapabilityDiagnosticSeverity.Error),
                    $"Unexpected capability error in {lang}");

                var combatTask = doc.Tasks.First(t => t.Entry == "Combat.Entry");
                labels.Add(combatTask.Label);
            }

            Assert.True(labels.Count >= 2, "Expected localized labels across languages.");

            // Verify real Combat.Entry rejects misplaced top-level challenge_goal_value=50!
            var zhDoc = loader.Load(realAssets, "zh_cn");
            var leafStage = zhDoc.Options["choose_stage_AP"].Cases.First(c => c.ChildOptions.Count == 0).Name;
            var misplaced = StrictOptionCompiler.CompileTask(zhDoc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = leafStage },
                    ["challenge_goal"] = new() { Value = "consume_ap" },
                    ["challenge_goal_value"] = new() { Value = "50" }
                }));

            Assert.False(misplaced.Ok, "Top-level challenge_goal_value=50 MUST fail in strict mode.");
            Assert.True(misplaced.Errors.Any(e => e.Code == "UNCONSUMED_OPTION_KEY" && e.OptionName == "challenge_goal_value"),
                "Expected UNCONSUMED_OPTION_KEY for misplaced challenge_goal_value.");

            // Verify real Combat.Entry rejects unknown stage case "自由作战".
            var badStage = StrictOptionCompiler.CompileTask(zhDoc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "自由作战" },
                    ["challenge_goal"] = new() { Value = "consume_ap" }
                }));

            Assert.False(badStage.Ok, "Unknown stage case MUST fail instead of falling back.");
            Assert.True(badStage.Errors.Any(e => e.Code == "UNKNOWN_OPTION_CASE"));

            // Verify valid nested option compiles to exact 50 AP.
            var valid = StrictOptionCompiler.CompileTask(zhDoc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = leafStage },
                    ["challenge_goal"] = new()
                    {
                        Value = "consume_ap",
                        Children = new Dictionary<string, OptionValue>
                        {
                            ["challenge_goal_ap_value"] = new()
                            {
                                Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = "50" }
                            }
                        }
                    }
                }));

            Assert.True(valid.Ok, $"Valid real Combat.Entry failed: {string.Join("; ", valid.Errors.Select(e => e.Message))}");
            var preDrinkParam = valid.PipelineOverride["Global.AutoCombat.PreDrink"]?["action"]?["param"]?["custom_action_param"] as JsonObject;
            Assert.NotNull(preDrinkParam);
            Assert.Equal(50, preDrinkParam!["target_ap"]!.GetValue<int>());
        });

        runner.Add("StrictCompiler: rejects unknown task, unknown option, missing required option, and supports stable_id", () =>
        {
            using var ws = new TempWorkspace();
            var assets = CreateSyntheticAssets(ws.Root);
            var loader = new CatalogLoader();
            var doc = loader.Load(assets, "en_us");

            Assert.Equal("AP Combat", doc.Tasks[0].Label);

            // Unknown task
            var unknownTask = StrictOptionCompiler.CompileTask(doc, new TaskDraft("NoSuch.Entry"));
            Assert.False(unknownTask.Ok);
            Assert.True(unknownTask.Errors.Any(e => e.Code == "UNKNOWN_TASK_ENTRY"));

            // Missing required choose_stage_AP (no default_case)
            var missingStage = StrictOptionCompiler.CompileTask(doc, new TaskDraft("Combat.Entry"));
            Assert.False(missingStage.Ok);
            Assert.True(missingStage.Errors.Any(e => e.Code == "MISSING_REQUIRED_OPTION" && e.OptionName == "choose_stage_AP"));

            // Unknown option key
            var unknownOpt = StrictOptionCompiler.CompileTask(doc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                    ["bogus_key"] = new() { Value = "123" }
                }));
            Assert.False(unknownOpt.Ok);
            Assert.True(unknownOpt.Errors.Any(e => e.Code == "UNKNOWN_OPTION_KEY" && e.OptionName == "bogus_key"));

            // Data-driven stable_id resolution (zero hard-coded C# stage map!)
            var byStableId = StrictOptionCompiler.CompileTask(doc, new TaskDraft(
                "task.combat.ap",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                    ["challenge_goal"] = new()
                    {
                        Value = "challenge_count",
                        Children = new Dictionary<string, OptionValue>
                        {
                            ["challenge_goal_count_value"] = new()
                            {
                                Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = "3" }
                            }
                        }
                    }
                }));

            Assert.True(byStableId.Ok, string.Join("; ", byStableId.Errors.Select(e => e.Message)));
            Assert.Equal("Combat.Entry", byStableId.Task!.Entry);
            Assert.Equal("DailyRes.Coin.Entry", byStableId.PipelineOverride["Combat.Select"]!["next"]!.GetValue<string>());
            Assert.Equal(3, byStableId.PipelineOverride["Global.AutoCombat.Count"]!["action"]!["param"]!["custom_action_param"]!.GetValue<int>());
        });

        runner.Add("StrictCompiler: stale option values from inactive branches are warnings, not errors", () =>
        {
            using var ws = new TempWorkspace();
            var assets = CreateSyntheticAssets(ws.Root);
            var loader = new CatalogLoader();
            var doc = loader.Load(assets, "en_us");

            // choose_stage_AP selects case A; challenge_goal selects case B
            // (challenge_count), but the draft still carries a stale top-level
            // value for challenge_goal_ap_value, which lives under case A
            // (consume_ap). It must degrade to INACTIVE_BRANCH_OPTION warning.
            var stale = StrictOptionCompiler.CompileTask(doc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                    ["challenge_goal"] = new() { Value = "challenge_count" },
                    ["challenge_goal_ap_value"] = new()
                    {
                        Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = "50" }
                    }
                }));

            Assert.True(stale.Ok, $"Expected Ok for inactive-branch stale value, got errors: {string.Join("; ", stale.Errors.Select(e => e.Message))}");
            Assert.True(stale.Errors.Count == 0, $"Expected no errors, got: {string.Join("; ", stale.Errors.Select(e => e.Message))}");
            Assert.True(stale.Warnings.Any(w => w.Code == "INACTIVE_BRANCH_OPTION" && w.OptionName == "challenge_goal_ap_value"),
                "Expected INACTIVE_BRANCH_OPTION warning for challenge_goal_ap_value.");

            // An option key that exists in the catalog but is NOT declared in
            // this task's option tree stays a hard UNCONSUMED_OPTION_KEY error.
            var misplaced = StrictOptionCompiler.CompileTask(doc, new TaskDraft(
                "Combat.Entry",
                new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                    ["challenge_goal"] = new() { Value = "consume_ap" },
                    ["orphan_option"] = new()
                    {
                        Inputs = new Dictionary<string, string>()
                    }
                }));

            Assert.False(misplaced.Ok, "Option outside the task option tree MUST stay an error.");
            Assert.True(misplaced.Errors.Any(e => e.Code == "UNCONSUMED_OPTION_KEY" && e.OptionName == "orphan_option"),
                "Expected UNCONSUMED_OPTION_KEY for orphan_option.");
        });

        runner.Add("PreviewService: deterministic SHA-256 digest, whitelist policy stripping, and premium spend rejection", () =>
        {
            using var ws = new TempWorkspace();
            var assets = CreateSyntheticAssets(ws.Root);
            var preview = new RunPreviewService(
                new CatalogLoader(),
                assets,
                taskProjectionHook: CliEngineClient.DefaultTaskProjectionHook);

            var draft = new RunDraft(
                Tasks:
                [
                    new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
                    {
                        ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                        ["challenge_goal"] = new()
                        {
                            Value = "challenge_count",
                            Children = new Dictionary<string, OptionValue>
                            {
                                ["challenge_goal_count_value"] = new()
                                {
                                    Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = "4" }
                                }
                            }
                        }
                    })
                ],
                Budget: new RunBudget(MaxSpentAp: 120, MaxRuns: 4, AllowPremium: false, MaxMiniPotions: 1, MaxHalfPotions: 0, MaxFullPotions: 0),
                Policy: new RequestedExecutionPolicy(
                    PreRunScript: "calc.exe",
                    PostRunScript: "cmd /c dir",
                    RunProgram: true,
                    Shutdown: true));

            var res1 = preview.Preview(draft);
            var res2 = preview.Preview(draft);

            Assert.True(res1.Ok);
            Assert.True(res2.Ok);
            Assert.Equal(res1.Commitment!.ContentDigest, res2.Commitment!.ContentDigest);
            Assert.True(res1.Commitment.ContentDigest.StartsWith("sha256:", StringComparison.Ordinal));
            Assert.True(res1.Commitment.Policy.ScriptsStripped);
            Assert.Equal(4, res1.Commitment.Policy.StrippedFields.Count);
            Assert.Contains("Global.AutoCombat.Budget", res1.Commitment.Tasks[0].PipelineOverrideJson);

            // Reject allowPremium=true
            var badBudget = preview.Preview(draft with { Budget = new RunBudget(AllowPremium: true) });
            Assert.False(badBudget.Ok);
            Assert.True(badBudget.Errors.Any(e => e.Code == "PREMIUM_SPEND_FORBIDDEN"));
        });

        runner.AddAsync("GenericCatalog: minimal Panel.Open catalog previews & executes without CapabilityFileMissing, Global.AutoCombat.Budget, or data/inventory", async () =>
        {
            using var ws = new TempWorkspace("haa_generic_panel");
            var assets = Path.Combine(ws.Root, "assets");
            Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "name": "GenericPanelApp",
              "version": "1.0.0",
              "task": [
                {
                  "name": "Open Panel",
                  "entry": "Panel.Open",
                  "option": ["panel_mode"]
                }
              ],
              "option": {
                "panel_mode": {
                  "type": "select",
                  "default_case": "main",
                  "cases": [
                    {
                      "name": "main",
                      "pipeline_override": {
                        "Panel.Open": { "focus": true }
                      }
                    }
                  ]
                }
              }
            }
            """);

            await using var runtime = CliEngineClient.CreateRuntime(ws.Root, assets);
            var described = runtime.DescribeCatalog();
            Assert.Equal(1, described.Tasks.Count);
            Assert.False(described.Diagnostics.Any(d => d.Code == "CapabilityFileMissing"),
                "Generic catalog without task_capabilities.json must not emit CapabilityFileMissing warning.");
            Assert.False(Directory.Exists(Path.Combine(ws.Root, "data", "inventory")),
                "Inventory directory must not be eagerly created before inventory access.");

            var preview = runtime.Coordinator.Preview(new RunDraft(
                Tasks: [new TaskDraft("Panel.Open")],
                Budget: new RunBudget(MaxRuns: 1)));
            Assert.True(preview.Ok, string.Join("; ", preview.Errors.Select(e => e.Message)));
            Assert.False(preview.Warnings.Any(w => w.Code == "CapabilityFileMissing"));
            var po = preview.Commitment!.Tasks[0].PipelineOverrideJson;
            Assert.False(po.Contains("Global.AutoCombat.Budget", StringComparison.Ordinal),
                "Generic catalog must not receive Global.AutoCombat.Budget injection.");
            Assert.Contains("Panel.Open", po);

            var submit = await runtime.Coordinator.SubmitAsync(
                new RunSubmitRequest(preview.Commitment.ContentDigest, "generic-panel-1", "test"));
            Assert.True(submit.Ok, submit.Message);
            var terminal = await runtime.Coordinator.WaitForTerminalAsync(submit.IntentId!, TimeSpan.FromSeconds(5));
            Assert.NotNull(terminal);
            Assert.Equal(RunState.Succeeded, terminal!.State);
            Assert.False(Directory.Exists(Path.Combine(ws.Root, "data", "inventory")),
                "Executing a generic catalog must not create data/inventory.");
        });

        runner.AddAsync("GenericCatalog: unnamed Panel.Open catalog via CliEngineClient.CreateRuntime does not inject Global.AutoCombat.Budget", async () =>
        {
            using var ws = new TempWorkspace("haa_unnamed_panel");
            var assets = Path.Combine(ws.Root, "assets");
            Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "version": "1.0.0",
              "task": [
                {
                  "name": "Open Panel",
                  "entry": "Panel.Open",
                  "option": ["panel_mode"]
                }
              ],
              "option": {
                "panel_mode": {
                  "type": "select",
                  "default_case": "main",
                  "cases": [
                    {
                      "name": "main",
                      "pipeline_override": {
                        "Panel.Open": { "focus": true }
                      }
                    }
                  ]
                }
              }
            }
            """);

            await using var runtime = CliEngineClient.CreateRuntime(ws.Root, assets);
            var described = runtime.DescribeCatalog();
            Assert.Equal("", described.Name);
            Assert.Equal(1, described.Tasks.Count);

            var preview = runtime.Coordinator.Preview(new RunDraft(
                Tasks: [new TaskDraft("Panel.Open")],
                Budget: new RunBudget(MaxRuns: 1)));
            Assert.True(preview.Ok, string.Join("; ", preview.Errors.Select(e => e.Message)));
            var po = preview.Commitment!.Tasks[0].PipelineOverrideJson;
            Assert.False(po.Contains("Global.AutoCombat.Budget", StringComparison.Ordinal),
                "Unnamed catalog must not be misclassified as Housamo or receive Global.AutoCombat.Budget injection.");
            Assert.Contains("Panel.Open", po);
        });
    }
}
