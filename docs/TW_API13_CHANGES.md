# SquadronPlanner Taiwan API 13 maintenance

## Lineage

SquadronPlanner is EnderWolf50's own plugin; it has no upstream repository and no base revision. It was written for the Taiwan client on Dalamud API 13 from the start (`Dalamud.NET.Sdk/13.0.0`, `DalamudApiLevel` 13).

Its game rules come from the client's sheets. Its solver replaces the web calculators the user had tried, after reading how each one works:

- ffxivsquadron.com, version 2.0.9 (no public repository; its JavaScript modules were read from the site). It searches only up to 3 training sessions by default and hides results that reach 2 of 3 requirements.
- `cycleapple/xiv-tc-squadron-cal` at `2dea4d7` and `Ronaldzzzzz/ffxiv-toolbox` (`public/Squadron/`) at `43dc65e`. Both search training pools breadth-first, to a depth of 5 and 9.
- The training shortfall rule (a stat with nothing left passes its loss to the other one) is what ffxivsquadron.com and cycleapple both do; Ronaldzzzzz refuses such a training instead.

Two memory facts come from `VeraNala/Squadronista` at `a6fa4497`: the selected mission's row id at offset 6536 of `GcArmyExpeditionData` (`Utils.SelectedMission`), and the mission window's requirement nodes (`TryReadRequiredAttributesFromUld`). Squadronista has no license, so only these facts were taken, no code.

## Changes

None from an upstream. The plugin as written:

