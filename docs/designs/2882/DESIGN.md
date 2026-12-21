# Training board: review that works

**Objective:** Gives the training board a review function: every tile starts unclean, a dedicated queue confirms tiles clean one by one beside the real stacked and stretched input, and every list can be filtered by goal and ordered by age.

## Review queue

**Objective:** The dedicated review queue: open tiles newest first, filtered by goal, with the tile in hand shown as the real input crop, a draw 1 | truth half-half and its place on the plate, and one key per verdict.

```screen id=queue
The queue, cell 231 in hand
```

**Notes:** A new Review page, first in the board's bar, with the open count on it. Open means unreviewed, and open counts as unclean: only tiles someone confirmed clean go to training. Every picture says where it came from: REAL (the plate, the input crop) or SYNTHETIC (truth, draws), so the speckle question is answered by looking left: if the input has no speckle there, the truth made it. The verdicts are one key each (C clean; S, R, H, X for the reason it is unclean; Space skips) so a pass through the queue never leaves the keyboard. The Difference panel is gone from this page; it lives as a view on the compare page.

## Rejected tiles

**Objective:** The tiles found unclean, with the reason, the real input crop and the half-half side by side, and the reasons counted per goal, so a pattern (speckle near bright nebula) shows up as a number.

```screen id=home
Rejected, newest first
```

**Notes:** Reached from the queue's "43 rejected". Reopen puts a tile back in the queue. The counts on the left are what tells whether a fix belongs in the step that makes the truth.

## Tiles

**Objective:** The tile sources, filtered by goal (Denoiser, Star removal, Deconvolution) and kind, ordered newest first, with when each was created, how far its review got and how many input plates it was cut from.

```screen id=tiles
Tiles, newest first
```

**Notes:** Created is a column of its own and the default order; Oldest first, Most left to review and Name are the other orders. Goal is a column and a filter, not a dropdown hidden in the bar. The banner points at the queue while anything is open.

## One source

**Objective:** One source's tiles as a grid of draw 1 | truth half-halves, each with its review state, beside the stacked and stretched input plate they were cut from, with every tile's square on the plate coloured by its state.

```screen id=source
r25/cache-short-qc, open tiles
```

**Notes:** "Each tile shows" switches the grid between the half-half, the real input crop and the truth alone. The plate is the real one; a cluster of red squares on it says where the truth goes wrong.

## Tile compare

**Objective:** The in-depth compare for one tile: the real input first and always, then truth and draw 1 each tagged synthetic, and the half-half, with the same verdict bar as the queue.

```screen id=cell
Cell 231, side by side
```

**Notes:** Replaces the A, B, "A or B" and Difference row. The input is pinned as the first frame whatever A and B are. Difference is a View choice, off by default, so the blotchy x38 picture no longer greets every tile. The plate thumbnail in the header marks where the tile was cut.
