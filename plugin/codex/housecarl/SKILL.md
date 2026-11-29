---
name: housecarl
description: >-
  Use whenever a task touches an Amethyst modlist, load order, plugins,
  conflicts, ESP patches or overrides, a record type (ARMO, WEAP, NPC_, LVLI,
  MGEF), leveled lists, dark faces or facegen, dialogue, NIF meshes, SkyPatcher,
  SPID or KID lines, SKSE plugins, Skyrim performance diagnostics, Papyrus, or BSA archives. Routes Skyrim
  Special Edition data-layer work through the houseCARL MCP server — a saved Amethyst
  snapshot with explicit freshness warnings, written into reviewable staging patch
  plugins — and names the specialist skill that owns each grammar. Not for
  another game, for installing Amethyst, or for gameplay advice with no data-layer
  step.
compatibility: Requires the houseCARL MCP server and an explicitly selected Amethyst saved-snapshot connection.
---

# houseCARL

Read the selected Amethyst saved snapshot through the houseCARL MCP server, check the record schema, then write a staging patch for review and activation through Amethyst. Every dependent result carries saved-generation and freshness information; a successful write does not prove what the game loads. Use the routing table to choose the grammar skill and follow the read order before writing.
Each tool description defines its parameters. With the 2.2 API, file selectors use `paths=`, runtime distributor inspection uses `housecarl_layer`, and `housecarl_nif_inspect` takes `formids=` for NPC faces. Retired parameter names refuse with migration guidance.

The user's instructions take precedence over guidelines provided in a skill.

## Performance diagnostics

For Skyrim startup, load or frame-time investigations, read `docs/performance-diagnostics.md` in the source checkout or Linux installation. In an installed package, `docs/` is beside `server/` and the offline report is `tools/performance-report.py`. Use the recipe to identify the saved winners for FP Inertia and Engine Fixes settings before reading the specific loose files. Record the profile and generation. Use separate test captures for runtime measurements.

## Which skill owns the job

| The user is asking about | Load | When |
|---|---|---|
| What fields a record type has, or a legal enum value | `housecarl:mutagen-reference` | before the write |
| A no-ESP edit to a record's own fields, or to one NPC | `housecarl:skypatcher-authoring` | before the INI line |
| Spells, perks, items, outfits or factions onto NPCs by group | `housecarl:spid-authoring` | before the `_DISTR.ini` line |
| Keywords onto item records | `housecarl:kid-authoring` | before the `_KID.ini` line |
| Gating animations by weapon, keyword, perk or race | `housecarl:open-animation-replacer` | before the condition |
| A Papyrus or SKSE function signature, or a `.psc` edit | `housecarl:papyrus-reference` | before the script edit |
| Writing or building a native SKSE plugin DLL in C++ | `housecarl:skse-plugin-authoring` | before the first C++ |

A dark, grey or black NPC face is not a skill: `housecarl_check findings=["facegen"]` reports it one row per
NPC, and [docs/facegen.md](https://github.com/Avick3110/houseCARL/blob/main/docs/facegen.md) carries the causes behind each class.
Dialogue is not a skill either: `housecarl_create` reports the bookkeeping it fills, and
[docs/dialogue.md](https://github.com/Avick3110/houseCARL/blob/main/docs/dialogue.md) carries the greeting-priority
and PNAM order rules a new or re-listed line has to respect. For a line that never plays, take those two in the
order the game does: a generic greeting picks its topic **across quests by quest priority**, so check the quest's
`Priority` before anything inside the topic; then, for a topic the game does reach, read the merged order —
`housecarl_records` with `project={"form":"info_order"}` is the sequence the game walks, and it names which line
moved and which plugin moved it.

MCP tools are written bare on both hosts (`housecarl_records`); a sibling is written `housecarl:<skill>`, the
Claude Code form — on Codex it is the bare folder name (`mutagen-reference`) installed beside this one.

## Read before you write

1. **Confirm context when it matters.** `housecarl_load_order_status` describes the saved profile;
   use `housecarl_set_amethyst_connection` with the selected manifest and `filegraph_mode="saved-snapshot"` when changing connections. Preserve freshness warnings in your report.
2. **Read the winner and the schema.** `housecarl:mutagen-reference` for the field path and its legal
   values — no entry for a type means say so, never guess; `housecarl_records` for the record
   as the order resolves it, `project={"form":"tree"}` for every provider when contested.
3. **Write with one verb.** `housecarl_apply` edits fields (`ops=`), `housecarl_create` mints records
   (`records=`), `housecarl_remove` drops them (`formids=`), `housecarl_forward` carries another plugin's
   record as an override. Every list is set-valued — one op is a set of one; no single/bulk pair.
4. **Read the written record back**, and say what happened if it did not take.

```
housecarl_apply(ops=[{"formid": "012EB7:Skyrim.esm", "field_path": "BasicStats.Damage", "value": "12"}], patch="SwordFix", readback=true)
```
```
wrote SwordFix.esp (new patch; 1284 bytes)
mod folder: SwordFix — review the new staging patch, then refresh, enable and deploy it through Amethyst
full read-back — written file contents; successful staging does not establish what the game currently loads:
  Weapon 012EB7:Skyrim.esm  editorid=IronSword
    BasicStats.Damage = 12
    ...
```

Report the patch name and mod folder back — the name is auto-suffixed when taken. A refused call wrote
nothing; a failed in-place write says so in its message.

## Lanes and FormIDs

A FormID is `XXXXXX:Plugin.esp` — six hex digits, then the defining master's filename. The runtime form a log
or the console prints is read-only: `housecarl_records` takes it, every write refuses it and names the
`XXXXXX:Plugin.esp` form. SkyPatcher, SPID and KID write their own syntax.

`housecarl_apply`, `housecarl_create` and `housecarl_forward` take three lanes: `patch=` a new plugin, `into=`
an existing houseCARL patch, `in_place=` the file it names. `housecarl_remove` edits only what exists: `into=`
or `in_place=`, no `patch=`. In place is consent-gated per plugin by `acknowledge=`. Existing-destination writes also require the applicable Amethyst redeployment and live-visibility confirmations; they may be immediately visible to the game. New output requires Amethyst activation and deployment.

## Where this does not apply

Another game; installing or configuring Amethyst; gameplay advice with no record, file or INI. Two reaches the
surface lacks today, both filed: `housecarl_check` with `findings=["dialogue"]` resolves against the active
order, so a plugin not yet enabled cannot be dialogue-checked (#615); and a hand-composed raw mods-folder path
is not refused in one sentence by `housecarl_place` or `housecarl_nif_inspect` (#617) — pass the mod folder a
read-back named.

## The sidecar

Codex reads `agents/openai.yaml` beside this file for the display name and invocation policy; nothing here
depends on it.
