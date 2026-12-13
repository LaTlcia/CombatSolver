# CombatSolver 适配验证入口

## v0.115.0 适配范围

[模组清单](../CombatSolver.json)要求游戏 v0.115.0 和 RitsuLib 0.6.19 起。安装版本决定能否加载，具体战斗还要检查程序集身份、补丁和监听器。

| 要核对的行为 | 源码与检查方法 |
| --- | --- |
| 伤害、替伤与死亡 | [伤害结算](../src/Engine/InCombat/Simulation/CombatPredictionSimulator.Damage.cs)先处理伤前回调，再按更新后的分支生命结算。对照[扣血修正的四个时点](../src/Engine/InCombat/Mirrors/Hooks/Damage/ModifyHpLostMirrors.cs)，核对 `DamagePreviewTiming`、格挡前的 Wuppy 转移和格挡后的奥斯蒂替伤。 |
| 复活和直接致死 | 用[首领与逐席账本用例](testing/combat-verdict.md#多人首领与直接致死)检查实验体复活、瀑布巨兽后续行动、幻象复活与无厌沙虫吞杀。逐席比较普通掉血、直接致死和治疗。 |
| 有限回血与精确残局 | 通用治疗与封闭残局分别审核了 RitsuLib 0.6.19 和 0.6.21。Runtime、Shared 必须与同一组已审核的模块标识一致。混装、额外的生命回调或未认可的结算补丁会撤销对应证明。[通用治疗剪枝](../src/Prediction/PredictionRitsuCapabilityAudit.cs)和[精确残局](../src/Prediction/ExactEndgameHost.cs)分别检查准入条件。无法限定未来治疗量时，搜索保留回血余量。 |
| 读档与原生回放 | 在 v0.115.0 下，RitsuLib 0.6.21 仅有已审核的[关键词查询范围补丁](../src/Engine/Common/MirroredHookListenerFilter.cs)可单独免写回放指纹。附加补丁仍参与核对。治疗剪枝和残局证明另行审核。见[读档实例与徽章判定](testing/combat-verdict.md#胜负徽章与读档)。 |

## 如何读取覆盖报告

[钩子覆盖报告](COMBAT_HOOK_COVERAGE.md)和[逐项目录](../coverage/catalog/generated/combat-hooks.json)记录的是 **CombatSolver 0.51.10、游戏 v0.114.0** 的历史快照。查 v0.115.0 的测试结果时，按[测试矩阵](TEST_MATRIX.md)中的游戏版本和场景逐项对照。

用 v0.115.0 程序集重新生成目录时，`CoverageCatalog` 在写入前发现[分类表](../coverage/catalog/classifications.json)中有 8 个旧键无法匹配，因而保留上次生成的报告。

- 4 个扣血修正键涉及 `HardToKillPower`、`IntangiblePower`、`TheBoot` 和 `TungstenRod`。旧签名缺少 `DamagePreviewTiming` 参数。
- 4 个 `AfterSideTurnEnd` 键涉及 `DislikeYouPower`、`KiVersePower`、`ShowOffPower` 和 `TaintedPower`。迁移时需逐个核对触发阶段与参与者。前三项见[回合结束处理](../src/Prediction/EndTurnPowerSupport.cs)，`TaintedPower` 在[持有者参与回合开始](../src/Prediction/TurnStartPowerSupport.cs)时清除。

分类、可重跑输入和运行证据的对应关系见[覆盖材料说明](../coverage/README.md)。复查旧版结果时，按[测试矩阵](TEST_MATRIX.md)确定当时的场景和版本，再对照[运行证据](../coverage/evidence/test-evidence.json)。

## 官方简中名称读取方法

官中名称以当前目标版本游戏目录中的 `SlayTheSpire2.pck` 为唯一依据。项目使用的游戏目录通常记录在 `local.props` 的 `Sts2Dir`；查询时把该目录下的 PCK 路径传给 Windows 的 `tools/inspection/read-game-localization.ps1 -PckPath` 或 Linux 的 `tools/inspection/read-game-localization.sh --pck-path`。两套脚本都解析 Godot PCK 文件表，只读取 `localization/zhs/*.json` 并用 JSON 键精确查询；不能再用二进制文本行号推断简中/繁中区间。脚本各自带有平台默认路径，也可显式传入 PCK 路径。工具只读 PCK，不生成或改写本文档。

Windows（PowerShell 7）：

```powershell
# 查询怪物名、行动名和 Power 名。
pwsh -NoProfile -Command "& .\tools\inspection\read-game-localization.ps1 -PckPath 'D:\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.pck' -Key ([string[]]@('AXEBOT.name','AXEBOT.moves.HAMMER_UPPERCUT.title','STEAM_ERUPTION_POWER.title'))"
```

Linux（Bash）：

```bash
# 查询怪物名、行动名和 Power 名。
./tools/inspection/read-game-localization.sh \
  --key AXEBOT.name \
  --key AXEBOT.moves.HAMMER_UPPERCUT.title \
  --key STEAM_ERUPTION_POWER.title
```

Windows 脚本和命令使用 PowerShell 7（`pwsh`），禁止调用 Windows PowerShell 5.1（`powershell.exe`）；Linux 脚本使用 Bash 与 GNU 风格长参数，不调用 PowerShell。修改解析规则时同步维护并验证两套入口。

键名规则：

- 怪物名称：`<MonsterModel.Id.Entry>.name`，例如 `AXEBOT.name`。
- 怪物行动：通常先去掉行动 ID 末尾的 `_MOVE`，再查询 `<怪物ID>.moves.<行动名>.title`，例如 `HAMMER_UPPERCUT_MOVE` 对应 `AXEBOT.moves.HAMMER_UPPERCUT.title`。
- Power、卡牌、遗物等实体：使用其模型 ID 和游戏表实际采用的字段；Power 名通常是 `<POWER_ID>.title`。不确定字段时先在 PCK 中搜索该模型 ID 的完整前缀，不能套用猜测结果。
- 查询脚本从 PCK 目录读取 `localization/zhs` 下的原始 JSON 资源；同一键在多个简中表中重复时直接报错，不猜测覆盖顺序。
- 返回 `Text = null` 表示游戏没有该精确键。此时检查是否为共用回调/重复行动：只有反编译源码确认两个行动共用同一语义和标题时才写“共用词条”；否则在文档中写“游戏无独立简中词条（内部 ID）”，禁止自行翻译。
- 本地化结果由开发者逐项写入对应专题文档；不得增加自动生成本文档的逻辑。
- 新验证记录写入当前测试入口或对应专题证据，完成批次后归档。
