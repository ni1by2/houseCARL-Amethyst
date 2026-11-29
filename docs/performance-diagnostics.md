# Skyrim performance diagnostics on Linux

Use houseCARL to identify winning config files and capture the saved profile before comparing performance. Use an isolated Amethyst profile and a disposable save for live measurements.

## Check SKSE settings

1. Call `housecarl_load_order_status`. Record the saved profile and generation. If the server reports stale or incomplete input, resolve that before continuing.
2. Call `housecarl_skse` with `findings="inventory"` and review the relevant config and DLL entries. Call `housecarl_asset_status` with `format="json"` and `paths` containing the files below. Record which loose provider wins each file. If the winner is missing, packed, or unreadable, report that explicitly. File presence in the snapshot does not establish runtime loading.
3. Confirm the physical source in Amethyst’s file view or use an explicitly identified copy. A virtual Data path and its provider name alone do not establish the physical path when routing rules apply. Read the confirmed winning loose copies. Use the report below or record the same facts directly. Keep the source paths and values alongside the saved profile and generation. Retry if the snapshot or effective inputs change.

| Data-relative path | What to report |
|---|---|
| `SKSE/Plugins/FPInertia.ini` | `bDebugLogging`, including missing, ambiguous or unrecognized values. An enabled flag is a reason to look at log volume and measure before changing it. |
| `SKSE/Plugins/EngineFixes.toml` | Explicit `[Fixes].bBSLightingShaderForceAlphaTest` in the base config. |
| `SKSE/Plugins/EngineFixesCustom.toml` | The same key in the custom config takes precedence when present for versions that support this override. Report both sources. Check the installed Engine Fixes version and its log before assuming the value took effect. |

The offline helper reads the files you supply and prints JSON. Pass every available winning loose copy relevant to the check. Omitted files are unexamined, and the report does not infer defaults or claim a setting is active in game.

```sh
python3 scripts/performance-report.py skse --fp-inertia /path/to/FPInertia.ini \
  --engine-fixes /path/to/EngineFixes.toml \
  --engine-fixes-custom /path/to/EngineFixesCustom.toml
```

## Compare existing frame-time captures

The report expects a plain-text export from your capture tool, with one raw frame duration in milliseconds per line. It does not capture frames or convert profiler logs. Check the units and use a per-frame export. A sampled FPS log cannot supply these percentiles.

1. Record the game and Proton versions, profile and save, scene or route, capture tool, graphics settings and frame cap. Keep these fixed. Use DevBench if available to replay the same scene.
2. Warm up each configuration the same way and exclude the warmup runs. Alternate repeated baseline and candidate runs. Change one setting at a time. For a startup or save-load experiment, record those timings separately under the same cache and save conditions.
3. Compare the captures for one scene at a time. The report shows each run, median and range across runs, and candidate-minus-baseline deltas. Repeat each flag to include more captures. Look at p99 and hitches as well as average FPS, and compare the size of any change with the spread across runs. A hitch here exceeds both 33 ms and twice the capture's median frame time.
4. Check a named behavior that the change might affect, such as the expected renderer behavior or whether the same save still loads cleanly. A saved file winner or a faster scene alone gives no evidence about that behavior.

```sh
python3 scripts/performance-report.py frames --baseline baseline-1.txt \
  --baseline baseline-2.txt --candidate candidate-1.txt --candidate candidate-2.txt
```

In the Linux archive, the helper is at `tools/performance-report.py`. Python 3.12 is sufficient and the helper uses only the standard library.

The measurement approach and Python statistics are adapted from [skyrim-modlist-optimizer](https://github.com/awarebayes/skyrim-modlist-optimizer/tree/cd51fa92a0fa63d2b35a645b103fafe200e2482d), under the [MIT license](performance-optimizer-LICENSE.txt).
