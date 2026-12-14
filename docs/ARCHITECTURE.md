# CombatSolver 架构与职责地图

本文说明当前运行链、状态所有权与源码入口。[模组清单](../CombatSolver.json) 要求游戏 v0.115.0 及以上、RitsuLib 0.6.19 及以上。安装布局见[使用说明](../README.md#安装与兼容性)，当前并行预算、日志和实测条件见[进程内并行与 SearchWorker 热池](performance/ils-workers.md)。

## 单场判定、战后出口与营火

- `src/Search/CombatBeamSolver.ExactEndgame.cs` 在准入域内按动作前缀展开。预算、截断、未建模的行为等都会终止证明。双目标共用 `FixedDamageAllocation` 的整数位集和前驱，找到的目标序列仍进入常规动作执行。单人和团队共用 `src/Prediction/ExactEndgameHost.cs` 审核原生程序集、补丁及回调。团队另由 `TeamFixedEndgame` 捕获封闭域，`TeamEndgameProof` 执行证明。
- `src/Search/VictoryExitCandidates.cs` 在 ILS 选择主路线时留取备选。单人 `Runtime/SearchWorkers/CombatAnalysisSession.cs` 管理同根候选、预算、失效和公开快照。配套 SearchWorker 恢复战斗并执行游戏动作，分别截取击杀与战后结算两个时点。主进程核对请求、根、模块身份、击杀回合与生命数据后才登记出口。出口的 `Replay` 支持从原生根重放，`SettledRun` 保存战后选择前的状态。调用方取得的字节数组为独立副本。
- 多人由 `Prediction/Multiplayer` 冻结各席位，`Search/Multiplayer` 处理联合动作和结束回合，`TeamNativeVerdict` 在隔离进程验证游戏胜利。只读 API 从 `Runtime/Multiplayer/TeamAdviceSession` 读取本机结果，采纳队友建议时，先按根和完整动作匹配本机回执；无匹配时，本机隔离重放。更换根、药水指令或采纳对象后重新核对。分享包只传建议。
- `Runtime/NextBattle/MapDecisionCapture.cs` 在读档完成、`RunManager.NetService` 已就绪后捕获单人的可走地图出口或可选休息的营火。`NextBattleSimulation` 在独立进程重建该休息点选项，提交原生 HEAL，再按可达地图出口分支。遇到需要选择的奖励会产生相应条件。

- `Search/PotionConservation.cs` 比较省药前后的完整终局。单人 ILS 和团队搜索在独立分支去掉一瓶智能药，再按原动作重放。单人 `Search/CombatBeamSolver.IlsPolish.cs` 还会在余费回合结束前补打至多三步。每组进程内通道合计最多 6,144 次转移，所有重启共用配额。多路搜索先预留一次补打和严格重放的额度，此后按普通搜索转移数的八分之一逐步开放，补打自身不增加额度。只有完整重放一致且 `WinCost` 严格改善才替换原胜路。
- `Search/HopperTheftForecast.cs` 保存被偷实体牌及其归属，`Runtime/HopperForecastSession.cs` 从稳定根分别取得实际偷牌和立即结束回合的结果。战斗面板读取这些结果及同根推荐路线。局外 `UI/MapGrowthPanel.cs` 复用成长设置。
- 单人由 `CombatBeamSolver.IlsObjective` 保存并比较保牌和放跑两类胜路，跨 worker 通过 `WorkerPortfolio` 重放；多人由 `Search/Multiplayer/TeamHopperRoutes.cs` 保留同一存活人数下的两类见证，`Runtime/Multiplayer/TeamHopperVerification.cs` 复核动作、掉血和失牌。

多人续行按已完成动作匹配卡牌。已有实体使用战斗牌编号；连续合规出牌产生的临时牌还要核对牌面状态和手牌位置。已核验路线的动作绑定随原动作数组缓存，下一次行动仍从新的真实局面重放剩余步骤。

## 1. 运行链

主线程捕获稳定战斗根 → 冻结请求政策 → 后台分支搜索 → 主线程接收结果 → 原版公开入口部署当前回合 → 续用戳核对或重新捕获。

后台只读取根与分支状态；真实战斗对象只用作稳定身份或只读模型元数据。未知语义形成明确边界或失败。

单人 `Runtime/SearchWorkers/WorkerPortfolio.Local.cs` 先保留主路，再按总线程上限、可用许可和根的 `SupportsLocalLanes` 决定是否增加最多三条辅路。主路完成前至少保留一半节点，未准入的配额仍归主路。每路从冻结根分叉模拟器，独占求解器、搜索缓存和种子区间。每个线程单独进入通知隔离，整个请求共用引用计数的 GC 作用域。`Search/IlsOptions.cs` 定义主路、保命、省药和探索策略。辅路胜解先在独立影子状态重放，再经各路邮箱交给主路比较。主路搜索停止后，协调器继续接收已复核的候选。采用请求先锁定路线，再取消本代所有辅路。旧代进度不会覆盖新搜索。

多人由 `Runtime/Multiplayer/TeamLocalPortfolio.cs` 在冻结根的所有者线程创建独立分支，辅路独占 CPU 许可、通知隔离、动作缓存及随机流。每路用原子邮箱保留最新改进，`TeamSearchSession.CheckCandidate` 在独立核验根检查行动、阶段、敌方有效生命、逐席账本与药水。原生胜利终审仍走隔离进程。存在跑局或战斗订阅者、BaseLib 卡牌修饰器或适配的 OnPlay 回调时，该根只走进程内主路。

单人与多人共享 `Search/SearchLaneBudget.cs`。主路至少持有一半预算，辅助通道先取探测份额，余量按最近通过独立重放的改进分片发放，分片后权重衰减。每路归还未使用额度一次。单人计展开节点，多人计联合转移。每次搜索都有共同的墙钟截止时间。单人每 150 毫秒或 1,024 次转移统计一片。新开局指纹只影响配额，不参与状态剪枝。保命与省药路按角色使用同一份快照上的两个原始网络输出。省药复核只重放指定动作，每步重新核对合法目标和选牌凭证。

`WorkerPortfolio` 与 `TeamWorkerPortfolio` 调度跨进程搜索，录像异步准备。`WorkerActivity` 按请求分别统计进程内转移、热池复用和子进程的六个阶段（请求、准入、启动进程、恢复根、启动搜索、完成）。主路在退出时用请求账本结算一次，取消时也保留已完成的工作。子进程按请求 ID 回报 `ROOT`、`SEARCH`、累计 `PROGRESS` 和 `DONE`。进度用于诊断，只有最终回执才能退还未用配额。`WorkerProcess` 选择单次进程或 `WarmWorkerPool`。热池按请求占用 CPU，按存活进程计 RSS。`WorkerMemoryBudget` 把启动预留、恢复后的常驻内存和增长余量计入同一游戏实例的 8 GB 水位。单人及团队搜索经 `WorkerFrame` 收发限长帧，守护进程在清空上一局、行动和回调后才发布完成帧。空闲超时、内存越界、取消、异常、父进程退出和引擎退出触发回收。下一战预览和原生胜负复核使用一次性进程。各项指标见[并行搜索与 Worker](performance/ils-workers.md)。

挂起选牌由主线程记录原生提示及动作前的冻结输入。单人 `CombatBeamSolver.SetupOpenings` 为辅助路固定选牌及结算后的回合戳，`SolvedRouteCache.Setup` 仅在同局同策略内检索并从准备阶段重放。多人 `TeamPendingDecision` 管理可见请求，搜索只读取冻结收据。`TeamNativePotionBranch.Pending` 从中断点分叉，`TeamRouteContinuation` 按实际回执和全席摘要核验剩余路线。已消费的回复不能用于再次提交或派单。

2–4 人团队建议由 `TeamAdviceSession` 管理。`TeamAdviceSession.Sharing` 优先分享完整路线，超出大小限制时尝试分享能独立核验的首个阶段。`TeamAdviceTransport` 负责房间发现、Steam 返回码和收包校验。`SteamHostConnectionScopePatch` 按游戏监听套接字或已接入的连接句柄筛选原生主机事件。`SolverOverlay.TeamAdvice` 将经复核的本机和队友建议投影到正式战斗主窗的路线区，设置、药水、窗口位置及快捷键沿用单人 HUD。多人可分别计算、分享、采纳建议和开启本席自动。药水页按持药者和实体药槽编辑，由 `TeamAdviceSession.Potions` 在本机战斗会话保管原瓶身份，计算时只传递席位、槽号、药水 ID 和策略。

主线程冻结全部席位、怪物及 RNG。普通战斗和额外回合通过 `TeamRoundTransition` 按共享怪物行动结算；`TeamPotionRules` 与 `TeamNativePotionBranch` 在影子上核对持药者、受药者、槽位、卡牌、选择和行动次序。`TeamSearchSession` 调度自适应 ILS 与可选子进程，共用用户的总线程数及 8 GB 子进程预算。子进程恢复原生回放并检查战斗和完整根指纹后才开始搜索。主进程从冻结输入分叉独立的核验根，后台重放候选。收到的 v4 建议也要从接收方的当前根重放，逐席核对累计掉血及其中的直接致死损失、终局生命和耗药，再比对胜负。`TeamSearchSession.CheckCandidate` 核验本机候选时还会比对各席的治疗量。多人模式的求解和收发路径均不会替玩家出牌。

`TeamAdviceSession.Adoption.cs` 管理待选建议和当前执行来源；`TeamLocalAutoPlay.cs` 根据席位和已结算动作驱动进度；`TeamNativeActionDriver.cs` 负责本席原生输入，按选择页持有人绑定操作。`TeamActionJournal` 在原生动作完成时记录实体和参与席。行动、历史、选牌、就绪、阶段、阵容及成员死亡复活事件使当前根失效，连续事件合并到同一次稳定捕获，每 5 秒兜底核对。会话按需物化一次模拟根。定向核验和续用重放时，`TeamChoiceTokens` 按动作下标收集选择并绑定根指纹和动作数组，集体结束的选择归第一步。主线程核对本机动作前的最新完整指纹、游标、实体和目标，仅消费本机生成的选牌计划。`TeamAdviceSession.Continuation.cs` 分别跟踪本机与收件路线、稳定根及动作游标。`Search/Multiplayer/TeamRouteContinuation.cs` 在冻结的新根上定向重放后续动作，必要时在当前阶段有界换序，并从新根重新计算逐席代价。

多人行动及回合边界的暂停由 `TeamNativePotionBranch.Pause.cs` 保管。模拟器退栈并完成历史、作用域及执行帧检查后，保留共享 RNG 位置、恢复点、监听器游标和待答席位。一个选择子树共享冻结前缀，每个答复独立分叉。所有待答面板、执行步骤、牌、死亡集和能力沿同一 `PredictionForkContext` 重映射。临时游标止于枚举器，动作缓存只保存已结算后继。

多人开场中，`Prediction/Multiplayer/TeamTurnStartResponses.cs` 在当前模拟分支中保存等待确认的能力及席位。谋略打断洗牌后的开场摸牌时，分支冻结可选实体和待执行的洗牌钩子，并记住该席剩余的摸牌次数。其他席位可继续开场；收到对应席位的确认后，恢复该席钩子和摸牌。玩家确认顺序随路线编码，回放按同一顺序消费共享 RNG。开场回答引发自动结束时，在捕获下一段执行状态前消费请求，只锁定请求席。敌方行动触发的选牌仅在单席、规格完整且无交错冲突时补全省略的选择席。

单人和多人共用 `CombatBeamSolver.StartPlayerSide`。普通回合冻结友方全员，额外回合只取获准玩家，选牌续跑和抽牌前缀沿用冻结名单。单人续用戳与团队决策根复用 `ContinuationStamp.AppendPowers`、`FoolStateSupport.AppendState` 和 `SimulatedCombatState.AppendMove`。普通路线沿用 v4。双方声明支持挂起选牌时才使用 v5，收据绑定应答人、选择序号、动作前根与结算后全席摘要。所有团队结算出口经 `TeamRoundTransition.ValidateSettledBoundary` 检查。

单人从挂起选牌开始时，`CombatBeamSolver.SetupOpenings` 在主通道轮转全部答案。辅助通道各自固定一个结算结果，独享开局池内全部收据。新一手牌尚未打出时，若所有代表盘面都面临致死攻击，`OpeningMacros.Relay` 让多个盘面跨回合竞争。它最多占用本通道前 60% 的时间，单次不超过 1.4 秒。相似盘面只参与候选限额分配。发布时仍从原始准备阶段核对提示、完整状态和胜路。

`Search/Acceleration/CandidatePressure` 持有八档压力的标量和 SIMD 公式。团队按每档最低生存余量评分，来伤取父节点模拟结束回合时的格挡前攻击量。`CombatValueFeatures` 从影子状态提取 96 维特征，覆盖准备阶段、已知牌序、席位间支援、增益到期以及生存、资源、敌人阶段、延迟伤害、牌库循环、成长、药水和保留窗口。伤害触发型阶段按敌方剩余生命与生效阈值之差、当轮和两轮覆盖率、解除致死攻击的机会分别编码。相同血量下阈值越高，所需伤害越少。`CombatValueNetwork`（96 → 96 → 48 → 2）输出单次定额续搜找到胜路的 logit 和胜局战略代价（战损与药水按 40 HP 归一）。概率头按两种种子、两种用药权限下四次续搜的实际成功比例训练。代价头只使用有胜路凭证的样本。

`ProjectValue` 在价值推理前从全队的药价均值和对数战损恢复支付下界。单人取已付战损和药价之和，多人按各席 `1 + 战损 / 15` 的几何均值反推保守战损，再加上全队已付药价。其余三项表达手牌抢伤能力、格挡缺口和费用覆盖。采集原始观测与动作父特征沿用原格式。`CombatValueGuidance` 用于保命、省药辅助路排序及开局跨回合结算后的比较。权重与着色器接口固定，评分不进入状态键、证明和最终胜路比较。

`CombatBeamSolver.PolicyExpansion` 只在单人辅助路的 ILS 展开中使用。父状态使用 64 维，行动使用 32 维，同父动作共享首层投影，`CombatPolicyFeatures` 读取合法动作、已算费用与目标，区分本回合可兑现的临时属性、永久成长、消耗换抽与计数器推进。未揭示时只编码触发机会。`CombatPolicyNetwork`（96 → 64 → 32 → 1）在 Fork 前计算动作先验。多人切席后重算行动席和队友缺口，父投影不跨席复用。任意非空批次都计算先验，六个动作起才允许缩减首访宽度。单人同一动作有多个回答时，`WriteSettledChoice` 在各分支结算后用七个槽表示可用攻防、过牌、保留、成长与手牌余量。合法空选照常参与。各回答只计相对最佳选项的分差，增加组合数不会提高父动作先验。`CombatPolicyGuidance` 管理重访宽度、保护动作和对排序的加分。保命与探索通道按重访次数拓宽，省药通道从首次访问起完整展开并保留先验评分，不分配访问表。访问记录只决定宽度，未完整展开的父节点不得写入前缀树或回合出边表。主路、禁药探测、严格增量核验与精确证明保留完整展开。

`CardChoiceSupport.Ranking` 在安全的手动选牌暂停点复用公共前缀。`CombatChoiceFeatures` 用当时的影子手牌、费用与可选牌提取 12 维需求、12 维所选牌价值及 8 维选后估计，另用 16 维区分提示来源、保留收益、牌序可达性、弃牌触发和队友支援。选牌前先计算可支付手牌摘要。每个子集只调整增减的牌，检查最后一个可用毒源或过牌来源、虚弱能抵消的来伤、消耗引发的抽牌和条件格挡。置顶按受击抽牌窗口与 `MonsterMoveEffects.DrawBindingTurns` 区分立即回抽和下一轮摸牌。生成牌的临时免费仅来自同一组真实揭示。`CombatChoiceNetwork` 在分叉前计算 48 → 48 → 24 → 1，`CombatChoiceGuidance` 将有界分数叠加到留牌、滤牌和回洗排序。后继真实抽牌只进入训练标签，不作为选牌网络输入。保命与探索通道从 4 个拓宽至 8、16 和完整列表。可选药水的消耗、弃牌换抽子集按 4、8、完整列表拓宽。指定使用、严格回放与验证路径保留完整选择。单张置顶、取回与生成选牌始终完整展开，先按可见牌评分，再在同一动作内用相对最佳回答的分差排序。分数按令牌列表的引用暂存，每次展开具体动作后清空。部分展开不会成为证明。

`StrategicEffectModel.TurnPayoff` 将本回合到期的属性与永久成长分开。手牌按能量、星星、有限免费次数合用一份预算。可立即抽到的有序牌只给部分权重。消耗和抽牌按本回合事件增量识别，计数器、费用和回洗变化也能触发药水联合扰动。评分只决定搜索顺序。

`CombatBeamSolver.OpeningMacros.Pressure` 在高压回合保护无伤、受伤存活、临界和资源转换盘面。分档只用于采样。`IlsOpeningPool` 分别登记普通访问与独立续搜领取记录。`CombatBeamSolver.SubRootRestart` 从冻结根创建新求解器，重放到 T2–T4，校验指纹、续用戳、战损及药水账本，再用独立搜索树续搜。从原始根再次重放整条胜路，通过终态及资源核对后才参与原有胜路比较。时间、种子和扩展量计入原通道。

`IlsFailureFrontier` 只存放当前搜索内可严格重放的阵亡路线，分别按存活时间、敌方剩余有效生命和死亡前成长潜力保留非支配代表。换起点时清空。胜负和已发布路线的比较仍使用原始结算。

单人扰动在切点内依次抽取行动类别、具体动作和目标、选牌组合。保命通道遇到多种弃牌组合时给每个切点等概率。探索通道在补全路线时分别扰动同一动作的各个选项。若有 n 个选项，独立均匀抽样的最大值为 m，将整组平移到最大值为 mⁿ，保持组内分差，同时让各组最高随机分遵循相同分布。

`Search/CardChoiceSupport.Discard.cs` 比较同一弃牌动作结算后的留牌、重抽距离和弃牌触发收益。`Search/IlsDamageWindow.cs` 把延迟伤害与结束回合后的已兑现伤害对齐到相同窗口。投影只用于排序，不参与胜负、剪枝或等价状态证明。

`CombatBeamSolver.IlsTactics` 在辅助路为多敌发育开局和已找到的零药胜路预留有界探索。修复切点按最早、最重、最晚掉血回合及其前序回合去重。智能策略允许从零药胜路的连续掉血窗口或首次能力启动后试用药水，先尝试复现原后缀，再在剩余额度内重排。用药探测与零药修复共用精修预算。新胜路仍须通过完整重放和 `WinCost` 比较。`TeamTacticalSampling` 按行动席统计合法槽位与目标组合。少于 6 项时原序放行并使用零先验，达到 6 项时才提取父状态并批量评分。按选择席给多选组合评分的流程独立保留。证明、重放和精确选择不借用采样结果。

`Runtime/Acceleration/HardwareAcceleration` 分别测量压力、价值（512、2,048 项）和动作、选牌（1,024、2,048 项）。自动模式只在同模型合批达到起测数量且 GPU 更快时派发，单个排队请求至少 128 项。三套双隐藏层网络各有独立的 SPIR-V 1.0 内核与常驻权重。动作内核接收一次父特征及各行动的特征，组内共享同一父节点的投影，合批时保留父节点边界。`PressureDeviceSession` 在专用线程持有设备、任务副本和权重，搜索只消费有效代次内未过期的结果。队列满、超时或设备不可用时由 CPU 完成评分。

团队搜索在 `Search/Multiplayer/TeamRolloutPolicy.cs` 估计出牌收益。它用父局面实际模拟的结束回合作为参照，逐席评估有效格挡、补牌、能力和跨席增益。局部排序中，可醒来的敌人被暂时打倒时按这次造成的生命变化和被取消的行动估价，跨回合仍保留其未来生命。临时力量以受益席当前手里单张能付费的攻击牌估算，永久力量按剩余回合估算。ILS 在发生倒人后，可以回到该席受创前的选择或更早的用药点重新展开，也保留随机扰动。取得全员存活的胜局后，每次降损重启都从冻结根建立独立参考，只跨阶段保留已核验的最佳路线。两阶段共用截止时间和转移预算，独立维护扰动轨迹与剪枝上界，共享对外发布的最佳胜局。同根胜路在 `Search/Multiplayer/TeamWinningRoute.cs` 重建带有累计战损的可扰动前缀，跨进程只传动作并在各自冻结根恢复。部分轨迹从高损阶段或上一阶段改变单步，其余继续常规扰动和重启。各批次和进程独占搜索种子区间。每条轨迹按种子抽取选牌分支；复核已选路线时使用完整合法动作和选牌身份。未击杀轨迹可指导下次扰动，界面始终按已验证的团队目标保留最好建议。

`TeamSearchOptions` 冻结团队搜索的深度和宽度。`TeamSearchResult` 用 `BoundaryKind` 记录选中路线的实际边界，用 `Exploration` 单独汇总探索期限制。搜索用有限候选池，具体建议走独立的按实体校验路径。重复动作缓存仅限单条搜索作业、同一物理父影子和完全确定的结算结果，缓存视图各自维护覆盖与枚举状态。

## 2. Runtime

| 入口 | 所有权 |
| --- | --- |
| `src/Runtime/Entry.cs` | 初始化、战斗生命周期接线 |
| `src/Runtime/Acceleration/` | 宿主注入评分后端。设备线程独占 Local RenderingDevice、管线、常驻权重与缓冲，按代际、截止时间和模式合并已就绪的推理任务。 |
| `src/Search/Acceleration/` | 压力评分、特征提取、价值、动作与选牌网络及 CPU 推理。独立 Worker 使用 CPU。 |
| `src/Runtime/SearchWorkers/` | 冻结战斗根、管理跨请求 CPU 许可与子进程 RSS、调度同根后台优化并回放胜路 |
| `CombatSolver.Workers/CombatSolver.SearchWorker.dll` | 单独安装的 .NET 9 程序，负责恢复原生局面、搜索和复核。未安装时仍可使用进程内搜索。 |
| `SolverController.cs` | 主线程请求、结果接收、续用、部署和自动执行 |
| `src/Runtime/NextBattle/` / `src/UI/NextBattlePanel.cs` | 在主线程冻结可走地图，隔离 worker 推进原生房间。协调器按代次与根接收结果，界面消费只读分支行 |
| `SolverControllerSessions.cs` | 战斗、搜索、部署会话生命周期 |
| `CombatBugReportUploadPolicy.cs` / `CombatBugReportDescription.cs` | 上传引导资格和错误分类。本版关闭上传引导，保留本地诊断。 |
| `CombatRootSnapshot.cs` | 在主线程捕获并核对稳定根 |
| `ContinuationStamp.cs` | live / predicted 跨回合一致性和字段差异 |
| `SearchGcPolicy.cs` | 进程 GC、NoGC 和跨战斗回收协调 |
| `SearchMemoryPressureSignal.cs` | 注入 Search 的分配边界与回收续搜信号 |
| `NativeChoiceRuntime.cs` | 原生选牌观察与逐实例计划匹配 |
| `PlayerTurnSetupPatches.cs` | 原生回合准备、选择和部署交接 |
| `src/Api/PreCombatForecastWorker.cs` | 预战独立子进程会话、请求和停止 |
| `src/Api/PreCombatForecastWorker.Idle.cs` | 空闲计时器发布、取消和取消源释放 |

政策由主线程从设置冻结到 `SearchPolicySnapshot`。后台通过请求参数、诊断 sink 与压力信号消费外部能力；算法不读取设置单例或操作 GC。Power 显示变量在主线程根捕获时物化；worker 只消费已物化值。克隆并发边界由 `BaseLibCloneConcurrencyPatch` 与原生克隆隔离规则维护。

常规 GC 搜索的系统余量、分配限额和 Gen2 回收由 Runtime 作用域持有，Search 只在排空后的提交边界消费压力信号。常规检查点刷新请求限额；不可分割提交通过显式退出将分配交给 CLR，下一请求重新建立限额。Runtime 在限额和诊断成功后登记作用域，入口失败释放信号并传播原异常；退出时按作用域清理计数和信号。

`SearchGcRuntimeInfo` 在 Runtime 一次探测按类型查询 GC 信息的能力。具备完整信息时保留后台回收与完成索引核对；检查点重建 NoGC 时直接请求一次压缩完整回收，确认新的压缩完成信息及释放的弱哨兵后才重建。Mono 等缺少详细信息的运行库以阻塞完整回收调用返回作为完成屏障；保守栈扫描可能保留弱引用目标，其存活状态独立于回收完成。暂停观测通过压力信号传递为可空值，Search 消费实际观测并保留其他工作量；检查点及回收日志明确标记不可用的暂停统计。

回合准备的原生自动出牌阶段完成选择后，续用交给 `StartCombatDeferredOperation` 管理。原生阶段先返回，随后原版解除行动暂停、上一部署释放会话，延迟操作再启动续用或重算。战斗重置取消并排空延迟操作，无人测试跟踪其异常与完成；准备阶段自身只等待所属原生任务。

预战空闲计时器以字段交换转移取消源所有权。
取消者取走当前源后负责取消和释放；后台只释放仍由自己持有的当前源。
token 在发布取消源前捕获，后台不再访问可能已释放的源的 `Token` 属性。
旧计时器完成时不能清除替代计时器或停止新会话。

## 3. Search

`CombatSearchCoordinator.Solve` 在 Release 下使用战损优先的自适应 ILS。团队入口为 `TeamAdviceSearch.SearchConfigured`，主路负责残局证明和药水审查，辅助搜索通过 `TeamPotionSearch` 展开。`CombatBeamSolver` 仍沿用原类名，负责单人模拟分支的展开、回放和终局比较。

`SearchExperiments` 配置定义 `OFFLINE_SEARCH_EXPERIMENTS`，允许走 `SolvePortfolio` 并编入回合 ILS、PVS 与首领侦察等实验代码。下面同时列出共享入口和实验入口。

| 入口 | 所有权 |
| --- | --- |
| `CombatSearchCoordinator` 与各分片 | 正式 ILS 请求、预算与结果接管，实验配置另有组合搜索编排 |
| `SearchRequestPipeline` | 请求级阶段顺序与停止条件 |
| `SearchPassContext` / `SearchPassResult` | 单轮冻结输入及返回合同 |
| `CombatBeamSolver.IlsSearch` / `IlsPrefixTree` / `IlsBounds` | 正式搜索的自适应纯 ILS、精确前缀复用与可证明的停止条件。由 CombatSearchCoordinator 单次调度 |
| `CombatBeamSolver.IlsJoint` / `AdaptiveIlsSchedule` / `CardChoiceSupport.Topdeck` | 同回合连续动作、早期发育参考与控顶排序。跨阶段优先级只影响探索顺序 |
| `CombatBeamSolver.OpeningMacros` 及其 `Ranking` / `IlsOpeningPool` | 按防守、成长、过牌和节奏分层发布 T2–T5 可操作开局。进程内分享不可变动作凭证，子进程可接收一条 T2–T4 前缀。接收方核对状态键、续用信息与资源 |
| `CombatBeamSolver.TurnBoundary` / `SimulatedCombatState.TurnBoundary` / `PredictionStateStore.Boundary` | 单路回合出边缓存与分支检查点。严格比较后在当前父链重建出边，检查点只按前缀身份命中。两者均不构成残局证明 |
| `CombatBeamSolver.TurnSearch` / `TurnEnumeration` / `TurnFrontier` / `TurnBellman` | 纯 ILS 的离线回合实验，管理 DFS 游标、物理动作覆盖、分型候补与终局回传 |
| `CombatBeamSolver.PvsSearch` / `PvsWindowSearch` | 离线逐动作加深、前一层主变例排序、期望与探测窗口 |
| `SearchBudgetLedger` / `SearchRequestWorkTotals` | 请求时间、额度和唯一工作量累计 |
| `FrontierContinuationScheduler` | 固定前缀成员派发与用途归因 |
| `CombatBeamSolver.cs` / `.Models.cs` | 不可变根配置、策略接线、节点和运行上下文 |
| `.Phases.cs` / `.Expansion.cs` | Solve 阶段和动作回放入口 |
| `CombatSearchCoordinator.BossTempo.cs` / `CombatBeamSolver.BossTempo.cs` | 实验配置的首领追加额度、首回合偏差侦察、纯值前缀与后续搜索 |
| `.ParallelExpansion.cs` / `.AdmittedExpansion.cs` | 固定 worker lane、已准入作业及确定性提交 |
| `.PrimaryChoiceReplay.cs` | 原预算必经的首层选择回放与暂存 |
| `.BeamRetentionPolicy.cs` | 去重、Beam、多样性、选择保路、药水配额与 Pareto |
| `.FinalPlanOrdering.cs` / `RouteQualityPolicy` | 完整路线质量与各既有投影顺序 |
| `.StateEvaluation.cs` / `.Terminal.cs` | 评分特征、终局回放和回合结果 |
| `SimulatedCombatState*.cs` | 分支战斗状态与动作语义 |
| `PrimaryIncumbentTable` / `ResourceIncumbentPolicy` | 同根同政策的资源桶见证、未来收益上界与认证回退 |

单人生产 ILS 的终局比较在 `CombatBeamSolver.IlsObjective`。它先核对强制药水指令，再将根起算的可选用药、战略血量、救命资源、偷盗与成长写入 `VictoryResources`。主搜索、worker 重放及后台切片均通过 `WinCost` 比较完整胜路。`PolicyOptimal` 使用同一根的血量、成长和遗物计数证明，跨回合击杀也能结束搜索。受限省药前缀独立保留，消耗原请求预算，其子边不参与穷尽证明。

可选的 `Runtime/AdvisorPriorBridge` 在主线程观察 SpireAdvisor 已有扫描，按会话对象、请求序号和完整战斗戳匹配已完成的回复。传入 Search 的 `ExternalActionPriorSnapshot` 只含回合、动作与对象标识。搜索在已展开的合法子节点中匹配唯一动作，再从该节点起步；余程沿用模拟器和同一终局比较。

### 组合搜索与共享资源界

以下组合成员的调度规则适用于离线组合搜索。成员共享原请求账本；预算准入、候选合法性和取优由所属策略决定。分支状态不承担 Beam 政策；中途保路和终局比较保持明确入口。药水反事实与强制用药的硬准入先于质量比较。终局可选用药遵守机会成本门槛，获胜且减少复活消耗或追回资源时保留对应政策例外；`RouteQualityPolicy.PotionPolicy` 为审计、组合成员和后置搜索统一比较战略战损加可选药水成本，成长与回合数在其后比较。固定前缀构造实际父链，EndTurn 从模拟前后状态生成 `TurnOutcome`。

`CombatSearchCoordinator.Audits` 的智能开局药水补搜逐成员扣除请求剩余节点和时间。开局成员沿用智能梯度同一次请求计算出的用药准入上限，首回合及损血边界续搜也受该上限约束；保留上游净差、必然受击及整场战损三轴准入。无药路线只有死亡、尚无完整胜利时，最后一个生成能力成员可复用同药水选择成员自生的完整首回合动作，并在其他复合前缀前调度；缓存只存纯值动作，不持有节点或实机状态。仍占原成员名额，沿既有前缀回放重建调度基线、普通排序及药水资格比较，不增加配置容量。

取得安全、最多两瓶且仍损血的完整胜利后，仅一个剩余复合成员可复用该路线最后损血回合之前的完整动作；边界由结果已有的逐回合损血摘要确定，前缀须含登记能力且结束于上一回合。消费原成员宽度，并从共享剩余节点/时间中按剩余名额分配一份有界续搜额度；其他成员保持原前缀和政策。全程只使用当前结果的纯值动作与摘要，最终仍按整场政策取优，不解析报告、不持有节点图或读取实机。

`PowerCommitmentRetention` 按机制族、登记能力集合、药水数量与回合选择有界代表；能力激活顺序不重复占席，不同能力集合不因族相同而合并。Beam 只保护实际代表，其他能力节点不预占代表配额；替换保持容量和既有必保节点。完整状态键、转置支配及终局政策不消费这种启发式分组。显式路径观察只复制纯值承诺及独立字符串数组，不保留节点或模拟器。

`CombatSearchCoordinator.PowerRepair` 在既有强制用药能力成员中选取已满足全部 Force 的回合边界。`CombatBeamSolver.CanContinueAtPrefix` 从冻结根完整回放该前缀，要求动作全部应用、仍存活、战斗继续且处于无风险稳定状态；随后发生的死亡由后续搜索处理。协调器只保留纯值前缀，沿现有成员容量继续求解。

组合补搜入口按基线完成情况与节点、时间余量准入。每个成员在 `CombatBeamSolver.Phases` 的提交边界预约内存，Runtime 检查点执行回收和区域重建，连续无进展时结束当前成员；成员可跨多个区域完成，累计分配量由组合诊断记录。

资源桶按失窃量、用药量、成长次数向量、遗物目标组合分层。CombatRootSnapshot 冻结根成长上界，ResourceIncumbentPolicy 另在保路时只读认证分支剩余上界；不改变分支状态键或续用戳。纯成长目标在已实现次数至分支上界之间逐桶消费独立战损基准，所有可能目标均无改进空间才停止公共展开。目标集合过大或上界未知保留搜索；混合遗物目标沿用最乐观最终资源桶。Runtime 会话只携带已保留的完整零药路线及对应桶，不跨根或政策沿用数值界。 已有剩余治疗界且没有成长目标/奖励、全部遗物计数HP额度为零时，标量界可跨满足掩码剪掉严格更差HP；同HP晚回合继续保留。资格、局部收紧及实际执行入口使用同一规则，付费计数与成长仍按资源桶处理。

预览路线的采用回放持有请求级取消令牌，单轮搜索结束与用户取消请求分别判断。强制结束回合的卡牌动作只消费自身选择，后续回合选择由AdvanceRound持有。固定前缀在仍进行的稳定父状态继续，药水统一沿正式候选政策准入。

`StrategicHpRecoveryBound` 在根快照中冻结回复环境资格，由 `.Remaining` 维护已审计来源闭包和分支剩余上界，未知来源保持无限上界。`.KnownSources` 单独提供当前原版已知来源策略，忽略尚未生成的随机药水回复；该策略资格不构成严格闭包证书。已有完整合规胜利可以沿既有 Retention 和组合成员入口提供界；严格组件根的后续计划也消费当前完整胜利，调用者保留胜利并按原质量政策择优。主搜索之前的计划安排仍只对严格认证根开放，其余根保留原阶段顺序。

`.Components` 组合逐项审查的卡牌、生成池、Power、遗物、药水和敌人证明，并锁定审计的原生 MVID（当前 `0.115.0` 的 MVID 为 `28a8de2d-31d6-4d10-8f3c-1ca84787b1b3`）。Runtime 在稳定根捕获证书以及拒绝原因；模拟状态只提供已捕获的战斗、永久牌组和全局监听前缀，不读取 live。资格随根冻结，分支上界重新检查牌堆、待返回牌、层数和用药记录，未知来源不调用已知来源估计来收紧无限界。Smart 的精确用药层以及开局用药后续搜索复用同一节血门槛，仅按分支已记录的非自动用药成本计算下界（未付未来费用下界为 `0`），不再使用冻结初始瓶价估算下界；完整无药胜利基线经既有 continuation 请求传递，成长、遗物、强制用药、资源追回、保命资源门禁以及 `BossTempo` 等 HP 保留门禁继续保留。证书是搜索元数据，不进入战斗指纹或续用文本。

扩展初始来源的回复证书由根独立冻结，保留原证书对前置计划、窄搜索与 Smart 阶段的资格。Search 的 `CanUseReviewedGrowthHpProof` 仅为原整体认证拒绝、仍有有效成长目标或已有成长收益的根选择新消费者；无成长根继续沿用既有比较。有效成长回血额度整个向量为零、无遗物或追回目标时，完整合规并且无保命消耗的胜利可跨成长桶否证严格更差战损，相等战损始终保留；共享表只提供同资源层、已知药水成本不高于分支已付成本的见证，未知来源与未知成本继续沿用原搜索。

`CombatBeamSolver.RetainedPrimaryBound` 消费调用者已保留的完整合规胜利，只在零成长 HP 额度、无遗物以及无追回目标的 Smart 追加搜索中，使用逐分支严格回复证明剪掉更差 HP。`ContinuationSearchRequest.RetainedPrimaryIncumbent` 只携带不可变数值，调用者继续按既有比较器保留或替换完整胜利；有固定前缀以及已用药仍可比较，精确用药层、未知来源与相等 HP 继续沿用原搜索。当前接入后期能力计划，并在非固定新颖性组合探索结束后向普通主搜复用完整胜利开局先导，不改变侦察、预算、保路排名或药水审核。

Smart 药水梯度在主成员耗尽时间时拥有一个独立成员时间：仅对无强制指令、无显式用药的完整搜索结果和可搜索药水启用，首个可选层使用软预算的 1/5（1–30 秒）及 1/6 收尾窗口。梯度显式限制层数；后置开局前缀仍按请求账本准入。该成员的工作进入原请求总账本。

首领成员在原请求的主搜和后处理完成后运行，按 `EncounterRoomType.Boss` 准入。节点和软时间分别追加原配置的1/5，工作累计到同一个请求账本。侦察最多使用追加额度的1/3，允许3次排序偏差，以深度优先枚举首回合边界；独立转置键包含完整状态与剩余偏差，六维支配标签沿原实现。边界回调只复制动作、状态键、消灭敌人数、用药数和中途排名，按用药档最多保留24个纯值前缀。有强制用药指令时，已兑现全部指令的前缀优先；随后按消灭敌人数、用药量及排名选取至多两个前缀，固定回放后由原Beam搜索完成后续，所有成员共享追加余量及纯值资源桶界。中途HP单次计价，侦察及后验均保留等损续路；最后只接纳安全完整胜利，沿既有结果政策取优。`Phases` 提供内存预约、进度、取消与接管边界，待处理快照由侦察成员释放。

正式 ILS 和离线组合搜索都通过 `SearchBudgetLedger.Capture` 生成预算报告，写入 `SolverResult.RequestBudget`。UI 用请求累计节点和预算边界生成统计与上限提示。该快照仅用于展示与诊断，搜索准入和结果比较沿原账本执行。

## 4. 模拟与 Prediction

`PredictionPlayerPotionCallbackAudit` 仅在根捕获检查公开用药完成事件以及已声明的原生悬停同步依赖，把拒绝原因冻结进已有 subscriber 捕获；Fork 只读共享字符串，后台不读 Player 委托、界面对象或同步注册表。未知来源使原整体、组件、剩余回复和已知来源策略失去剪枝资格；它不实现未知回调，也不认证其余生命或界面事件。

`PredictionCardCallbackAudit` 在同一根阶段检查 8 个无参卡牌通知以及已经冻结的暂时离堆所属卡，沿用 subscriber 捕获中的不可变拒绝原因。精确 Tracker 绑定依赖先执行的生命转发门槛；未知来源只撤销回复剪枝，不获得模拟支持。后台和 Fork 不读取委托；此门槛不认证其他卡牌事件、界面信号以及未来注册。

镜像 Hook 分发沿用原生监听器顺序。已有分段的列表把 Power 等前缀和卡牌后缀分别查表，避免一种牌序与多个前缀组成大量重复数组。线程一级缓存和根内四路组相联缓存仅持有不可变类型与掩码，命中须逐项比对。接收对象始终来自当前分支。

RitsuLib 的最低安装版本和证明准入分别检查。游戏 v0.115.0 的有限回血、并发克隆和精确残局分别支持已审核的 RitsuLib 0.6.19 和 0.6.21 配对。每个根还要检查实际回调、能力来源和补丁组合。对 0.6.21，`MirroredHookListenerFilter.IsKeywordQueryScope` 只认可已审核的单一只读关键词查询补丁，监听筛选和续用戳共用这一判断。此例外不扩大有限回血或残局证明的适用范围。

`PredictionRitsuHealingAudit` 在主线程根捕获与 live 采用边界检查实际启用的 Ritsu 进程级治疗监听器。其他原生 Heal 补丁组合只影响有限回复上界的资格，搜索可按一般策略启动。Fork 不读取运行时注册表。OnPlay 来源审计另外纳入原生战斗生成超集和固定状态/诅咒来源，初始/永久牌组仍然单独覆盖；仅模型身份元数据共享，不扩大任意扩展的语义支持。`PredictionRitsuCapabilityAudit` 同样仅在根/live 读取已存在能力宿主、未识别保存条目与默认注入注册表；不调用工厂，不把可变资格带入后台或 Fork。

| 位置 | 职责 |
| --- | --- |
| `src/Engine/InCombat/Simulation/` | 通用命令时序、历史、RNG、牌堆、伤害和 Fork |
| `src/Engine/InCombat/Mirrors/` | 原版 Hook / Model 方法镜像 |
| `MethodMirrorRegistryDescriptor` | 向 CoverageCatalog 暴露 registry 支持元数据 |
| `src/Prediction/` | 怪物 AI、隐藏状态、生命周期、死亡/召唤、选择与 subscriber 捕获 |

`SimulatedCombatState` 分别持有完整原生监听序列与镜像专用派生视图。已登记卡牌非空时，镜像构造可沿现有不可变类型位图直接省略参与位图为零的卡牌、附魔、苦难与球，保留参与者身份、重复与顺序；完整列表容量预扫描仍限于至少 `256` 张。主线程建根时检查原生模块身份（含 v0.115.0）以及相关 getter 无 Harmony 补丁，并通过 `LiveCombatStamp` / `ContinuationStamp` 使根后安装的 getter 或基 Hook 补丁立即淘汰旧路线；不透明成员、缺少 Power 插入锚点或校验模式保留完整构造。

`SimCardPile` 在上述路径缓存单份有序的潜在接收者索引，Fork 共享不可变索引并通过当前分支包裹与预览解析模型；非空索引在成员增删、可写预览、结构完成通知或所属变更时失效，空索引在分支内最多追踪两张待复验卡（Fork 经同一上下文 `RequireRemap`），第三张变化或存在不透明/别名包裹时回退完整扫描。该索引属于可丢弃派生数据，不进入战斗指纹或续用文本。

`CombatPredictionState` 用按捕获顺序排列的生物和玩家槽表保存分支状态。召唤追加身份，移出阵容后仍能读取原槽。玩家随机流按冻结座次分叉。受击次数按根内攻击者和目标做矩阵写时复制，召唤相关项另存。小计数表共享四槽存储，写入第五个不同键时转为字典。

`SimulatedCombatState.CompactPowers` 保存原版单实例 Power 的层数、回合初值、跳次和仪式延迟位。模板及归属在根捕获或施加时冻结。API 首次需要对象时创建分支模型，暴露后以该模型为准。Fork 读取当前值并通过 `PredictionForkContext` 按源引用登记延迟映射。复杂 Power 和多实例 Power 走完整克隆。监听器布局只记稳定身份、槽号或所有者和类型，增删成员时失效。

`PredictedCard.Fork` 在首次创建包装时填入登记槽。离堆卡和重复引用按缺槽补齐，表完整后才绑定当前分支的观察者。牌堆顺序决定分发顺序。续执行的预览牌和球存在显式映射时，监听表逐项重映射。

每项战斗语义只有一个权威结算实现。可变值由根快照、影子状态、克隆 Model 或 `PredictionStateStore` 持有。一次 Fork 共用 `PredictionForkContext`，引用随同一上下文重映射；COW 取得可写所有者后再写。

`SteamEruptionPower.AfterDeath` 通过死亡 Hook 将瀑布巨兽切入无限生命阶段，强制下一招为 `ABOUT_TO_BLOW_MOVE`。`SimulatedCombatState.DeathLifecycle` 管理实验体及幻象的待复活状态，复活动作先清除标记，再调用 `CombatPredictionSimulator.Heal`。幻象复活招式还保存后继行动和必须执行一次的约束。

手动选牌续接在复制战斗状态前调用 `PrepareExecutionCardPlay`，使正在执行卡牌、`CardPlay` 与 Power 内引用沿同一个 Fork context 重映射。

`CombatRulesSnapshot` 在根捕获冻结游戏模式、原生进阶集合及领域身份。生成池、变牌、怪物效果、缓存和续用消费同一快照。原生怪物的同步初始化与静态参数采集用 `NativeCombatRulesScope` 暂时提供该根的进阶查询；作用域按线程嵌套恢复，运行时补丁仅在该作用域内返回冻结值。领域和 RunModel 按原生顺序进入克隆监听表，战斗中可变状态沿现有 Power／StateStore 所有权维护。

怪物受击效果通过 `ICombatPredictionMonsterStateSink.GetMonsterStaticInt` 消费同一份静态参数快照；模式相关数值由根捕获和召唤初始化提供，镜像沿既有 Power 施加、眩晕和移除顺序结算。

`BeforeHandDrawMirrors` 与 `AfterCreatureAddedMirrors` 分别拥有抽牌前和生物入场的精确类型登记。Hook facade 冻结有序监听者并调用原有单项效果；抽牌前挂起选择通过既有执行帧恢复。知识诅咒的共用效果体由首领与领域分别提供候选、伤害和时机；敌方回合选择与玩家准备选择按 `PlanChoiceTiming` 区分。

Fork 发生在动作、选牌、Power、死亡和出牌事务允许复制的稳定边界。玩家记录的卡牌/药水嵌套效果作用域由引擎持有；选牌检查点保存不可变身份序列，恢复建立分支独占列表。最外层效果结束后再检查手空。稳定根及跨回合状态的该作用域为空，普通 Fork 要求为空。

未知 gameplay subscriber 显式拒绝；已支持来源在主线程捕获，并在分支中消费隔离状态。登记合同与封闭入口见 [第三方适配手册](third-party/README.md)。

资源初始化冻结玩家基础最大能量，最大能量与抽牌按分支监听表、回合号及遗物隐藏状态结算；准备根和普通跨回合都一次性消费延迟能量。玩家 Hook 活动标志由引擎在死亡清理时关闭，Fork 继承并进入状态键，金币回调据此筛选成员。攻击意图由分支当前怪物 AI 行动派生，行动替换即时生效。

回合末自动出牌先于 BeforeSideTurnEndEarly，PAELS_EYE 的手牌消耗由该 Hook 镜像拥有；额外回合资格在阶段结算后判断。部署会话区分动作、玩家结束／敌方阶段与下一玩家回合；最后一个结束阶段选择确认前解除旧会话归属。UI 的步骤和完成回调核对所属回合及当前路线快照。

额外回合的提前判断、普通判断与后置效果由 `ExtraTurnMirrors` 登记。`HookMirrors` 先遍历 Early，再遍历普通阶段；首个命中来源持有本次资格，后置仅调用该来源。选牌暂停沿动作重放恢复；分支 Power 与帕尔之眼使用状态由 `SimulatedCombatState` 持有。

`RunModels` 在主线程根捕获时克隆，按原生顺序进入监听前缀，Fork 保持分支所有权。九条战斗 RNG 与每名玩家的 `NonCombatGeneration` 共用完整状态快照及惰性物化合同。`CombatCardOrdering` 按新版原生顺序比较逐实例状态，费用经分支 Hook 解析；模拟洗牌和搜索投影共用此入口。

箭槽由 `SimPlayerCombatState` 持有；`ImpaledPower` 的有序箭引用经同一个 Fork context 重映射。`CombatPredictionSimulator.Arrows` 负责射击、插入、拔出和销毁，`ArrowMirrors` 派发原生箭 Hook。旋律 Started／Finished 计数和首次 CardPlay 身份由 `SimulatedCombatState.Melodies` 持有。`AimPowerMirrors` 保存攻击后仍有效的来源身份；`SimulatedCombatState.ShowOff` 保存成长 Power 对卡实例的引用。玩法 Dupe 持有分支原牌，包含离开牌堆的来源；Clone 与 Fork 分别保留原生玩法语义和分支隔离。

`CardChoiceSupport.GetPotentialEffect` 提供开局选择类型；候选在实际出牌时构建并消费历史与 RNG。动态保留由 `CombatPredictedCardExtensions.ShouldRetainThisTurn` 合并分支关键词与逐实例单回合标记；指纹保存后者及已存在的关键词／Power 状态。回合准备的原版快捷路径与扩展 registry 共用 `TurnStartPowerSupport.ApplyBeforeSideTurnStartPower`，包含 Yah/Lullaby 复位；测试使用相同 Hook facade。

监听参与位的 `AdditionalCallbacks` 汇集箭、额外回合及新伤害回调，按类型保守保留成员；各方法仍由精确 registry 或原有推断入口执行。`SolverDisplayNames` 和 UI 共用 `DingyDaggerDisplayNames` 的原生名称段，根冻结本地化规则后按实际等级格式化。

`CombatPredictionSimulator.Damage` 在 `BeforeDamageReceived` 完成后读取分支 HP。实结算与来伤预估共用 `CalculateDamageResults`，依次处理 Wuppy 前置转移、格挡、奥斯蒂替伤和溢出。实结算按原生顺序派发替伤前后回调并处理死亡。每席宠物身份在建根时冻结，召唤与死亡只修改分支。战宠生命、最大生命、格挡和关联遗物计数进入状态键与续用；战宠死亡后是否保留阵容由分支死亡语义判断。

金币命令由 `GoldGainSupport` 串联标准镜像：修改使用跑局前缀和战斗监听表，获得后的回调使用原生 null-child 跑局作用域。`SimulatedCombatState.GoldHooks` 在主线程冻结活动成员与已克隆全局来源，Fork 只读共享；遗物、药水、金币和 HP 仍从所属分支读取。未知金币 override 显式拒绝。监听参与位图为三个金币方法共用一位，只形成保守成员超集，精确方法仍由 registry 区分；不溢出或复用其他 Hook 位。`CombatPredictionSimulator.GainMaxHp` 单独实现实际封顶增量与后续 Heal，Feed、FruitJuice 和 DragonFruit 共用这一权威入口。

## 5. UI

`SolverOverlaySnapshot.Capture` 将单人搜索结果投影为路线快照，可读取 `SolverResult` 与显示元数据。`SolverOverlay`、`SolverRouteRow`、`SolverActionPill` 只渲染只读 snapshot。

`SolverOverlay.RenderCombatVerdict` 结合 `CombatAnalysisSession.DisplayStatus()` 和当前展示的路线快照绘制[单人胜负徽章](testing/combat-verdict.md)。API 只返回 `Winnable`、`ProvenUnwinnable` 或 `Unknown`。前两者分别显示「可赢（原生复核）」和「已证当前策略下无胜路」。当 API 仍为 `Unknown` 且已有完整无风险胜路时，等待重放显示「可赢（原生复核中）」，当前环境不支持恢复、缺少录像或 Worker、复核超时则显示「可赢（模拟胜路）」。重放不一致、证据冲突或缺少完整胜路均保留「能否获胜：未知」。

路线身份、选择、目标与显示值由主线程投影；UI 不持有搜索分支或从 `ModelDb` 重新解释路线。设置输入由相应面板持有，Controller 负责政策冻结和续用失效。中英文本同时维护。

## 6. Testing

源码按 [Testing 入口](../src/Testing/README.md) 收纳：Host 持有编排与协议，Support 持有共享差分辅助，Replay 持有恢复；Contracts 按 Combat/Search/Runtime/UI/ThirdParty 分组，Regressions 保存社区和报告回归。各目录沿用原程序集与 partial 类型。

组件剩余回复上界和 Smart 用药资格合同位于 `Contracts/Search`；根状态与完整原生差分仍由既有 Support/Runtime 合同提供，不改变 partial 方法、请求路由或状态所有权。

| 入口 | 所有权 |
| --- | --- |
| `UnattendedTestRunner` | 请求级编排与共享 fixture helper |
| `ProtocolHost` | 请求循环与每请求开关 |
| `ScenarioBuilder` | 建局与状态注入 |
| `Executor` | 差分、搜索、部署执行及临时设置 |
| `Assertions` | 执行前后断言 |
| `Writer` | 结果协议和原子写入；求解侧实测值（含 `UnavoidableHpLost`）在此进入 `UnattendedSolverMetrics`，两平台 launcher 的 `ExpectedInitial*` 参数只做透传，断言落在 Contracts |

原生与模拟核对完整状态、顺序、引用、RNG 和续用合同。离线宿主只产搜索指标；headless 不证明真实可见布局或帧时间。按[测试源码说明](../src/Testing/README.md)选择场景，运行命令见[测试矩阵](TEST_MATRIX.md#当前矩阵命令)。

检查点完整搜索 profile 由 `ProtocolHost` 在请求内持有，Runtime 捕获政策时读取其不可变记录；请求结束清除。显式 CLI 扰动沿既有入口覆盖单项，不将测试 profile 写入玩家设置或后台读取器。

保存预测路线的读取、严格回放、路径观察及原生终局断言属于Testing；生产Search不识别报告或测试场景。通用`RecordedPlan`与`KnownRoutePathTrace`消费归档中的完整路线作为只读观察目标，严格回放先核对原生身份、完整状态及增量等价；路径观察运行正常协调器，不注入固定前缀。Q002专属一次性路线/成员诊断已移除，机制合同和历史证据保留。部署沿现有Runtime入口，跨战斗结束的真实后台搜索代次只通过`SolverController.Testing`只读暴露；不以会话清零计数或已清空的临时账本推断终局。

离线组合搜索中，能力路线组合的候选与名额选择归`CombatSearchCoordinator.PowerRoutes`：安全且有明显损血的无新增用药胜利可将首个单能力组合的已有宽、次排序及最后成员用于自身首回合结束处续搜，动作来自当前搜索结果。宽成员可追加边界上真实可打、按登记优先级选择的能力；组合一旦准入，后续成员资格不会因中间胜利低于原触发门槛而失效。保留原四成员容量、各自宽度/预算和次排序配置。既有调度器负责严格前缀回放与启发式基线重建，最终整场政策比较不变。

既有成员时间低于`MinimumPowerRouteMilliseconds`时，自生首回合续搜也可先追加边界上可用的最高登记优先级能力；短成员无需重新搜索该铺垫。仍沿同一构建入口执行合法性检查，不追加成员、提高宽度或预算；未取得安全胜利、能力不可打或未满足原准入时不改变原规则。

旧批次的硬编码路径调查退出当前树，仍被原生回归、生成上下文与搜索合同调用的快照辅助保留在 Support。一次性验证代码由 .local/tool-tasks 持有并在任务结束清理，普通构建显式排除 .local 源码。

## 7. 工具与维护

开发工具按职责分目录管理。testing 持有无人实例与生产回归检查，replay 持有包恢复与会话，search/performance 持有离线指标与采样，inspection 持有目录和结构检查；build/release/community 分别维护构建、发布与社区流程。Windows MemoryCleaner 由独立工具项目提供。

`SolverSettings.OnlineFeaturesEnabled` 固定为 `false`。本版关闭在线统计、战绩上传和问题反馈，诊断与路线缓存保存在本机。玩家主动发起的联机路线分享由 Steam 房间传输，独立于统计设置。

tools/Directory.Build.props 统一工具项目的仓库根与构建产物路径，生成内容放在 .local/。`tools/inspection/verify-refactor-boundaries.ps1` 和 `.sh` 维护同一职责边界。CoverageCatalog 从公开描述与结构化证据生成覆盖报告，报告的生成版本与测试来源分别说明。

[coverage](../coverage/README.md) 持有手工分类、证据、复用输入、固定语料和归档摘要。CoverageCatalog 读取 catalog/classifications.json 与 evidence/test-evidence.json，替换 catalog/generated 的现行快照；候选 fixture 写入 .local/coverage-fixtures。证据按完整仓库相对路径读取，缺失材料显式失败。脚本与完整运行产物分别属于 tools 和 .local。

修改职责时在同一提交替换本文对应章节，并同步相关 skill 与结构门禁。开发进度写入当前开发记录，测试细节写入证据，历史报告冻结归档。