- `SquadronPlanner/Domain/Model.cs`: the domain types. `Stats` (physical, mental, tactical), `Recruit`, `Mission` with its six weekly `Requirement` variants and the success formula `PercentBase + Σ PercentXMet for met stats + PercentAllMet when all are met`, capped at 100, `Squadron` (recruits, pool, cap; compared by value) and `Plan`. Flagged missions need no special case: their sheet values (base 0, per stat 0, all 100) already make them all or nothing. `Mission.Identify` picks the mission and variant whose requirement equals the numbers the window shows.
- `SquadronPlanner/Domain/TrainingGraph.cs`: a breadth-first search over training pools from the current one, through `GcArmyTraining` rows 1-6. Below the cap a regimen only adds; past the cap the stats it does not raise pay the excess 20 at a time, so a stat with nothing left passes its share to the other one. A pool with a stat outside `[0, cap]` is refused.
- `SquadronPlanner/Domain/Chemistry.cs`: chemistry (吉兆) and mission affinity (隨機獎勵). `Trigger` is one case per kind of `GcArmyExpeditionTraitCond` row, and `Trigger.ByCondRow` maps all 26 rows to it; rows 4-9 name races 1, 2, 4, 3, 5, 6 and rows 10-18 classes 1, 3, 5, 4, 29, 2, 6, 7, 26, in the sheet's order rather than the id order. `Affinity` lists the races and classes the mission names. `TeamStats.Of(team, mission, affinity)` gives each member's stats with chemistry and whether it is active, and their sum.
- `SquadronPlanner/Domain/Solver.cs`: every team of four ready recruits with at least one at the mission level, against every reachable pool, with each team's chemistry and the mission's affinity counted. Each team keeps its best pool; teams rank by success, then fewer trainings, then the smaller shortfall, then more recruits below level 60, then lower total level, then a larger margin over the requirement. Fewer trainings come before the shortfall at the user's choice: when no team reaches 100%, the plan with the fewest sessions leads, and among those the one that falls least short.
- `SquadronPlanner/Domain/SheetData.cs`: loads the sheets once in the client's language. `GcArmyMemberGrow.MemberParams[L]` is level L up to 59; level 60 sits in `Unknown1`-`Unknown3`. The cap per squadron rank is `GcArmyProgress.Unknown1`. `Chemistry(trait, cond, tier)` turns a recruit's `GcArmyExpeditionTrait` row, `GcArmyExpeditionTraitCond` row and 0-based tier into a stat chemistry: rows 1-3 raise the recruit's own physical, mental or tactical by `Unknown1`-`Unknown5` per tier (10, 10, 15, 15, 20%), rows 4-6 the whole team's (3, 3, 3, 3, 5%); `Unknown6`-`Unknown10`, the trigger rate, is 100 on all six. Rows 7-23 (EXP, chemistry acquisition, loot) change no stat. A tier outside 0..4, an unknown condition or a rate below 100 counts as no chemistry. `AffinityTargets` are the races and classes of `GcArmyExpeditionMemberBonus` (rows 1-6 races 1-6, rows 7-15 the nine squadron classes), with `Race.Masculine` and `ClassJob.Name` as their names.
- `SquadronPlanner/GameReader.cs`: reads the recruits, their busy flags (`OnSquadronMission`, `InTraining`) and the pool from `GcArmyManager.Instance()->Data`; the selected mission from the offset above and, as a second candidate, the name in `GcArmyExpeditionData.MissionInfo[SelectedRow]`; and the requirement from the `GcArmyExpedition` window: the root component with NodeId 40 (`NodeList[16]` on this client), then its component nodes with NodeId 2, 4 and 6 (physical, mental, tactical), then the first text node holding a number. Squadronista indexes those components as `NodeList[4]`, `[2]` and `[0]` and comments their NodeIds; this reader looks them up by NodeId. The current team's totals (目前戰力) sit in the root component with NodeId 43 (`NodeList[13]`) in the same layout, and the mission's affinity (隨機獎勵, label NodeId 25) in root text nodes 27, 28 and 29: each visible, non-empty one whose text is a `GcArmyExpeditionMemberBonus` race (`Race.Masculine`) or class (`ClassJob.Name`) counts, other text is ignored, and an unread affinity counts as none. Each recruit's race is `GcArmyMember.Race`; its chemistry is `ActiveTrait` (0x1F, a `GcArmyExpeditionTrait` row), `ActiveTraitCond` (0x20, a `GcArmyExpeditionTraitCond` row) and the tier, the unnamed byte at 0x21, 0-based. The tier offset comes from SquadronScribe's probe on the global client; a tier above 4 is logged once per recruit and counts as no chemistry. While the squadron member list (`GcArmyMemberList`) is open, its AtkValues give row i's state at index 5 + 15i (picked when bit 1, value & 2, is set) and its name at 6 + 15i, as LlamaLibrary's `RemoteWindows/GcArmyMemberList.cs` and Erisen8974's `snd_scripts/squadron.lua` read them on the global client. `LogDebug` writes the raw reads (per recruit its race, trait, condition, tier byte and the chemistry they resolve to; the affinity; the current totals; each member list row's name and state value), every AtkValue and every text node of the window to the Dalamud log (`/xllog`); this client's log file keeps only errors, so read them there.
- `SquadronPlanner/PlannerWindow.cs`: the window. It shows the mission and this week's requirement, the pool and its cap, the mission's affinity as read (「隨機獎勵：精靈族、格鬥士、貓魅族」), then the best plan (four recruits with their stats after chemistry and a 吉兆 column, green when the chemistry applies and grey when its condition is unmet, team total against the requirement per stat, success, training count and the regimen names in order, the pool after training) and up to three other teams. It solves only when the squadron, mission, requirement or affinity changes; a mission picked by hand counts no affinity. While the member list has exactly four recruits picked, it computes their totals with the current pool and shows them beside the game's 目前戰力, green when equal and orange with both numbers when not; a difference is logged once per team. Without a game read it offers a mission picker grouped by `GcArmyExpeditionType`, and a requirement picker listing the mission's distinct variants. While the mission window is visible it sits against that window's right edge, top-aligned, or against its left edge when the right side has no room on the main viewport, and moves with it; otherwise the player places it.
- `SquadronPlanner/StatIcons.cs`: the game's physical, mental and tactical icons, cut from `ui/uld/GcArmy_hr1.tex` with the rects of parts 2-4 in part list 4 of `ui/uld/GcArmyExpeditionSelect.uld`, and named on hover. The requirement line, the pool line and the stat column headers use them; pickers and warnings keep the words.
- `SquadronPlanner/Plugin.cs`: the `/squadron` command (toggle; `/squadron debug` logs the reads), and the `GcArmyExpedition` lifecycle listeners. PostSetup and PostRefresh read at once; PostUpdate reads at most every 250 ms; PreFinalize closes the window. The window opens on the mission window's first visible update after PostSetup, and stays closed if the player closes it; every update passes the mission window's rect while it is visible. A read that throws (an address ClientStructs could not resolve on this client) is logged once and the window falls back to its pickers.
- `tools/SolverCheck/`: a console project, outside the plugin build, that compiles `SquadronPlanner/Domain/*.cs`, loads the Taiwan sheets through Dalamud's Lumina and checks the loader, the training rule, the success formula and the solver, including a brute force over every team and every training sequence up to 6 sessions. It also checks the chemistry rows against the sheets (each race or class condition row must name the race or class its trigger checks), each trigger kind, the affinity rule, the ranking, and the user's in-game screenshot: 納納索米 弓術士 Lv60 with 與斧術士同行 戰術＋15%, 塞西莉 幻術士 Lv60, 哈斯塔爾烏雅 斧術士 Lv60 with 與幻術士同行 戰術＋10% and 索菲娜 巴術士 Lv60, on pool 140/120/140, must total the game's 目前戰力 383/432/465. It takes the `game\sqpack` folder as its first argument or from `.local/solvercheck.json` (`{"sqpack": "..."}`, gitignored).

