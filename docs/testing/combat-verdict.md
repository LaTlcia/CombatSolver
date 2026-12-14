# 单场判定、出口与营火验证

## 胜负徽章与读档

当前版本面向游戏 v0.115.0，最低依赖 RitsuLib 0.6.19。单人面板显示当前局面与用药策略下取得的证据。悬停徽章查看原因。下表中「模拟胜路」要求面板所示路线已经结束战斗、没有风险标记，且并非只找到死亡路线。

| 单人徽章 | 触发条件 | API 的 `CombatVerdict` |
|---|---|---|
| 可赢（原生复核） | 独立进程已从相同起点重放出胜利，战后出口通过核对 | `Winnable` |
| 可赢（原生复核中） | 有模拟胜路，正在搜索或等待原生回放 | `Unknown` |
| 可赢（模拟胜路） | 有模拟胜路，但缺少原生起点或 Worker、暂不支持原生复核，或复核超时 | `Unknown` |
| 已证当前策略下无胜路 | 已排除当前策略下的所有合法胜路 | `ProvenUnwinnable` |
| 能否获胜：未知 | 尚无充分证据，或出现回放不一致、胜负证据冲突 | `Unknown` |

[CombatAnalysisApi](../../src/Api/CombatAnalysisApi.cs) 的 `GetLatestAnalysis()` 只读取当前单人分析，局面失效后可能返回 `null`。同一局面可有多个已复核的[战后出口](../../src/Api/CombatAnalysisContracts.cs)。用 `TryGetExit(rootToken, exitId, out exit)` 取回指定出口，分别读取击杀时的 `KillHp` 和战后效果结算完、选择奖励前的 `SettledHp`。团队分析通过 `ExportTeamAnalysis()` 导出 UTF-8 JSON。

游戏版本、补丁和监听器会影响证明范围。[精确残局审核](../../src/Prediction/ExactEndgameHost.cs) 针对游戏 v0.115.0 和 RitsuLib 0.6.19 或 0.6.21 的指定配对程序集。0.6.21 的[关键词查询补丁](../../src/Engine/Common/MirroredHookListenerFilter.cs)已确认只读，适用于回放根核对。0.6.21 的配套 Runtime 与 Shared 另通过了通用有限回血审核。其他模组改变模型表或战斗状态时，按[原生复核排查](../troubleshooting.md)区分不支持和证据冲突。

### 读档与边界验证记录

- `UI-LOCALIZATION` 使用 `PHROG_PARASITE_ELITE`，在英文、简中和繁中下检查就绪、搜索中与清空候选后的标签及提示。仅完整无风险胜路在原生复核等待期间或无法执行时显示可赢。死亡路线、风险路线、未完成路线与证据冲突均保留未知。对外 `CombatVerdict` 不从界面路线推断。
- `MIRRORED-HOOK-FILTER` 使用 `IRONCLAD`、`FUZZY_WURM_CRAWLER_WEAK` 和根快照停止参数。RitsuLib 单独安装的已审核关键词查询补丁不改变原生回放根。再加一个前缀后，实机与冻结根都必须记录补丁，移除后指纹恢复。
- 战后出口与下一战的拒绝用例分别检查两条路径。翻转录像的 `ModelIdHash` 一位时，两者都返回 `native_replay_unsupported`。改动战斗根或可用目标时分别返回 `native_replay_mismatch` 与 `route_mismatch`。击杀 HP 变动必须拒绝出口。各失败回执均检查原因摘要。
- 游戏 0.115.0、BaseLib 3.4.9、RitsuLib 0.6.21 的隔离读档对照使用故障机器人第二层 `SLUDGE_SPINNER_WEAK`。旧包复现两条进程在 `RestoredSearch.Solve` 因 `hook_projection_patches` 多出一项被拒。修复后第 4 回合击杀，生命 71 → 65，3 条候选均原生复核通过。5 个预览任务结束后两条路径到达 `SEAPUNK_WEAK`，均为战损 3、第 3 回合击杀。另一路停在事件选择。
- [地图与营火捕获](../../src/Runtime/NextBattle/MapDecisionCapture.cs)的过渡帧用例中，单人跑局已经可读，`NetService` 尚未就绪。营火预览返回 false，地图捕获返回 null，接入单人服务后恢复准入。`UI-NEXT-BATTLE` 覆盖预览界面与原有未知徽章译文。

