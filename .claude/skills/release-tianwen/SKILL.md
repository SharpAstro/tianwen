---
name: release-tianwen
description: Cut a TianWen binary release. Triggers a workflow_dispatch run of `.github/workflows/dotnet.yml` on `main`, which builds AOT publishes for all six RIDs (win-x64, win-arm64, linux-x64, linux-arm64, osx-arm64, osx-x64) and creates a GitHub Release tagged `v<VersionMajorMinor>.<run_number>` with .tar.gz assets for tianwen-cli, tianwen-fits, tianwen-gui, and tianwen-server, plus a .dmg per architecture for tianwen-fits and tianwen-gui on macOS (Developer ID signed and notarized when the Apple secrets exist, ad-hoc otherwise; see packaging/macos/README.md). The SAME dispatch builds the Microsoft Store package (tianwen-fits as Astro Photo Viewer) and bakes its Partner Center submission record from packaging/windows/msix/release-notes/NEXT.txt, so use this for a Store submission or an MSIX too. Use when the user asks to release, ship, publish, or cut a TianWen release, or to build, submit or update the Store package. NOT for sibling NuGet libraries -- use `/release-lib` for those.
---

Usage: `/release-tianwen` (no arguments).

## What this does

The TianWen CI workflow (`.github/workflows/dotnet.yml`) gates `publish-apps`
and `release` on `github.event_name == 'workflow_dispatch'`. Pushes to main
only run build + tests + nuget publish; binary releases are manual, since six
native legs are too much for every push. They cost no LFS bandwidth: the build
job takes the objects from the Actions cache and hands them to the legs. The
Linux x64 programs are also compiled every night (`heavy-tests.yml`,
`native-programs`): look at its last run before a release.

This skill triggers a manual workflow run, polls until it completes, and
reports the resulting GitHub Release URL.

## Steps

1. **Verify clean state.** Run from repo root:
   ```bash
   git status --porcelain
   git rev-parse --abbrev-ref HEAD
   ```
   - Working tree must be clean (no staged or unstaged changes).
   - Branch must be `main`. Releases off feature branches are not supported
     by the workflow's `tag_name: v${{ env.VERSION_PREFIX }}` -- the tag
     would point to a commit not on main.
   - If either check fails, stop and tell the user what to fix.

2. **Confirm sync with origin.** The workflow checks out by SHA, so any
   un-pushed commit would not be in the release. Run:
   ```bash
   git fetch origin main
   git rev-list --count HEAD..origin/main
   git rev-list --count origin/main..HEAD
   ```
   - Both counts must be 0. If `HEAD..origin/main` > 0, user needs to pull.
     If `origin/main..HEAD` > 0, user needs to push first (and re-run after
     CI passes -- otherwise release contains untested code).

3. **Show the user what will happen.** The version is NOT written in the
   workflow any more -- since the 2026-08-09 conversion it derives from the
   single `<VersionMajorMinor>` in `src/Directory.Build.props`, which CI reads
   back into `VERSION_PREFIX`. Read it from there:
   ```bash
   grep -o '<VersionMajorMinor>[^<]*' src/Directory.Build.props | sed 's/.*>//'
   ```
   Then confirm `CHANGELOG.md` has that version's section. `/bump-version` commits the entry with
   the bump, and this is the check at the other end, so a version cannot be released without its
   note by either route:
   ```bash
   v=$(grep -o '<VersionMajorMinor>[^<]*' src/Directory.Build.props | sed 's/.*>//'); grep -q "^## $v\$" CHANGELOG.md && echo "changelog has $v" || echo "NO CHANGELOG ENTRY for $v: add it before dispatching"
   ```
   Stop on the second message. The GitHub Release lists the commits by itself
   (`generate_release_notes: true`); the changelog section is the half a commit list cannot write.
   Then get the next run number:
   ```bash
   gh api "repos/SharpAstro/tianwen/actions/workflows/25402710/runs?per_page=1" \
     -q '.workflow_runs[0].run_number'
   ```
   The release tag will be `v<VersionMajorMinor>.<that_number + 1>`
   (e.g. VersionMajorMinor 6.1 + run 1226 -> `v6.1.1226`).

4. **Trigger the workflow.** Dispatch on main:
   ```bash
   gh workflow run dotnet.yml --ref main
   ```

5. **Find the new run.** `gh workflow run` doesn't return the run ID. Poll
   for the run created in the last ~30s:
   ```bash
   sleep 5
   gh run list --workflow dotnet.yml --branch main --limit 5 \
     --json databaseId,createdAt,event,status \
     --jq '.[] | select(.event=="workflow_dispatch") | .databaseId' \
     | head -1
   ```
   Capture that ID into `RUN_ID`.