Not modelled, on purpose: level-ups during training. They can only raise the real stats, so leaving them out keeps every plan safe. Without chemistry the nine level-50 Priority missions (rows 25-33) need a requirement sum of 1325, above four level-60 recruits (at most 214 each) plus a full pool of 400; only the recruits' chemistry and the mission's affinity can reach 100% there. `tools/SolverCheck` checks this against the sheets.

Chemistry rules, and how sure each is:

- A self chemistry adds floor(stat × percent / 100) of the recruit's own class-and-level stat. Checked against the user's screenshot (弓術士 Lv60 132 tactical with 戰術＋15% shows 151; 斧術士 53 with ＋10% shows 58; the team total 383/432/465 matches).
- A whole-team chemistry (rows 4-6) adds floor(stat × percent / 100) to each member separately. Not checked in game.
- A recruit whose race or class the mission's affinity names has their chemistry active whatever its condition (`Addon` row 10559, 在隨機獎勵影響下常時生效) at double the percentage. The doubling is the wiki's, not checked in game.
- Condition readings. "同行" means another team member, never the recruit itself. Where the wording allows two readings the stricter one is taken, so a plan never counts chemistry the game might not grant; none of these is checked in game:
  - 20 同行者與自己的種族不同 and 22 同行者與自己的職業不同: every other member differs from the recruit (not just one).
  - 23 同行者的種族均不相同 and 24 同行者的職業均不相同: all four members distinct, the recruit included.
  - 25 同種族者有3人以上 and 26 同職業者有3人以上: at least three members, the recruit included, share the recruit's race or class.

Taiwan client data read from the client's `game\sqpack` (`ffxivgame.ver` 2026.11.05.0000.0000) with Dalamud's `Lumina.dll`, language `TraditionalChinese`:

