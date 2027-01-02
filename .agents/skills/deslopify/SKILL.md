---
name: deslopify
description: 对 HAA-engine 的抽象层、通用执行内核、IPC/Maa 适配层、东放原生处理器、规划器、CLI/MCP 与测试执行只读精简调研，或按维护者选定项逐条实现。
---

# Deslopify

## Survey

收到简化、去冗余、结构重构或“再查一轮”请求时，默认执行**只读调研**，不修改工作树，也不在仓库中生成报告文件。优先检查上游最新 `main` 提交（网络可用时先 fetch）或调用方指定的目标；若目标与当前检出不同，直接通过 `git` 读取目标树而不切换分支，并在报告开头记录精确短 SHA（若检出工作树含未提交改动，必须明确区分已提交 `HEAD` 与工作树差异，避免把未提交实验接口当成主线能力）。在翻出旧提案前，先查看近期合并提交、相关 PR/Issue 以及调用方提供的审阅结论或审计文档（如既有架构/复用审计），并在证据指向其他模块时跳出上一轮范围。

跳出逐次增量提交形成的局部视角，对照 `DESIGN.md`、`docs/architecture/fr_dp_matrix.json` 与 `skills/haa-operator/SKILL.md` 从全局重读代码库。渐进迭代常留下修补态、跨层业务泄漏、重复解析或过早抽象，只有在全局视角下才显得别扭。目标是用更清晰的心理模型和更低的偶然复杂度，服务于每个分层各自的角色：`Haa.Engine.Abstractions` 与 `Haa.Engine` 追求**正交、完备、与具体游戏解耦**的最小核心（观察、动作、运行控制、事件与回执）与紧凑状态不变量；`Haa.Engine.Ipc` 与 `Haa.Engine.Maa` 追求薄而确定的传输与平台/Maa 生命周期适配；`Haa.Engine.Planner`、`Haa.Engine.NativeAgent` 与 `Haa.Cli` 集中承载东放领域规则与对外入口；`tests/` 与 `tools/` 追求自明的契约清晰度与稳定可观测验证。既包含定向清理，也包含能消除整类胶水的边界重设计；按共享意图与不变量合并，不按表面相似硬抽，跳过仅由格式化或静态检查覆盖的纯外观改动。

常用切入视角（非穷举清单）：

- **通用内核与游戏业务解耦**：以“无东放资产的极小目录（如 `Panel.Open`）”为反例，核查 `Abstractions`、`CatalogLoader`、`StrictOptionCompiler`、`RunPreviewService`、`EngineRuntime`、`MaaExecutionBackend` 与 `DeterministicSimBackend` 是否向普通目录隐式注入东放概念（体力药、编队/助战虚拟键、`allowPremium`、`task_capabilities.json` 警告、库存加载）。优先通过函数拆分与 `CliEngineClient.CreateRuntime` 显式装配收回游戏投影；在第二个真实后端出现前，拒绝动态插件 ABI、通用规则虚拟机、进程间事件总线或无必要的新程序集拆分。
- **单一编译真相与预算不变量**：追踪选项编译、方案解析、目标与整轮/单项限额（`maxRuns`、`maxSpentAp`、药剂上限、0 跳过、未知成本防超扣）在 `ApPlanFacade`、`RunPreviewService`、`MaaBudgetPayloadBuilder`、`MaaExecutionBackend` 与 `NativeSessionState` 之间的流转。消除“预览摘要与实际执行参数漂移”“预览与执行二次注入/重复解析”“任务级局部重置误清会话级全局累计”等问题。
- **Agent 友好协议、执行权与停止时序**：核对 `haa mcp`、`haa rpc-stdio`、Named Pipe IPC 与 CLI 是否沿同一条 `CliEngineClient` 路径共用预览、提交、取消与游标读取；检查独立模式与显式共享主机的边界（`host.ping` 校验真实后端、工作区与租约，禁止 `dry-run` 冒充真机或无 `runner.lease` 派发新意图）、`RunCoordinator` 派发与取消登记竞态、终态回执与 `hasMore` 尾页一致性、阶段与任务序号透传，以及永久安全护栏（禁止 `AuthKey`、命令执行、`allowPremium=true`）不得被当成样板误删。
- **零 Python、NativeAOT 与热路径开销**：坚守零外部 NuGet 与 NativeAOT/Trim 零警告（不得以压制 `IL2026`/`IL3050` 换取通过）；追踪每帧短租约（`PooledBufferLease` / `TryCaptureScreenPooled`）、`.hbin` `MemoryMappedFile` 零 LOH 加载、`HaaTextOcrBridge`（`haa_text.dll` + `multi.bin`）与遗留回退路径的冗余、事件长轮询以及预览落盘清理开销。已确认的 OCR 模型直接按依赖消费，非明确要求不提出模型重训或基准跑分工程。
- **测试克制与验证链演进**：审查 `tests/Haa.Engine*.Tests` 与 `tests/tools`，标出缺资产时静默返回造成的伪覆盖、并发 stdio 竞态脆弱断言、白盒内部镜像测试与重复用例；评估 `tools/` 中遗留 Python 门禁的可简化或向 .NET/Node 迁移空间，但不得在等价非 Python 门禁到位前直接移除架构与契约校验。

在对话中输出报告时，先给出检查的短 SHA、范围以及本轮约束。按收益对发现排序，区分“直接的内部简化/低价值测试清理”与“涉及边界、协议或公共契约的较大重设计”。每条发现需说明：当前代码与调用点（精确文件路径、行号范围、符号及相关提交/PR）、结合该文件角色的改进价值、拟议简化或重设计方案、对公共 API/RPC/MCP 协议或行为的影响，以及能区分修改正确性的可观测行为或测试。将疑似正确性缺陷单独列出，并明确标明哪些已验证、哪些仅为静态推断。空列表或短列表同样是有效结果。报告完成后即结束调研。

## Implement selected findings

当维护者从调研中选定条目后，完整承接所选条目及审阅约束。默认在一个 PR 中按“每条发现一个清晰可审阅的提交”推进，不把试错过程带入提交历史。

改动后按受影响范围执行完整验证，并在结果中记录实际运行项与任何受限跳过项（如本机缺少 NativeAOT 链接器或真实头像资产）：

- 架构与既有门禁：`python tools/check_fr_dp_matrix.py`、`python tools/verify_replay_gate.py`、`python -m pytest tests/tools`（若本轮引入了等价非 Python 门禁则运行新门禁）
- 核心解耦与全解编译：`dotnet build src/Haa.Engine/Haa.Engine.csproj -c Release -warnaserror` 与 `dotnet build Haa.Engine.sln -c Release -warnaserror`
- C# 测试套件：依次运行 `tests/Haa.Engine.Tests`、`tests/Haa.Engine.Planner.Tests`、`tests/Haa.Engine.NativeAgent.Tests`（`Release --no-build`）
- 涉及 NativeAOT、JSON 源生成、CLI 标志或裁剪边界时，验证 `dotnet publish src/Haa.Cli/Haa.Cli.csproj -c Release -r win-x64 -p:PublishAot=true -warnaserror`（或说明本机限制并交由 CI 验收）

修复疑似缺陷前先补一条聚焦的黑盒回归测试；若调整分层、协议或工具面，同步更新 `docs/architecture/fr_dp_matrix.json`、`skills/haa-operator/SKILL.md` 与 `README.md`。最后返回提交列表、改动摘要与验证结果供审阅。
