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
- `SquadronPlanner/GameReader.cs`: reads the recruits, their busy flags (`OnSquadronMission`, `InTraining`) and the pool from `GcArmyManager.Instance()->Data`; the selected mission from the offset above and, as a second candidate, the name in `GcArmyExpeditionData.MissionInfo[SelectedRow]`; and the requirement from the `GcArmyExpedition` window: root `NodeList[16]`, then the component nodes with NodeId 2, 4 and 6 (physical, mental, tactical), then the first text node holding a number. Squadronista indexes those components as `NodeList[4]`, `[2]` and `[0]` and comments their NodeIds; this reader looks them up by NodeId. `LogDebug` writes the raw reads, every AtkValue and every text node of the window to the Dalamud log (`/xllog`); this client's log file keeps only errors, so read them there.
- `SquadronPlanner/PlannerWindow.cs`: the window. It shows the mission and this week's requirement, the pool and its cap, then the best plan (four recruits, team total against the requirement per stat, success, training count and the regimen names in order, the pool after training) and up to three other teams. It solves only when the squadron, mission or requirement changes. Without a game read it offers a mission picker grouped by `GcArmyExpeditionType`, and a requirement picker listing the mission's distinct variants. While the mission window is visible it sits against that window's right edge, top-aligned, or against its left edge when the right side has no room on the main viewport, and moves with it; otherwise the player places it.
- `SquadronPlanner/StatIcons.cs`: the game's physical, mental and tactical icons, cut from `ui/uld/GcArmy_hr1.tex` with the rects of parts 2-4 in part list 4 of `ui/uld/GcArmyExpeditionSelect.uld`, and named on hover. The requirement line, the pool line and the stat column headers use them; pickers and warnings keep the words.
- `SquadronPlanner/Plugin.cs`: the `/squadron` command (toggle; `/squadron debug` logs the reads), and the `GcArmyExpedition` lifecycle listeners. PostSetup and PostRefresh read at once; PostUpdate reads at most every 250 ms; PreFinalize closes the window. The window opens on the mission window's first visible update after PostSetup, and stays closed if the player closes it; every update passes the mission window's rect while it is visible. A read that throws (an address ClientStructs could not resolve on this client) is logged once and the window falls back to its pickers.
- `tools/SolverCheck/`: a console project, outside the plugin build, that compiles `SquadronPlanner/Domain/*.cs`, loads the Taiwan sheets through Dalamud's Lumina and checks the loader, the training rule, the success formula and the solver, including a brute force over every team and every training sequence up to 6 sessions. It also checks the chemistry rows against the sheets (each race or class condition row must name the race or class its trigger checks), each trigger kind, the affinity rule, the ranking, and the user's in-game screenshot: 納納索米 弓術士 Lv60 with 與斧術士同行 戰術＋15%, 塞西莉 幻術士 Lv60, 哈斯塔爾烏雅 斧術士 Lv60 with 與幻術士同行 戰術＋10% and 索菲娜 巴術士 Lv60, on pool 140/120/140, must total the game's 目前戰力 383/432/465. It takes the `game\sqpack` folder as its first argument or from `.local/solvercheck.json` (`{"sqpack": "..."}`, gitignored).

Not modelled, on purpose: chemistry (吉兆), mission affinity and level-ups during training. Each can only raise the real stats, so leaving them out keeps every plan safe. The cost is that the nine level-50 Priority missions (rows 25-33) need a requirement sum of 1325, above four level-60 recruits (at most 214 each) plus a full pool of 400, so the window shows at most 60% for them; chemistry may still reach 100%. `tools/SolverCheck` checks this against the sheets.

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

Nothing has been confirmed in game yet. Pending, each to check with `/squadron debug` and the window in the barracks:

- The requirement node path: root `NodeList[16]`, NodeIds 2, 4 and 6, first numeric text node. It comes from Squadronista's comments and code at API 14, not from the 7.3 Taiwan client.
- The selected mission's row id at `GcArmyExpeditionData` + 6536, and whether `MissionInfo[SelectedRow].Name` names the same mission. The offset lies in the struct's unnamed tail (ClientStructs sizes it 6552 bytes).
- The success chance with 2 of 3 requirements met: the sheet gives 60%; Squadronista assumes 66%.
- The shortfall training rule at a stat of 0: 基礎訓練：體能 at 360/0/40 gives 400/0/0. Two web calculators do this; the game has not been checked.
- That `GcArmyManager.Data` is loaded while the mission window is open, that `InTraining` marks only recruits who cannot be sent, that the window lands beside the mission window and follows it when dragged, and that the stat icons show the right cut of `GcArmy_hr1.tex`.

## Rebase policy

There is no upstream to rebase onto. A newer Squadronista or ClientStructs fact (the selection offset, the node path, chemistry fields) can only be ported by hand, and only as a fact, since Squadronista has no license.