| Sheet | Rows | Content |
|---|---|---|
| `GcArmyExpedition` | 1-34 | 34 named missions; rows 7, 14, 15 and 34 are flagged (base 0, all-met 100); row 7 is 225/205/230 in every variant |
| `GcArmyTraining` | 1-6 | 基礎訓練：體能 / 心智 / 戰術 (+40), 組合訓練：體能＆心智 / 體能＆戰術 / 心智＆戰術 (+20/+20); row 7 綜合訓練 changes no stat |
| `GcArmyMemberGrow` | 1-9 | 斧術士, 劍術士, 弓術士, 雙劍士, 槍術士, 格鬥士, 幻術士, 咒術士, 巴術士; 斧術士 level 1 is 60/12/24, level 60 is 130/31/53 |
| `GcArmyProgress` | 0-19 | cap 120 (rows 0-7), 200 (8-11), 280 (12-14), 400 (15-19) |

## Build and package

```bash
dotnet build SquadronPlanner/SquadronPlanner.csproj -c Release
dotnet run --project tools/SolverCheck -c Release
```

Last verified 2026-12-02 at `df02fc2`: the build has no warnings, and `SquadronPlanner/bin/Release/SquadronPlanner/latest.zip` holds `DalamudApiLevel` 13, `InternalName` SquadronPlanner and `AssemblyVersion` 0.1.0.0. `tools/SolverCheck` passes all 45 checks; a solve for 8 recruits at cap 400 took a median of 1.6 to 2.0 ms warm and 8 to 13 ms on its first call, JIT included, over six runs.

Not published: the plugin has no entry in the home repo's `plugins.json` or `repo.json`, and no GitHub repository yet.

## Runtime verification

Confirmed from the user's `/squadron debug` dump on the Taiwan client: the requirement block is the root component NodeId 40 (`NodeList[16]`) with NodeIds 2, 4 and 6 (590/430/305), the 目前戰力 block is NodeId 43 (`NodeList[13]`, 383/432/465), and the affinity texts are root NodeIds 27-29 (精靈族, 格鬥士, 貓魅族).

Pending, each to check with `/squadron debug` and the window in the barracks:

- The chemistry tier byte at `GcArmyMember` + 0x21: in `/xllog`, each recruit's `tier byte` must be 0-4 and its resolved chemistry must match the percentage the game shows in the recruit's 吉兆 panel (tier 0-1 is 10%, 2-3 is 15%, 4 is 20% for a self stat chemistry).
- The check line: with four recruits picked in the member list, the window's computed totals must equal the mission window's 目前戰力. An orange line names both numbers; send the `/xllog` warning and the dump.
- A whole-team chemistry (全員體能／心智／戰術＋%): the 目前戰力 with it active, against the per-member floor.
- Affinity: a team with a recruit of the named race or class whose chemistry condition is unmet; its chemistry should show as active and doubled (for example 戰術＋30%) and the check line should stay green.
- The strict condition readings above (rows 20, 22-26): a team where the loose reading would apply and the strict one does not, to see whether the game grants the chemistry. If the game is more generous, the plan understates the team; the check line shows the difference.
- The member list row layout (state at 5 + 15i, name at 6 + 15i, picked when value & 2): `/squadron debug` with the list open must list every recruit by name with the picked ones marked `selected`.
- The selected mission's row id at `GcArmyExpeditionData` + 6536, and whether `MissionInfo[SelectedRow].Name` names the same mission. The offset lies in the struct's unnamed tail (ClientStructs sizes it 6552 bytes).
- The success chance with 2 of 3 requirements met: the sheet gives 60%; Squadronista assumes 66%.
- The shortfall training rule at a stat of 0: 基礎訓練：體能 at 360/0/40 gives 400/0/0. Two web calculators do this; the game has not been checked.
- That `GcArmyManager.Data` is loaded while the mission window is open, that `InTraining` marks only recruits who cannot be sent, that the window lands beside the mission window and follows it when dragged, and that the stat icons show the right cut of `GcArmy_hr1.tex`.

## Rebase policy

There is no upstream to rebase onto. A newer Squadronista or ClientStructs fact (the selection offset, the node path, chemistry fields) can only be ported by hand, and only as a fact, since Squadronista has no license.
