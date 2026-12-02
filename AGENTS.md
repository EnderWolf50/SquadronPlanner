# SquadronPlanner Taiwan API 13 branch

`api13` holds SquadronPlanner, EnderWolf50's own Adventurer Squadron mission planner for the Taiwan client (game 7.3) on Dalamud API 13, recorded in `docs/TW_API13_CHANGES.md`. Read that record before changing this branch.

## Invariants

- `SquadronPlanner/Domain/` references Lumina but no Dalamud or ClientStructs type, so `tools/SolverCheck` compiles the same files against the real client sheets. Run it after any change there (`dotnet run --project tools/SolverCheck -c Release`); it prints PASS or FAIL per check and exits non-zero on a failure. The plugin project does not build `tools/`.
- Game memory and addon nodes are read only in `SquadronPlanner/GameReader.cs`, which checks every pointer, count and parsed number. A read that fails yields a missing value, never an exception into the draw or lifecycle path; the window then falls back to its mission and requirement pickers.
- The plugin acts on the game only in `SquadronPlanner/TeamAssigner.cs`: every `FireCallback` is there, one click per framework update, each waiting for the game to show its effect. It picks recruits in the member list and never presses the mission window's deploy button.
- The requirement numbers shown in the mission window decide which mission and weekly variant apply (`Mission.Identify`); a memory read of the selected mission is only a candidate.
- Game text (mission, regimen, class and recruit names) comes from the client's sheets in the client's language, never from hard-coded strings.
- A plan never overstates the team. Chemistry (吉兆) and mission affinity (隨機獎勵) are counted only from the game's own data: the recruits' chemistry fields, the trait sheets and the affinity the mission window shows; anything unread or unknown counts as none. A chemistry condition whose wording allows two readings takes the stricter one (`Trigger` in `Domain/Chemistry.cs`, listed in `docs/TW_API13_CHANGES.md`). Level-ups during training stay out. While the game's member list has four recruits picked, the window checks their computed totals against the mission window's 目前戰力 and shows any difference.
