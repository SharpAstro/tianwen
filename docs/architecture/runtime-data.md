# Runtime data (AppData)

The tree under `%LOCALAPPDATA%/TianWen/` (`TianWenDataRoot`), or the folder `TIANWEN_DATA_ROOT` names. Add a directory here when you add one in code: nothing creates them from one place.

```
TianWen/
├── Logs/<date>/        # <appName>_<timestamp>.log per process and day: GUI_*, Server_*, Keeper_*, ... (FileLoggerProvider; rolls at local midnight)
├── Profiles/           # Per-profile data (*.json + NeuralGuider/*.ngm + BacklashHistory/*.json)
├── Planner/            # Pinned targets: <profileId>/<date>.json, remote rigs under rigs/<bindingId>/
├── Session/            # Session-setup state, <profileId>.json (SessionPersistence)
├── Guider/             # Guider frames dumped for plate solving (guider_*.fits + .ini)
├── Weather/            # OpenMeteo / OpenWeatherMap forecast cache
├── ObjectImages/       # Wikimedia object pictures, one file per (image, standard width) (ObjectPictureStore)
├── PlanetMaps/         # OPAL colour composites for the atlas's planet discs, one TIFF per apparition (PlanetMapStore)
├── SmallBodies/        # JPL SBDB comet cache: comets.json + apparitions.json
├── Viewer/             # tianwen-fits' own: planetary-telescope.json, the planet and telescope panel's last telescope (PlanetaryTelescopePersistence); and <hash of the full path>.json, one per file, the display it was last shown with, stamped with its size and modification time (ViewerDisplayMemory, #1814); and clear-sky.json, each rig's most recent clear nights (at most five per rig and site) that a run's cloud grade is judged against, each with the moonlight its darkest sky held and what a nanolambert of it added in counts (since 2026-12; a night written before says neither and is read as moonless), added to through UpdateJsonAsync so two viewers cannot lose each other's nights (LightGradeReferenceStore, #1976; the Lib's since #1981, so the stacker reads the same nights); and expected-sky.json, the fitted expected-sky models, one per site, rig, sensor, filter, exposure and bin (`tianwen dataset sky-model`, `ExpectedSkyFitter` and `ExpectedSkyStore`, #1974; a save replaces the keys it fitted and keeps the rest, through UpdateJsonAsync)
├── Workbench/          # recent-projects.json: the projects the Home screen offers again, newest first, at most 30 (WorkbenchRecentProjects, #2581); written by `tianwen workbench new|apply|run` and the app through UpdateJsonAsync so two processes cannot lose each other's entries; a hint only, the project itself is read for its state, and Forget never touches the project's folder
├── TrainingBoard/      # reviews/<export folder>-<12 hex of its path>.json: the training board's verdicts on an export's truths, one document per export (TileReviews, #2870)
├── Notifications/      # desktop-alerts.json: this computer's desktop-alert level (Off, ErrorsAndSafety, AllWarnings), per computer and never per profile (DesktopAlertSettings, #2507)
├── Mounts/             # <deviceId>.last-position.json: where a mount's encoders last stood, written by its driver, so a mount that lost power can be put back (MountPositionMemory, #1954)
├── Planetary/          # telescopes.json: the telescope each camera was last said to be on, which AUTO reads (PlanetaryTelescopeMemory, #1391)
├── models/             # AI ONNX models (ModelResolver; also finds GraXpert's model in GraXpert's own cache)
├── Secrets/            # 0600 file per device secret, non-Windows or a TIANWEN_DATA_ROOT tree (else Credential Manager). The credential store holds as well what a pairing keeps (#2981): this machine's key (`device/key`, one per user and data root), each paired rig's public key by its node id (`tianwen-node-<id>/grant`, RigKeys) and the id of the node under another account this computer paired with (`tianwen-local-node/id`)
├── Images/             # Only in a TIANWEN_DATA_ROOT tree (else Pictures/TianWen): lights, flats, darks, bias, planetary SERs (External.ResolveImageOutputFolder); kept under the root as Secrets/ is, so a node on it touches none of the user's data (hosting-api.md's --fake-devices promise)
├── node.sock           # The machine's node's socket (NodeSocket), owner-only on Unix
├── node.lock           # One node per socket: held for the node's life, never deleted (NodeLock)
├── node-settings.json  # The node's own state: "Share this rig on the LAN" and its active profile (NodeSettings)
├── node-grants.json    # Who may command this node over TCP: each grant's public key, label and when (LanGrants); a copy grants nothing
├── node-grant-origins.json  # Which grant made each grant and each allowed application, so a revoke ends what it made (NodeGrantOrigins)
├── device-key.json     # LAN.Lib's note that this machine has a key, with its public half; with the note and without the key, the person is told
├── pairing-codes.txt   # The pairing codes this computer's windows gave out, shared by the GUI and the TUI (LanPairingLimit, RigKeys); the node counts its own in memory
├── node.journal        # The node's crash journal: what it holds, gone once it holds nothing (NodeJournal)
├── lan-node-id.txt     # tianwen-server's stable LAN NodeId, the key remote-rig bindings persist against
└── machine-paths.json  # Where this development machine keeps scratch, datasets and archives (training/ scripts only, nothing under src/ reads it; training/denoise/machine-paths.example.json)
```

