using Haa.Engine.Tests;

var runner = new TestRunner();
CatalogAndCompilerTests.Register(runner);
CoordinatorAndLedgerTests.Register(runner);
PreviewPersistenceAndStandaloneSubmitTests.Register(runner);
InventoryAndStateTests.Register(runner);
IpcTests.Register(runner);
McpServerTests.Register(runner);
MaaAdapterTests.Register(runner);
DiagnosticsTests.Register(runner);
Phase1HardeningTests.Register(runner);
Phase2CoreAndMaaTests.Register(runner);
CarbonAuditHardeningTests.Register(runner);
CombatConfigRpcTests.Register(runner);

return await runner.RunAsync();
