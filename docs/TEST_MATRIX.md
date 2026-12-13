# CombatSolver 测试入口

## v0.115.0 · 按机制选择用例

- [胜负徽章、关键词补丁和读档](testing/combat-verdict.md#胜负徽章与读档)覆盖模拟胜路与 API 的区别、原生复核失败分类和下一战。RitsuLib 0.6.19 和 0.6.21 的治疗证明、0.6.19 的残局证明及只读查询补丁分别按[适配范围](ADAPTATION_VERIFICATION.md)核对。
- 单人离线合同使用 `OFFLINE_HARNESS_COMBAT_CONTRACT=1` 和 `--milestone M1`。储君运行 `ORBIT-CAPTURED-ROOT` 及 `NATIVE-HEALING-CALLBACK-BOUNDARY`、`NATIVE-HEALING-CAPABILITY-BOUNDARY`。铁甲战士运行 `MODEL-CLONE-CONCURRENCY`、`MIRRORED-HOOK-FILTER`、`SOLO-LANE-QUOTAS`、`SMART-POTION-CONSERVATION` 及 `SOLO-RUNTIME-DIAGNOSTICS`（异构子进程、前缀回执、取消计数、进度帧、治疗补丁归属与精修退避）。同样用铁甲战士跑 `SOLO-POLICY-WIDENING`（保命与探索重访拓宽、省药全展开与先验、小批先验、选牌分差、分层抽样、弃牌价值、延迟结算、保护动作、禁药路线重放、致死后不请求手牌）、`SOLO-ILS-JOINT`（多步、药水解锁、交错顺序、失败前沿、胜路补打三步、省药复核与单席强制结束回合）、`ILS-OPENING-MACROS`（T2–T5 四族开局、前缀交接、指纹和资源拒绝）和 `SOLO-TURN-CACHE`（置换、碰撞与淘汰）。`CHOICE-COMBINATION-CONTRACT` 比对旧版枚举与完整展开，`SOLO-POLICY-WIDENING` 另测选牌前缀、4/8/15 拓宽、洗牌顺序、选牌网络训练与运行时逐列一致、弃唯一毒源的分差、完整展开的单张置顶和生成选牌计分、SIMD 尾批及稳态分配。均用 `FUZZY_WURM_CRAWLER_WEAK`，克隆合同应加载真实 BaseLib 与 RitsuLib 克隆补丁。
- [多人选牌与并行](testing/combat-verdict.md#团队建根选牌与降损)检查嵌套选择、共享随机数、独立降损重启、预算分配和双 Worker 复用。[多阶段首领与直接致死](testing/combat-verdict.md#多人首领与直接致死)逐席核对复活时点和战损。
- [并行与硬件日志](performance/ils-workers.md#怎样读跑分和日志)区分进程内各路和跨进程计数。[设备自检](../src/Runtime/Acceleration/PressureDeviceSession.cs)用 65 项检查尾批越界。[跑分](../src/Runtime/Acceleration/HardwareAcceleration.cs)对 512 与 2,048 项各预热一次，取五次中位数。压力分与标量逐项相等，价值网络 GPU 输出必须有限且绝对误差不超过 `1e-4`。离线宿主 `--check-value-compute` 输出 65、512、2,048 行输入和基准结果，SwiftShader 与物理 Metal 直接绑定、参数缓冲绑定均须检查两套内核和尾部哨兵。
- 联机分享从 `STEAM-HOST-CONNECTION-SCOPE` 及[双端排查](troubleshooting.md#steam-房间能出牌但分享路线失败)开始。0.51.13 双客户端分别执行本机与采纳路线，走完 9 步后均获胜，额外整场搜索 0 次。重复动作行由 `UI-TEAM-ROUTE-LOOPS` 单独覆盖。

## 0.51.12 · 智能药水与草蜢

[智能药水、草蜢夺牌与局外设置](testing/combat-verdict.md#05112-的验证条件)包含同根放跑与夺回的战损对照。单人智能用药还需比较终局代价、跨回合早停与省药重搜。

## 0.51.11 · 判定、出口与营火

[单场判定用例](testing/combat-verdict.md#05111-的验证条件)保留固定伤害穷举、保药与耗药出口、营火及原生终局对照。该批环境为 v0.114.0，以下旧版记录保留当时的运行条件。

## 0.51.9 愚者能力牌路线优化
能力牌登记、万事无忧的触发合同及愚者整场对照见[历史卷 32](archive/testing/volume-32.md)。

## 0.51.8 治疗补丁启动修复
治疗后置补丁加载时的求解、治疗原生差分和日志包回执合同见[历史卷 31](archive/testing/volume-31.md)。

## 0.51.7 薄荷尖塔兼容与诊断取证
真实薄荷尖塔与 BaseLib 的原生差分、诊断 ZIP 和上传回执合同见[历史卷 30](archive/testing/volume-30.md)。

## 0.51.6 社区 PR 与工具整合
原生差分、离线合同、独立检查和测试工具的复跑入口见[历史卷 29](archive/testing/volume-29.md)。

## 0.51.5 结算顺序与运行时交接

定向原生差分、第二回合续用、便携 GC 合同及未验证项见[历史卷 28](archive/testing/volume-28.md#0515-结算顺序与运行时交接)。

## 0.51.4 战斗逻辑与选牌续接

5 项定向原生验证、复跑入口和未验证项见[历史卷 27](archive/testing/volume-27.md#0514-战斗逻辑与选牌续接)。

## 0.51.3 同牌多减益与部署异常

本轮三项定向原生差分、复跑入口及待定位的原生飞刀异常见[历史卷 26](archive/testing/volume-26.md#0513-同牌多减益与部署异常)。

## 0.51.2 属性削减与诅咒持续时间

0.51.2 的族母、诅咒持续时间、仪式兽最小差分及验证范围见[历史卷 25](archive/testing/volume-25.md#0512-属性削减与诅咒持续时间)。

## 0.113 实例状态与 RNG 问题包

0.51.1 的最小差分、失败记录与验证范围见[历史卷 24](archive/testing/volume-24.md#0113-实例状态与-rng-问题包)。

## 0.113 Part 2：恐惧与极速

0.51.1 的领域、怪物、随机生成、六角色集成、续用与恢复证据见[历史卷 24](archive/testing/volume-24.md#0113-part-2恐惧与极速)。

## 请求预算显示

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#请求预算显示)。

## v0.113.0 标准模式适配

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#v01130-标准模式适配)。

## 首领卖血预算搜索

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#首领卖血预算搜索)。

## 社区批次 Q010 与组合补搜

该批次的组合搜索按共享节点与时间准入，执行期间在每批提交边界处理内存预约、回收和停止。原包 SearchOnly、Beam 组合检查及真实 CLR 合同的结果、失败与未验证项见 [历史卷 20](archive/testing/volume-20.md#社区批次-q010-与组合补搜)。

## 0.50.1 智能药水机会成本

终局单药／双药低收益拒绝与 Force、奖励抵扣、原价高收益哨兵由 `SMART-OPENING-POTION-ADMISSION` 覆盖；跨成员比较由 `python -B tools/testing/checks/BeamWidthPortfolioChecks/run.py` 覆盖（118项通过）。原生 runId `d9629992ac31423586c7465510c18f6d` Passed（23.63秒，含建局），实例已清理。失败基线、同根材料与未验证范围见[问题记录](issues/potion-opportunity-20261006.md)。

## 社区批次 Q015：路线保留

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#社区批次-q015路线保留)。

## 社区批次 Q013 同根哨兵与部署夹具

0.51.0 定稿的验证结果、复跑入口、失败与未验证项见[历史卷 23](archive/testing/volume-23.md#社区批次-q013-同根哨兵与部署夹具)。

## 开局药水补搜准入

固定两槽满栏，使用原版奖励 RNG 捕获确定掉药／不掉药的搜索根。`SMART-OPENING-POTION-ADMISSION` 覆盖低损共同准入与换药抵扣，`SMART-OPENING-POTION-VALUE` 覆盖原价省血边界。失败基线、最终结果与验证范围见 [历史卷 20](archive/testing/volume-20.md#开局药水补搜准入)。

```text
pwsh -NoProfile -File tools/testing/run-unattended-test.ps1 -ScenarioId SMART-OPENING-POTION-ADMISSION -CharacterId SILENT -EncounterId FUZZY_WURM_CRAWLER_WEAK -EnemyCurrentHp 1000 -EnableNoGcRegionForTest 0 -TimeoutSeconds 120 -CleanupInstanceOnExit
./tools/testing/run-unattended-test.sh --scenario-id SMART-OPENING-POTION-ADMISSION --character-id SILENT --encounter-id FUZZY_WURM_CRAWLER_WEAK --enemy-current-hp 1000 --enable-no-gc-region-for-test 0 --timeout-seconds 120 --cleanup-instance-on-exit
```

将 ScenarioId 改为 `SMART-OPENING-POTION-VALUE` 可单独执行原价省血边界。

## 0.49.1 日志站硬逻辑（2026-10-04）

强制结束回合选牌、群体 Power、死亡金币回调、延迟能量／等离子球、开局小刀、回合末自动出牌、行动意图、资源隔离、反应格挡和界面归属的原生差分见 [逐类验收](issues/0.49.1-hardbugs-20261004.md#原生验收证据)。该记录保留失败基线、runId、复跑入口、第三方边界及未验证项；生产部署合同包含增量验证和计划外重算断言。

0.49.2 内容性 Mod 失败分类的原生合同、完整命令及未验证范围见[历史卷19](archive/testing/volume-19.md)。

## 0.49.1 内存提交回归（2026-10-04）

`CombatSolver.GcPolicyChecks` 直接编译生产 Runtime 内存代码。`default-commit` 在未改生产代码时 Failed：显式回退后分配上限仍有效；修复后 2 项 Passed，覆盖普通检查点保留限额、不可分割提交完成回收后续行、后续请求重新建立限额与取消保持原准入。

```bash
dotnet run --project tools/testing/checks/CombatSolver.GcPolicyChecks/CombatSolver.GcPolicyChecks.csproj -c Release -- default-commit
```

相邻真实 CLR 回归：`default-entry` 2 项、`recovery-lifecycle` 3 项 Passed，包含实际 NoGC 退出与恢复、显式退出持续生效及诊断失败清理。每项设有 15 或 20 秒截止时间。未重放 18 份原包整场，也没有可见 Steam 或低内存宿主性能结论；[排查记录](issues/0.49.0-memory-commit-regression-20261004.md)保留固定报告身份与触发窗口。

## PR #203 的机制合同

金币、最大生命回复与遗物间接回复的贡献者证据见 [专题记录](performance/gold-max-hp-healing-20261003.md)。独立场景为 `GOLD-HEALING-MECHANISMS`、`MAX-HP-HEALING-CALLBACKS`、`FEED-MAX-HP-CAP`、`RELIC-MAX-HP-HEALING-BOUNDS` 和 `AXEBOT-JOSS-DEFERRED-FORK`，均从平台原生无人入口运行，使用 IRONCLAD、FUZZY_WURM_CRAWLER_WEAK、120 秒上限及实例清理。原作者结果与本轮合并验证分别记账。

金币和回复合同同时传 `-EvidenceDirectory .local/validation/pr203/<场景>`（Bash：`--evidence-directory`），初始生命为 50/80。金纸合同还传 `-RelicsPath coverage/fixtures/regressions/axebot/axebot-joss-deferred-relics.json`（Bash：`--relics-path`）。搜索阶段顺序合同为 `KNOWN-HEALING-MEMBERS` 和 `KNOWN-HEALING-OPENING`，使用 SILENT；受影响的固定前缀合同使用 IRONCLAD，强制结束回合牌合同使用 REGENT。

## 当前矩阵命令

矩阵启动器只读取本节的平台原生命令；历史记录不作为自动执行清单。以下两项分别检查倾泻手空边界与相邻效果作用域，不运行整场搜索。需要当前游戏及 RitsuLib 路径，矩阵启动器统一管理实例并在结束时清理。

```powershell
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId CASCADE-EMPTY-HAND-NATIVE -EnemyCurrentHp 1000 -HeadlessFastModeForTest Instant -DeploymentFastModeForTest Instant -DeploymentInterActionDelaySecondsForTest 0 -TimeoutSeconds 120
pwsh -NoProfile -File tools\testing\run-unattended-test.ps1 -ScenarioId EFFECT-SCOPE-ADJACENT-CONTRACT -EnemyCurrentHp 1000 -HeadlessFastModeForTest Instant -DeploymentFastModeForTest Instant -DeploymentInterActionDelaySecondsForTest 0 -TimeoutSeconds 120
```

```bash
./tools/testing/run-unattended-test.sh --scenario-id CASCADE-EMPTY-HAND-NATIVE --enemy-current-hp 1000 --headless-fast-mode-for-test Instant --deployment-fast-mode-for-test Instant --deployment-inter-action-delay-seconds-for-test 0 --timeout-seconds 120
./tools/testing/run-unattended-test.sh --scenario-id EFFECT-SCOPE-ADJACENT-CONTRACT --enemy-current-hp 1000 --headless-fast-mode-for-test Instant --deployment-fast-mode-for-test Instant --deployment-inter-action-delay-seconds-for-test 0 --timeout-seconds 120
```

## 0.48.0 硬错误机制合同

历史结果和复跑命令见[历史卷 22](archive/testing/volume-22.md)。

## 社区批次 B013 回归夹具（2026-10-03，Refs #172）

以下为贡献者在 PR #204 记录的结果，与本轮验证分别记账。五个主题的独立机制回归在 `src/Testing/Regressions/Community/B013*Checks.cs`，命令统一为
`tools/testing/run-unattended-test.ps1 -ScenarioId <ID> -TimeoutSeconds 120 -CleanupInstanceOnExit`（角色/遭遇按夹具要求，详见 PR #204）：

- `B013-BLOCK-DECIMAL-BOUNDARY`（T010，格挡乘法 Decimal 边界）：修改前 `dec22b8f` Failed（栈同报告）→ 修改后 `e2757311`/`a23dcf21` Passed；代表包 DOP1 哨兵路线与展开/转移一致。
- `B013-FIXED-PREFIX-TERMINAL-BOUNDARY`（T008，固定前缀越过锁定终局）：`971ccdd1` Failed → `0b3f96a6` Passed；代表包哨兵 22809/129762、终局一致。
- `B013-FIXED-PREFIX-TURN-END-CARD`（T007，结束回合卡固定前缀）：`eb64242d` Failed → `899ef881` Passed。
- `B013-RADIANT-PEARL-HAND-DRAW`（T006，抽牌前遗物生成对账）：`cd227ff6` Failed → `15c80923` Passed；代表包 SearchOnly 失配 → `TURN_SETUP_STATE_MATCH`。
- `B013-DEFAULT-GC-LIMIT`（T009，默认 GC 请求分配边界）：`6ac0f466` Failed（`limit=long.MaxValue`）→ `7c6f3b83` Passed。

变基到 0.48.1（`2ead87d9`）后五夹具复跑 Passed：`0f19174f` / `57e2086d` / `9d7173af` / `3892e307` / `fdfc8734`。代表包哨兵在新基线：T010 DOP1 与旧基线逐字段一致（展开 7426、转移 77129、4 回合胜、finalHp 71），耗时 3458.9ms；T009/T006 代表包 7 回合胜、finalHp 88、boundary None（展开 26194、转移 190351，路线随上游搜索改动微调）。

完整修改前后、哨兵与未验证项见 PR #204；批次状态与剩余项（T007 第二样本未复现）同样记录在该 PR。

## PR #203、#204 合并验收（2026-10-04）

以下为本轮直接运行结果；全部使用120秒上限和实例清理，已通过的请求未重复运行。无头验证停在对应机制边界。

| 场景 | runId | 结果与范围 |
| --- | --- | --- |
| `GOLD-HEALING-MECHANISMS` | `3bc7928290c343cca88248c0c28dd95e` | Passed；金币修正、三个回调、完整原生状态/RNG和父分支隔离 |
| `MAX-HP-HEALING-CALLBACKS` | `cd6549478924451882fc600e67724a53` | Passed；最大生命实际增量、封顶与回复回调的原生差分 |
| `FEED-MAX-HP-CAP` | `ddcf661e391c4013a0aa87861f8542f3` | Passed；两次致命出牌的实际增量与成长计数 |
| `RELIC-MAX-HP-HEALING-BOUNDS` | `bee94b31824d449e8f7e9fa55cbe94f5` | Passed；两项直接原生遗物回调与熔化来源排除 |
| `AXEBOT-JOSS-DEFERRED-FORK` | `0fd9902a8a594e36a0a9fbf533ceee65` | Passed；根计数、零状态指纹、父子/兄弟Fork与逐分支消费 |
| `KNOWN-HEALING-MEMBERS` | `fab7a8170a3942e9920e09fa466aa34e` | Passed；严格增量、DOP2、控制质量、成长门与live隔离 |
| `B013-FIXED-PREFIX-TERMINAL-BOUNDARY` | `5b097fd5f17745a0868a6b49d7af3b37` | Passed；终局前缀截断与可交付胜利 |
| `B013-FIXED-PREFIX-TURN-END-CARD` | `c778f285a52a4b9fbbe0e370688e6ec1` | Passed；强制结束回合卡的固定前缀推进 |
| `B013-RADIANT-PEARL-HAND-DRAW` | `ca904a20eafd43b690d8c824f60e2069` | Passed；抽牌前生成的原生数量、升级与归属对账 |
| `B013-DEFAULT-GC-LIMIT` | `3e440c65f9564b5ea6a65d094521b8d7` | Passed；限额、真实Gen2回收续搜、退出清理与CLR模式 |
| `KNOWN-HEALING-OPENING` | `3fecd35f80a34cb792a43ca3b5bc3b1c` | Passed；非认证根延后计划、单次执行与控制质量 |
| `FIXED-PREFIX-TURN-OUTCOMES` | `b18d23d1829b4438a557a5f75acf6425` | Passed；独立前缀完整状态oracle、多回合结果与终局截断 |
| `B013-BLOCK-DECIMAL-BOUNDARY` | `b556026e627c4153bb3d2bf23948a095` | Passed；原生虚弱倍率、完整状态/RNG；模拟96/95/200层与零格挡 |

真实CLR工具：`default-entry` 2项、`diagnostic-failure` 8项、`scopes` 8项 Passed。入口失败基线为日志抛错后信号仍启用；修复后同异常传播、信号清理及后续独占准入均通过。

失败记录：首次无头启动在私有进程身份检查处失败并清理，未进入游戏测试，原因未确定；金币首轮14项对账已通过，但缺EvidenceDirectory导致产物写入失败；金纸首轮缺遗物输入。补齐请求参数后仅重跑失败请求，成功记录在上表。固定前缀09f94286012d420d81242f480ebd1803仍执行旧的终局拒绝断言，合同更新为开局探测和完整搜索共同截断，并断言终局动作数及回合。新增格挡夹具初次编译因原生调用参数及私有setter失败，修正后Release零警告/错误。

L0：原生回复审计工具迁入tools/inspection后构建和真实DLL扫描通过。CoverageCatalog重新生成3035项目录，状态字段未分类为0；`--verify-state-writes`仍因既有InfusedCore.AfterSideTurnStart缺运行证据失败（1项）。PowerShell结构检查247文件通过，工具检查290文件/37项目通过，文档427文件/1635链接及覆盖目录检查通过。额外Bash结构检查因运行耗时停止，未完成；两平台脚本静态语法检查通过。

范围：本轮没有重跑作者长预算全根性能筛查，没有验证低内存玩家宿主、原生整场部署或可见Steam性能；原作者失败与未验证项保留在所属报告。

## 性能研究分支

既有组件、药水、魂枢及未达标原型的合同与历史结果见[历史卷18](archive/testing/volume-18.md)。PR #207最新上游整合、逐次ABBA、23根品质回归及NoGC波动/超时限制见[当前验收](performance/pr207-upstream-0494-integration-20261005.md)。

## 手牌上限状态一致性（PR #224）

原版根／Fork 合同与贡献者的动态上限及耗时证据见[历史卷21](archive/testing/volume-21.md#手牌上限状态一致性pr-224)。

## 多人实验体同预算对照

v0.113.1。每个起点一次搜索，单线程、搜索种子 20261124、180 秒或 300000 次转移先到为止。各组都用满转移预算，计时只含搜索。三人 A10 的 23/29/25 张牌取自第 46 层入场历史，原始洗牌未知，本次比较和复打使用同一重建根。四人 A0 从原生战中快照恢复，P2 跳过赌博筹码。逐席数字依次为 P1 到 P4。

| 起点与算法 | 搜索耗时 | 交付结果 | 逐人余血 | 逐人累计掉血 | 各席耗药 |
|---|---:|---|---|---|---|
|三人 A10，旧版|46.75 秒|74 步前缀，敌方各形态合计剩 1210|4/21/37|65/59/33|0/2/2|
|三人 A10，最终版|54.52 秒|113 步，T7 击杀，全员生还|66/57/67|3/23/3|0/2/2|
|四人 A0，旧版|44.26 秒|70 步前缀，敌方各形态合计剩 2512|69/55/33/1|13/22/17/28|3/2/3/3|
|四人 A0，最终版|60.89 秒|180 步，四端 T8 击杀，P4 于 T3 敌方阶段倒下|57/45/17/0|25/32/33/29|3/2/3/3|

三人旧版滚动复算在 T8 敌方扑击时首次倒下 P1、P2。同预算旧版前缀在 T3 敌方阶段就掉了 33/27/33，最终版仅掉 3/0/3。两版均在 T1 用完四瓶，最终版让 P2 先对 P1 使用能力药，再对 P3 使用无色药。P2 在 T7 击杀。

同根消融。始终允许败因回溯，2244 次转移首次全活，最终损 60，三端 T8 胜。只关闭定向切点，首次全活推迟至 25753 次，最终损 29，三端 T7 胜。最终版保留前者 2244 次首个全活，在第 179878 次找到后者的 113 步路线。四人起点一次都未找到全员生还，未触发降损阶段。

多人本席自动、采纳建议、手动行动后的路线续接及跨席随机数差异，见[联机排查](troubleshooting.md)和[逐席核对用例](testing/combat-verdict.md#团队建根选牌与降损)。