## 团队建根、选牌与降损

下表对应[团队测试入口](../../src/Testing/Contracts/Search/UnattendedTestRunner.TeamPotionSearch.cs)，场景名统一加 `TEAM-POTION-JOINT-` 前缀，角色为 `IRONCLAD`，默认遭遇 `FUZZY_WURM_CRAWLER_WEAK`。请求还需 `schemaVersion=1` 与 `cards=[]`。后文保留各次验证的宿主版本和参数，离线专用探针与配套 Worker 需另行准备。

| 场景后缀 | 断言 |
|---|---|
| PAUSE-ACTION | 双人三层嵌套选择。核对同一前缀的两个后继、原生出牌、父子快照、11 条随机流和 CardPlay 身份。 |
| PAUSE-START、PAUSE-END | 三人带闪电与等离子，开场三层、收尾两层。按选择席位核对监听器游标、原版确认顺序和 12 条随机流。 |
| LANES | 同根 1、2、4 路交错计时。先固定 1024 次转移比对路线质量，再检查 16 个种子、取消和预算回收。见[并行搜索与回放](../performance/ils-workers.md)。 |
| AUTOMATION-INBOX | 600 次空闲读取只捕获一次，事件合并、忙碌、兜底、核验根写隔离、过期拒绝以及本机和采纳路线各一张自用牌的原生回执。 |
| CHOICE-CACHE | 宽池找到的队友双选经定向重放预绑定并由原生选择器消费。核对 4、8、全量三档、错席、乱序、v4 降级拒绝与 v5 续接。窄池碰过采样上限仍能发布无边界胜路。 |
| ENEMY-CHOICES | 遭遇 `KNOWLEDGE_DEMON_BOSS`，集体结束后的选择人顺序、旧根、替换动作数组和无预解析记录均有断言。 |
| ROUND-CHOICES-AFFLICT-2 | 让首席抽牌并受到束缚，次席随即选牌。核对三次附着记录、双席逐字段重放、分支间对象隔离，并断言缺少映射或附着已解除时拒绝恢复。 |
| ROUND-CHOICES-PILLAGE-1 | 覆盖整轮攻击牌均被阻止、没有出牌且全部洗回的情形。可正常打出的连续抽牌、计数达到触发点、洗牌补入新牌须按原生顺序继续。循环风险不能充当胜利或必死证据。 |
| ROUND-CHOICES-SOLO-1 | 核对单席开场连续选择的游标、回复次序、随机数和父分支隔离。 |
| TACTICS | 对照选牌结算后七项资源特征与完整价值输入。检查少于六项时跳过动作先验、恢复宽手牌排序、目标席临时增益、联合扰动和独立续搜。 |
| AUTO-END、STRENGTH-ORDER | 恢复选牌后的自动结束只作用于对应席。核对药水与出牌顺序。 |
| ROUND-CHOICES-RNGIMPLICIT-3 | 多席同时隐式选牌明确分类为交错顺序未定。 |
| REFINEMENT | 种子 53、500 次转移、16 个种子名额。检查发布结果不退化、独立降损重启、零预算、非法热启动和深度限制。 |
| MULTIROUND | 对照两阶段穷举与原生逐席账本。额外设置 `OFFLINE_HARNESS_TEAM_BENCH=1` 时先按种子 17 和 512 次转移预热一次，七次独立搜索计中位数，计时外逐次重放，要求第二回合全活且损失 8 HP。 |
| WORKER | 同一开关开启双 Worker 三轮复用，要求热轮 PID 与冷轮相同。每路每轮 96 次转移，检查独立计数、选择计划不外传、父进程重放逐席血量与药水一致。保留原生跨回合恢复和热启动合同。 |

