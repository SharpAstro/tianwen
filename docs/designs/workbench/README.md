# Workbench design (#2553)

The owner's mockup of the redesigned processing app (`tianwen-edit`), kept with the code. Each file is HTML with the
screen's data in the script at its end. **These files are the source of truth; they do not render on their own.** Each loads
`./support.js`, the runtime the claude.ai design canvas they were drawn on supplies itself, which is that canvas's and is not in
this repo. To see them, they are published to the owner's canvas ([TianWen Edit workbench](https://claude.ai/artifact/97sgMjwz6yjZfhjp86WJca),
private to the owner): a change here is published there too (its `project/` folder, one file per screen, and `project/canvas.json`
for a new screen), and the repo's copy wins where the two differ.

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
