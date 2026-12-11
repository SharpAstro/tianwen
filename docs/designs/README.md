# Designs

A design is a drawing of screens, kept on main beside the code that follows it. Each design has one folder, named after its
issue (`docs/designs/<issue>/`). The exception is the owner's workbench mockup (`workbench/`, #2553), which has its own README.

- **A folder holds** `DESIGN.md` (what the screens are for, one block per screen), `screens/` (one file per screen: HTML with a
  shared `style.css`, or JSON in a design drawn before pilot's designer wrote HTML), `prototype.json` and `renders/` (a PNG of
  each screen, made from the screens, so the screens are the truth).
- **A design changes through a PR like any other file**, best the PR that builds it. Its versions are the folder's git log.
  No design is kept on a `design/<n>` branch any more: `design/1640` (DSN-1) moved here on 2026-12-12 (its eight earlier
  versions stay reachable at the tag `design-1640-final`), and pilot is to publish
  here instead of to a branch (pilot#1782).
- **A change to this folder alone builds and tests nothing.** `plan` in `.github/workflows/dotnet.yml` asks whether every
  changed file (a renamed file counts under its old path too) is under `docs/designs/`; if so, build and every test job are skipped and `gate`, the check main requires,
  passes. A PR that also changes anything else runs everything.
- **Nothing in `src`, the tests or the tools reads this folder**, which is what makes that skip safe. Code cites a screen in a
  comment only. A test or tool that starts reading a file here has to take the folder out of the skip.
