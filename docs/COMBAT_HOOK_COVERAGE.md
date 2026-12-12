# CombatSolver 战斗钩子覆盖目录

生成来源：CombatSolver `0.51.10`，游戏 `0.114.0`，模拟核心 `embedded`。本文件由 `tools/inspection/CoverageCatalog` 生成，不手工编辑。

## 汇总

| 分类 | 条目 | 未分析 | 待实现 | 引擎精确 | 引擎推断 | 引擎不支持 |
|---|---:|---:|---:|---:|---:|---:|
| Affliction | 3 | 0 | 0 | 0 | 0 | 1 |
| Card | 1433 | 0 | 0 | 375 | 146 | 205 |
| Dominion | 45 | 0 | 0 | 13 | 0 | 1 |
| Enchantment | 45 | 0 | 0 | 13 | 0 | 0 |
| MonsterMove | 343 | 0 | 0 | 0 | 0 | 0 |
| Monster | 357 | 0 | 0 | 15 | 0 | 0 |
| Orb | 18 | 0 | 0 | 14 | 0 | 3 |
| Potion | 70 | 0 | 0 | 20 | 0 | 50 |
| Power | 597 | 0 | 0 | 255 | 0 | 57 |
| Relic | 520 | 0 | 0 | 152 | 0 | 9 |
| RunModel | 7 | 0 | 0 | 1 | 0 | 0 |

## 有效支持状态

| 状态 | Hook 数 | 实机/运行时证据 | 静态证据 | 无独立证据 |
|---|---:|---:|---:|---:|
| Exact | 2670 | 1998 | 1 | 671 |
| OutOfScope | 768 | 13 | 138 | 617 |

## 主动效果运行证据

带边界或性能退化的证据状态分别保留，不计入无条件 Runtime 通过；生成目录只核对登记和历史证据，不重新执行战斗测试。
带已记录边界的 Hook：0；带已记录性能退化的 Hook：0。

只有 `EngineMirror` 与 `SolverCompensation` 的运行时差分证据才计入本节；仅完成注册或静态分类不代表跨回合时序正确。

| 分类 | 主动 Exact | 有运行证据 | 尚无运行证据 |
|---|---:|---:|---:|
| Affliction | 1 | 1 | 0 |
| Card | 681 | 681 | 0 |
| Dominion | 18 | 18 | 0 |
| Enchantment | 15 | 15 | 0 |
| MonsterMove | 336 | 336 | 0 |
| Monster | 3 | 3 | 0 |
| Orb | 15 | 15 | 0 |
| Potion | 69 | 69 | 0 |
| Power | 432 | 432 | 0 |
| Relic | 215 | 215 | 0 |
| RunModel | 1 | 1 | 0 |

## 分支内计算变量

- 含 CalculatedVar 的卡牌：50
- 缺少分支内公式：0

## 持久遗物预测状态

- 缺少统一指纹/续用描述：0

## 原生结算后自动重搜

以下行为可无人值守执行，但不会在同一条静态路线中跨过原生动态结算边界。

## 明确排除范围

- Combat：416 Hook
- DeprecatedPlaceholder：1 Hook
- MultiplayerOnly：89 Hook
- OutOfCombat：192 Hook
- TestOrMock：70 Hook

## 待有效适配


## 未分析条目
