# Install the Linux 2.2.1 preview

Version [2.2.1 is a prerelease (Linux preview)](https://github.com/ni1by2/houseCARL-Amethyst/releases/tag/v2.2.1), targeting Ubuntu 24.04 x64. Python 3.12 or newer is required. It supports API 13 at engine revision 1 with schema 9/rules 13 and schema 10/rules 14, 15, 18 and 19. Four native readers cover Amethyst 2.5.4, 2.6.0-beta.7/2.6.1, 2.6.2-beta.3, 2.6.3 and 2.6.4-beta.1; the same rules-19 contract was also verified with 2.6.4-beta.4 and stable 2.6.4. The [compatibility policy](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.2.1/docs/architecture/amethyst-shared-reader-compatibility.md) explains why 2.6.3 reuses a reader and the beta needs its own. Other contracts refuse until verified.

The [2.2.0 integration record](upstream-220-linux-integration.md) records this package's checks; the [runtime verification](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.2.1/docs/testing/amethyst-runtime-compatibility-2026-11-10.md) covers genuine producer fixtures, regression tests and review. The installer and pinned Papyrus utilities are unchanged. Earlier isolated install/rollback and Proton CachyOS checks remain recorded for [2.0.5](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.1.1/docs/testing/upstream-205-integration-2026-10-15.md); those system workflows were not repeated for this release.

Version 2.1.5 fixes connection failures when disabled plugins remain in `loadorder.txt` but are absent from `plugins.txt`. Upgrade houseCARL without deleting those order entries or enabling the disabled mods. Forced masters, installed Creation Club plugins and explicitly INI-loaded archives remain supported. The [activation contract](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.2.1/docs/architecture/amethyst-plugin-activation.md) describes the rules.

Download these three assets from **the same release** into a new directory:

- [housecarl-amethyst-linux-x64.tar.gz](https://github.com/ni1by2/houseCARL-Amethyst/releases/download/v2.2.1/housecarl-amethyst-linux-x64.tar.gz)
- [housecarl-amethyst-linux-x64.tar.gz.sha256](https://github.com/ni1by2/houseCARL-Amethyst/releases/download/v2.2.1/housecarl-amethyst-linux-x64.tar.gz.sha256)
- [install-linux.py](https://github.com/ni1by2/houseCARL-Amethyst/releases/download/v2.2.1/install-linux.py)

## Changes in 2.2.1

Version 2.2.1 adds a read-only [performance guide](performance-diagnostics.md) and an offline helper for frame-time comparisons and SKSE config checks. The server uses the same upstream houseCARL 2.2.0 API and Amethyst readers as the previous preview. Read the [2.2 migration guide](upstream-220-linux-integration.md) for renamed tools and parameters, shared file selectors and batched script decompilation. Restart every MCP host after upgrading so it reloads the tool schemas and skills. The install command, bundled .NET 10 runtime, selected connection and transaction recovery workflow are unchanged.

## Quick start

Install the [runtime prerequisites](#runtime-requirements) first. Quit Claude Code, Codex and any other MCP host running houseCARL. Keep a separate terminal open for installation. From the directory containing all three downloads, verify the archive and then install it:

```sh
sha256sum -c housecarl-amethyst-linux-x64.tar.gz.sha256 &&
  python3 install-linux.py install --archive housecarl-amethyst-linux-x64.tar.gz
```

Continue with installation only if the checksum reports `OK`. The `install` action and `--archive` argument are required. Running `python3 install-linux.py` alone exits with the missing-action error; it does not install anything. Use your normal user account for the installer, without `sudo`. Reopen Claude Code or Codex afterward. On a first installation, [select your Amethyst connection](#select-an-amethyst-connection); an upgrade retains an existing selection. The MCP host starts the server automatically.

Use the checksum asset from the same release as the archive. The release notes also record its SHA-256. Do not mix archives, checksum files or installers from different releases.

## Runtime requirements

The package includes the .NET 10 and ASP.NET Core runtimes; it also needs the operating system's runtime libraries. On Ubuntu 24.04, install Python and those libraries with:

```sh
sudo apt-get install python3 ca-certificates libc6 libgcc-s1 libgssapi-krb5-2 libicu74 libssl3t64 libstdc++6 zlib1g
```

ICU is needed even for MCP startup. A build machine may already have it through Clang, while a minimal Ubuntu installation does not. The .NET SDK and C++ build tools are unnecessary for running the package.
DDS headers and pixel statistics use the built-in decoder. For PNG exports on minimal Ubuntu installations, install `libfontconfig1` and `fonts-dejavu-core` so the renderer can load and label the images.

## Install, update and remove

The offline installer keeps program versions under `~/.local/opt/housecarl-amethyst/versions`, activating them through `current` and `previous` links. It validates the archive manifest and every payload hash before activation, refuses unknown or pending transaction journals, and retains user configuration and transaction state outside the program directory. `rollback` switches to the previous owned version. `uninstall` removes only validated owned versions and host registration; modified or unrelated host settings remain.

Install with:

```sh
python3 install-linux.py install --archive housecarl-amethyst-linux-x64.tar.gz
```

The installer registers the server for Claude Code in `~/.claude.json` and Codex in `~/.codex/config.toml`, preserving unrelated entries. It installs the bundled skill directories under each host's skills root, refuses to overwrite unowned skill folders, and records hashes outside the program tree so uninstall removes only unchanged skill payloads. Existing host configuration files are backed up beside the originals with a `.houseCARL.bak` suffix. Restart the host after installation so it reloads the MCP server and skill inventory.

Use `python3 install-linux.py rollback` to switch back or `python3 install-linux.py uninstall` to remove the program. Both actions refuse to switch or remove files while a transaction journal is pending, corrupt, or newer than the package understands. The installer does not remove Amethyst data, houseCARL transaction recovery data, unrelated settings, or modified skill directories.

To update from an earlier package, run the new release's installer with its archive using the same `install` command. The previous activation is retained for rollback. Installing a version that is already present refuses to overwrite it.

### Update from an earlier Linux preview

1. Download all three 2.2.1 assets listed above into a new directory. Open that directory in a separate terminal.
2. Quit every Claude Code, Codex or other MCP host using houseCARL. The installer refuses to switch versions while an installed server is running. If it names PIDs, close the owning host normally and retry.
3. Run the Quick start checksum and `install` commands above. Continue only after the checksum reports `OK`. Successful installation reports `Installed 2.2.1`.
4. Confirm the active package:

   ```sh
   readlink -f ~/.local/opt/housecarl-amethyst/current
   ```

   The result should end in `/versions/2.2.1`.
5. Reopen your MCP host and ask the assistant to verify houseCARL's version and Amethyst connection. `housecarl_load_order_status` should report server 2.2.1 and your selected saved profile. The installer-managed registration is named `housecarl`; use that entry if an older development registration also exists.

Your selected connection and transaction state are retained outside the program directory. Updating the server does not refresh, enable, reorder or deploy Amethyst mods. If a read reports that the saved profile is stale, use Amethyst's **Refresh Modlist**, let it finish, and retry the read. Deployment is not a substitute for Refresh.

For a read-only asset check, ask the assistant to inspect `scripts/actor.pex` with `housecarl_asset_status`. On the tested profile, its provider chain included `Skyrim - Misc.bsa` with `read_incomplete=false`. Other profiles may still report genuine missing configuration or unreadable archive sources.

To roll back, quit the MCP hosts again and run:

```sh
python3 install-linux.py rollback
```

Then reopen the host. This restores the previous server package, not Amethyst's database or game state. A previous 2.1.0 server cannot read a schema-10 filegraph, and 2.1.1/2.1.2 cannot read rules-15 snapshots. A 2.1.3 server cannot read rules-18 or rules-19 snapshots. Rolling back to 2.1.4 restores the historical-plugin activation bug fixed in 2.1.5. Rolling back houseCARL does not downgrade Amethyst's filegraph.


If installation reports an unfinished transaction, preserve its journal and inspect that exact ID with `housecarl_staging_status` in the current compatible server. Use the supported recovery action for its recorded state before retrying installation. If no compatible server is available, stop and request recovery help. Do not delete journals or select a different state root to bypass the check. Older development test runs could leave journals referencing deleted temporary fixtures; establish their origin and preserve a backup before quarantining any such records.

The Linux package bundles .NET 10. Upgrading the Linux archive does not require installing a system .NET runtime or SDK.

## Select an Amethyst connection

Installation registers the MCP server; it does not select or change an Amethyst profile. After restarting Claude Code or Codex, select your existing schema-v1 connection manifest with `housecarl_set_amethyst_connection`, passing its absolute path as `manifest_path` and explicitly setting `filegraph_mode="saved-snapshot"`.

If you do not have a manifest, save a separate JSON file using the following structure and replace every placeholder with an existing absolute native path:

```json
{
  "schemaVersion": 1,
  "manager": "amethyst",
  "gameId": "skyrim_se",
  "profileRoot": "/absolute/path/to/Amethyst/staging-root",
  "gameConfigDir": "/absolute/path/to/AmethystModManager/games/skyrim_se",
  "pathsFile": "/absolute/path/to/AmethystModManager/games/skyrim_se/paths.json",
  "deployStateFile": "/absolute/path/to/AmethystModManager/games/skyrim_se/deploy_state.json"
}
```

Use Amethyst's existing configuration paths. `profileRoot` is the staging root containing `mods` and `profiles`, not an individual profile directory; it must match a nonempty `staging_path` in `paths.json`. Both JSON configuration files must reside directly inside `gameConfigDir`. Do not edit those manager files to fit the example. The server validates the selected saved filegraph and refuses incompatible or incomplete inputs. Automatic connection discovery is also available through the [source-only setup command](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.2.1/docs/linux-development.md#create-a-connection-manifest-from-source), which requires the .NET 10 SDK (10.0.400 or newer).

Saved-snapshot responses identify the profile and generation used and warn that changes since Amethyst's last Refresh may be missing. Writes stay in staging until you review, Refresh, enable and deploy them through Amethyst. A later deployment check verifies which file wins; a successful staging write alone does not establish game visibility.

## Release limits

Windows utilities such as the Creation Kit compiler and BSArch require Skyrim SE's explicit Steam compatibility-tool selection and the matching Amethyst prefix. Runner discovery includes Steam library installations, the user's `compatibilitytools.d`, and `/usr/share/steam/compatibilitytools.d` and `/usr/local/share/steam/compatibilitytools.d` for distro packages such as Proton CachyOS. These directories can contain a tool subdirectory or a root-level `.vdf` manifest with a relative or absolute installation path. Relative paths must stay inside the manifest's directory after resolving symlinks. Multiple matching runner copies refuse instead of guessing. Discovery reads configuration only; it does not select a tool in Steam, create a prefix or reconfigure an existing prefix.

The package build fetches the pinned Caprica and Champollion source commits, builds them with the pinned vcpkg dependency baseline, smoke-tests a synthetic compile/decompile round trip, and stages source archives and license notices. The [2.0.5 verification record](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.1.1/docs/testing/upstream-205-integration-2026-10-15.md) separates earlier clean Ubuntu install/upgrade/rollback checks from final-source CI, package verification and isolated Arch-derived installation/Proton acceptance.

The selected-Proton check used real BSArch with Proton CachyOS, a copied prefix and synthetic inputs. It verified pack/list/extract and byte equality without touching the live profile. It does not establish Creation Kit compiler compatibility with that runner. Flatpak/custom Steam runner layouts are unsupported. Windows execution, the actual manager GUI workflow, live-profile deployment and gameplay were not tested. Package verification does not prove which outputs the game currently loads.

## Test a newer Amethyst version

Use the [compatibility suite guide](https://github.com/ni1by2/houseCARL-Amethyst/blob/v2.2.1/docs/amethyst-compatibility-testing.md) to run the GitHub Actions experiment or compare a clean upstream checkout with an extracted houseCARL release. This is a maintainer test using disposable synthetic profiles. It does not refresh your real modlist, alter compatibility policy or certify gameplay. Read the per-reader and production-server results separately; the guide explains why a comparison against an older reader can fail even when the selected runtime works.
