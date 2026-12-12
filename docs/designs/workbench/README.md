# Workbench design (#2553)

The owner's mockup of the redesigned processing app (`tianwen-edit`), kept with the code. Each file is HTML with the
screen's data in the script at its end. **These files are the source of truth.** They were drawn on the claude.ai design
canvas, which is where the owner changes them: a change here is published there too ([TianWen Edit workbench](https://claude.ai/artifact/97sgMjwz6yjZfhjp86WJca),
private to the owner; its `project/` folder, one file per screen, and `project/canvas.json` for a new screen), and the repo's
copy wins where the two differ.

## Opening a mockup from the repo

Each file loads `./support.js`. On the canvas that is the canvas's own runtime. In the repo it is ours (`support.js` here), a
small stand-in that draws what these mockups use, so a file opens from a checkout in any browser: double-click it, or render a
picture of it without a window:

```
msedge --headless=new --user-data-dir=<a scratch folder> --virtual-time-budget=6000 --window-size=1480,960 --screenshot=<out.png> file:///<path>/Main.dc.html
```

- **Never upload `support.js` to the canvas.** The canvas supplies its own under that name, and the mockups are drawn on it.
- **What it draws:** `<x-dc>` with its `<helmet>`; `<sc-for list as>` and `<sc-if value>`; `{{path}}` in text and attributes
  (a dotted path, or a literal); `onClick="{{fn}}"`; the component's `state`, `setState` and `renderVals()`. A mockup that reads
  `location.hash` shows that state: `Main.dc.html#running`, `#opening`, `#grading` (the grading state is drawn in the Lights group's panel, so open it, then click Lights).
- **A construct it does not know** is named once in the browser's console. Something new drawn on the canvas that the repo copy
  then draws wrongly or not at all means `support.js` needs that construct added; the canvas's drawing is the one meant.
- Clicks work: a tree row, a frame group, a switch, a view tab. Each click draws the screen again, so a scrolled panel goes
  back to its top.

## The screens

- `Import.dc.html`: New project, what is in the folder. The groups detected on the left, the chosen group's files on the
  right with kind, why, exposure, filter, temperature and grade; a per-file kind dropdown; a "Needs a look" group.
- `Home.dc.html`: what opens first (#2581). New project from a capture folder (the one accent) and Open a project...,
  the recent projects newest first as cards (target, folder, workflow, progress in words, last opened, a preview), an
  unfinished or failed card marked by a mark plus words, a missing-folder card that says so, Forget on every card, and
  the first-start state. Shown wide dark, narrow light and wide light.
- `Workflow.dc.html`: New project, choose a workflow. The workflows that fit and why, the ones that do not, the chosen
  one's tree previewed.
- `Main.dc.html`: the workbench. Project tree, panel of the selected step or frame group, canvas, toolbar, status strip.

The design language is `.github/docs/design-language.md` in the org root.