阶段二固定双人场景启用 `DOTNET_TieredCompilation=0`，阶段一与阶段二搜索中位数分别为 24.412 和 24.594 ms，原生结算两席各损失 4 HP。双 Worker 共 192 次转移，30 个候选全部重放一致，预算触顶计数为 2。

## 多人首领与直接致死

本批离线合同使用 `OfflineSearchHarness` 的 `ProductionProbe` 构建，参数为 `OFFLINE_HARNESS_COMBAT_CONTRACT=1`、`--milestone M1 --request <请求文件> --out <输出目录>`。请求含下表的场景、遭遇和角色。四席 `TEAM-POTION-JOINT-EXACT-4` 用默认蠕虫遭遇，验证灼伤穷举、预算耗尽、目标分配与原生团灭。`TEAM-POTION-JOINT-WORKER-PROOF-4` 额外需要配套 Worker 和 .NET 9，先验证隔离进程胜负回执、保药和用药。正式安装时 `CombatSolver.Workers/` 与 `mods/` 并列，见[安装与兼容性](../../README.md#安装与兼容性)。v0.115.0 回放在 `EndTurnPhaseOneFlush` 完成后发送各席就绪动作。击杀账本在战后遗物回血前冻结。

同一离线合同入口也支持 `HP-MODIFIER-COLLECTIONS`、`TURN-POWER-ORDERING`（铁甲战士）、`AUTOMATION-CAPTURED-ROOT`（故障机器人）、`MELANCHOLY-OSTY-DEATH`（亡灵契约师），遭遇均为 `FUZZY_WURM_CRAWLER_WEAK`。亡灵契约师的 `CONSTRUCT-OSTY-RISK` 使用 `CONSTRUCT_MENAGERIE_NORMAL`，逐字段核对护卫后的下回合和奥斯蒂替伤能力的回合初层数。

单人合同使用独立进程运行 `--milestone M1`。默认铁甲战士搭配 `OFFLINE_HARNESS_DAMAGE_CHECKS=1` 检查荆棘反伤、溢出和两种宠物的替伤顺序。`--character FOOL` 分别搭配 `OFFLINE_HARNESS_STAMP_CHECKS=1`、`OFFLINE_HARNESS_FOOL_CHECKS=1` 检查逐字段变异、旋律和预览时机。精确残局的 `OFFLINE_HARNESS_EXACT_NATIVE_WIN=1`、`OFFLINE_HARNESS_EXACT_NATIVE_DEATH=1` 使用 M2，先断言未知生命回调或程序集版本撤销证明，再按求解结果执行原生出牌或唯一结束回合动作。在 v0.115.0 中，0.6.19 和 0.6.21 各自配套的 Runtime 与 Shared 可进入审核。混装或附加未知补丁时，这项证明必须保持关闭。

无人测试请求使用下表的 `scenarioId` 和 `encounterId`，角色选 `IRONCLAD`。团队场景自动建三席，实验体自动设为第三幕 A10。单人入口直接走正式求解器的结束回合回放。

| scenarioId | encounterId | 断言 |
|---|---|---|
| TEAM-POTION-JOINT-FORMS | TEST_SUBJECT_BOSS | 三条命为 432、826、1220。两次致死出牌、等复活、复活后重建根、独立 Fork、跨回合行动及最后击杀。 |
| TEAM-POTION-JOINT-STEAM | WATERFALL_GIANT_BOSS | 击穿前、准备时、锁伤后建根。准备零伤害，爆炸逐席扣血，与原版自毁对照。 |
| SOLO-FORMS-RECAPTURE | TEST_SUBJECT_BOSS | 单人求解器从两次零血窗口结束回合，与原版复活后重建的根核对血量、有效生命和下一招。 |
| SOLO-SANDPIT-COST | THE_INSATIABLE_BOSS | 17 HP、99 格挡的玩家被吞，预计即死战损 17。现场先受伤 3、回血 3 再被吞，账本与回放均记战损 20。 |
| SOLO-STEAM-RECAPTURE | WATERFALL_GIANT_BOSS | 单人结束回合回放与原版逐阶段对照。 |
| TEAM-POTION-JOINT-SANDPIT | THE_INSATIABLE_BOSS | 两席剩一回合的流沙。普通与直接致死、格挡、单人逃生、击杀来源、Osty 归属、团队分享与 Worker 序列化。第二个根要求两席都先逃生，下一回合击杀。 |
| TEAM-POTION-JOINT-ILLUSION | FOGMOG_NORMAL | 原版召出 EyeWithTeeth，击倒后通过团队 REVIVE_MOVE 恢复满血。 |

2026-12-12 在 macOS arm64 上用本机 v0.115.0 的 `sts2.dll` 执行这七个专项，另通过倒地队友钩子、掩护者死亡、力量药水排序、跨席支援牌、玩家死亡能力清理和瀑布巨兽攻击意图切换六个既有合同。三人沙虫直接结束的逐席损失为 54 / 0 / 14，打一张逃生牌后为 0 / 0 / 14，击杀来源后为 0 / 0 / 0。第二个根用 1,024 次转移预算找到两席各打逃生后全活的胜路，并重放核对逐席成本。

普通双人哨兵使用 `FUZZY_WURM_CRAWLER_WEAK`，敌方 26 HP，P1 痛击、P2 打击，搜索种子 17，512 次转移。游戏安装版与本次 Release 均在 T2 全员生还、合计掉血 8，路线均通过回放。各预热一次后计五次纯搜索耗时，中位数分别为 63 ms 和 60 ms。

## 0.51.12 的验证条件

macOS arm64、v0.114.0 隔离客户端，联合动作在同一实例中模拟多个席位。

| 场景 | 实际观察 | 当时使用的用例 |
|---|---|---|
| 智能用药 | 肌肉与能量各自的两条路线均在 T2 以 67 HP 胜；需要额外 5 伤击杀时保留肌肉药水。果汁、强制用药保留。多人满血可省血瓶，强制时仍使用。 | `SMART-POTION-CONSERVATION`、`TEAM-POTION-JOINT-CONSERVATION` |
| 草蜢偷牌 | 单人直接结束偷震荡波+，先打出它则偷防御。双席直接结束各偷一张震荡波+，一号先打出它则分别偷痛击和震荡波+。分别与原生 SwipePower 的卡牌、升级及持有人比对。另验证原生无可偷牌、同根正式推荐及 Godot 标签。 | `HOPPER-FORECAST-END`、`HOPPER-FORECAST-PLAY` 及对应的团队场景 |
| 夺回奖励 | 击杀后原持牌者得到一份领回奖励，领取使同一实体永久牌回到牌组一次，跳过时牌仍不在牌组。实际逃走没有领回奖励。双席分别领取和跳过，逐席核对原牌。 | `HOPPER-FORECAST-REWARD` / `-SKIP` / `-ESCAPE`、`TEAM-HOPPER-FORECAST-REWARD` |
| 额外战损 | 单人同根放跑掉 8 HP、夺回掉 11 HP。额度 2 选放跑，3 和 4 选夺回。团队同根两人存活，差额 3 HP，通过相同阈值。两条路线均零损时，额度 0 选保牌；另一个只可放跑的双人局正确标出夺回代价未知。地图预览覆盖同价保牌、更新单边价格与跨阈值更改路线。43 项地图合约包括异步返回胜路的两种到达顺序，并分别保留可重放的动作包。 | `HOPPER-RECOVERY-BUDGET`、`TEAM-POTION-JOINT-HOPPER-BUDGET`、下一战预览用例 |
| 局外设置 | 原生营火将额度设为 3，重新加载设置并打开面板仍显示 3。真正休息后进入地图改为 2，也能保存，两次均保持禁忌魔典额度。 | 隔离客户端的营火与地图界面用例 |
| 同预算哨兵 | 同一 SHRINKER_BEETLE_WEAK 快照、种子 17、3,000 节点、30 秒，0.51.11 和候选版本的空药带、智能肌肉药水两组均为第 2 回合零战损、零耗药。含冷启动的单次耗时分别为 2.07/1.92 秒及 2.30/1.95 秒。 | 同根固定种子的 ProductionIls |

## 0.51.11 的验证条件

macOS arm64，游戏 v0.114.0，RitsuLib 0.6.16。原生探针和 Godot 用例都使用隔离存档。

| 场景 | 观察与验收 |
|---|---|
| 小残局 | 1 HP 持灼伤且只能结束回合，精确展开判无胜路，游戏原生结束回合后死亡。增加超出证明域的牌时保留未知。物理药槽中的瓶中精灵即使设为禁用也阻止判负；小树到达局部工作上限仍返回未知。 |
| 双目标 | 三次 6 伤打 7/11 HP，即使总伤恰好也不能分出胜路。改为 6/12 HP 后，回溯目标并逐张原生出牌清场。相同 10/20 HP，交换抽一攻击链的两张牌后，原生获胜目标次序分别为 2、1、2 和 2、2、1。另有 106,832 项整数案例与独立穷举对照。 |
| 单人出口 | 同一原生根在预览关闭、一个总线程下产生保留或消耗星辰药水的两个出口。击杀 59 HP，燃烧之血结算后 65 HP。恢复后出口 ID 一致，错误根、错误击杀 HP 被拒绝，旧根失效，调用方改返回数组不会改缓存。按请求文件落盘至回执落盘计，保药 1.457 秒，耗药 1.465 秒，均含 worker 冷启动。 |
| 营火 | 休息由 40/72 到 61/72。向前进入 SHRINKER_BEETLE_WEAK 后，预览与独立原生操作所得战斗根逐字段一致，第 2 回合胜、累计掉血 0。 |
| 速度药水 | 相同战斗根，不喝、先防御后喝、先喝后防御，回合末格挡分别为 5、5、10。下一回合均无敏捷，前两种的生命相同，只有第一种保留药水。没有测试者的战斗快照，无法核验其截图的后续四个回合。 |
| 实际选路回归 | 两个版本的 ProductionIls 在同一速度药水战斗根、种子 17、单线程、3,000 节点与 30 秒预算下，均为 T1 痛击、打击，T2 重锤获胜，掉血 0。0.51.10 在打击后喝速度药水再结束，新版直接结束，药水仍在。 |
| 多人 | 双人和四人原生客户端检查同根保药和耗药两种出口，核对逐席生命及药槽。三席独立客户端从同根获得两个出口，第 1 回合胜，击杀及结算时三席均为 80 HP。四席全员灼伤截止局验证完整树和固定伤害判定；限制展开后返回未知。四席原生结束回合后全员死亡且敌人存活；单线程被占用时核验仍服从原截止时间。队友路线收据按根和全部动作匹配。 |
| 营火界面 | F7 火堆未选择休息、地图关闭时，原生 Godot 客户端显示带休息条件的下一战。此时仍为 40 HP；点击原生按钮后变为 61 HP，旧根及其列表清除。下一战面板分别在 eng、zhs、zht 检查了展开、收起和不同分支更新。 |
| 同预算回归 | SHRINKER_BEETLE_WEAK，种子 17，3,000 节点，30 秒，同机两个独立 worker。0.51.10 与开发版均用 141 个节点、686 次转移，零损第 2 回合胜。从进程启动到首胜为 2.012/1.959 秒，退出为 2.199/2.163 秒。各一次，计时包含启动，不能推断整体性能提升。 |
| 历史 Vantom | 匹配原存档的 v0.113.1 游戏与冻结版求解器重放，第 9 回合胜，剩余 4 HP。9,915 次扩展转移，含重放 11,812 次，完整路线与历史对照一致。 |

双人、四人可用 `TEAM-POTION-JOINT-WORKER-DIRECTIVES` 及 `TEAM-POTION-JOINT-WORKER-PROOF-4` 团队合同复跑。营火实际界面通过单独启动的隔离客户端检查。

当时另用离线探针核对精确残局的数值与原生操作、保药和耗药的战后出口。营火与速度药水对照均从原生营火入口存档恢复，单独保存输出。

该批次没有跨机器 Steam 联机或 Windows 客户端结果。双席 worker 在同时另跑一个隔离游戏实例时有一次未收到 DONE，单独复跑通过。仓库所有权脚本在改动前后均报告原有的 `CombatSearchCoordinator.cs` 1219 行超过 1200 行。

## 0.51.10 · 游戏 v0.114.0

macOS arm64、Steam public-beta Build 26909018，使用独立存档和 RitsuLib 0.6.16。原生用例通过 macOS 隔离客户端运行，单项超时 120 秒，退出后清理实例。测试时通过 `COMBATSOLVER_BASELIB_DIR` 指定 BaseLib 安装目录。

| 范围 | 本轮结果 |
|---|---|
| BaseLib 3.4.8 与 CombatSolver | 两者均完成初始化和模型扫描，铁甲战士首回合获胜，结束时 80/80 HP。 |
| 愚者战斗 | 15 个普通卡牌、6 个塔罗场景通过原生差分。箭槽、首张 Ki 的随机升级、能力牌跨回合、重放和两种小花各有专门场景。 |
| HP 与转移 | 168 组原生扣血边界通过。Wuppy、格挡、缓冲、荆棘和 Hard to Kill 共 6 个对照通过。2 格挡加 2 层 Hard to Kill 的单项检查确认掉血 2。 |
| 动作中死亡 | 怪物反伤身亡后，预测与原生均在弃牌堆生成 1 张伤口。狂宴触发荆棘的终局核对为 3/83 HP。 |
| 选牌边界 | 铁甲战士首次变出 The Shot 后获得箭槽，射击造成 20 点伤害及 1 层穿刺。Wah Ki 击杀最后一个敌人时免去弃牌选择，同一场景在移除终局判断的对照构建上失败。 |
| 升级与覆盖目录 | 原生和模拟升级分别移除 Mythic Form 的 Ethereal、移除 Optimism 的 Exhaust、给 Quiver 增加 Innate。CoverageCatalog 对 3,438 个钩子的分类、运行证据和状态写入检查通过。 |
| 搜索工作进程 | 读取已有地图分支存档后完成独立搜索，返回第 2 回合胜利、掉血 0。 |

## 自适应纯 ILS 多起点回归（本地）

| 同根场景 | 对照与结果 |
|---|---|
| A10 愚者 F24 残杀千足虫，48 HP 入场 | 旧版默认种子 17 在 1,693 个节点后只找到死路。新版在相同根和 180 秒预算内自动派生第二起点，先得 4 HP 胜路，继续换起点后先后达到 13 HP 和 20 HP。180 秒到时保留 T3 胜、剩 20 HP（340,116 次搜索转移，含重放 371,154 次）。玩家单机历史为 T3 胜、剩 13 HP。 |
| 同一千足虫，3,300 个节点 | 第 3,231 个节点带着 4 HP 胜路重新出发；剩余 69 个节点用尽，返回的完整路线与原胜路逐动作一致。 |
| 同一千足虫，180 秒、1,800 个节点 | 两次起点分别消耗 1,693 和 107 个节点，合计 1,800 后报节点边界。 |
| O068 / BECKON | 分别对比两版成品 ILS。预热后 300 ms 均得到相同胜路；30 秒宽松上限时路线逐动作相同，搜索转移分别为 1,137 / 19，含重放分别为 1,490 / 42，均无重启。300 ms 的冷启动可能在首轮完成前超时。 |

搜索采用独立 .NET 离线宿主和复制的存档。手动种子、共享缓存与自定义时间的合同入口为 OfflineSearchHarness 的 `OFFLINE_HARNESS_ANCILLARY_CHECKS=1`；可用 `OFFLINE_HARNESS_PRIOR_DEATH_ROUTE` 提供同根的旧版死亡路线缓存验证替换。