## Who creates these, and how a file here is written (moved from CLAUDE.md, 2026-10-09)

CLAUDE.md keeps the rules in short form; this is its section's full text as it stood, moved verbatim ("here" in its first paragraph is CLAUDE.md, "there" the code).

`%LOCALAPPDATA%/TianWen/` (`TianWenDataRoot`), or the folder `TIANWEN_DATA_ROOT` names: a whole tree kept
apart from the user's, which a test's node runs on and a spawned node inherits. The whole set, because there
is **no** single choke point that creates these: `IExternal.CreateSubDirectoryInAppDataFolder(name)` covers
four of them, `Planner`/`Session` are built from `AppDataFolder` directly, `Profiles`/`Logs` off
`SharedStaticData.CommonDataRoot`, and `models` + `lan-node-id.txt` + the node's socket and lock are resolved by
their own owners. Add a directory here when you add one there.
Folders (annotated tree: `docs/architecture/runtime-data.md`, **add a directory there when you add one**): `Logs/<date>/` (`<appName>_<timestamp>.log` per process and day, rolls at local midnight), `Profiles/` (`*.json`, `NeuralGuider/*.ngm`, `BacklashHistory/*.json`), `Planner/` (`<profileId>/<date>.json`, remote rigs under `rigs/<bindingId>/`), `Session/` (`<profileId>.json`), `Guider/`, `Weather/`, `ObjectImages/`, `PlanetMaps/` (the atlas discs' OPAL maps, `PlanetMapStore`), `SmallBodies/` (`comets.json` + `apparitions.json`), `Viewer/` (`planetary-telescope.json`, `tianwen-fits`' Best stack telescope; `clear-sky.json`, each rig's clear nights for the cloud grade; `expected-sky.json`, the fitted expected-sky models), `models/` (AI ONNX; also finds GraXpert's model in its own cache), `Secrets/` (0600 file per device secret, non-Windows or under `TIANWEN_DATA_ROOT`), and the node's own files: `node.sock`, `node.lock` (held for the node's life, never deleted), `node-settings.json`, `node.journal` (its crash journal, gone once it holds nothing), `lan-node-id.txt` (`tianwen-server`'s stable LAN NodeId, the key remote-rig bindings persist against).

**Every file here has more than one PROCESS on it** (the GUI, the TUI, the CLI, the server, the viewer, MCP), so it
is written with `IExternal.AtomicWriteJsonAsync` and read with `TryReadJsonAsync`, or `SharedFile` (`TianWen.Lib/IO`)
underneath both, never a bare `FileStream`. A write stages under a name of its own and replaces the file with the
POSIX-semantics rename on Windows, because `File.Move` refuses to replace a file any reader holds open, delete sharing
or not; a read shares read, write and delete, without which even that rename is refused; and **a reader believes a
file is gone only when no replace is in progress** (`SharedFile.TryOpenReadAsync` / `ListAsync`), because an NTFS
replace hides the name for a moment and a planner that read "no pins" would save that back. The
evidence is the staging file `<name>.<guid>.tmp` a write keeps beside the name until its replace is done: a miss with
one beside it is polled every 5 ms (up to a 1 s deadline, after which it is a crashed writer's orphan), and a miss
with none is confirmed by one more look 5 ms later on Windows. It used to be four looks at fixed times (now, +5, +25,
+100 ms); CI run 43825096116 (two writers replacing one profile back to back, 1,254 reads beside 2,000 writes) had
one read miss at all four, with nothing logged. That is the evidence; the mechanism is one of two it cannot tell
apart (several replaces' absent windows, one per look, or one window longer than the 130 ms the looks spanned). A
one-off probe on the desktop (Release, 16 cores, two writers flat out for 20 s, 20,265 writes; its script is not in
the repo) saw the name absent at 2 of 266,782 looks (about 7.5e-6 per look), 0 nulls from 120,253 `TryOpenReadAsync`
calls, and a staging file visible at both absent looks; four independent misses would need a per-look rate near 0.2,
so one long window fits at least as well. Neither is measured on the runner; the on-demand `shared-file-repeat`
workflow is the proof at CI scale. More or longer fixed looks would only have moved it; the rule covers both and is
about what the looks show. A file deleted for good has no staging file and is answered at once. **Do not replace those
looks with a reader/writer lock**: measured, the real-time scanner then holds a replaced file in kernel mode and every
rename onto it is refused for minutes. **A file every host ADDS to** (the comet apparition cache) goes through
`UpdateJsonAsync`, which holds its directory's `.lock` across the read, the merge and the write; a whole-file write
there drops what another host added. P0c item 3 of `docs/plans/hardware-in-the-server.md`; pinned by
`SharedAppDataFileTests`.
