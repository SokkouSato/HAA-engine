using Haa.Engine.Tests;

var runner = new TestRunner();
CatalogAndCompilerTests.Register(runner);
CoordinatorAndLedgerTests.Register(runner);
InventoryAndStateTests.Register(runner);
IpcTests.Register(runner);
McpServerTests.Register(runner);
MaaAdapterTests.Register(runner);
DiagnosticsTests.Register(runner);

return await runner.RunAsync();