6. **Watch the run.** About an hour (53 minutes on 2026-12-27), much of it
   waiting for a Mac. Use `gh run watch`, slowly: it asks every 3 seconds
   otherwise, and the API limit is shared.
   ```bash
   gh run watch $RUN_ID --exit-status --interval 180
   ```
   `--exit-status` makes the command exit non-zero if the run failed -- so
   the skill can branch on success/failure cleanly.

7. **On success**: fetch the release URL and report it.
   ```bash
   gh release view v<VersionMajorMinor>.<run_number> --json url --jq .url
   ```
   Paste the URL into the chat.

8. **On failure**: don't try to retry blindly. Show the failed-job summary:
   ```bash
   gh run view $RUN_ID --log-failed | head -200
   ```
   And ask the user how to proceed. Common failures:
   - **macOS publish OOM** -- transient, suggest re-running just the failed
     job: `gh run rerun $RUN_ID --failed`.
   - **LFS bandwidth exceeded** -- happens if the monthly cap is hit. Check
     usage in GitHub Settings > Billing. No retry will help; wait for the
     1st of the month or buy a data pack.
   - **Test failure** -- the test jobs run regardless of dispatch, and
     `release` needs them. A test broke after the last green push -- fix
     forward, push, then re-trigger the release.

## Notes

- The workflow uses `${{ github.run_number }}` for the version, so each
  dispatch produces a new tag (no version collisions). Don't try to
  pre-bump the version -- the run_number bumps automatically.
- Don't push --force or amend commits between trigger and completion --
  the workflow checks out by SHA at trigger time, so amending main would
  diverge the release tag from the published commit.
- `publish-nuget` runs on every push to main (gated on tests), independent
  of binary releases. The library can ship to NuGet without a binary
  release and vice versa.
- A reproducer too big for an issue (the CLI will not attach 100 MB to one) goes on a DATA-ONLY
  prerelease under a non-version tag, as `test-data-autocrop-holes` did for #250. No workflow here
  triggers on a tag, so nothing builds or publishes; the release notes must say it is not a release,
  and it is deleted when the issue closes.
- Run number progression: as of 2026-09-15 the latest `run_number` is 1716.
  Each push to main + each workflow_dispatch increments it, so the number is a
  poor estimate of how many releases there have been.

## The same dispatch also builds the Microsoft Store package

`tianwen-fits` ships to the Store as **Astro Photo Viewer**, and the `msix` job rides on this
same `workflow_dispatch` (a push builds no package at all). So a release and a Store submission
come from ONE run, and the run number in the Store version is that run's, never the merge's.

**Write `packaging/windows/msix/release-notes/NEXT.txt` BEFORE dispatching.** The package version
ends in `github.run_number`, which does not exist until the run does, so a record written
afterwards is written from memory. The msix job bakes that draft
(`packaging/windows/msix/bake-release-notes.ps1`): it fills in the version, tag, previous version,
span and run id, measures the Partner Center block, and uploads the result beside the package as
the **`msix-release-notes`** artifact.

The draft carries the standing instructions, so read it rather than restating them here. Two
things about the bake are worth knowing before it surprises you:

- **An unwritten record only WARNS.** Most dispatches are a binary release that owes the Store
  nothing, and failing those would train everyone to ignore a red packaging lane.
- **An over-cap What's New FAILS the job**, after the package has been uploaded. Partner Center's
  field is capped at 1500 characters and does not report what it did with a longer paste, so an
  unmeasured block is a listing that may be live and truncated mid-sentence. `release` does not
  depend on `msix`, so this never costs a GitHub Release. Cut the copy and re-dispatch.

After a successful run, if this was a Store submission:

```bash
gh run download $RUN_ID -n msix-store-package     # AstroPhotoViewer.msixbundle, ~145 MB
gh run download $RUN_ID -n msix-release-notes     # the baked record + the paste copy
```

The notes artifact holds two files: the record, and `whats-new-<version>.txt`, which is the
Partner Center copy ALONE. Paste the second one; selecting the block out of a 20 KB record by eye
is its own error, since taking in a marker line or the sentence above it puts that in the listing.

Then commit the record as `packaging/windows/msix/release-notes/<version>.txt` and reset
`NEXT.txt` for the next cycle. That directory is the only record of what has been submitted; the
paste copy is derived, so it is not committed.

## When NOT to use this skill

- Sibling library NuGet release (DIR.Lib, Console.Lib, etc.) -- use
  `/release-lib <name>` instead.
- Just publishing a NuGet of TianWen.Lib -- that happens automatically on
  every push to main via `publish-nuget`.
- Bumping the version locally without releasing -- use `/bump-version`.
