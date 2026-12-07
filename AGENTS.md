# RimBridgeServer

RimBridgeServer is a C# RimWorld 1.7 mod that turns a running RimWorld session into a live automation bridge for external tools, test harnesses, and AI agents. It is a Harmony-heavy runtime mod plus a small tool, documentation, and test ecosystem. It ships a frozen published 1.6 payload beside the active 1.7 build.

## What makes RimBridgeServer special?

These are the things we never trade away while iterating.

### 1. The real game, not a simulation

The bridge drives RimWorld through its own logical seams: publicized RimWorld API first, all game state touched on the main thread, reflection only for third-party adapters. See [architecture.md](docs/architecture.md#non-negotiable-constraints).

### 2. Players never break

Published payloads are a promise. The `1.6/` payload is frozen byte-for-byte, the public ZIP pins it, and player ZIPs carry no test or companion DLLs.

### 3. Agents discover the surface

Agents find tools dynamically through the bridge. The annotated tool surface is the contract, and the docs and skills are generated from it. Keep old public tool names out of it unless compatibility is explicitly required.

### 4. Two ways in

GABS is the recommended mode: it starts the game and discovers tools. Direct mode connects to the bridge without it. See [README.md](README.md#installation).

## A note from Steven

I like ambitious ideas, simple systems, and software that feels obvious. Do not preserve complexity just because it already exists. Do not introduce machinery because it looks architecturally impressive. Understand the real constraint, then fight for the smallest model that makes the correct behavior unsurprising.

Channel both "measure twice, cut once" and "yagni". Fight scope creep. Try to honor the dev's intent in both a minimal and realistic fashion.

The rest of this document is meant to help you navigate the codebase and make changes effectively. Think of these instructions less as "hard rules", more as "good defaults". The developer's preferences should be able to override anything here.

Of note: Most RimBridgeServer contributions will come from T3 Code, often controlled remotely. This means you should be careful about accessing data, killing dev servers, and other things that may damage the T3 Code session or the GABS instance that the contributor is using.

## Terminology

- **you** = the agent reading this file. **user** = the person driving you. **bridge** = this mod running inside RimWorld. **companion** = an optional DLL in sibling `BridgeTools/<Mod>` that extends the bridge.
- Bridge internals (capability, operation envelope, target reference, wait condition): [architecture.md](docs/architecture.md#internal-contracts).

## The three ways to hurt yourself

1. **Rewriting the frozen payload.** Never rewrite anything under `1.6/`. The build writes only to `1.7/Assemblies/`. Local installation preserves existing 1.6 files in place, even when their bytes differ.
2. **Installing the fixture into a real game.** `Tests/Fixtures/RimBridgeFixture` (`brrainz.rimbridgefixture`) belongs only in a test game's `Mods` folder.
3. **Deploying to the wrong root.** Verify the active mod root with `rimworld/get_mod_configuration_status` before live smoke testing. If the enabled mod is an exact active root, such as a Steam Workshop item folder, use `RIMWORLD_MOD_TARGET_DIR` instead of `RIMWORLD_MOD_DIR`.

## Build and deploy

Use the quiet scripts. Success prints exactly `ok`. Failure names the step and log and exits nonzero. Full logs are in `artifacts/logs`.

- **Build:** `scripts/build-mod.sh [--test]` after any C#, project, or dependency change. Add `--test` when test projects are affected. The build also produces and verifies `artifacts/package/RimBridgeServer.zip`. The harness build compiles the test fixture.
- **Deploy:** `scripts/deploy-local-mod.sh --mods-dir <active Mods folder> [--test]`. It verifies installed and ZIP DLLs against build bytes and keeps test companions outside the player ZIP.
- **Install stops** on missing or extra legacy files, mismatched shared frozen resources, symlinks, a running game, or unknown process status.
- **Env deploy:** with `RIMWORLD_MOD_DIR` set, the build copies the mod into `$RIMWORLD_MOD_DIR/RimBridgeServer` and creates a ZIP there.
- **Companions:** derive the companion root from the active `Mods` folder. Mod DLLs go in `$(RIMWORLD_MOD_DIR)/SomeMod` and companion DLLs in `$(RIMWORLD_MOD_DIR)/../BridgeTools/SomeMod`. Use a separate override or a mod-local `1.6/BridgeTools` layout only when the task targets that rare packaged-mod case. The main build includes `Companions/Multiplayer`; its README covers native host, join, status, and leave controls.
- **Live fixture:** `scripts/deploy-live-fixture.sh --mods-dir <absolute test Mods folder>`, then activate `brrainz.rimbridgefixture` in that test game.

## Changing public tools

1. Edit the `[Tool]`, `[ReadmeTool]`, and `[ToolParameter]` annotations in `Source/RimBridgeTools.cs`.
2. Write descriptions in ASD-STE100 Simplified Technical English: one idea per sentence, no semicolons, no parenthetical asides.
3. Run `scripts/generate-tool-reference.sh`, then `scripts/install-skills.sh` to refresh the generated live-bridge skill and the companion-tool skill.
4. Build, and check the regenerated [tool-reference.md](docs/tool-reference.md) diff.

## Live sessions

- Use the live `rimbridge-server` skill only when the task needs a running RimWorld session. Editing this repo is not a reason to load it.
- For UI or visible in-game checks on macOS, use the home-directory Computer Use/BrrainzTools instructions and prefer bridge-owned semantic tools for gameplay.
- **RimWorld 1.7 proofs:** read [autonomous-development.md](skills/rimworld-17/references/autonomous-development.md) first, then run `scripts/live-smoke.sh --waylith-poc --game-root PATH --gabs-bin PATH`. Optional Waylith companion builds add `-- -p:BuildWaylithTools=true -p:RimWorld17ManagedDir=PATH` to the normal build and deploy commands. See [Companions/Waylith/README.md](Companions/Waylith/README.md).
- Test-method hot reload is iteration only. Final acceptance needs a clean build, deploy, and game restart.

## Pull requests

- `origin` is the user's fork. `upstream` is the original repo. Open PRs against the fork unless told otherwise.
- Body: the problem in a sentence or two, then the fix. In Verification, list the commands you ran and what they printed.
- One request is one PR.

## Where code lives

- `Source/` - the mod: capability modules, main-thread dispatcher, Harmony patches, and `RimBridgeTools.cs` (the annotated tool surface).
- `Source/RimBridgeServer.Core`, `.Contracts`, `.Extensions.Abstractions` - pure shared logic and contracts. Thin adapters, thick core: put testable logic here.
- `Source/RimBridgeServer.Sdk` - the SDK, pinned at published 2.0.0 independently of server releases. The host and companions restore it from NuGet.org. Keep SDK project references only for SDK development and tests. Normal builds need no local SDK feed or package generation.
- `Companions/` - optional companion DLLs (`Multiplayer`, `Waylith`). Excluded from player ZIPs.
- `Tests/` - unit tests, deployment tests, live smoke, and `Fixtures/RimBridgeFixture`.
- `Tools/RimBridgeServer.ToolDocGen` - generates the tool reference from annotations.
- `skills/` - repo-owned agent skills.
- `Directory.Build.props` - source of truth for `ModVersion`, `ModFileName`, repository metadata, and RimBridge package version pins.

Dependencies: the main mod and Multiplayer companion build for `net10.0` and AnyCPU. Shared contracts and SDK projects keep their multi-target setup. `global.json` pins .NET SDK 10.0.400 with `rollForward` set to `latestPatch`.

### Docs by area

Read the matching doc before changing code in that area.

| Area | Read first |
| --- | --- |
| Setup, GABS vs direct mode, tool groups | [README.md](README.md) |
| Runtime architecture and ownership | [architecture.md](docs/architecture.md) |
| Generated tool contract | [tool-reference.md](docs/tool-reference.md) |
| Lua scripting | [lua-frontend-design.md](docs/lua-frontend-design.md) |
| Semantic inspection and notifications | [semantic-state-design.md](docs/semantic-state-design.md) |
| Blocking attention | [attention-policy.md](docs/attention-policy.md) |
| Mod repro-and-fix stack | [rimworld-mod-debugging-stack.md](docs/rimworld-mod-debugging-stack.md) |
| RimWorld 1.7 development | [rimworld-17 skill](skills/rimworld-17/SKILL.md) |
