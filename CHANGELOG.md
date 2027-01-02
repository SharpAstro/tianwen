# Changelog

Release notes for TianWen, newest first, one section per `MAJOR.MINOR`.

The version NUMBER is not here. It is one line in `src/Directory.Build.props`
(`VersionMajorMinor`), and CI's `version` job reads that property back rather than restating it, so a
build can never declare a version this file disagrees with. Bump it there and add the entry here, in
the same commit.

The patch segment is CI's `github.run_number` and is never written by hand, which is why the tags
read `v7.0.1532` while the sections below read `7.0`. Per the org convention in the SharpAstro
`.github` repo, `X.Y` to `X.(Y+1)` is additive and `X.*` to `(X+1).0` is breaking.

Each GitHub Release is cut with `generate_release_notes: true`, so it already lists the commits.
This file is the half a commit list cannot write: what a release was FOR, and what breaks.

Entries before 7.1 were reconstructed from the release commits and the tags rather than written at
the time, so they record what each bump was for. Where a bump commit said nothing beyond the number,
the entry says so instead of inventing a theme. The date on each is its release tag's; a new entry
carries none, because the tag will.

**The history was rewritten once, during 4.2** (the LFS migration of 2026-04-22, between CI runs 601
and 611), and **releases before 4.2 no longer exist on GitHub.** Until 2026-09-06 the seven release
tags from `v3.0.440` through `v4.0.564`, plus 71 orphan tags, still pointed into the pre-migration
history, which kept 594 MB of superseded catalog and fixture blobs (the Tycho-2 binary in four
encodings, the `.fits.gz` fixtures) in every fresh clone: a 632 MB pack for a 48 MB repository.
Those seven releases and their binaries were deleted (four had never been downloaded; the others had
12 to 28 lifetime downloads, all from their first weeks), every orphan tag was removed, and the seven
release tags were re-created on `main` at the commits with the same subjects, so the entries below
stay, their dates stay verifiable, and `git log v3.6.493..v4.0.564` answers the same 200 commits it
always did. Hashes quoted in the docs from before the migration were re-pointed the same way. Any
other commit hash from before 2026-04-22 no longer resolves anywhere.

## 12.0

**A window and a rig pair by two typed codes** (#2981). Instead of a token sent with each request over plain HTTP, the
window shows a code of six digits that is typed on the rig (on its screen, in its terminal, or `tianwen node allow
<code>`), the rig then shows a second one that is typed on the window, and from then on everything between them is encrypted
and each proves its key. **Every window pairs once again**: a grant from before ends at the node's first start, and a kept
token is dropped. The node's wire is version 5, so **both computers need the update** to pair; seeing goes on.
A paired rig is taken only by its key: over plain HTTP a window only watches, a rig is chosen by its binding and never
by a name, one whose key cannot be read is said so and sent nothing until it is paired again, and no request to a rig
follows a redirect or asks a proxy. Every grant and every application allowed says which grant made it, and a revoke
ends the grant with all it made and names each. The node's TCP port answers only a `Host` that is an address, `localhost`
or the computer's name (anything else is a 421), so an app that reaches a rig by another DNS name now has to use one of
these. A browser page asks the node only from an origin of its own network (another is a 403), and a page outside it
commands nothing as an allowed application. `tianwen node` talks to this computer's own node on its socket only.

**Who may command a rig is a short list, and taking somebody off it is final** (#2995). At most 32 addresses and 32
host names are allowed, one more is refused and says so, and the lists are read and revoked without a question to the
network. A command is judged when it takes effect, so one whose body arrives after a revoke changes nothing; a revoke
closes the connections of every key it ends, and what a key that pairs again had made stays with it. Revoking an address
also takes away the host name it was let in by; where the node holds none for it, the answer says a name always allowed
may still let it in. A window commands a
node on this computer only over its socket or once it has paired with it, and `tianwen` says which account to run a
command under. A browser's command on Alpaca or ninaAPI (its `User-Agent` begins with `Mozilla/`) is an allowed
application's only with an `Origin` or a `Referer` of the network. A paired rig is looked for at the address that proved
its key every second time, between at most 16 announced ones.

**What a run waits for is the run's** (#2995). Reading a picture over Alpaca takes nothing from whoever holds the camera:
a run, a preview or guiding keeps every frame, and the reader gets the last one the node showed; a client that exposed by
itself reads its picture as often as it likes until the next exposure. A guide picture is taken only from a PHD2 on this
computer, and only the file it makes for it. A search for devices ends within a minute, asks every Alpaca server at once
under a time and a size, one source that fails or never answers leaves the others to be searched, and a run's start waits
no longer for the first one and says what it went without.

**The window listens for rigs and announces nothing** (SharpAstro.LAN 3.3). It had announced itself with port 0, which 3.3 takes for no announce, and
nothing looked for it. `tianwen-server` announces its port as before, so a window or a server from before sees the other. Off Windows the file of a
stored secret, and the `Secrets` folder where there is none yet, are the owner's alone from the moment they are made (SharpAstro.AppShell 1.9.541).

**`SharpAstro.TianWen` no longer references DIR.Lib** (#2826 part 1). Its two drawings, the plate-solve
annotation's marks and the focus V-curve chart, now draw on `SharpAstro.Raster`'s `RgbaImage`, so a consumer that took
DIR.Lib only through TianWen.Lib stops restoring it. The pixels moved with Raster 4.4's ellipses, which follow the
pixel-centre rule (`AnnotationPixelPinTests` holds the new digests): the detected-star circle is centred on its star, the
focus chart's dots are 4 by 4, and the residual line starts at the middle of the circle.

It is a major release because of one public signature: `MetricSampleMap.Draw` takes `SharpAstro.Raster`'s `RgbaImage`
instead of DIR.Lib's `RgbaImageRenderer`. A caller passes the Raster image and nothing else changes. The UI projects
are on the DIR.Lib 14.0 family (`SharpAstro.DIR` 14.0, Console 7.0, SdlVulkan 9.0, WebGl 3.0, Canon.SDK 6.0) and take
`RgbaImage` and `RGBAColor32` from `SharpAstro.Raster`.

`SharpAstro.TianWen` now takes the whole `SharpAstro.*` codec family at 4.4.*, so a consumer pinned to a codec
package older than 4.4 (3.x or 4.1 to 4.3) gets a version conflict and must move to 4.4.* together with it.

**Giant stars come out** (#2892): Antares, Alnitak and the other stars whose glare fills a hundred pixels were left standing by
Tianwen's own star remover, a pale stump with a coloured rim. They are now taken out by measurement before the remover runs: their
round light, rays, reflection and spider spikes are read off the photo itself, and only the burnt middle, 8 to 28 pixels, is
filled in. A bright star beside a giant keeps its own light, with no hard line round it (#2913), and what the telescope draws beside
all the giants of a photo, a dot or a faint patch of light, goes with them (#2919). It is on for `image remove-stars`,
`sharpen`, `combine` and the apps' Enhance where our remover serves (RC-Astro's gets the photo as before);
`image remove-stars --no-giant-step` leaves it out and `image remove-giants` is the step alone. Each giant costs 10 to 40 seconds of
processor time, shared by all cores (twice that where the giants show something of the telescope's together), and a photo without one is untouched. A giant that lights a nebula of its own (Merope, Maia)
comes out as well and its nebula stays (#2897), for about 65 seconds: the photo's other giants, at least two, say how much of the
light is the star's. A giant in bright, uneven nebula, one on a photo cut closer than 230 pixels about it, an equal pair and a
cluster are still left to the remover.

**The atlas finds an object by the name people use for it** (#3027). "Seagull", "Thor's Helmet", "Heart Nebula", "Pacman" and "47 Tucanae"
found nothing, since the catalogues the names come from do not have them. 573 names of 308 objects are added for the search, the planner's
too, from the titles English Wikipedia forwards to each object's article; the map and the panel still say IC 2177 and NGC 2359. The atlas
finds a name by any part of it, with its apostrophe curly, straight or left out ("cats eye"), and says so when it finds nothing.

**The names of the atlas's objects no longer lie over each other** (#3027). The web atlas put every label at a fixed side of its object
whether one stood there or not, so six names lay on one spot at Lynds 1551. It places them as the desktop does now, and in a crowded view,
on both, the less important label gives way, as every one does to a planet's, a comet's and a meteor shower's name. A label no longer
begins inside its own circle on a screen of high density, and the faint stars without a magnitude behind such nebulae show only where the
view is narrower than half a degree.

**A galaxy's own knots are no stars** (#2974). Star databases made from Gaia list the gas clouds, star clusters and brightest stars of other galaxies
beside the stars of ours that lie in front. 18,622 of those are left off now where a photo's stars are read from an installed star database,
so a galaxy's protected core keeps them, and the training's truth plates do too.

**No training tile holds a pixel a sub does not reach** (#2980). Where the frames of a night are turned against each other, the dataset's tiles were
laid out in the box around the sky every frame shares, so a tile at a corner could hold pixels some frame never saw, written as black. The tiles are
now laid out in the rectangle every frame reaches. A store's sessions stay as they are; `--rebuild-session` makes one again. A session baked again replaces its stored master and tiles,
and `dataset degrade` refuses a cell list naming cells the store does not have, and `--force` into a folder cut from an earlier bake of a session.

**A colour stack has no stripes from one pixel row to the next** (#2815). Where the sky changed over a night in one part of the photo (haze, a
cloud, a gradient that turns), a stack could have every second row of red and blue pixels at another level than the rows between, in the worst photo
by nearly three times its grain. Each frame's sky is now levelled place by place before the frames are clipped or drizzled, and a frame with a roof, a
tree or a thick cloud before part of its sky has no part in the stack there, so the stars behind it keep their light. `dataset build` prints
how far each stack's rows, columns and checkerboard stand apart and warns of a striped one, and `dataset check-training` fails data cut from one. A
store's sessions stay as they are; `--rebuild-session` stacks one again.

**No borders and mottles in the sky of a session master** (#3012). A master made of frames that were levelled place by place is given one sky back. In a dataset build,
whose frames are not scaled to one brightness, that sky could jump from one block of 32 pixels to the next where the night's sky changed much: by nearly
a pixel's noise on a night of the Orion Nebula, up to ten noises off where it should have been. It is now one smooth sky, made of the frames whose skies are alike.

**A colour stack is measured in much less time** (#3019). To find its stars and to see how far red and blue lie off green, the stacker turned every photo into a full
colour picture twice, and threw both away. The stars are found on the raw photo, and only the ground round the stars that are read is turned into colour now. A stack of
40 real photos takes a fifth less processor time, one of 80 drizzled photos a quarter less, and every pixel comes out as before. `--grade-only` reads no colours any
more, since it places no photo. `--centroid-debayer` has changed nothing for a long time but how long a stack took; it is still taken, and no longer listed.

**A stack measures several photos at the same time** (#3045, #3090). One photo by itself keeps only a few of a computer's threads busy, and photos that share all of
them wait for one another. So as many are measured at once as the computer has threads, each on a thread of its own. A drizzled stack also makes as many ready to be added up, any other at most four. With 16
threads and the faster steps below, some 16 photos of 9 megapixels are measured in a second, where one took more than a second. A computer that is short of memory
takes fewer at once, and the log says how many. A drizzled stack also leaves out a reading that only a demosaiced one needs (#3042). Every pixel comes out as before.

**Drizzled photos are combined in less time** (#3046). Before a photo is added to the stack it is loaded and calibrated, and its brightness and its own sky are
read. That went one photo after another, and some of it twice. Several photos are prepared at the same time now, each step is done once, and the sky, the slowest of
them, takes about half as long to read. Every pixel comes out as before: in a stack of 80 real photos the picture, its maps and the calibration frames are the same in
all 218 million values. For who extends the library: `IntegrationJob.RawBayerFrames`, a stream, is `RawBayerFrameAt` now, which loads one photo by its number, and `WarpedFrames` is `WarpedFrameAt`;
`FrameRegistration.WarpToCanvasAsync` is `AdoptOntoCanvasAsync`, which takes the photo it is given.

**Drizzled photos are added up on the graphics card** (#3047), where there are 30 or more of them; fewer are added up by the processor.
`tianwen stack --device` says where: `auto` (the default: the best card that will do, else the processor),
`cpu`, `gpu`, `gpu1` or a part of a card's name; without a value it lists the cards. A stack of 80 photos took 181 seconds with a GTX 1070 instead of 264. Every pixel comes
out as the processor makes it: a card is tried on nine small photos first, and one whose sums differ in a single digit is not used. Up to four photos go to the card
together, so it reads and writes its sums once for all of them (#3090). Each photo's own sky is read in a third of the time, with or without a card. Against the last
version a stack differs in its last digits, so a workbench project stacks again once.

**A stack needs a fraction of the time and less than half the memory** (#3048). Before photos are combined each one is measured: calibrated, asked for its bad
pixels, its sky and its stars found. Each of these steps goes through all of its pixels; the slowest work on many of them at once now and are four to thirty
times as fast. A photo's memory goes on to the next photo, and the finished picture, its maps and the cropped one are written side by side while the preview is
made. A computer with four threads measures four photos at once now, where it took one: with a graphics card it stacks 80 photos of 9 megapixels in 63 seconds
instead of 181. Measuring a photo is twice as fast again since: whether a pixel is a bad one is counted for 64 of them at once, a middle value is looked for where a small
sample says it lies, and what is needed again stays near the processor. Every pixel and every grade comes out as before,
except the middle of a comet in a comet stack: a star beside it could tilt the fit that puts the middle back, and is now left out of it as meant. Making a photo ready to be added up then takes two fifths of the work it did: it is asked once how much
of its dark it has in it, not three times, and its own sky is found in two steps instead of five, which moves the finished picture by less than a hundredth of its noise. Without
a graphics card, each photo is added up in a third to three fifths of the time. What comes after the last photo no longer
waits for one thread: the colour balance is written where the header stands and not by copying the file for each of its four
numbers, the maps and the preview are compressed in pieces, and no photo is read a second time for the manifest, or a third time to count its burnt-out
pixels. For a master of 113 MB that was 10 seconds and more on a laptop and is about one. A stack that does not drizzle takes 400 MB less memory for
photos of 5.8 megapixels, and more for larger ones.

**A few photos of a colour camera keep their colours** (#2787). From 5 photos on they are drizzled now, where they were moved enough from one to the next; until now that took 60. Fewer were
turned into colour one by one first, which made red a fifth too weak and blue a tenth: of one night of Eta Carinae 33, 18, 12, 8 and 6 photos all come out with the same balance now. A satellite's trail in one of
5 photos is gone, where it used to stay whole in a stack of up to 9. An empty sky has a little more grain in red and blue, about a fifth. Photos that are too few for that or hardly moved, so that a
pixel would get its red and blue from beside its own place, are still turned into colour one by one, and the log says why. But they keep their stars' colours now: that is done by MHC, held between the neighbours, and no longer
by AHD, which washed out a quarter to four fifths of the differences between the stars. `--drizzle-min-frames 60 --stack-debayer AHD` brings back the old least number of photos and the old demosaic, not the old question of how far the photos were moved. A workbench project stacks again once.

**The brightest part of a nebula has no grid of dots any more** (#2787). Each photo of a drizzled stack was scaled by how bright its sky was. When the sky got darker through the night the later photos went in with
more contrast than the first ones, though their stars were as bright, and where neighbouring pixels get their light from different photos, as in the core of Orion on a night of three pointings, that showed. The photos are
compared by the stars they share now and all go in at one contrast, and one taken under a bright sky counts less, as it should. Two fainter grids stayed in the dark places beside that core. One was green: where the light is almost too
steep to read a photo's sky from, that sky could be read for every second green pixel and guessed for the others. It is read for both now, or for neither. The other was red: the burnt-out middle of the core, as even as a calm sky,
was taken for one.

**Stars in a drizzled stack have truer colours at their edges** (#2787). A pixel of such a stack is fed by the spots of each photo that fall on it, and those lie a little beside its middle, for each colour to another side. So
at the edge of a star single pixels came out purple, green or red, most in a stack of few photos. The stack keeps where each pixel's light comes from now and puts it back to the pixel's middle: on drawn stars red is off by 1.2 % of
a star's peak in place of 2.8. And it drizzles nights whose photos were moved less than it needed until now, nearly all of those in the archive this was measured on.

**A steady night's photos all go into the stack.** The stacker leaves out photos that are worse than the others of their night, and the more alike they were the less it took: of nine photos of Eta Carinae it threw away the
one with the sharpest stars, because they were 0.4 % longer than the others'. Now a photo goes where its stars are a tenth wider or a tenth longer than usual, or more than that after a restless night. In an archive of 8,600
photos that brings 169 back. A photo with missing stars goes as before, for something was in front of them. And each panel of a mosaic is judged by its own night: of 64 photos of the Orion Nebula 22 had gone because the
night of the panel beside them was calmer, and now none does. The log tells each panel's limits.

**No black rings from dew on the sensor** (#2573). Small drops of water on a cooled camera's sensor are dark rings at the same place in every photo until they dry. Where the telescope hardly moved they end up in
the stack. They are found on the photos themselves, and the sky under one is taken from the photos that show it without. One such photo is enough, and it may have grain. What no photo shows is a gap of a few pixels in
the stack, which the viewer and every picture fill from what lies round it, and the log says how many pixels of the stack have no data, whether a drop or anything else left them so.
Before a bright nebula a drop that is drying can hide, and looked like a small star in the stack. A photo on which nobody can tell gives those few pixels up, if a quarter of the photos show that sky.

**A gap in a stack is filled smoothly** (#2573). A stack can have no data inside the picture, where a drop of dew lay or where a nebula's core is burnt out in every photo. Pictures of it, the viewer and the enhance fill that from what lies
round it. The grain of the gap's edge ran into it as coloured streaks; now the brightness of the surroundings goes on through it.

**A stack that is not drizzled takes less time.** From a mono camera, or where the photos were hardly moved, each photo is turned into colour and laid on the stack's grid by
itself. Both steps work on many pixels at once now: on one laptop a photo of 9 megapixels takes 27 ms for the first instead of 358, and 83 ms for the second instead of 368.
The released x64 programs were a seventh slower still at the first, because it used an instruction that they may not count on. One pixel in 19,000 of a colour photo comes out
different, by a ninth of its noise, and red and blue come as near to a place without data as green does, so a workbench project stacks again once.
Then every pixel is compared across all the photos, and what does not belong there, a satellite or a cosmic ray, is left out. That works on several pixels at once too, and takes a seventh of the
time for 8 photos and a twelfth for 60. It leaves out the same values as before. Several photos are made ready at the same time now, as a drizzled stack does it, and the rows of the picture are combined
without the threads waiting for one another: on a laptop 24 photos of 5.8 megapixels are ready in 7 to 10 seconds instead of 12 to 16. The combining alone, measured on 24 photos of 3 x 2 megapixels, takes about a quarter to seven tenths of the time. A stack that keeps its photos in half precision to save room (`Float16Staged`) could differ in its last digits from one time to the next, by how much memory was free;
it comes out the same every time now.

**The x64 downloads ask for a processor with SSE4.2**, as Windows 11 does; the last ones without it went out of their makers' support around 2013. The programs were made for any x64
processor there ever was, and paid for that at every pixel. Now a stack of 80 photos without a graphics card takes a fifth less processor time, to find and measure a photo's stars takes 0.8
seconds of it instead of 2.0 to 2.3, and to find its place on the sky 2.2 instead of 3.5. On an older computer a program ends at its start and says that the processor does not have
the instructions. The ARM downloads stay as they were.

**A plate solution no longer waits for programs that it does not need.** Before the first solution TianWen asked every solver whether it is there, astrometry.net by starting WSL, which
takes 5 to 7 seconds where that is asleep: of the 8.5 seconds of a `tianwen solve` 7 were that wait. Now one is asked only when its turn comes, and TianWen's own comes first.

**A photo is solved whatever its header says of where it points** (#2637, #2268, #1528). TianWen's own plate solver needs neither a position nor a scale any more: the photo's
stars alone say where on the whole sky it lies, how large it is drawn and which way round, mostly within a second. It refused a photo that states no position and found none whose position was
off by more than about a photo's width, so such a photo was left to another program, or to none; where the sky is full of stars it tried for 12 to 24 seconds first, and now it is done in a third of one.
A photo of a long telescope with ten stars of the catalogue in it is solved as well, where it took ten pairs of stars that agree, and so is a short exposure of a bright nebula, whose faint stars
are looked for the way the star remover finds them. So the viewer, `tianwen solve`, *Solve & sync*, a preview and a stack have their place on the sky, and with it the colours that are measured by the
stars; a polar alignment may start with a mount that was never synced; a mosaic of photos that do not say where they point is laid on the sky and not flat. `--search-radius` is a limit: nothing
outside it is answered.

**A mosaic is stacked in one go: `tianwen stack --mosaic`.** Put all of a mosaic's photos into one folder and it finds out by their stars which show the same panel and how the panels hang together, whatever each
photo says it shows. One plate solution then says where every photo lies on the sky, and each is laid there bent as the sky is round and the lens draws it: with a short lens
a panel that is only shifted and turned lies many pixels off at its far edge. The panels may be of many nights, with other exposures, gains and temperatures: every night is calibrated with the dark
and the flat that fit it. They come out equally bright, measured on the stars that neighbours share, and fade into each other. Nothing is cropped off, and
the finished picture carries its plate solution. The workbench's Stack and Grade steps have it as a setting. It needs a star catalogue (TianWen's own will do) and memory for the
whole picture, about 1 GB for every 10 megapixels, and says so beforehand where there is too little.

**The empty border of a picture is no longer taken for sky.** The panels of a mosaic do not fill the rectangle they are joined in, and a stack of moved photos has an
empty border. The automatic stretch counted those pixels as the darkest sky there is: with a quarter of a mosaic empty its sky was drawn with two thirds of its contrast, and
with more than half empty everything came out white. Now the viewer, `image render` and the small pictures measure the picture alone, and so does the noise estimate that
NoiseXTerminator's strength goes by. An ordinary stack changes a little: with 6 % of it empty its sky was drawn
with 93 % of its contrast, and now with all of it.

**No tinted strips where some of the photos end.** After the meridian flip the camera is turned half round and seldom points quite where it did, so along one side of a stack only the photos
from before the flip reach, and along the other only those from after it. The sky jumped there by one or two percent, in a tint of its own, since what the flat leaves of the lens's shading
lies the other way round on the two. A mosaic showed it at the sides of its panels. The sky goes on now as all the photos together show it: on five real nights it is 0.1 to 0.2 percent off
there, where it was 1.5 to 3. A workbench project stacks again once.

**Enhancing a large picture takes far less memory.** `tianwen stack --enhance` gave up on a mosaic of 77 megapixels on a computer with 64 GB: RC-Astro was refused the memory that
it asked for, while TianWen held up to 31 GB, most of it pictures that it no longer needed. A picture is let go now once the last step that reads it is done, and its memory is given
back before RC-Astro starts. Where it is still too little the message says that in plain words. And **a run whose enhancing failed now fails**: its last lines say why and name the
command that enhances the finished stack by itself, and it ends with exit code 1. Before, only the log said so. The stack itself is written first and is whole either way. A folder
that holds fewer than four photos of one object is told so too, where the run used to end in "0 integrated / 0 groups".

**The discs that a filter throws round bright stars can be taken off** (#1659). Through a 3 nm filter on a fast lens they are plain to see, most of all round red stars.
`tianwen image remove-stars --remove-halos` takes them off once the stars are out, and so do `image sharpen`, `tianwen stack` and the workbench's Remove stars and Enhance steps
("Take halos off"). The stars keep their own glow and the sky its grain, and the two pictures put together are the photo without its discs. Only light that is as high at its rim as
in its middle, and that ends on all sides, is taken for a disc. A nebula round a star stays, and so does a soft glow without an edge, for nothing tells it from such a nebula.

**How a picture gets its colours is your choice** (#3062). `tianwen stack --colours` makes it, and `image render` has it too. `measured` shows the colour balance
that is measured from the stars, for everything in the picture. `separate` brightens each colour by itself, which is how a picture taken through a filter for
emission lines has looked until now. `foraxx` is for a filter that passes hydrogen and oxygen: oxygen turns blue, hydrogen red, and where both are strong it
is gold. The two lines are taken apart for it and made equally bright (see the next paragraph). That one is a look and no measurement; its formula is from
[The Coldest Nights](https://thecoldestnights.com/2020/06/pixinsight-dynamic-narrowband-combinations-with-pixelmath/). `--white galaxy` or `--white sun` says what the
balance holds to be white, an average spiral galaxy or a star like the Sun. The stack's header keeps both, so the viewer and the thumbnails draw it
the same way; the stacked pixels do not depend on them. **Left out, a picture through a line filter looks different from before**: its balance was measured and
then cancelled, so a hydrogen nebula was orange. Now the balance counts, against a star like the Sun, and the nebula is red. `--colours separate` gives the old look. In the viewer
the choice is the Stretch menu, with *Foraxx* in it, and the white is two buttons under the colour button. In the workbench the White balance step has the white,
and *Foraxx palette* (`image foraxx`) is a step that saves its picture. Stars that `image render --stars` lays over a picture take the picture's balance now. For who
extends the library: `MasterPreviewRenderer.RenderAsync` and `StatedToApplyAsync`, `EnhanceOperation.WhiteBalanceToApplyAsync` and
`AstroImageDocument.ComputeSpccColorCalibrationAsync` take one more argument.

**Hydrogen and oxygen of a colour camera can be taken apart, and made equally bright.** Behind a filter for two emission lines a colour camera's green and blue see
some of the hydrogen too, 13 and 9 % of what red sees through a 3 nm one, so a palette finds oxygen where there is none and its reds come out pale. `tianwen image
separate-lines` takes that out of the linear picture; white stars and the sky stay as they are. It reads the shares off the camera's and the filter's curves, needs the
colour balance measured from the stars, never takes more than the picture shows, and says what it took. `tianwen image normalize-lines` then lifts the weaker line of the
stretched picture until it is as bright as hydrogen (and brings a stronger one down to it), before the palette (`image foraxx`), after the way of Bill Blanshan's and Mike Cranfield's NarrowbandNormalization.
That one is a look and no measurement. Both are steps of the workbench too, *Lines apart* and *Lines equally bright*. **With one click it is all of it**: a
picture shown in the Foraxx colours, by `--colours foraxx`, in the viewer or as a thumbnail, looks as the four steps make it, and none of them has to be run. Where the
picture does not say enough to tell its lines apart, with no balance measured from its stars or behind a filter that TianWen has no curve of, they stay mixed and the
rest is done. The workbench has a workflow with the steps one by one, *Narrowband, colour camera*, and offers it first for a night through such a filter.

**Bright coloured spots look the same on the screen and in a saved picture.** Where more saturation takes a bright colour past white, it keeps its brightness now and gives up
only as much colour as it must, as the Luma stretch does already. Until now the screen cut off its strongest channel, which turned its hue, and a saved picture drew it darker. The workbench's *Saturation* step and
`image saturate` do the same.

**"Normalize" in the viewer's stretch works for pictures in a camera's own units too.** It brings the brightest spot of a picture up to white, and did nothing for those.

**Dust lanes can be made darker** (#527). `image darken-dust`, and *Darken dust lanes* in the workbench, deepens dark dust before a nebula and dark clouds before a
field of stars. It takes only what has light on all sides of it. So the sky beside a bright nebula stays as it is, where the usual filters for this leave a black rim.
`--amount 1` makes a lane about twice as deep, and `--widest` says up to which width a structure counts. The stars may stay in the picture, but the step is best
between taking them off and putting them back. **In the viewer it is a dial**, *Dust lanes* under Tone, which shows at once what the step would write and keeps no second
picture for it. Saved pictures, both halves of a comparison and a picture shown with its stars apart have it too, and a file remembers it. `image render --dust-lanes` is the
same dial on the command line.

**A red star is compared with a red giant when colours are balanced.** The balance compares every star with a spectrum chosen by its catalogue colour, and orange
giants, the most common red stars, were given that of a far redder kind. On 76,000 stars of 55 stacks the stars agree better now, and pictures come out a little
redder: by about 5 % through a 3 nm filter for hydrogen and oxygen, and by about 3 %, with 3 % less blue, through wide filters. It holds for `tianwen stack`, the
viewer and the workbench alike. A master keeps the balance that is written in it; stack it again, or balance it again in the viewer, for the new one.

**Before / after shows the picture as it was** (#833). In the viewer the left half was drawn by the settings of the picture that replaced it: after an enhance a
picture balanced on its stars stood there green, a single photo of a colour camera red on black, one whose channels were switched meanwhile showed the channels from
before, and with little memory free both halves showed the enhanced picture and nothing said so. Each half is drawn by itself now, and every dial moves both. In the
workbench a linear input beside its stretched output was black, a turned picture was pulled into the other's shape, and often both halves were the
output: a file that was still in memory could come on show in the middle of a frame, and that frame then kept the picture before it on the canvas.

**Two settings of one picture side by side say what differs, whichever dial it is.** Halves that differed by contrast, saturation, the level of the sky, the white or a
dial of the stars read "Live (same)".

**The viewer holds a picture fewer times.** Counted in whole pictures, an enhanced one whose stars were taken apart was held seven times, in memory and on the
graphics card together. Now it is four, and five while you compare. The price: pressing *A*, or turning Enhance off, reads the original from its file again.

**The viewer and the workbench draw only when something on the window changes.** While a file was read both drew at the display's rate, for a window on which
nothing moved. And what had arrived in the background, an original read back or the second picture of a comparison, could wait for the next move of the mouse. A
move of the mouse over the picture repaints the values under the pointer and nothing else, where the workbench repainted its whole window for each pixel crossed.
Dragging the line of a before / after repaints the strip it crosses, and a window in which nothing happens asks itself four times a second whether to draw, not
sixty. While the stack of a video is worked out or sharpened, nothing is drawn before there is something new; it was whole frames at the display's full rate.
In the viewer with the sky round a picture, the small palette of the sky's layers fades by itself now.

**A long message in the viewer's status line is no longer cut off at the window's edge.** It ends in an ellipsis, says what was just done first, and the whole of it
is on hover.

**The continuum comes out colour by colour.** `tianwen image continuum` and the workbench's Continuum step take the starlight that a filter for one emission line
lets through out of a picture, with the help of a second picture of the same field through a wide filter. With colour pictures that went wrong: the scale was
measured in green and served every colour, and a mono picture of a line was always subtracted from red. Every colour has its own scale now, and a mono line is
read against the colour that holds it, red for hydrogen and sulphur, green for oxygen III and blue for H-beta. The line is read out of a longer filter name too (`Antlia 3nm Ha`). Where the filter does not say which, the step asks.
So a colour camera's stack through a two-line filter and one without it are a pair now. The help and the step say what the second picture has to be.

**`tianwen stack` takes the night's own flat, and finished masters of other programs** (#590, #682). It chose a flat by its temperature first, so a cold flat of
another month went before the night's own, shot with the cooler off. It goes by filter, telescope and days now, and says which file it took and how many days that lies
from the lights. Finished darks, dark flats, flats and bias frames of another program, Astro Pixel Processor's for example, are taken beside the raw ones. Lights are
never divided by a flat of another known filter (#3041); they go without one, and the log says so.

**A flat belongs to the f-number it was shot at.** Between f/2.8 and f/3.2 a lens's corners differ by 1 to 3 %, so `tianwen stack` takes a flat at the lights' own f-number before a nearer one at
another, unless it is months older. It reads the number off the folder's name first ("Panel 1 f3.2") and then off the card, for a lens is stopped down by hand and the capture program is not told.
Where nothing says it, everything stays as it was. And flats of two folders, or of one folder shot more than 18 hours apart, are never blended into one master any more; they were where both had the same exposure.

**The colour balance matches the right stars, and faster.** A stack's colours are set by its stars, whose true colours a catalogue knows. When the stars were looked for there, the distance from east
to west counted a fifteenth, so a few of them were taken for a neighbour up to a minute of arc away. The fit had thrown nearly all of those out: on five finished stacks the balance moves by 0.0004 at
most, and no picture looks different. The search takes a tenth of the time. A workbench project's white-balance step runs again once.

**A photo is put in its place by all of its stars** (#1543). The stacker finds out how a photo lies on the others by the shapes that its 100 brightest stars
make. Two photos that share only a third of the picture have few of those stars in common, so such a photo was often left out. It is tried again with 300 and
then 1,000 stars now, and stacked where it shares a third of its picture or more; of one that lies farther off the log says where. A place that only a handful
of stars spoke for is held against all the others: of 8,358 made-up pairs 60 were put 12 to 210 pixels off, and none is any more. A photo that shows every
star twice, because the telescope moved while it was exposed, is left out as before, but the log says why, and it is never the one that the others are laid
on. `tianwen image align` and the workbench's Align step place a finished master by all of its stars too.

**No coloured dots from hot pixels in a stack of few photos** (#453). The stacker knows a camera's defective pixels, from the dark and from the photos
themselves, and until now used that only for Bayer drizzle. A stack of under 60 photos relied on outliers being thrown out, which cannot work when the sky
hardly moves from photo to photo: a hot pixel then lies on the same stars every time, and stays as a red, green or blue dot. Each photo now has its known
defects repaired from the pixels beside them before its colours are worked out, and a star that lies on such a pixel keeps its colour. A camera without a cooler
was worse off: so many of its pixels are warm that its map came out empty, for Bayer drizzle too. It now holds the hottest hundredth. A night without a fitting
dark takes the map from another dark of the same camera, whatever its settings; that dark is not subtracted. Pixels go bad over the years, so the map also asks a dark
taken after the night: one taken before it does not know what went bad since, one taken after it does. The map that is read off the photos themselves no longer
takes the edges of bright stars and the grain of a bright nebula for defects. And a night on which the telescope hardly moved between the photos is no longer drizzled by
itself, which left pixels without data inside the picture; `--strategy BayerDrizzle` still does it.

**No fine rows in green from a camera whose two greens differ** (#2922). A colour camera has two green pixels in every cell, and some sensors read one of them a
little brighter; on the ASI462MC they are a fifth of the noise apart. The demosaic drew that into the photo as faint rows, which stacking brought
out. Each photo now has its two greens brought to one level first, where they are that far apart. Of the seven colour cameras tried only this one
was; the stacks of the others come out as before.

**`tianwen stack --stack-debayer VNG` stacks to the end** (#2929). With a demosaic such as VNG the stacker could choose the one strategy that works strip by
strip, which only AHD, MHC and held MHC can, and end with an error after it had registered every light. It now passes that strategy over, and refuses
`--strategy TilePipelined` with any other demosaic in one sentence before it reads a light.

**No red tails on the stars near the edge of a wide photo** (#2916). A lens draws each colour at a slightly different size; a 24 mm lens behind a
dual-band filter puts red nearly 3 pixels further out than green in the corners. The stacker moved red and blue as a whole and could not undo that. It now
reads off the stars how much larger the lens draws each colour, once for the whole run, and makes it as small as green without resampling
the frames once more. A stack of too few frames for Bayer drizzle keeps about two thirds of the red tail on very small stars, since the
demosaic has already drawn part of their red where green is. `image channel-offsets` prints it for a frame, and `--no-colour-align` switches all of it off. `dataset build` aligns no
colours, as before.

**Red and blue are put where they belong in photos with small stars, too** (#2916). On frames whose stars are under 2 pixels wide, the stacker
misread how far red and blue lie from green, since each star lights only one or two of the sensor's red or blue pixels. On a 24 mm night it moved
blue 0.2 pixels away from green instead of leaving it there. It now reads each colour off all the stars together, which on test stars of that size is right
to about 0.02 pixels. `ChannelOffsetOptions.MaxOffsetPx` is now how far a colour as a whole may lie off at the middle of the photo, 5 pixels, no
longer a limit for each star; how much larger it may be drawn is a limit of its own, `MaxLarger`, 2 %.

**A training store chooses its demosaic** (#2787): `dataset build --debayer` sets how a colour session it does not
Bayer-drizzle is demosaiced, VNG by default as before. On small stars VNG makes red and blue about a fifth wider than
green, a purple rim round each star in the master; `MHCHeld` stays near what the photosites hold. A store baked without
the option keeps its sessions' keys; a resume with another demosaic rebuilds every session, Bayer-drizzled ones included,
since the recipe is in each session's fingerprint. `--remeasure-subs` measures on the same demosaic.

**The workbench runs its workflows to their end, and keeps the right results.** What a review of the whole program found:

- `image white-balance`, and the workbench's White balance step, measure the balance from the image's own stars where neither the
  command nor the master states one (#2284). The colour workflow stopped there on every stacked master. `--optional` goes on without one.
- A built-in workflow leaves out a step this computer has nothing to run with (Deblur or Denoise without RC-Astro) and says so. The colour
  and the comet workflow waited for it for ever.
- A comet's track that could not be fetched is fetched again from the project, by **Fetch the track**.
- A master flat is built again when its bias changed, and any calibration master when its frames were replaced under the same names. Two
  cameras never share a master.
- A step's copied command line writes beside the project's results, never over them. A stored result that was cut short is made again.
- A capture folder can be moved, renamed or copied with the project inside it.
- A frame's kind read off its folder's name is one answer for the import and the stack, and it is said where it came from.
- Every FITS image has maps and a stack manifest of its own, by name: those of `master.fit` are `master.fit.coverage.fits.gz` and so on,
  where they were the files of a `master.fits` in the same folder. A crop, a step's result or an export written to such a name replaced
  that master's maps or took them away. What lies beside a `.fits` master keeps its name.
- An export, `tianwen solve -o`, `image continuum`, `image combine` and the planetary verbs that write one file put `.fits` after a name
  that is not a FITS file's, as the other `image` verbs did. Under a name that ends in `.fits.gz` every verb and every export writes the
  file compressed: `image convert` refused the name, and an export of a stored result was a file nothing could open there.
- `tianwen solve --update-fits` on a stacked master keeps its frame count, its strategy and its alignment. It dropped them.
- An export of a crop made from another step in memory has that crop's maps beside it. A plate solve after a crop hands the crop's maps on to
  the steps after it, and an automatic crop after another crop goes by the coverage of the frames: it judged the edges by their noise.
- On the screen a second press during a change does nothing, a refusal is said beside what was asked for, a number that waits for a run is not
  typed in, the Files view says which frames the stack leaves out and why, and the run mark of the step under the pointer can be seen.

A project made before this runs most of its steps again once, since their pixels, or what is kept beside them, changed.

A consumer of the package that uses the workbench's engine or the master builder changes with it: `OperationInput.ReadCoverage` and
`WithCoverage` are `ReadMap`, which takes the image's size, and `WithMaps`; `SharpenCoverage.For` takes the size of the master, not of its
crop; `SolveOperation.WriteSolved` takes the file the image was read from; `StepPlan.CommandLine` is asked for when it is wanted (a function); the step edits of
`WorkbenchWorkflows` take the image as it was shown, not its name; `ApplyAsync` takes the operation catalog; `StepStore.FolderOf` is gone;
`MasterFrameBuilder.InputSetFingerprint` and `AddInputSetCards` take the pedestal's frames and the contents' digest too.

**Moonlight is no longer taken for cloud.** The cloud grade reads a light's sky against its night's darkest, which is taken with the
Moon down where it is down for part of the night, so clear moonlit lights were named `MAYBE_CLOUD_`, left out of the stack, and
cost the run its target after a quarter of an hour. The grade now works out how much the Moon adds to this rig's sky and calls a light
cloud only past that. A rig's clear nights on file (`Viewer/clear-sky.json`) keep their moonlight from now on. Measured in
`docs/measurements/moonlit-sky-2026-12.md`, with what the rule still cannot tell.

**Sharpening a planet is faster and takes about a third of the memory.** Working out what the telescope's diffraction leaves of the detail took
448 MB for each channel of a coarse capture, and was done again at every stop of a dial. It takes one grid now, on every core, and the last few
are kept. The viewer's four hungriest planetary tests took 51 to 145 s and held 0.9 to 2.7 GB at their highest. They take 32 to 59 s and
hold 0.3 to 0.6 GB, and every result is the same to the bit (`docs/plans/planetary-restoration.md`, "The memory the sharpening works in").

**A pause for cloud ends when the sky is clear.** The check that ends it counted the stars of one 5 s frame, which showed a clear sky as cloudy on
five fields of nine, so the run gave the target up, and a real cloud as clear on one of them. It now compares the light of the field's
brightest stars with that of the target's clearest light (`docs/measurements/cloud-recovery-2026-12.md`), waits for a camera that reads out
slowly, and keeps the mount's safety limits while it waits. The setting reads "Imaging pauses below this share of a clear sky's starlight",
and a wait that nobody set says how long it is ("Auto (10min)"), where the settings page said "None".
With it:
- an overcast that closes within one exposure is cloud, where its lights used to be saved as good ones and the run never paused;
- telescopes whose exposures are out of step are dithered, refocused and paused for cloud, where they got none of the three;
- a target given up for cloud keeps every light it took, where the last ones could be missing on disk;
- a target whose spare was imaged first is no longer compared with the stars of the spare's field, which could end it at its first light;
- the hold for cloud before the first target ends when any telescope sees a clear sky, where only the first one was asked.

**"Pause before the meridian" pauses.** The log said that it did, on every tick, while exposures went on starting. With the setting on, none now
starts from that many minutes before the meridian until the flip. Without it a run images on up to the flip as before, and no longer goes without
its dithers and its look for cloud in the minutes between the meridian and the flip. While a run waits for the flip or for the sky, the status
line says so and the camera is shown as idle, where it was shown as downloading its last frame.

**Rough focus goes on when the sky clears.** After a quarter of an hour without stars it took no new frame, so a run that began under cloud
stayed there for good, covers open into the day. It now looks on until the night ends and then says so, and always gives the camera its own gain
back. Its gain for looking is three quarters up the camera's range; on a camera whose gain starts at 0 it was 0.

**The gain, the offset and the temperature you set on the Session tab reach the cameras.** The tab showed a gain of 120 and an offset of 0 for every
camera, and no run was ever sent either. A target's own gain went nowhere, and the first telescope's temperature went to every camera of the rig.
A run now keeps each camera at what was asked of it from the first frame to the last, and looks before every exposure, since a camera that drops
out comes back at another gain. **A gain you set is really used now, so your lights need darks taken at it.** Where you set nothing, nothing is
sent: the camera stays as it stands, and the tab shows that value in brackets. A 120 or a 0 in saved settings, which the tab had put there itself,
counts as not set. A value the camera does not take ends the run at its start, and the reason says what it does take. With it:
- what you set stays when the profile is edited, a telescope is added or devices are looked for, where each of these put it back to the defaults;
- double-click a gain, an offset or a temperature to type it, or hold Shift to step by one: steps of ten could not reach a gain of 56 or 139;
- the terminal's Session tab follows the same rules, names a Canon's ISO speeds, gives a value back to the camera with Delete, and locks during a run;
- the exposure set for a target on the Session tab is saved with the plan, and so are the three settings of the meridian flip;
- a target that was waited for to rise, and a spare, are centred before their first frame, where the mount was still on its way to them;
- two telescopes at different temperatures are both warmed up to the end: the time allowed was made for the warmer camera's shorter way, and the
  colder one was let go early;
- the API takes all of it: `CameraSettings` in a session's configuration.

**Native cameras have their gain in the Preview, and a camera that lacks something works without it.** ZWO, QHY, Player One, ToupTek and SVBony
cameras said that they took no gain, so the Preview had no control for it and rough focus never raised it. An ASCOM camera without a gain was asked
for one every two seconds, with a warning in the log each time (#1901). One that does not state its full well never handed over a picture, and an
Alpaca one could not be connected. A gain that cannot be read is said to be unknown, where it stood as 0 or -32768.

**A device that stops answering no longer passes for one that stands still.** An ASCOM driver's failed reads were answered with values: a focuser
read "not moving", a mount "not slewing", "not parked" and "not tracking", a cooler "off". So a move was over while the focuser still travelled, and a
target was given up over one lost reply. Such a read is an error now, as it was for most other drivers, and it is asked again. What goes on over lost
replies, where one of them ended a target, or with some drivers the night: the imaging, the autofocus, a cool-down, the guiding, a filter change, a
cover's move and the park at the end of a run. With it:
- a goto is refused, and a run ends at its start, where the mount does not say whether it is parked. It was moved as a mount that is not;
- a mount or a camera that is gone while its driver still says it is connected ends the run after five minutes without an answer;
- a run that a lost device ended, or a mount that does not track, ends as failed and names it, where it read as complete;
- rough focus takes a picture again that the camera never gave, where it waited a quarter of an hour for it, and where the mount does not track it says
  so, where it spoke of covers and the sky;
- at the end of a run a cooler that does not say whether it is on is switched off;
- an ASCOM driver's own words on what went wrong reach the log and the screen, where they said "Exception occurred" (#1900);
- a native camera's gain, offset, temperature and cooler, an Alpaca focuser's temperature and an Alpaca mount's clock follow the same rule.

**An Alpaca device that loses an answer while it connects no longer comes up as less than it is.** One lost reply left a mount that could not slew or a
camera that could not cool, until you connected it again. The connect fails now, and connecting again asks for everything anew. **A connect that fails
says why** for ASCOM and Alpaca devices, such as a port that another program holds: that was in the log alone. An Alpaca mount's guide rates are the
ones it has now, where they were those of the moment it was connected; and TianWen's own Alpaca server says what went wrong with a device that did not
answer in time, where its client got an empty error.

**On Linux a serial device is opened where it is plugged in, not by a name another one has by now** (#784). Linux names USB serial ports in the
order they are plugged in. Two identical Gemini focusers that were plugged in again in the other order while TianWen ran changed places without a
word, and a device that dropped off the bus for a moment came back under a new name, where a reconnect never looked. Every serial device is now
opened on the port that has its own key, the adapter's serial number or the USB socket, whatever that port is called today. Where it is not plugged
in and its old name is another device's, the connect is refused and says to plug it back in or to run Discover. A port you type yourself, in an
OnStep's settings or with `profile set-mount-port`, is opened as you typed it until a Discover finds the device again. The names on the Equipment tab
("Gemini Focuser Pro on /dev/ttyUSB0") follow the device too. Tested without a Linux computer: a report from one is welcome.

**When USB loses a device, TianWen says so** (#1745). "The camera stopped" is often the hub: a power box whose USB hub resets takes the camera, the
filter wheel and the focuser along, and each of them failed by itself with nothing to tie them together. TianWen watches the USB of the computer the rig is
on now. "A USB hub reset: ZWO ASI294MC Pro, ZWO EFW and Gemini Focuser Pro were gone for 2 s." stands once in the notifications, with what to check
where something did not come back. The lines about a lost frame, a lost picture and a reconnect say what USB did to that device just before, and a night
that a lost device ended sends you to the hub where it was the hub. The log has every arrival and removal with its time, ids, hub and port, and
`GET /api/v1/usb/changes` and the `USB-CHANGED` event give them to a client, without serial numbers. It works on Windows and Linux, for every device with a
serial port and for the cameras, wheels and focusers of ZWO, QHY, Player One, SVBONY, ToupTek and Canon; a device driven through ASCOM or Alpaca cannot be
tied to its plug. Tested without a hub that drops: a report from one is welcome.

**A run can image with a mount driven through ASCOM.** The clock of such a mount could not be read (since 3.0), which passed for a mount that has none. A
run waited for its slews by that clock, so it ended at its first one with "Could not achieve initial focus", and it converts its targets by it. A goto from
the sky atlas worked. The clock counts now, as every other mount's does; a run sets it when it starts.

**A camera driven through ASCOM has its named gains, offsets and readout modes.** The lists of them read as empty, so a DSLR, whose gains are ISO speeds,
had none to choose, and neither had a camera with several readout modes. The Session tab shows a gain by its name once the camera is connected, an
Alpaca camera's too, where it stepped through numbers by ten; an offset with a name as well, and "None" for a camera that has no offset.

**A readout mode that an ASCOM or Alpaca camera does not have is refused.** It passed for done, so darks asked for in it were taken in the mode the camera
was in, and so did a mode's name in another case.

**A QHY Q-Focuser is found and connects.** TianWen's own driver for it took the firmware's date for a text, which it is not, so it never got past the
first answer of a real one. What came after was wrong as well: it never asked where the focuser stands, so no move would have ended. It now asks for the
position each time, takes a move for over when the focuser is there or has stood still for ten seconds, and says in the log when one stopped short. The
temperature is the external probe's, and without a probe there is none (#1761). **It is built from what other drivers of this focuser do and what was
measured on real ones, and has run against a stand-in only**, so watch the first moves on yours.

**A QHYCFW3 filter wheel on its own USB cable reaches every slot.** A turn to slot 11 or beyond was sent as two turns, and a wheel standing at one read as a
wheel that turns for ever, as did one that does not answer: that is an error now. The wheel showed one slot more than it has. It connects while it is
still finding its first slot after being switched on, and where it does not answer the refusal names the button inside its case, which chooses between
its own cable and a camera's. **If yours now shows one slot too few, please report it with its firmware's date**, which is in the name it is found under.

**A ZWO focuser's or filter wheel's lost answer is asked for again**, as a camera's is, where the first one counted as final.

**The session settings page shows its words whole.** Its longest descriptions ended in an ellipsis however wide the window was; now only a narrow
window cuts them, and the row says the whole of them on hover. The focus filter's value can be read at night (it stood at 1.8:1 on its fill, now at
5.8:1) and is named in words: Auto, Luminance or Scheduled. So can the description of the chosen row (2.9:1 before, 4.1:1 now). While a session runs
the cameras' setpoints and gains and the targets' exposures are locked with the rest of the page: their steppers took presses beside a banner that
says the settings are locked, and nothing of the run changed. A target's name and its time window stand level with the rest of their rows.

**A button as wide as its row has its words in the middle again**: Start Session, the answers of a question, the flats', polar alignment's and
planetary panel's own buttons, and the workbench's offer to read the unknown files. They had stood at the left edge since every text button got the engine's look.

**The live session's sentences are whole.** What the flats' source does, what a flat run is at, and what a polar alignment says, the reason it failed
among them, were each one line that ended in an ellipsis. They wrap now, and in a window too short for a panel's rows these scroll above its
buttons, where an alignment's error gauges ran on over Cancel and Done. Why a live view ended is whole on hover.

**A question is read whole before it is answered.** A session's prompt, the quit's question and a request for control had each sentence on one
line, so a window narrower than the longest cut it off: at 150 % that was one under 1950 px for a request for control, and what went was what
allowing it gives. They wrap on a card now. The equipment tab's refusal to switch profiles stands on the same card. In a small window it had run
over its own OK button, and a press beside it reached the devices' switches under it.

**Every word can be read, in every theme.** What was chosen on the planetary panel was written in the accent on a wash of it, at 2.3:1. Measured on what
each stands on, so were many more: the word for what a run is at (from 1.0:1), the atlas' time steps in the light theme, camera temperatures, guide
numbers and target names in it, whether the mount tracks or slews on the Equipment tab (1.6:1), the slot being assigned and the devices offered for it,
the names of the twilight zones on the planner's chart, and white words at night. All of them reach 4.5:1 by day now, and 3:1 in a control that takes no
press. The night, red on black, has 3.4:1 for its floor. The seconds left of an exposure stand beside its bar, where its fill had run under them; "Settled"
and "Aligned" are told by a filled light and an empty one, not by its colour alone; and an alignment's camera says why it cannot be changed while one runs.
The same holds for a control the pointer is on, which lights and used to lose its words by it: the marks that pin a target, the date and its arrows in the
window's bar, the night calendar, the home board's cards, the choices of the planetary panel. The FITS viewer's toolbar, sliders, file list and playback bar follow the theme too, where they
were grey and blue with white words in every one of them; a button that is on is the app's orange there now, not blue, and the panels over the picture let
less of it through.

**The sky atlas has the night's colours too.** At night its panels, lines, names and markers are orange and red, and the Milky Way, the sky, the
ground and an object's photo are drawn in orange alone. The stars and the planets keep their colours. That leaves a little over a quarter of the light the atlas
gave the eye. By day it is as it was, but for two things on the desktop: the halo of a pinned target and the cross of a pinned star have the orange of their
marker now, and in the light theme the mount's reticle and its words, the line and the time of a slew, and the scheduled targets are drawn in the dark theme's
amber, green and grey, since the light theme's were made for a white page and this sky is dark. In the browser a pinned target's name has its marker's orange too.
The FITS viewer's grid, objects and star marks follow at night; the photo under them does not, and a saved annotated picture has the day's marks in every theme.

**The planner's curves have colours for the night.** They went on in blue, purple and teal. At night they are amber, red, olive, orange, yellow and brown,
which are easier to tell apart than the day's six and cost under half their light. The selected one is drawn twice as wide as the others. The weather
band above them has no blue any more either (#2856). The Moon at the top of its curve shows its phase at night too: as an emoji in orange, a new Moon had
looked like a full one. On a very tall chart (a 4K screen at 100 %) no hour or name runs into it any more, by day either.

**A picture has black round it at night.** The FITS viewer and the camera's picture on the Live Session tab had the day's grey there, four fifths of the
light of a viewer with no picture open. Red, green and blue are red, olive and brown at night, on the toolbar's buttons (#2858) and in the histogram, which
was the brightest thing beside a dark picture. The marks of a polar alignment have colours for the night too. The picture itself keeps its colours, as the dials of
the white balance do.

**Every emoji can be read at night.** Twelve of those that the app draws could not, the icons of the sky map and of the session setup among them: but for a
few bright spots they were nearly black. By day an emoji has no dark line round it any more.

**A polar alignment can be seen under its grid,** by day and at night. The lines of right ascension stood so close at a pole that they covered the camera's
picture in blue, with a green bar of hours at its top and bottom. They are as far apart now as the lines of declination, at a pole as anywhere, and where they
are seconds of time apart their hours say the seconds: in a narrow picture lines beside each other had read the same. The names of the poles, the rings and the
centre of rotation no longer lie over each other or run out of the picture. A tick or a star on a button has no white line at its edge any more.

**At night what is chosen has an orange edge and orange words on a dark ground.** It was a patch of dark orange whose words were hard to read (2.9:1, now
6.8:1): the chosen one of a few, a button of the viewer that is on, the slot being filled on the Equipment tab, the planner's rating filter. The buttons that
show a value and change it, on the Equipment tab, the flats and the polar alignment, look as every other button does at night. The control the keyboard is on and
the field being typed in are ringed in amber there, so that they are not taken for what is chosen. Scroll bars and the sliders of the viewer's Tone
and Background popovers and wavelets spent blue at night and do not any more. The light and the dark theme are as they were, but for the scroll bars of the device list,
the planner's targets, the notifications, the viewer's file list and the menus, which were near black on a light page.

**High speed and Reduce background are switches,** in every theme, as every other setting that is on or off: the one on the planetary panel, the
other in the viewer's Background popover. Only the switch is pressed, not its row.

**A running session's view keeps its rows.** In a window under 885 units (with two telescopes) the right panel was painted over the second one's
readouts, and before a session over the capture buttons; the panel with the buttons keeps its width now and the other gives way. In a short window the
cooling chart gives way, where how far the exposure is had been pushed off. The focus curve is drawn at last: it had a place in each telescope's column
and no height there. Names in the log and on the timeline end in an ellipsis and are whole on hover, where they were cut after so many letters or ran
over each other; the timeline's first and last hour are whole, and its needle no longer runs through the time under it. Before a session the
timeline's twilights say on hover which they are and when, where only their shade told them apart. At night the cooling chart and the temperatures
spend no blue. A focus run whose fit fails no longer leaves its samples standing as a run in progress. On the Equipment tab a device's name that its
column cuts is whole on hover, among the found devices and in the profile's slots; nothing told the rest of it.

**The planner's chart can be read on a full night.** The names at the tops of the curves lay over each other, over the degree scale and past the
window's edge, handoffs a quarter of an hour apart hid each other's hours, and the hours that had passed took their words with them into the shade.
Each word has a place and a ground of its own now, over the shade. The row under the chart names a target whole where there is room, says how many
more there are, and stands beside a line in each one's colour; it had cut names after eleven letters and left targets out without a word. A target's
shaded window ends at its curve, where it had stood up to a quarter of an hour beside it, the forecast's first hour no longer lies over the names of
its rows, and in a short or narrow window the scales name every second step. In the list a pinned target's name can be read on its green (3.6:1 in the
light theme before) and in the details the warning of a short window on the light strip. A name that is cut is whole on hover in both, where a long one
had run on under the button. The terminal's exposure log ends a name it cuts in an ellipsis.

What breaks: `LightGradeVerdict` and `LightGradeReference` have new optional members, so a program built against an older TianWen.Lib
that constructs them has to be built again, and so does one that constructs a `SessionConfiguration`, for the same reason. `Fft2D.ForwardOnEveryCore`
and `Fft2D.InverseOnEveryCore` take a `Memory<Complex>` where they took an array: source that passes an array still compiles, a built program has to be
built again. `BitVectorExtensions` is gone; nothing used it any more. So are `ObservationScheduler.ResolveGain` and `ResolveOffset`, which only tests used.
A read that a connected ASCOM device does not answer throws an `IOException` where it returned a value, so a program that asks a driver in a loop of its
own has to expect that; `ReadStatusAsync` on a driver asks up to three times. `IGuider.StartGuidingLoopAsync` takes, before its cancellation token, what it
asks while it waits: a call that passes the token by position has to name it.

**A device that drops out during a run is opened again.** A cable that a slew pulls at, a hub without power or a server that is started again can take a
device away for a minute. TianWen never opened it again, though its log said "Reconnect succeeded": a mount or a camera that had long been back was waited for
until the run ended after five minutes, and a filter wheel or a camera that was about to take a light ended it at once. A run now opens a device again once its
connection is really gone, not after one lost answer: at once, and then every ten seconds, for up to five minutes. What the device forgot is put back: a
camera's gain, offset, readout mode and cooling, and a wheel's filter. With it:
- a mount that is back and does not point where it did was started again, and does not know where it points. A goto from there could drive the telescope into
  its pier, so it is stopped and not parked, and the run ends and says so;
- a focuser that is back and counts from somewhere else is not told to go on with its move;
- a run that could not stop or park its mount as it ended says so, however it ended: only the log did, and the night read as complete;
- a run that is cancelled while the mount slews ends the goto before it stops and parks the mount. An OnStep takes neither while it moves, so it went on to its
  target and tracked on from there;
- a park command that gets lost is given once more, and an OnStep has four minutes to get to its park, where one that slews slowly read as failed after one;
- a wheel or a camera that is away holds up its own telescope only;
- an ASCOM driver whose program was closed or crashed is started again;
- Connect does the same for a device that dropped out while no run holds it.

A QHY camera and a Canon do not say that they are gone, so a run still ends after five minutes without them. **This has run against stand-ins only, not with
real cables pulled**, so a report from a night with a loose one is welcome.

**A mount that does not answer is not taken for one that stands still, two more times.** An LX200 or an OnStep that did not say whether it slews counted as arrived, and
a SkyWatcher that did not say where its axes stand counted as standing where it was last seen (#810). And closing a serial port wakes whoever waits for it,
which was left waiting for good (#2322).

**PHD2 that is closed, hangs or is started again.** TianWen went by the network connection, which goes on saying that it is connected after PHD2 was
closed, and no request to PHD2 had a time limit: while PHD2 hung, a run stood still, with the mount tracking on and the end of the run, its parking,
warm-up and covers, never reached. A PHD2 that was closed, or leaves a request unanswered for 30 s, now counts as gone, and one that falls silent is asked.
When it is back its camera and its mount are connected again, without which it does not guide. Starting to guide while PHD2 took exposures without guiding
(its Loop button) stood still for good, too. Clearing PHD2's calibration over the N.I.N.A.-compatible API failed every time.

**A calibration that fails in PHD2 is told, and tried again.** PHD2 says it once, goes on taking exposures and refuses to guide until it was stopped: TianWen
waited for it for close to three hours, and both further tries were refused. A star that PHD2 lost for good while it calibrated was waited for as long, and
passed for one that guides. Such a start ends now, after five minutes where PHD2 has no word for it, the next one is made, and a run that cannot begin
without its guider names PHD2's reason. The mount's limits are kept while the guider starts, and a mount that stops at one ends the run, where it went on to
the next target with the tracking switched on again. A PHD2 that does not know its pixel scale is told of with what to enter in it.

**The mount stands still while a run waits.** In the wait for dark, in a gap between two targets and while a target rises, the mount tracked on, for hours in a
long gap, and its limits were not checked: it could come to the pier. At best the run ended at the next target, for a limit passed long before. The mount rests
now and tracks again for the next target. One that cannot be stopped is watched, and ends the run as it comes to its limit.

**Mount limits stop what goes past them, and nothing else.** With the limits switched on, a run with a mount of the LX200 family ended at its first goto, a goto
from the east to the west or a meridian flip could end one on other mounts, and so did a mount that merely stood past its limit as the run began, parked or stopped
there earlier. A goto that did go past the limit was not stopped by it. Now a goto is judged where it lands, or on its way where the mount tells the angle of its
axis, and is ended where it goes past; a mount at rest is reported and left alone; and a stop command that gets lost is sent again. A run does not send its mount
out again once a limit has stopped it, whatever it was waiting for just then.

**An LX200 or an OnStep on its cable or its Wi-Fi takes the command after the guiding.** The built-in guider stopped in the middle of a correction and
left the mount carrying it out, and neither takes a goto or a stop of its tracking meanwhile, nor an OnStep a park. A change of target that fell into a
correction lost the target, and an OnStep tracked on after a run that ended in one. The stop now waits for the correction to end, two or three seconds at most.

**The last word counts for an LX200 and an OnStep.** A goto, a move and the way home take several commands, and a stop or a park that came while they were going out was overtaken by
the rest of them: the mount set off behind it. An abort came too early for a goto that was just being sent, and then it was not even passed on, nor was it for a move whose button
was held. Now nothing sets out behind what ended it, and an abort is always sent. With it:
- a sync that came in the middle of a goto no longer sends the mount to where the sync said that it was;
- a second goto that comes while the first is being sent is refused. The mount got both, and an OnStep halts then and goes nowhere;
- tracking that is turned off again at once stays off;
- a park, or the way home, that is aborted says so at once. An OnStep's was waited for, for four minutes.

**A stop is carried out though the app that asked for it is gone by then**, with every mount. Over Alpaca and N.I.N.A.'s API it was given up on with its request: an app that hung up too
early had one axis stopped and the other slew on, or nothing stopped at all.

**A run outlasts a guider that is gone for a while.** A PHD2 that was closed when a run was about to slew, dither, refocus, flip, or pause for cloud ended the
night with "Unexpected error". The run waits up to five minutes for it now, connects it as soon as it is back and guides on; where it stays away
the run ends and says so. A mount that stops answering on its way to where the run focuses, to where the guider calibrates, or over the meridian
is waited for as it is before a target.

**A focuser that never arrives no longer holds a run.** One that is stuck, or whose driver goes on saying that it moves, was waited for without an end by an
autofocus, a filter change and a move by hand. Once it has stood in one place for five minutes it is halted, and the move has failed: an autofocus is
given up and the run goes on.

**A run no longer images beside its target after a look for a tree.** A new target with too few stars is looked at again about half a field higher, which tells
a tree from cloud. Where the goto back got lost, the run went on from up there for as long as the target was due. The goto is sent again now, and where that
does not help the target is pointed and centred anew. A camera that failed as the scout looked again, once the tree had been waited out, ended the run.

**A mount that refuses to point at the zenith no longer costs the sky flats.** They are taken where the telescope stands, as they are where it does not get
there. Such a refusal ended flats asked for by hand with "Unexpected error", and a run went on without its flats. Flats asked for by hand while the mount is
parked and a run may not unpark it say so now; they blamed a device that would not connect.

**Flats started by hand say what is missing.** Where the twilight was over, the mount cannot slew, or no panel was switched on, they took nothing and
ended as "Flats complete". Such a run has failed now, and says why and what to do: "It is too late for evening sky flats. They are taken until the Sun is 14°
below the horizon, and it is 20° below the horizon now." Where only some filters got theirs, the others are named, and `tianwen flats` answers with exit code 2.

**A SkyWatcher that misses a command is told again.** On a loose cable or a weak Wi-Fi a command gets lost now and then. TianWen wrote that in its log and went on
as though the mount had heard it: one that was told to stop, at its limit too, went on turning, a move at 8x ran at half the speed of the stars, and a mount
that had not said how many steps it turns came up connected and then neither slewed nor tracked. A command is given up to three times now, and if the mount
takes none of them you are told that it did not. With it:
- a sync of a mount that tracks stops it for a moment first. Sky-Watcher's own document says that a mount takes a sync only while it stands, and TianWen
  counted it as done without looking;
- a slew that the mount did not take is said to have failed, and is over. TianWen took it for finished, with the mount where it had been, or sent it after all the
  next time it asked where the mount is;
- a guide pulse is as long as it was asked for, also where the answer to its start gets lost;
- an eastward guide pulse at a guide rate of 1.0x holds RA all but still, as it is meant to. Where a mount's clock is fast for its gearing, RA turned on at some
  other speed;
- an answer that comes late, over a slow line, is no longer taken for the answer to the next question;
- a mount that lost its power is noticed the next time it is asked, where it could take a minute after a guide pulse;
- a camera on the mount's shutter port has its shutter closed when the exposure is cancelled.

**Letting go of a direction button no longer stops a SkyWatcher's tracking.** It did so every time: both axes are told to stop then, and RA, which only
tracked, stood still from there on. A SkyWatcher gives the same answer when it tracks as when a button turns it in RA, and TianWen mixed the two up elsewhere as well. A button
held while a safety limit parked the mount set it tracking again as it was let go of, out of its park. On a mount that did not track, so did one whose speed was changed while
it was held. And a mount that lost its power while one was held tracked by itself after the next sync.

**The last word counts for a SkyWatcher.** What it is told takes several commands, and a stop that came while they were going out was overtaken by the rest of them. After a
quick tap on a button, given by an app over Alpaca or N.I.N.A.'s API, the mount ran on with nobody holding it. It tracked on though tracking had been turned off again at once, or
though a sync had been aborted. Now it ends up as if it had been told one thing after the other, however quickly they follow. With it:
- a direction button ends a slew: both axes stop, and the mount tracks from where the button is let go of. The mount took the axis back under the button, and went on to its target;
- a direction button ends a park and going home in the same way, and the mount stands where the button is let go of. The axis without a button slewed on. Turning tracking on ends these
  two as well, and unparking ends a park that is on its way;
- a guide pulse no longer ends what is given while it runs, such as tracking or a button in Dec;
- a stop is carried out to its end. Where the app that asked for it was gone by then, RA could stand and Dec slew on;
- what an app asks for and gives up on before the mount was told any of it leaves the mount as it was;
- after a slew the mount tracks, also where the app that watched it is gone at that very moment. It could stand still at its target;
- a mount that goes home is said to slew until it is there, and is no longer said to be there where it has lost its power on the way;
- a park or a way home that fails stops both axes, as a slew does that fails. One of them could go home alone, also where the mount was said to have been stopped at a safety limit;
- a sync no longer fails, or leaves the mount standing, where a guide pulse sets out at the same moment;
- an axis stops at the end of a guide pulse, or as its button is let go of, also where something that was asked for meanwhile has failed, such as a slew or a park. It could go on
  turning;
- a guide pulse is refused while the mount slews. One in Dec stopped the axis on its way, and after a few of them the mount said that it was there, far from its target. So it did
  where a slew was given during a guide pulse of more than three seconds;
- a guide pulse does nothing to an axis while a direction button is held. It ended what the button did.

**This has run against a simulated mount only**, so a report from a real one is welcome.

**A SkyWatcher is parked when it is there.** TianWen said "parked" as the mount set out, up to a minute early, which is too early for a roof that closes on that
word. A run let go of the mount then, and the next evening it was asked about as a mount that had lost its power, or the run ended at that question with nobody
there. A mount that tracks on by itself after a slew turned away from its park position all day. It says so once it stands there now, as ASCOM asks, and slews
until then. A polar alignment that ends with a park keeps the mount until it is parked, and a park that somebody stops is told as stopped after ten seconds, where
it was waited for five minutes. A run that ends with its mount standing short of its park has failed now, and says to check where it stands. And a stop that
another program gives a SkyWatcher ends its way home too, where the mount was sent on.

**PHD2 guides with the profile chosen in the Equipment tab.** It guided with whichever one stood in PHD2, since TianWen compared the chosen name with itself.
A chosen profile that PHD2 does not have ends the start of a run, which says so. A profile with `#`, `?` or `%` in its name has to be chosen once more: its
name was cut or changed in the guider's address.

**An external plate solver gets the photo's name as one word, whatever is in it.** ASTAP and `solve-field`, also in WSL and in Cygwin, are given their
arguments one by one and no shell reads them. Their numbers have a decimal point on every computer, also where Windows writes a comma. For who extends
`ExternalProcessPlateSolverBase`: its three `Format...` methods and `StartRedirectedProcess` take and return a list of words instead of one text.

**A search for devices passes over an answer it cannot read.** WiFi cameras, OnStep and SkyWatcher mounts and Alpaca devices are looked for by asking the network, where anything
may answer: a packet that is cut short, or is no answer, no longer ends the search. It goes on to ask 64 devices at most.

**The Linux x64 downloads start on Ubuntu 24.04 again.** Those of 10.1 were built on 26.04 and asked for its newer system library. They are built on 24.04
now, as those for arm64 are, and run there and on anything newer. In the Linux and macOS downloads every program is marked as executable, so none needs a
`chmod` first; without the mark on `tianwen-server` the GUI and the command line could not start it, in the Mac's disk image either.

**A node that answers late is waited for.** On a busy computer the node of the last version could take longer than two
seconds to answer the app after an update, and the app then went on with it as if it had started a new one. It is waited for
now, and replaced as it should be, and the new node waits until the old one has let go. One that never answers is named as that.

**A command says its last lines.** What a long command of `tianwen` reports could come out of order, and its last lines, the
reason of a failure among them, could be missing.

**A stack says which TianWen made it.** `SWCREATE` in the header of a stack, of its maps and of a calibration master names the version and the commit after the
writer, and so do a stack's manifest and a dataset session's record (#3017). For who extends the library: `IntegrationFitsWriter.SoftwareCreator`,
`MasterFrameBuilder.SoftwareCreator` and `SourceDetectionWriter.SoftwareCreator` are properties now and no constants.

**New Chinese text no longer holds the window** (#3018). In the window, characters that were not drawn before
are made in the background and fill in over a few frames; in the web page, characters typed into a text field fill in
over several frames, which for Chinese is one character a frame, so a long name takes a few seconds (#3034 made each
frame cheaper). Neither pauses for long. Chinese lines wrap
between their characters, also in the Notifications list, where a long Chinese message now shows all of it. An input
method types in the text field that has the focus.

## 11.0

**The packages move under the `SharpAstro.` prefix** (SharpAstro/.github#20): `TianWen.Lib` is now
`SharpAstro.TianWen` and `TianWen.Devices.Native` is now `SharpAstro.TianWen.Devices.Native`. Only the package ids
change; the code is 10.1's, and the assemblies and namespaces keep their names, so a consumer edits its package
references and nothing else. It is a major release because a graph holding an old id beside a package that depends
on the new one restores the same assembly twice (CS0433). The old ids are deprecated on nuget.org.

SharpAstro.TianWen.Devices.Native now packs a README of its own, about the five vendors' drivers, instead of the
repo README, which never mentioned it.

**A light in a `.fits.gz` file is found by the archive scan.** The scan reads each file's header alone, and FITS.Lib 7.0's
header-only read could not pass over a gzipped file's pixels: the scan took the error for a bad file and left every `.fits.gz`
light out without a word. TianWen takes SharpAstro.FITS 7.1, which reads past them (FITS.Lib#15), and `tianwen image info`
no longer allocates a gzipped file's pixel array to show its headers (the pixels are still inflated and discarded, so a
scan costs a full decode of each `.fits.gz` light: measured on a 6248 x 4176 16-bit light, a header-only read takes 176 ms
gzipped against a fraction of a millisecond plain, over a thousand times as long, least of 5 readings). The scan leaves a
master's map sidecars (rejection, coverage, bad pixel, saturation, standard error) out by name before the read, so a
retained master's `.fits.gz` maps are not inflated on every scan.

**An image of 2 GB or more in one channel is opened and saved.** FITS.Lib counted the bytes of a channel in an `int`: one of
2 GB or more (a 30,000 x 40,000 float image is 4.8 GB) was read only in part, the rest left zero, and written short. TianWen
takes SharpAstro.FITS 7.3, which reads and writes such a channel whole, in pieces of 1 GB (FITS.Lib#17, FITS.Lib#19), and
writes a FITS file to a stream that cannot read, which threw before.

**One staged strategy** (#2735): `Float16StagedStrategy` and `FootprintStagedStrategy` repeated the same staging,
cache and integration code; both are now `StagedStrategy.Float16` and `StagedStrategy.Footprint`. The two old public
classes stay as `[Obsolete]` forwarders with their old constructors, so a consumer still compiles; they will go in
the next major release.

**VNG treats a frame in ADU as it treats the same frame on [0, 1]** (#2785). It averages every direction in which red or
blue differ by less than a hundredth of full scale, so that noise does not pick the direction; on a frame in ADU, which is what a
stack demosaics, that hundredth was a hundredth of one ADU, and red and blue came out 19 percent noisier. A stack with
`--stack-debayer VNG` is less noisy now, and star measuring (VNG by default) moves slightly, so a workbench project runs its
stack and grade steps again. The viewer and the files it saves are unchanged.

**A shift with fewer dark edges beside sharp stars, on request** (#2444): `--warp-interpolation Lanczos3Rooted` moves each frame on the
square root of its brightness above the sky. In a stack of 45 frames of M83 by VNG, the stars with a pixel clearly darker than the sky
beside them fall from 54 to 18 percent in green and from 86 to 34 in blue. Away from stars each frame is moved as today, to the bit. The
default is unchanged.

**MHC held, a demosaic without the checkerboard round stars** (#2787): the viewer's debayer menu and `--stack-debayer` offer `MHCHeld`
beside MHC. It keeps each filled-in value between its neighbours of the same colour, so a small bright star no longer wears MHC's ring
of dark pixels. The light of the stars above 200 sigma on a real IMX533 frame is kept within 3 percent as an average over their places
on the mosaic (a synthetic 1.7 px star's mean has green 6 percent high); one small star on one still takes a colour cast that depends
on its place. A stack takes it where the strategy debayers whole frames; the tile-pipelined strategy debayers strips
(`DebayerRegionIntoAsync`), which supports AHD only, and refuses MHC, MHCHeld and VNG. Nothing uses it unless it is chosen.

**Drawn training stars carry the rays their optics make** (#1241, #2761): `dataset degrade --spikes-as-measured` puts a nine-blade lens's 18
soft fans, an eight-blade lens's 8 or a spider's 4 thin spikes on every burnt-out star wide enough, as read on 123 real masters, and
none on a refractor whose file names no telescope. `--optics` takes a lens's blades (`lens8`). Exports without it are unchanged.

**Training data is checked before anything trains on it** (#2813): `tianwen dataset check-training` reads a star remover's finished tiles and
holds what they ask the model to take against the data of a model known to be good. It says in plain words what is wrong and ends with 1 when
they must not be trained on. `dataset degrade` now ends with 2 when any session failed, where it ended with 0 as long as one had not, and
leaves its command in the export.

**A training store may drizzle shallower sessions** (#1996): `dataset build --drizzle-min-frames` sets the fewest subs a colour
session with a matched dark is Bayer-drizzled from, 60 by default as before. Under it a session is demosaiced, which takes light from a
star and tints it (#2787). A store baked without the option keeps its sessions' keys. `dataset repair-plates
--core-min-peak 30` then finds a galaxy's core on the drizzled masters, whose noise stands higher (#2796).

**Five commands for an image as a file**, all under `tianwen image`. `info` prints a FITS file's headers (#513). `histogram` shows how the
pixel values are spread, as text or as a PNG (#514). `debayer` turns a raw colour frame into a colour image (#510). `resize` makes an image
smaller, by averaging, or larger, and writes its plate solution to match; it is a workbench step too (#2281). `convert` writes it as FITS,
TIFF, PNG or JPEG with its pixel values unchanged (#515).

**Five more, each a workbench step too.** `image rotate` turns an image by any angle, mirrors it, or turns it so north is up, and its
plate solution goes with it, distortion included (#2280). A mirror and a quarter turn keep every pixel as it was; another angle is
resampled once. `image saturate` makes the colours stronger or weaker and leaves the sky and the star cores alone, as the viewer's Tone
popover does; `image compress-highlights` brings a bright core down so its detail shows; `image reduce-background` darkens the sky
(#2282). `image mix` puts two images together: average, add, subtract, multiply, screen or unscreen, all of it or a part (#2283). Each
writes on its input's scale.

**A PNG, a JPEG or an 8 or 16-bit TIFF saved as FITS keeps its picture.** The reader puts their values on 0 to 1, and the FITS writer then
stored them as the integers their bit depth named, so nearly every pixel came out 0. They are written as floats now.

**A command's default output for `x.fits.gz` or `x.fit.fz` is named after `x`**: `x_sharpened.fits`, where it was `x.fits_sharpened.fits`.

**Cancelling a planetary stack stops the fits inside stacking and de-rotation.** The fit of the planet's limb, tens of seconds on a large
disk, did not look at the cancellation, so a cancelled stack went on until the fit was done. The final sharpening's own fit still runs to
the end (#1368).

**A session no longer loses a finished frame when it is held up.** After a long settle or a guider recovery, an exposure could have ended
before the session looked for it, and the next one started over it. The finished frame is fetched first now, and a meridian flip that
comes before the fetch saves it too, waiting up to 30 s for a camera that is still reading out (#2706).

**The FITS viewer's star overlay (`S`) shows every star of the frame, and the catalogue's** (#2206). It drew only the stars a frame is
measured by, a few of a rich field's. Now a red ring marks each star found, and on a solved frame green ticks mark each star the
Tycho-2 catalogue has there, as nova.astrometry.net does; a star that is both has both. A legend says which mark is which and how many
there are, or that the frame has no plate solution. A click on either mark shows what is known of the star. HFD, FWHM and the grade are
measured as before.

**`image flatten` and `image sharpen` keep their input's scale.** A master in ADU (an older one, another program's, a 16-bit file) came
back on a 0 to 1 scale, `flatten`'s `--save-gradient` background too, and nothing said so. They are in ADU now, as `deblur`, `denoise` and
`remove-stars` write theirs, and a workbench's gradient and enhance steps run again once. A stretched result (`sharpen --dual-stretch`,
`--stretch-mode`) is a picture's and stays on 0 to 1. The node's enhance endpoint and a deblurred master with a lifted star keep their input's scale too. A master `tianwen stack` writes is on 0 to 1 already and does not change (#2202, #2804).

**A cooling setpoint a camera cannot take is refused, not dropped** (#426). A native camera (ZWO, QHY, ToupTek and the others)
ignored a setpoint outside its range without a word, cut fractions off (-9.9 became -9) and never looked at the vendor SDK's answer.
- `SetSetCCDTemperatureAsync` throws now, with the range in the message, and rounds to the nearest degree. `ICameraDriver.SetpointRangeC` says
  what a camera takes; null where it does not say, as with ASCOM and Alpaca.
- Alpaca clients get ASCOM's `InvalidValue`. The ninaAPI's `camera/cool` and the node's cool job are refused before the cooler is switched on.
- The cooling ramp keeps to the range, so a warm-up on a night hotter than the camera's warmest setpoint ends there. A setpoint the camera
  fails to take is logged and asked again at the next setpoint step; three refusals in a row let that camera go, with one giving-up warning that names the camera and the last error (each refusal before it has a warning of its own); the others go on and the ramp answers false.

## 10.1

Additive, so a minor. It gathers what landed on `main` since 10.0 into a release, mainly so the
ARM64 Linux build a Raspberry Pi runs is current. No change since 10.0 was made as a breaking one.
Four defaults changed, and all change what the same input produces:

- **`tianwen stack` leaves out lights graded cloud or twilight by default** (`--reject-cloud` is on),
  judging cloud only in a group of at least ten graded lights. A light that is only suspected
  (`MAYBE_CLOUD_`) is left out unless `--include-maybe-cloud`.
- **A run unparks a parked mount at its first move** (`SessionConfiguration.UnparkMount`, on by
  default), never during the wait for dark. A goto or Home on its own still never unparks.
- **`image remove-stars` protects cores by default** (`--no-protect-cores` turns it off; `--protect-cores` is
  still accepted). No core is taken at the frame's edge or on a star, a clipped one with a wide flat top
  included (#2360), and the colour composition's
  star splits protect them too (#2199). On a plate-solved master the catalogued stars inside a core stay
  removed (#2242; `--core-catalogue none` puts them back with the core), and `image protect-cores` is the step
  on its own.
- **`image remove-stars --model` fills the digs by default** (`--no-fill-digs` turns it off): the holes TianWen's
  own models dig under the stars they take are filled to the sky around them (`DigFill`, #2204). RC-Astro's
  plate is never touched. `image fill-digs` is the step on its own. The fill fades out where the sky around a
  star cannot be trusted, inside bright, structured nebula, where it drew flat patches (#2243), and where the
  removed stars' pixels as a whole stand far from that sky: it no longer cuts square holes into a nebula knot
  under crowded stars, nor lifts a dark globule that the input shows too (#2252).

What it is for, by subject:

- **Guiding without a session (#1915).** The Guider tab loops the guide camera, lets a star be picked
  on the looped frame, calibrates and guides on it as a run the node owns, and takes the guide
  camera's dark library. A failed calibration names its cause and every step's displacement (#2050).
- **A mount that lost power is not trusted.** A Skywatcher mount comes up POSITION LOST and can be
  synced from its last known position; a restore after a power loss stands only once a plate solve
  has synced the mount. The node stops every mount's axes and tracking when the OS is about to
  suspend, and keeps the computer awake while it holds hardware. Home goes back to the power-on
  position.
- **Cooling.** The ramp has a ceiling on its rate in C per minute, cooling and warming, and a camera
  with no heat sink is warmed to the settled sensor reading its cool-down started from.
- **A frame's grade sees cloud and twilight.** The viewer's Grade section names why a frame is
  rejected (cloud, streaky, defocused, obstruction), in its file name, and each rig's clear nights
  are kept so every verdict reads against them.
- **A device is matched on the evidence (#1090).** A serial device on a serial-numbered cable is the
  same device in any socket, and a profile follows the cable.
- **Stacking.** A master carries a saturation sidecar counting the subs clipped at the ADC ceiling,
  which tells SPCC's clip gate which stars were saturated (#1991).
- **Planner and atlas.** Back and Forward over the tabs; the selected target's verified picture in
  the details strip; the atlas info box draws the night curve with the planner's usable part shaded
  (#2059). The accent is the logo's orange, and a warning or error carries a mark beside its colour
  (#2025).
- **Embedded data by group (#2155, #2161).** A trimmed consumer of `TianWen.Lib` switches a group of
  embedded files off (`TianWen.Lib.EmbeddedData.Sky`, `.Stars`, `.Imaging`, `.FakeDevices`) and its
  host supplies them through `DataFiles.Source` (`IDataFileSource`). The web planner serves the sky's
  catalogues as plain files beside the app. Desktop hosts read the embedded files as before.
- **Plate solving a frame that states no scale (#2249).** Told only where a frame points, the built-in
  solver reads the scale off the stars and solves; before, it refused such a frame and only an
  external solver could take it. A frame holding few catalogue stars (66 on the one tried) still
  gets no answer, nor does a wide-lens frame, 18 degrees and more across (#2268).

## 10.0

Breaking, so a major. The hardware moves into the server (#751, P9 #938 of
`docs/plans/hardware-in-the-server.md`): the rig is run by `tianwen-server`, a node, and the GUI,
the TUI and the CLI are its clients. What that breaks:

- **Closing a window no longer stops the rig.** A run, a cooler and a connected mount belong to the
  node, which keeps them when the last window closes; quitting asks first only when it is the last
  client attached, and stopping the rig is its own order (`RigShutdown`).
- **Every host needs `tianwen-server` beside it.** `tianwen-gui` and `tianwen` start the machine's
  node from their own folder; every release archive carries it there, and a checkout's build puts it
  there too (`src/ExeBeside.targets`). A host copied out on its own cannot drive hardware.
- **A node a client starts stays off the LAN until it is shared.** Over TCP, seeing is free and a
  command needs control granted by the rig's owner; local-only (`TIANWEN_LOCAL_ONLY=1`,
  `--local-only`) binds nothing but loopback and the node's socket.
- **Profiles are edited through the node**, which writes them through one writer and refuses a write
  made against a stale revision; changing a profile is open only on the node's own socket.
- **The `TianWen.Lib` API moved with it**: `WarmAndDisconnectAsync` is a Lib extension on the device
  hub (`DeviceHubCameraSafetyExtensions`), and the job and node wire DTOs live in
  `TianWen.Hosting.Contracts`.

**Stop the rig before extracting a release over the folder a node runs from**: Windows locks a
running `tianwen-server`'s executable, so the extract fails part way. Extracting into a new folder
works as well; the client and node versions are compared on connect, and an idle, unattended node of
another build is replaced.

Every planetary CLI verb moves under one `planetary` group command:
`tianwen planetary stack`, not `tianwen planetary-stack` (#1276). The 39 dashed top-level
`planetary-*` names are gone, with no alias and no shim. A multi-word verb keeps its dash
INSIDE the group (`planetary render-truth`, `planetary spectral-ratio`, `planetary limb-sectors`,
`planetary finest-band`, `planetary lucky-frames`, `planetary derotate-run`), the same rule the
`image`, `dataset`, `node` and `profile` groups already followed; now one naming rule holds
everywhere, a space between group and verb, a dash only within a name. A script or alias that
invoked a dashed `planetary-*` verb needs the space in its place.

`--ai-backend n2n` is now `--ai-backend tianwen`, also with no alias (#844): the backend picks
TianWen's own model for every role that has one, which since the deblur (`--deconv-kernel`) is
more than the N2N denoiser. `n2n` is refused with a message naming the new value, on the CLI and
on the hosted enhance endpoint alike.

## 9.0

Breaking, so a major. The ZWO and QHYCCD drivers move to a package of their own, the geometry types
in `TianWen.Lib`'s public API are its own now, the dependency floor moves two majors, a filter name
the library does not recognise stops comparing equal to `Filter.Unknown`, and the hourly forecast
record carries the seeing estimate's four inputs. Several further changes alter what a dataset bake
produces from the same archive, which no signature announces.

**A consumer that drives ZWO or QHYCCD hardware now needs a second reference**, `TianWen.Devices.Native`
beside `TianWen.Lib`. Nothing else changes: the namespaces and the `AddZWO()` / `AddQHY()` calls are
exactly as they were, so it is a reference to add and no source to edit. A consumer that does not drive
that hardware needs nothing and stops paying for it, which is the whole point of the split.

**`System.Drawing.Rectangle` and `Point` are gone from the public API**, replaced by
`TianWen.Lib.Geometry.PixelRect` and `PixelPoint` in 24 public signatures, among them `Image.Crop`,
`Image.LargestCoveredRectangle`, `Image.SettledCoverageRectangle`, `Image.DebayerRegionIntoAsync` and
`CoverageEdgeWalk.Trim` / `Measure`. The assembly was never the GDI+ one, but the name carried a
drawing and Windows association the imaging and device layers do not want, and `Devices` had already
kept it out with its own `RoiRect`. `Right` and `Bottom` stay EXCLUSIVE, as the replaced type defines
them; the one inclusive convention is the FITS section cards, converted in `FitsSection` and nowhere
else. A caller swaps the type and changes nothing else.

**The dependency floor moves**: DIR.Lib 9.3 to 10.0 and FITS.Lib 5.0 to 6.0, both majors (FITS.Lib's
`PartialFitsReader.ReadRegion` takes four edges instead of a drawing rectangle, which is what let the
namespace go), with TianWen.DAL 2.1, QHYCCD.SDK 1.1 and ZWOptical.SDK 4.3. The DIR.Lib move landed on
`main` after 8.2's entry was written and so was published under 8.2 packages; Console.Lib 5.0,
SdlVulkan.Renderer 7.43 and WebGl.Renderer 1.33 moved with it. Within 9.0 the toolkit then moved
again, additively, to DIR.Lib 10.2 (popover triggers and groups, tab item presses, layout scroll
containers, and a router that no longer blurs a field the same press's handler focused), with
Console.Lib 5.1, SdlVulkan.Renderer 7.44 and WebGl.Renderer 1.35 rebuilt against it. Console.Lib
then moved to 5.2, additively: without colour (`NO_COLOR`) a list's selected row is reverse video, where
it used to look like every other row. SdlVulkan.Renderer then moved to 7.45, a correctness fix rather
than a feature: an atlas flush obeys the transfer queue's `minImageTransferGranularity` when it copies,
a queue may require image copies aligned to a granule, violating it is undefined behaviour rather than a
validation nicety, and the path it sits on is the glyph and texture atlas upload every frame of both
Vulkan hosts goes through. The pin read `7.44.*` and so could not float across the minor, which nothing
local would have shown: `UseLocalSiblings` self-enables when the sibling clone is present, so the pin is
exercised only by CI and by a release.

**`Filter.FromName` keeps a name it does not recognise.** It returned `Filter.Unknown` and dropped the
text, and an unknown filter's identity IS that text, so every such filter built from a name (the
implicit string conversion, a manual filter wheel) was identical to no filter at all: the info panel
showed "Filter: Unknown" over every L-eNhance and LPS-D3 frame, and a manual wheel stored the literal
`Unknown` in its URI and lost the filter it was created for. Only the FITS reader put the text back,
by hand. It now returns an unknown filter carrying the text as `RawName`, which is also its
`IdentityKey`. A test of `filter == Filter.Unknown` no longer
catches it: ask `filter.IsUnknown`. A blank or whitespace name still returns `Filter.Unknown` itself.

**`HourlyWeatherForecast` gained four fields, so its constructor changed.** The seeing estimate reads
the wind at 250, 500 and 850 hPa (#305, published under 8.2 after its entry was written) and records
the boundary-layer "mixing height" beside them; all four are trailing optional parameters of the public
positional record, NaN where a provider has none. A caller that names or omits them compiles
unchanged, but one compiled against 8.2 binds a constructor that no longer exists, and the record's
positional deconstruction takes four more out-parameters. A forecast cache written before them reads
them back as NaN, not zero: the primary constructor is now `[JsonConstructor]`, since zero jet wind is
the best seeing class there is.

**A flat whose headers cannot prove the optical train is used only within 14 days of the lights.**
`CalibrationResolver` read a missing `TELESCOP` or `FOCALLEN` as a wildcard, and SharpCap writes
neither on a flat, so a flat from one train could be chosen for lights shot through another on the
same camera. Flats now rank by filter first in three levels (same filter, one side unstated, both
stated and different), then a train the cards prove ahead of one only the date admits, then the old
score or the distance in days; `calibration-coverage.tsv` gains a `flat_train_proof` column saying
which. The window is the archive's own distances: a session's own flats sit 0.03 to 1.97 days from
its lights, a SharpCap campaign's shared set up to 8.9, and the nearest set from another train 17.5.
On the reference archive 19 of 95 sessions changed flat, all of the SharpCap era, and one now has
none.

**An unnormalised drizzle shifts every frame's sky onto the session's.** The dataset bake integrates
with normalisation off so its masters stay on the subs' linear scale, and drizzle's uneven weights
over the four Bayer phases turned sky drift into a fixed 2x2 level pattern: a median 0.28 sigma over
the 2026-09-16 bake's 57 drizzled masters, 8.9 at worst. `IntegrationOptions.DrizzleSkyReference`
(opt-in, ignored when normalising) moves each frame's per-colour sky onto one reference without
touching its scale, and `SessionRegistrar` hands the median sky of the session's subs to the master
and both halves. On Statue of Liberty the worst term went from 8.88 sigma to 0.06 and blue's
background sigma from 7.1e-4 to 1.8e-4, with the sky level within 7 percent of before. A drizzled
master baked earlier keeps the pattern until it is re-baked.

**A hot-pixel mask is measured per Bayer position, and a degenerate one is refused.** A CFA dark is
one channel holding four interleaved populations that need not share a level, and `BadPixelDetection`
sampled it at stride 8: an EVEN stride lands on (even, even) everywhere, so the noise scale came from
one photosite colour and was applied to the other three. On the eta Carinae ASI294MC dark the four
colours sit at R 540, G 520, G 520, B 621 ADU, because a non-neutral in-camera white balance was left
on and a ZWO applies it as a digital gain that scales the pedestal too. The sample was the red plane,
its MAD collapsed to the 4.0 ADU fallback, and the sigma-8 threshold landed at 587.4432, below blue's
own floor: 100.000 percent of the blue photosites were flagged hot, drizzle deposited nothing into
that plane, and the master was written with an all-NaN blue channel while the session reported
success. Each Bayer position now gets its own median and MAD (0.278 percent masked for blue on that
dark, 0.33 to 0.89 across the four), the sampling stride is odd so an undeclared mosaic cannot
phase-lock either, and the runaway guard that bounded the estimation loop now also covers the chosen
threshold, which is the step that writes the mask: a count past it masks nothing and logs why.
`IntegratedMaster.Labelled` refuses a master with a channel holding no finite pixel at all, so any
other route to an empty plane fails the session instead of writing it. One master of the reference
archive's 92 was affected; masks change slightly for every CFA dark, so a bake re-run will differ.

**Published under 8.2 after its entry was written, and recorded here (#292).** With normalisation on,
drizzle normalises each frame per CFA colour, closing a phase-locked colour bias and the column
stripe a whole-frame scalar left behind. Every integration strategy writes its master in [0, 1],
labelled with its observed peak as `MaxValue`, no `SensorFullScaleAdu`, and the pedestal and black
point the normalisation actually left; a master written before claimed `DATAMAX = 1` over pixels up
to 62.

**`tianwen image sharpen` runs the canonical program, which changes what it produces.**
`SharpenRequest.Canonical` and `DeblurFirst` are the single source of truth for the enhance step
order, and the FITS viewer's Enhance button and `tianwen stack --enhance` both take their program
from there. This verb did not: it assembled its own list starting at `RemoveStarsStep`, so it ran
neither the whole-frame deblur nor the gradient correction the other two have always run, and the
same master enhanced in the viewer and on the command line came out visibly different, with an
uncorrected background and its colour cast intact. It now takes the head of the canonical program:
`DeblurStep` when a deblurrer is live, then `GradientCorrectionStep`, before the star split; and with
BlurX live the starless deconvolution is dropped, as `DeblurFirst` drops it, since the whole frame
has already been deconvolved. An explicit `--deconv-blend` still asks for it and `--no-gradient` opts
out. A script pinned to the old output will see a different picture, deliberately: measured on the
10P/Tempel master the background's peak-to-peak per channel goes from 3.43 / 2.77 / 2.77 percent to
0.25 / 0.19 / 0.18, with the three channel backgrounds landing on one level.

**Additive CLI verbs**: `image autocrop` crops a master to the rectangle its subs covered, calling the
same `ViewerActions.ScanForCrop` the viewer's auto-crop uses (the drizzle weight plane from the
`.rejection.fits` sidecar where one exists, the coverage edge walk otherwise) and holding no logic of
its own; its `--margin` insets every edge by a fraction of the axis for a caller whose crop feeds a
background model rather than an eye, because the walk REFUSES an edge whose band never settles and a
refusal keeps the ramp for the model to fit. `image deblur` and `image denoise` expose
`IImageDeblurrer` and `IDenoiseEnhancer` as verbs of their own, as `remove-stars` and `flatten`
already did for their roles; both are absent rather than fatal on a host with no backend for the role.

**Additive**: `ImageMeta.DataSection` and `BiasSection`, read and written as `DATASEC` / `BIASSEC`
(`TRIMSEC` stands in only where `DATASEC` is absent); `ImageMeta.FrameSequence` with its counter
source (`FRAMESEQ`, `SEQSRC`), counted per connect by the DAL camera driver; the sensor geometry DAL
2.1 exposes, declared on full-frame unbinned captures only; `FitsHeaderEditor.SetFrameTypeAsync` and
the `dataset tag-frame-type` and `relabel-frame-type` verbs; `CalibrationProvenance` on the PSF
store's session record; `--hold-out-session` and a `dataset-parameters.json` for standing bake
decisions.

**Additive, planner**: a "Seeing" row in the weather band, a class from 1 to 5 estimated from the
jet-stream wind (a forecast, never written to `StarFWHM` and never read by the session), and the
mixing height in the band's tooltip. An OpenWeatherMap profile, which has no upper-air field, gets
both from keyless Open-Meteo through `IWeatherDriver.GetHourlyForecastWithUpperAirAsync`, which fills
only the fields the provider lacks.

**Additive, planner: the night calendar.** The GUI's status-bar date opens a month of nights, each
with its Moon, its forecast where there is one, and one verdict: Go, Marginal or No-go from the clear
dark hours inside the forecast horizon, Dark or Moonlit from the Moon alone past it. A click plans that
night, and the planned night's verdict sits beside the date. The pure halves are public API:
`NightSummary.Compute`, `NightVerdict.For`, and `IWeatherDriver.GetExtendedHourlyForecastAsync`, whose
`ExtendedForecast` is the profile's own provider for every hour it covers and Open-Meteo after it, with
the split named. The planner's weather band is now a slice of that one multi-day forecast, so stepping
the date through the next two weeks asks the network nothing, and a night past Open-Meteo's horizon
asks for nothing where it used to fail with a 400.

**Open-Meteo reads a null in any hourly array as that hour unknown.** Only the upper-air arrays were
nullable, so a null anywhere else failed the whole response. A single night never met one; a 16-day
request always does, at its far end (`cloud_cover[403]` on the calendar's first live request, which
lost all 408 hours to it). The weather band also stops drawing an hour with no cloud value as a clear
sky.

**Additive, planner: the pinned targets on each night.** A strip along the foot of each calendar
cell shows when the pinned pointings are up that night, dusk to dawn, clear or cloudy by the verdict's
own rule, and the detail strip adds a line per pointing: its window, its hours up and clear, and the
Moon's closest approach. The verdict stays about the sky and does not read the pins. The computation
is public: `NightPins.Compute`, with a planet or comet placed on each night by its catalogue index.

**Additive: the night calendar in the TUI and in the browser.** The same widget, not a copy: the TUI
draws it over the planner chart on its Sixel canvas, with the planned night and its verdict on the
top bar. The web draws it on the canvas under a new date control in the toolbar. Every calendar now
takes keys: the arrows move a cursor, PageUp and PageDown a month, Enter plans the night and T plans
tonight. The web build gains weather for the first time, from keyless Open-Meteo, so its planner chart
now has the weather band. `NightCalendarActions.RefreshAsync` and `EnsureMonth` take a site
`Transform` and a weather URI for a host with no profile.

**Device behaviour**: a QHY guide pulse now runs for the duration asked where the device can time its
own, where it was a fixed 50 seconds nothing could stop; a QHY cooler with nothing engaged reports its
setpoint as `NaN` rather than a plausible -100; the QHY DDR frame buffer is enabled on every connect,
since it reads off on each freshly opened handle.

**Every headless render now obeys four rules the viewer already had, and the pictures change.**
`MasterPreviewRenderer` (the `master_*.png` companion of `tianwen stack`, `image render`, the dataset
gallery) resolved its stretch mode from a literal `StretchMode.Linked` where the viewer resolves through
`StretchModeExtensions.ResolveAuto`, so the line-selective veto measured over all 183 shipped filter
curves applied on screen and nowhere else: a 3 nm L-Ultimate master's SPCC triple (a fit against a
continuum that never reached the sensor, `1.136 / 1.000 / 1.860` on one) was asserted as colour through
one shared shadow point, and red clipped to zero once the enhance had shrunk the noise. Five of 139
gallery cards, every one that filter, rendered teal; each such master renders Unlinked now, with the
triple still printed. The coverage-plane crop tier lacked the border-reachability rule the pixel tier
gained in 8.0, so a saturated core whose samples rejection had dropped (the Trapezium, 35 blocks of
35,910) read as an uncovered edge and cut the Great Orion master to 51.8 percent of a canvas whose
blocks pass at 97.3; `FloodFromBorder` is the one method both tiers call, and that crop is 96.8
percent. Interior NaN (a drizzle master's rejection voids) reached the PNG as a blue-and-yellow speck
on the brightest part of the picture; the display render fills them from their neighbours as the
viewer's document open does (`Image.WithInteriorHolesFilled`, a copy, the linear master untouched).
And `SharpenPipeline` filled the same voids with each channel's frame MEAN before enhancing, a third
implementation of the fill and the wrong one: red's hole got the sky beside green's real value, and
the enhanced view of that card carried the speck after the render fix had cleared the raw one. The
enhance boundary takes the neighbours now and keeps the mean for the border ring alone. Also passed
through: the fourth resolver input, whether a frame's backgrounds are already level, measured by
`StretchSolver.ChannelsAgree` for both renderers instead of by the viewer alone.

**The GraXpert gradient corrector preserves each plane's own level, and both correctors restore the
model's median.** `OnnxBackgroundExtractor` added back one mean over all three channels, which lands
every channel on that value: background neutralisation, not level preservation, and it silently
equalised the colour of every OSC master that went through an enhance with GraXpert installed. On
the SV605CC Small Magellanic Cloud master (channel medians genuinely `R/G 0.332`, `B/G 0.552`) the
output read `1.004 / 1.003`; it reads `0.331 / 0.553` now. The level restored is each plane's MEDIAN
of the model, the statistic `ClassicalBackgroundExtractor` has always restored, so which corrector a
machine has installed no longer decides where its sky lands. Every enhance output through GraXpert
changes; the bake's retained linear masters, tiles and training corpus never ran the enhance and are
untouched.

**The linear enhance step order has one declaration.** `LinearEnhanceProgram.For(supportsDeblur)` is
the program `SharpenRequest.Canonical`, `SharpenRequest.DeblurFirst`, `tianwen stack --enhance`, the
hosted enhance endpoint and `tianwen image sharpen` all read; callers vary which steps are present and
at what blend, never their sequence. The `image sharpen` correction above was the symptom of four
hand-written copies drifting.

**Additive**: `tianwen image render --white-balance R,G,B` renders on a given triple instead of
solving one, and the verb prints the triple it used in the same form, so a render of an enhanced
master can inherit the balance solved on the unenhanced one rather than re-fitting against a
background the enhance has flattened (`MasterPreviewRenderer` always took the override;
`MasterPostProcessor` has always shared one solve across the split-plate TIFFs this way);
`tianwen dataset masters --store <bake> --out <json>` lists a bake's retained masters by the rules
that made the files (sidecar, pier side, the stats join, a real plate solution, and where the sky is
through `Image.FindBackgroundRegion`); the bake prints where each session's frames went on the
console and records every dropped sub with the stage that dropped it (`SessionPsf.DroppedSubs`);
`Image.Clone`, `Image.WithPedestal`, a per-channel `Image.Subtract`, and `StretchSolver.ChannelsAgree`.
The dataset gallery tooling under `tools/dataset-gallery/` is not shipped and is documented in its
skill.

**A staged master carries a coverage plane too, so its crop is exact.** Only drizzle wrote one (its
weight, in the `.rejection.fits` slot); every other strategy's sidecar was a rejection fraction, which
nothing reads and the exact crop tier cannot use, so every consumer of a staged master fell to the
edge walk, which estimates the border and refuses an edge whose band never settles. On the V1045 Ori
master a dither strip 350 px wide at 2.7x the noise ran down the left, the walk declined it, the
fallback trimmed 264 px and the strip stayed. `IntegrationResult.Coverage` (frames with a finite
sample per pixel, counted where the streaming integrator already reads every sample) is written as
`<stem>.coverage.fits` with `MAPKIND=COVERAGE` beside the fraction, `IntegrationFitsWriter.TryReadCoverageMap`
takes whichever sidecar says coverage, and master listings and the ingest skip exclude the new
suffix. A master baked before this keeps the estimated crop until it is re-baked.

**A resumed bake re-does a session whose inputs or recipe moved, and only that one.** `--resume`
counted a session done when its tiles were still on disk and its PSF record existed, which says
nothing about whether the lights still match, the calibration library is the one it was built
against, or the strategy still produces the same files. `stats/sessions.jsonl` now records, per
completed session, a fingerprint over the recipe version, the output-shaping options, a digest of
the calibration library and every light's path, size and mtime (one `stat` per light, never a
read); a resume recomputes it and re-does a session whose fingerprint differs, whose recipe version
is behind, or whose retained master exists without the coverage plane the recipe now writes. The
redo removes the tiles, prunes the session's manifest rows and the retained master with its
sidecars, then builds it fresh; `RunResult.Redone` counts them. A session the ledger has never seen
is re-done unless its PSF record proves the lights are today's (registered plus dropped subs, path
for path), in which case the ledger adopts it; a store whose records predate the dropped-sub column
is therefore re-baked whole on its first resume, on purpose. A missing retained master is recovered
through the re-register path with the tiles untouched, rather than left missing.

**The vendor device drivers are their own assembly, so referencing the library no longer ships their
native binaries.** `TianWen.Lib.Devices.ZWO`, `TianWen.Lib.Devices.QHYCCD` and the `AddZWO()` /
`AddQHY()` registrations moved into a new `TianWen.Devices.Native` package. Every namespace is
unchanged, so a consumer that drives that hardware adds a reference and edits no source, and one that
does not gets neither the assembly nor the binaries. `Astro Photo Viewer` 8.0.1716 shipped
`ASICamera2.dll`, `qhyccd.dll`, `EAFFocuser1.6.dll` and `EFW1.7.dll` to the Microsoft Store: 8.2 MB of
camera, focuser and filter-wheel drivers inside an image viewer that connects no hardware and registers
no device source. Nothing had asked for them. The SDK projects mark their natives
`CopyToOutputDirectory` deliberately, a `runtimes/<rid>/native` layout being a NuGet mechanism a
`ProjectReference` does not honour, and MSBuild propagates that to every transitive consumer's output;
nothing downstream could undo it either, because trimming reasons about MANAGED reachability while a
native library is an opaque blob a `DllImport` may resolve by name at run time. So the fix is the
reference graph rather than a filter. The viewer's publish now carries none of the four, against 61
DLLs in total, while the GUI, the CLI and the server keep them. The drivers stay internal and see the
DAL device abstraction through `InternalsVisibleTo`, rather than a packaging split freezing a
deliberately internal abstraction into public API.

**`tianwen stack` and the dataset bake now agree on which frames are fit to integrate.** They differed
three ways, so the same session stacked both ways produced two different masters with nothing in either
output saying which rule built it, and none of it had been decided: `StackingOptions.QualityRejectSigma`
defaulted to null under a doc comment saying it "preserves the pre-this-feature behaviour". The rule now
lives once, in `FrameQualityFilter`: sigma 3, which both option types default to; a maximum reject
fraction of 0.50, the bake's value, since every master under the reference store was built at it; and
the zero-star hard reject moved inside, where it also excludes such frames from the statistics and from
the keep floor, having previously sat in the bake's analyzer alone so that stacking kept a frame the
detector found no stars in, unconditionally. Two real bugs fell out of the keep floor, each pinned by a
test seen to fail against the old code. A cap of zero indexed one past the end (`sevSorted[n -
maxReject]` with `maxReject` 0), reachable at the old 0.20 fraction on any 4-frame session, and it
throws rather than reprieving anything. And the cap was not a bound when severities tie, because it took
a cutoff VALUE off a sorted copy and reprieved `severity < cutoff`, which reprieves nobody sitting
exactly on it; the floor now ranks the flagged set worst-first and reprieves past the cap, frame order
breaking a tie. Measured end to end on the archive's 2026-02-20 Rim Nebula session with its 33 graded-out
frames put back, the gate still drops none of them: after registration the 90 survivors span 400 to 6595
stars and no session-relative MAD threshold reaches into that. This makes the two paths agree; it does
not make either one detect cloud. Separately, fourteen sites across eight files that sorted a whole
buffer to read a single order statistic now call `StatisticsHelper`, each keeping its own rank
convention (nine took the upper median, two averaged the middle pair, four indexed `(int)(len * p)`, one
rounded) so that no number moves in the stretch solver, the colour calibration or the comet model, with
a source test that flags the next `Array.Sort` followed by a single indexed read.

**A master's per-pixel sidecars are quantised before they are compressed, and the bad pixel map is
kept.** Every sidecar was float32, which is what made them both large and incompressible: a real
3072x3060x3 coverage map is 112.80 MB and gzips to 94.68 MB, a factor of 1.2, because the low mantissa
bits of a weight are noise. Quantised first it is 1.71 MB, 66x. The compression comes from the
quantisation and not from the compressor, so the two ship as one rule, `IntegrationFitsWriter.MapStorage`,
for coverage, rejection and bad pixels alike: whole numbers that fit keep unit steps, so a coverage COUNT
is stored as that count and reads back exactly in any tool with no scale to believe (8-bit to 255 frames,
16-bit beyond), and anything else spreads its own observed range over a 16-bit container through `BSCALE`,
the finest step the data allow. Then `.fits.gz`. The bad pixel map is now written too, `.badpixels.fits.gz`
beside every master from both paths, in AstroPixelProcessor's own format (`BITPIX 8`, 127 linear / 255 hot
/ 0 cold, `NBADPIX` / `PBADPIX`) read off one of this archive's 18 maps rather than invented, so their maps
are legible here and ours in their tools. A store therefore becomes a dated series per camera, which is the
point: a sensor's defect population moves over years, and the mask was computed on every run and then
discarded. Two silent bugs came out of it. `Fits.Write` wraps any stream in a `BinaryReader`, so a
write-only `GZipStream` is refused outright, and the writer goes through a scratch file rather than
buffering tens of MB per map. And the `.gz` READ path had never worked at all: handed FITS.Lib's own
`BufferedFile`, a compressed file yields an EMPTY HDU list rather than an error, so every reader answered
"unreadable" for one, silently, for as long as the suffix has been recognised, and nothing had written one
yet. `Image.OpenFits` is the single opener now, and five call sites carrying their own copy of that pattern
go through it. `SensorGeometry` gains nine cameras from those same 18 maps, which are built against a
camera's own full frame and so are authoritative per-camera frame sizes; one pair is the argument for
keying that table on the CAMERA rather than the die, `ZWO_ASI585MC_Pro` at 3840x2160 and `Uranus-C` at
3856x2180 being the same IMX585 with different active areas.

**A camera whose model number hides its die now finds its QE curve.** The matcher reached a curve either
by exact name or by pulling a number out of the product string and looking for a key containing it, which
works for an ASI533 (533 is in IMX533) and fails for everything whose model number counts megapixels
instead: "2600" appears in no key, and "Poseidon" contains no number at all. No curve was added,
`sensor_qe.gs.gz` already holding 16; what was missing was the route to data already shipped. The alias
table now covers IMX492 (ASI294MC/MM, Artemis), IMX571 (ASI2600, QHY268, Poseidon), IMX455 (ASI6200,
QHY600, Zeus), IMX533 (Ares, Saturn), IMX585 (Uranus, Xena), IMX462_SEESTAR (Seestar S50, Ceres) and
PANASONIC_MN34230 (ASI1600, QHY163), which is the market and not just the cameras behind this repo.
Measured over the reference archive's 24 distinct `INSTRUME` values, coverage goes from 73.5 to 92.3
percent of frames, 168,273 to 211,369 of 228,965. A wrong alias is worse than a missing one, a miss
falling back to no matrix and Rec.709 weights while a hit applies a confidently incorrect QE to a colour
calibration, so every vendor name was read off the vendor rather than recalled, which is how the one
entry written from memory was caught: Artemis is the IMX492, not the IMX533 its stablemates Ares and
Saturn use. Two further consequences of the same rule: a token that is a substring of another word is
qualified ("aresc", never "ares", which lives inside "Antares"), and an ambiguous product line gets no
alias at all, Player One's Apollo being IMX428 or IMX432 depending on the model when curves for both are
held.

**The coverage edge walk looks twice, and its trim cap no longer bounds its own search (#71).** The
reported problem was that a dither strip wider than `MaxTrimFraction` is refused rather than trimmed, so
a master from another stacker crops wrong, and widening the knob could never have worked.
`MaxTrimFraction` was read twice in `MeasureEdge`, as the cap on what an edge may lose and as the depth
the profile had to settle within, and it is coupled to a third constant: `ReferenceFraction` is fixed at
0.15 while the cap moves, so a guard fires and returns an internal value carrying `Settled: true,
EdgeRatio: 1.0`, which reads to every caller as "I looked, there is nothing to trim". Swept on four real
masters, every edge of every master goes to 0 px at ratio 1.00 from 0.08 upward and stays there: the
knob's useful range ended at about 0.075 with nothing saying so, and turning it up to reach a deep strip
silently disabled the crop entirely. The three duties are separate now. `MaxTrimFraction` is the loss cap
alone; `SettleSearchFraction` is how far the walk looks, defaulting to twice the cap and floored at it,
because looking less far than you are willing to trim can only manufacture refusals; and
`ReferenceFraction` becomes a floor, the reference pushed outside the window being profiled. The bool
became `CoverageEdgeOutcome` (Clean, Trimmed, BeyondCap, NeverSettles, NotMeasurable), because "could not
look" and "looked, it is clean" were one value, and `BeyondCap` carries the depth, an edge that settles
past the cap being a known quantity at a known price. The walk also profiles out to 1.5x its search and
runs the settle rule at BOTH widths over that one array against the one reference level, because inside a
single window a real border and a gradient that happens to go quiet are indistinguishable: a border
answers the same depth however far you look, while a gradient answers differently every time the window
moves, the answer having been the window. The comparison needs no tolerance, which was not obvious: the
wider scan walks outward from deeper, so where everything between the two limits is quiet it breaks at an
index IDENTICAL to the narrow scan's, not close to it. `CoverageEdgeOutcome.Unconfirmed` is that verdict,
Declined and never Settled, carrying its depth for diagnostics only, and a consumer must not trim to it.
Over the 139-master corpus at the shipped window, Unconfirmed is 7 borders to 15 gradients.

**`IntegrationResult` says coverage one way.** Every strategy but drizzle put a rejection FRACTION in
`RejectionMap` and the count in `Coverage`, while the two drizzle strategies put their accumulated WEIGHT
in `RejectionMap` and raised `RejectionMapIsCoverage`: one field meaning two things that are opposite in
sense (high is bad in one and good in the other) and different in range (a fraction in [0, 1] against a
frame count), with the flag the only thing standing between a consumer and reading one as the other.
`RejectionMap` is always a rejection fraction now and is null for a strategy that rejects nothing,
`Coverage` is always coverage, and `RejectionMapIsCoverage` is gone along with the branch in the sidecar
writer, the parameters on `WriteRejectionMap` and `RetainedMasterStore.Write`, and the field on
`RegisteredSession`. One on-disk change falls out and is the point rather than a side effect: a drizzle
master's weight plane is written as `<stem>.coverage.fits` like every other strategy's, where it used to
be `<stem>.rejection.fits` carrying `MAPKIND=COVERAGE`. Readers are unaffected, `TryReadCoverageMap`
having taken either since #315, so old masters keep working and new ones stop being a special case. Two
bugs came out of it: `MasterPostProcessor.CropIntegrationResult` never cropped `Coverage`, so an autocrop
master came out 2628x2919 beside a 3414x3121 sidecar describing a different picture, invisible while only
drizzle wrote coverage because drizzle put it in the rejection slot and that WAS cropped; and the same
method dereferenced `RejectionMap` unconditionally, which a strategy that rejects nothing does not have.

**The sky atlas says what a click would take.** A translucent wash sits under the object a press would
select. It does not reopen the click-over-hover choice of 2026-09-10, which settled which gesture
SELECTS and still holds; this is the question that left open, that on a field of overlapping markers
nothing told you which object the press would land on. The wash and the click come from ONE resolver,
`SkyMapSearchActions.TryResolveHit`, because two hit tests written the same way is exactly how a wash
over one object and a panel about another happens, which is worse than no wash. It is one `FillEllipse`,
which all three renderers implement natively, so it needs no instance stream, no cache key and no
shader, and it is drawn first of the annotation layers, which is what makes a pointer resting over the
search modal or the layer palette harmless with none of them claiming the pointer. Ctrl is deliberately
not honoured, the modifier being read at the press while a hover carries none, so guessing would be
wrong exactly where it matters. At most one resolve per painted frame, and the resolve was made
allocation-free on the way there: 389 us and 225 KB over bare star field became 157 us at 1 degree FOV,
falling to about 1.7 us by 60, with 9 us over an object at any zoom and 0 B on every row, because a
`CelestialObject` names its constellation by precessing the star to B1875, which a hit test never reads,
and that plus a base91 decode was 320 of the 389 us. Both are allocation-free now, which every catalogue
lookup in the program inherits. `ShowOnlyObjectsWithPicture` also reaches the click resolver, so an
object filtered out of the overlay is no longer selectable through apparently-empty sky.

**Tests run on Microsoft.Testing.Platform, and `dotnet test` is opted into it through a
`global.json`.** xunit.v3 4.0 dropped the VSTest bridge and the .NET 10 SDK refuses that path
outright, so a bare `dotnet test` failed with "Testing with VSTest target is no longer supported"
until the runner was declared. `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio` and
`coverlet.collector` are gone from all four suites (nothing ever collected coverage, and
`Microsoft.Testing.Extensions.CodeCoverage` is the equivalent if it is ever wanted), each test
project is now an `Exe`, and the crash dump, hang dump and TRX come from
`Microsoft.Testing.Extensions.CrashDump` / `.HangDump` / `.TrxReport`. `--filter` keeps its VSTest
syntax and `xunit.runner.json` keeps its meaning, while `--logger` and `--blame-*` no longer exist
and fail the run with an unknown option rather than collecting less. The crash sequence is a TSV
written as the run goes (`<app>_<hash>_crash.sequence.log`) and deleted on a clean exit, not a
`Sequence_*.xml` written on death, so a hang or a kill leaves one too and a green run leaves none. CI's DEBUG leg drops its hand-rolled "the trait matched
nothing" TRX read-back for the platform's own `--minimum-expected-tests 1`. This `global.json`
pins no SDK version, so the org rule against pinning one is untouched.

**Every third-party pin moves to its current release**: the `Microsoft.Extensions.*` and
`System.*` 10.0 lines to 10.0.12, ASP.NET Core WebAssembly to 10.0.12, TimeProvider.Testing to
10.10, DotNext.Threading to 6.8, Nerdbank.Streams to 2.14, System.CommandLine to 2.0.12,
NSubstitute to 6.2, Pastel to 8.0, Playwright to 1.62, Meziantou's xunit logger to 3.0, and Roslyn
to 5.9. **Roslyn is the one with a floor**: a source generator that references a newer Roslyn than
the compiler loading it is silently DISABLED, which surfaces as one `CS9057` warning and then a
flood of missing-type errors from the code it should have generated, so 5.9 makes SDK 10.0.4xx the
minimum for building this repo. **ONNX Runtime deliberately stays at 1.24** though 1.30 is out:
`Microsoft.ML.OnnxRuntime.DirectML` and `.QNN` have no 1.30, and bumping the core package alone
would unify `Microsoft.ML.OnnxRuntime.Managed` to 1.30 over 1.24 native execution providers.

**A `Timeout` that could never fire is gone from 36 tests.** xunit.analyzers 2.1.0 rides in with
xunit.v3 4.x and adds `xUnit1069`, which flags a test carrying `Timeout` that never references
`TestContext.Current.CancellationToken`: the bound fails the test but cannot stop its body. Every
one of the 36 it found was a SYNCHRONOUS computation test (session-factory construction, the
synthetic renderer's maths, guider URI parsing, the quad-catalogue probes) where there is nothing
to cancel and the attribute was decoration, so the attribute went rather than a token being
threaded through. The rule stays on, because it protects the tests that DO drive a run, and those
already pass the token and so never warned: `DeviceOwnershipTests` and the fake-time pump tests keep
their bounds, as does `ReportWhetherTheQuadMatchSurvivesTheProductionProjection`, the one probe in
that file that is async and does reference the token. Worth knowing before trusting any of these
bounds:
`IFactAttribute.Timeout`'s own documentation says using it "with parallelization turned on will
result in undefined behavior", and both suites run `maxParallelThreads: 4`.

**Two latent nulls the build was already warning about are fixed** rather than carried:
`TilePipelinedStrategy` passed a strip's `RejectionMap` straight into the copy, which is null for
a strategy that rejects nothing, so turning rejection off would have thrown on the first strip; it
is now guarded exactly as `Coverage` beside it is. The two tests that read a rejection map now
assert it exists first.

**One test was asserting on test ORDER without saying so, and the runner change found it.**
`StretchUboChangeDetectionTests.WritingTheSameValuesTwiceIsNotAChange` takes its pipeline from a
CLASS fixture, so the UBO slot it writes still holds whatever the previous test in the class left
there, and its first assertion ("this write is a change") held only while the order happened to put
an ALTERING test immediately before it. xunit 4.x discovers the class in a different order from
3.2.2: under the new order the test before it leaves the baseline already written, and the
assertion failed. It passed on xunit 3.2.2 in both configurations and it passed on 4.x in Debug, so
the order, not the configuration, is what moved. The test now writes a known-different shape first
and asserts what it meant to assert. Worth generalising: a shared fixture plus an assertion about a
FIRST write is an order dependency whether or not the current order satisfies it.

## 8.2

The sibling pins move as a family, and a flat pixel with no throughput stops being multiplied by a
million.

**A dead flat pixel yields absence, not a number six orders too big.** `Calibrator` divided by
`max(flat, FlatEpsilon)` with an epsilon of 1e-6, and that clamp does not prevent a division by
zero: it converts one into a multiplication by a million and returns a finite value nothing
downstream can tell from data. Measured in the wild on `Eta Car SII NB / QHYCCD / 2024-03-02`, whose
overscan columns are exactly 0 in the flat, the integrated master peaks at 2.46e8 against a sky of
213, and 245,827,712 x 1e-6 = 245.83 is precisely the ADU value that went in. Those pixels rode
through warp, staging and the mean into the master.

`FlatEpsilon` keeps its name and changes both its meaning and its default, to **0.02**: it is now
the throughput below which a flat pixel carries no calibration, and such a pixel is marked
`NaN`. That is the vocabulary the rest of the pipeline already has for absence, and
`LargestCoveredRectangle`, `MeanCombiner` and `FillInteriorHolesInPlace` each do the right thing
with it where none of them could do anything with the old number. The threshold was measured, not
chosen: across the 18 master flats of the reference bake, 15 carry no pixel at all below 0.3 of the
mean and the three that do have populations complete by 0.02, so the dead pixels and the shallowest
real vignette sit either side of an empty band 15x wide.

**This changes OUTPUT for existing inputs**, which no API-compatibility check can catch: a caller
relying on the clamp now gets `NaN`, and a master rebuilt after this differs from one built before.
Only 3 of the bake's 18 flats contain a pixel the new floor touches, so a session calibrated with
any of the other 15 is byte-identical and needs no re-bake.

**The pins move together** (`DIR.Lib` 9.2 to 9.3, `Console.Lib` 4.35 to 4.36, `SdlVulkan.Renderer`
7.38 to 7.40, `WebGl.Renderer` 1.29 to 1.30), which the 9.1 `MouseUp`/`MouseMove` release made
mandatory, and `Directory.Packages.props` moves from `src/` to the repo root so `tools/` comes under
CPM as well. A split pin in `tools/lavapipe-repro` had been invisible to the sibling sweep for the
third time in this repo's history; a version the sweep cannot see is a version that drifts.

## 8.1

Additive: one new method on `Image`, a fix to what the auto-crop calls absence, and a viewer control
that stops claiming to be something it is not.

**The viewer's `HDR` button was never HDR, and now says so.** It applies a soft knee AFTER the MTF
and INSIDE [0, 1] (`Image.ApplyHdr`), so it compresses highlights into SDR white and never asks the
panel for a nit above it. Useful, and misnamed: someone with an HDR display reads that label as a
promise about their panel. It has folded with `Boost` into one `Tone` popover on the terms
`Calibrate` and `SPCC` folded into the white-balance one -- the boost and its curve mode, the soft
clip's amount and knee as continuous dials, and a greyed block naming the display HDR the viewer
cannot do, with the reason beside it. Two toolbar buttons become one; `ToolbarAction.CurvesBoost` and
`ToolbarAction.Hdr` are gone, replaced by `ToolbarAction.Tone`. `B` and `H` keep their ladders and
the wheel over the button keeps the soft clip's; the boost loses its wheel with its button, because a
popover has two dials and a wheel has one axis. The MATH is untouched: the shader, `Image.ApplyHdr`
and every stretch test are byte-for-byte what they were. `docs/plans/hdr-display.md` P1.

**An interior drizzle hole is not a canvas ring (#250).** `Image.LargestCoveredRectangle()` treated
any NaN as absence on the reasoning that NaN is "unambiguous". It is unambiguous about the PIXEL and
says nothing about WHY, which is the only question being asked, and the exempt case was the common
one: 53 of 79 masters in one bake carry interior NaN, every `BayerDrizzle` one, and 1,856 of them on
a 3024 x 3025 master took a 99.94 percent covered frame to 0.528 of its canvas, because a largest
RECTANGLE has to thread between islands. Absence is now border-reachable for NaN exactly as it already
was for zero: a ring touches the border by construction, an island never does. The two are still
recognised differently (zero in EVERY channel, NaN in ANY) and prove the same thing.

**`Image.FillInteriorHolesInPlace`** (new, the additive half) interpolates each interior NaN from its
measured 8-neighbours, per channel, closing a hole from its rim inward one pixel per pass, and never
touches the ring, which is the only evidence the crop works from. `AstroImageDocument` calls it at
load before any statistic is taken and reports the count as `InteriorHolesFilled`, because a viewer
that silently invents pixels is one you cannot trust a measurement from. A frame with no NaN costs one
classify pass and nothing else.

**The absence flood runs 64 columns at a time.** Both halves come out of one walk of the pixels, the
planes are `BitMatrix`, and the border flood is a word AND plus a word OR across rows and a
Kogge-Stone occluded fill along them, six shifts per word with one carry bit crossing each word
boundary: 29 ms to 6.3 ms on that master, the whole crop 92 ms to 67 ms. `BitMatrix` gained a flat
backing and a word surface (`RowWords`, `AllWords`, `PopCount`, `Any`, `NextSetBit`, `ClearPadding`);
its existing API is unchanged. Two things were measured and NOT done: bit-packing the per-row scratch
(28 ms to 72 ms, it is in L1 either way) and blocking the classify loop by word (22 ms worse, it puts
plane residency resolution in the inner loop). The flood is pinned against a per-pixel reference at
widths 63/64/65/127/128/129, because a frame wider than that passes with either carry deleted.

## 8.0

Breaking, so a major. Four things break, three of them narrow and one of them the whole toolkit
underneath.

**`Image.GetLumaStretchStatsAsync` lost its `debayerAlgorithm` parameter.** It materialised a full
debayer on an RGGB frame to reach the Rec. 709 path, three scalars bought with an interpolated
three-plane copy, some 288 MB on a 6000x4000 OSC sub. It takes the statistic in place now, as the
document already did, and the parameter went with the debayer rather than staying a knob that selects
nothing. Nothing in this repository was paying that cost (the document passes the mosaic case itself,
and the test harness guards on `ChannelCount >= 3`, which a mosaic is not), so the removal is visible
to outside callers only.

**`StretchParameters.Presets` is an `ImmutableArray<StretchParameters>`, and `Default` is a property
over `Presets[0]` rather than a field.** A plain array is readonly only in its reference: any caller
could rewrite element zero and move `Default`, which reads it on every call, for the whole process.
Indexing and iteration are unchanged; assigning the array to a `StretchParameters[]` is not, and the
field-to-property change is binary-breaking even where the source still reads the same.

**`Image.FindStarsAsync` takes a `SpikeGuard` before its `CancellationToken`.** A call passing the
token positionally in the last slot no longer binds; named or defaulted calls are unaffected. The
guard is the new one described below, and it is defaulted on, which is itself the behavioural half of
this break.

**The dependency floor moves to DIR.Lib 9.0**, whose `DesignScale` is a per-axis pair where the
pre-layout scale was a bare float. `TianWen.Lib` carries DIR.Lib for `TiffWriter` and `PngWriter` on
the export path, so a consumer pinned to DIR.Lib 8.x cannot take TianWen.Lib 8.0 without moving too.
The rest of the sibling set moves with it: SdlVulkan.Renderer 7.37, Console.Lib 4.33,
SharpAstro.AppShell 1.1 and the codec family at 3.14.

**Three things RENDER differently, which is the half of a major that no signature announces.**

The default auto-stretch is an inspection stretch, N.I.N.A.'s per-light preview exactly: the sky
lands at 0.2 rather than 0.1, and a pixel three MAD above it separates by more than 0.08 where the
old default gave 0.036. That is why a target could be barely visible here while N.I.N.A. showed it
plainly on the same sub, and the viewer's 150 percent Boost could not make up the difference, 0.1
times 1.5 still being under 0.2 before contrast enters. Every preview, thumbnail and TUI render moves
with it; `StretchDefaultInspectionTests` pins the rendered result rather than the parameters, since
what went wrong was never that the numbers looked unusual.

Every VNG demosaic changes. A gradient in a demosaic compares two samples of the SAME colour, so it
is zero on a flat field whatever the sky's colour is, and VNG's were colour differences that were
also an affine function of the value they select: "keep the smallest gradient" meant "keep the value
nearest the centre pixel's own level", so green read about +99 ADU high at blue sites and correctly
at red ones. Blue sites are alternate rows AND columns, so it reached the screen as a two-pixel
alternation on both axes, fine stripes over the whole background at 1:1, 6.4 display levels against
12 of pixel noise and thirty times what MHC or AHD show on the same frame. It was invisible to every
test the suite had, because a demosaic had only ever been checked against ITSELF or against the GPU,
which mirrors the same mistake; `VngFlatFieldBiasTests` asserts on a flat field, the one input where
a bias has nowhere to hide.

A Bayer mosaic's statistics are three colours, taken on the mosaic in place, wherever they are taken
-- the document, the live preview and the masked walk. `Statistics`, `Histogram` and
`GetPedestralMedianAndMADScaledToUnit` gained a defaulted `CfaChannel? cfa`, and
`StretchSolver.CollectPerChannelStats` a defaulted `pixelStride`, all additive. The masked case was
the one still wrong at the end of the cycle: without a `cfa` the walk is a fixed grid from (0, 0) and
any EVEN `pixelStride` keeps both parities, so the default 4 never left the phase it started on and
`StarMaskedLumaStats` measured whichever photosite the origin landed on while claiming the whole
mosaic. The even-stride rule is now stated on the API rather than left for the next caller to find.

**A star detector's spike guard** (`SpikeGuard.PeakShare`, default on): a detection carrying over 85
percent of its background-subtracted 3 by 3 flux in one photosite is not a star. A single warm
photosite on an OSC mosaic becomes a 2 by 2 blob under the detector's mono fold and passed the size
floor, so on a night whose lights kept residual warm pixels half of every star list was them, and
every median over it read their width.

**The viewer is where most of the release went.** The sky behind the frame left the annotation ladder
for its own button and key (`Y`): it reads as one more rung of the same idea and is not, since it
puts a second view BEHIND the photograph, takes the pan clamp off and raises its own layer palette,
and riding the ladder cost it three ways, each now pinned. A click in the file list is its own
auto-stretch, and carries the run's calibration, with `Ctrl+H` also carrying the stretch and a blink
reduced to a click within one target. The white balance and the colour calibration moved into one
popover under a mark-only toolbar button (`W`). Below 100 percent the colour demosaic runs at the
screen's resolution, so an OSC frame stops aliasing at fit zoom. The live preview draws a histogram,
solved from a mosaic's three colours as a document's is, with one collector deciding what a channel
is. `Shift+H` steps HDR back, the held frame carries an `[H]` in the file list, and `D` no longer
cycles a demosaic a mono frame has no use for. `CycleStretchPreset` reconciles against the parameters
in hand instead of stepping off a stored index that went stale whenever anything else set them, so
the first press stops appearing to skip.

**Source detection lands in `TianWen.Lib`**: `BackgroundMap` and `SourceSegmentation`, the
`Background2D` and `detect_sources` shapes, with `EdgeSpreadProfile` reading an extended segment's
boundary as a line-spread function. The crowded-field rule was measured on the Statue master -- a
large segment with many maxima is a field, not a source, so the detection re-thresholds a sigma
higher and says which sigma it was detected at: 49,614 segments in 25 s with the field-sized blobs
gone. `tianwen image sources` writes the detection to disk as `MAPKIND`-stamped sidecars with a
segment table.

**Deconvolution P2 E3** shipped the unrolled Richardson-Lucy operator, its noise-free control and the
residual prior (#241), on the calibration, warp default and degradation cache of #227.

**The rest.** The catalog pins OpenNGC to v20260501 with both snapshots re-baked. A thumbnail handler
reads nothing until asked and declines a fast extraction, so Explorer asking whether thumbnails exist
no longer hydrates a folder of cloud placeholders; `0x8004B205` is recorded as EXTRACTIONPENDING
rather than a failure, and OneDrive's own whole-root provider is documented as the reason our handler
is never asked inside a sync root. The macOS lane signs every file in `Contents/MacOS`, not only the
Mach-Os, which is what two release runs died on. APP's `AD-PED` is read as the pedestal where
`PEDESTAL` is absent. MCP SDK 2.2.0.

## 7.1

Additive, so a minor: every public member that existed at 7.0 survives (the only public line the
diff removes is `HfdPsfEstimator`'s old one-parameter constructor, replaced by the wider one), and
the new constructor parameters are all defaulted, so `new HfdPsfEstimator()` still compiles.

**`RichardsonLucy` (`TianWen.Lib/Imaging/Deconvolution`)** is the known-kernel maximum-likelihood
iteration, shipped as library surface rather than as a training script, because the deconvolution
work needs an oracle that anything trained can be scored against. It was validated against answers
known in advance before it was used to judge anything: a ceiling measured with a broken instrument
is worse than no ceiling, since every arm would be scored against it and the error would never
surface. It recovers 100, 97 and 86 percent of a known blur on noise-free synthetic stars given the
exact kernel, conserves interior flux to 0.000 percent, is inert to 4e-4 under a near-delta kernel,
and reports rather than absorbs a negative input, since the update is multiplicative and a negative
sample flips the sign of its own correction.

**`PsfKernel.Mirrored()`** is the adjoint the correction pass convolves with. It equals the original
for every kernel this family can build, and is built unconditionally rather than short-circuited, so
that a future asymmetric kernel turns it into a real correction instead of silently leaving every
deconvolution running the wrong operator. A `[Theory]` pins that equality.

**The measured oracle ceiling**, which is the number any trained deconvolver may be held to, at 60
Richardson-Lucy iterations with the exact kernel over 180 rows of real masters: full recovery to 1.3x
blur (residual 0.00 px), the recovered star 1.01 to 1.02 times the truth through 1.6x and 1.09 to
1.14 at 1.6 to 2.0x, so "within 10 percent up to about 2x" holds; past 2x the star is about 1.6x the
truth, most of the blur still present. A first table at 30 iterations read 1.6x as the boundary and
was under-converged by roughly three in residual; a too-low ceiling flatters every arm scored against
it, so it was re-measured rather than annotated. Nothing recovers below the truth (rec/truth at or
above 0.99 in every band), which is the line a trained arm may not cross, and ringing arrives before
recovery degrades (15 percent of stars at 1.1 to 1.3x while the residual is still 0.00 px), so the
usable range is set by the ringing column, not the width.

**`HfdPsfEstimator` takes its radius range at construction**, and TianWen's own measured contract
lands beside it as `TianWenMinRadiusPx` / `TianWenMaxRadiusPx` ([0.5, 4.0] px). **The default is
deliberately NOT changed**: it stays SAS's [1, 8], because the range belongs to the MODEL, and the
shipped `OnnxNonStellarDeconvolver` runs SAS AI4. A graph trained on [1, 8] handed a number encoded
over [0.5, 4] does not fail. It runs, and is quietly told a PSF about twice the one it was given. A
test pins that the container still resolves the shipped range, which is exactly what the new
optional constructor parameters could otherwise break in silence.

The encoding arithmetic behind that choice is worth stating, because the intuitive move is
backwards. `psf01` is a ratio of logs, so widening the range divides every difference by its span:
lowering the floor makes the spread SMALLER. [0.5, 4] and [1, 8] are both 8:1 and resolve
identically; the whole measured gain is unclamping the six of 79 masters that were pinned to SAS's
floor. The span sets the resolution, the window's position decides what clamps, and buying real
resolution means narrowing the span at the cost of clamping one end.

**`DatasetDegradationExporter`** gains `MaxBlurRatio`, `PerChannelKernels`, and psf01 labelling on
every blur row: `Psf01Estimated`, read off the DEGRADED cell, beside the training-only
`Psf01FromKernel`. Two rules the exporter enforces. The label is measured on the LINEAR cell,
because `OnnxNonStellarDeconvolver` measures it there too, before the runner stretches, and a tone
curve moves a star's half-maximum crossing. And a psf01 is never written without stars behind it:
the estimator falls back to a constant default radius when it finds none, so the exporter writes
null instead and a consumer drops the row, rather than conditioning a model on a number nothing
measured.

**The ceiling with an ESTIMATED kernel** (E1b), measured with the same probe: where the kernel is read
off the blurred frame's own stars, the recovered width stays within 0.01 to 0.05 of the exact-kernel
result everywhere but the 1.3 to 1.6x band, where the difference width is over-read by a quarter and
the width-only estimate over-deconvolves into fabrication (15 percent more stars than the truth has).
The number that decides the next step is that `PsfProfileFit` declined 75 of 180 rows, half of the
noisy ones, most of them narrowband masters: at deployment depth the estimator answers about half the
time, so a kernel estimator becomes its own step before any unrolled Richardson-Lucy is built.

**`DatasetPsfNoiseReport.SessionPsf` gains a per-sub identity**: `SubFile`, `SubEpochUtc`,
`SubAirmass` and `SubHeaderAirmass`, aligned index for index with the existing `SubFwhm`, plus
`SubSelection` naming which subs the arrays describe. Records written before this read back with the
new columns null; `SubIdentity` carries them through a master re-measure, which cannot recover them
(a master does not say which frames made it). **`tianwen dataset build --remeasure-subs`**
(`DatasetBuildOptions.RemeasureSubs`) re-runs the measure stage alone over every recorded session
and rewrites the sub arrays with the identity, about two minutes a session against ten for the
re-registration `--force-psf` falls back to; the two are refused together and run as two passes,
subs first. The store's JSON context now allows NaN, which the per-sub air mass is for every light
whose header has no site.

**`SiteContext.Airmass` and `SiteContext.AirmassFromAltitude`** are the one air-mass computation;
the session's sky gauge and the gradient report forward to it. The per-sub form answers NaN for a
target below the horizon rather than a clamped value that would read as a deep observation.
**`ImageMeta.Airmass`** reads the capture software's `AIRMASS` card, recorded beside the computed
value as a cross-check and never substituted for it. The archive-wide measurement it was built for
(E2.9) then found that computed and card agree to a median 0.015 on 50 of the 52 sessions carrying
both, and that every SharpCap capture writes no `SITELAT`/`SITELONG` at all (27 of 79 sessions have
no computed value); `tools/psf-airmass-report.py --airmass either` uses the card where the
computation has no site, labelled as such, on the strength of that agreement. The FWHM half of that
measurement is withdrawn: `SessionPsf.SubFwhm` is the registration detector's width on the
pre-debayer mosaic, which reads 1.70 px on every sub of an OSC night whatever the seeing (the
debayered green plane puts the same subs at 1.7 to 2.5), so it ranks frames on a floor, not on
seeing, and a per-sub width that reads seeing is owed before the question is asked again.

**`MoffatComposition` (`TianWen.Lib/Imaging/Degradation`)** is the width of one Moffat convolved
with another and its inverse, the kernel that takes a clean profile to an observed one. It exists
because a quadrature of FWHMs is the Gaussian rule and a Moffat is not a Gaussian: read as an
estimator does, `sqrt(obs^2 - clean^2)` over-reads a difference kernel by 1.11 to 1.24 on the
archive's cores (measured numerically, then found as the 1.24 the estimated-kernel oracle showed at
1.3 to 1.6x blur), and the composed inverse lands within 0.02 of the truth at every band from 1.3x up.
It also composes a continuous core with a `PsfKernel` **as sampled**, and inverts that into the
kernel's `EffectiveKernelFwhm`, because `PsfKernel` samples its profile at pixel centres and a
kernel narrower than about 1.5 px does not blur by its label: a nominal 1 px beta-4 Moffat widens a
2.15 px core as a 0.73 px continuous one would, and a nominal 0.5 px kernel is a near-delta. Nothing
downstream had noticed, since the training label is measured on the degraded cell; the oracle probe
had, reading a correct estimate as a 0.65 under-read against a width the kernel never applied. The
exporter's training-only `Psf01FromKernel` now composes the clean width with the kernel applied
instead of a quadrature with the drawn width. And the exporter's blur draw is a RATIO of the cell's
own width (`MinBlurRatio`, `--min-blur-ratio`, default 1.05, up to `MaxBlurRatio`), with the nominal
kernel width solved by bisection so the kernel as sampled realises it (`SolveNominalFwhmForRatio`;
realised within a thousandth on every row of the test fixture, nominal 0.74 to 3.47 px); the row
records `BlurRatioDrawn` and `ComposedFwhmPx`, the realised width. A cell with no measured width, or
a ratio floor of 1.0 or less, keeps the pixel draw, and the pixel bounds still clamp the solved width.
A cache exported before this carries the lighter light end E1d found. Opt-in `EstimateKernels`
(`--estimate-kernels`, `--estimate-window`, default 1024 px) runs the estimator step on every draw
and writes its kernel on the row for the unrolled operator to train on: the profile fit by the signal
floor on the linear clean window (once per cell) and on the linear degraded window, the width by
Moffat composition and the shape from the degraded fit (`EstimatedKernelFwhmPx`,
`EstimatedKernelBeta`, `KernelSource` estimated or drawn, the refusal), beside the drawn kernel's
`EffectiveKernelFwhmPx`. A 256 px tile cannot support the fit (17 stars where it needs 40), which is
why the reading is over a window, as inference takes it over the whole image; on the Rosette session
47 of 48 rows estimate, within 3 to 8 percent of the effective width at the median from 1.3x blur up.

**`PsfProfileFit` says why it refuses, and can select its stack by an absolute floor.** A
`Diagnostics` overload returns which of the five checks declined (`Refusal`) with the counts at each
stage, after two years of a bare null; the first tally over 180 oracle rows put 28 of 30 whole-frame
refusals on ONE check (`PoorFit`) on RICH fields, because the default brightness band is a
percentile of the frame's own detections and on a field with 5,000 stars it stacks faint ones whose
wings meet the noise floor within a few pixels. `StarSelection.SignalFloor` (opt-in, the default
band is unchanged so the archive survey stays comparable) takes every star over fifty background
MADs, brightest first, and cut the refusals to 30 of 180 with the widths unchanged; the ones that
remain are sparse or heavily blurred frames with too few such stars, a different and honest refusal.

**`OnnxNonStellarDeconvolver(perChunkPsf:)`**, off by default, conditions each inference tile on
its own region's PSF instead of one frame-wide value: `ChunkedInference.Layout` is the tile grid
without the pixels, `ChunkedNafnetRunner` takes its extra inputs per chunk, `IPsfEstimator` gains an
`EstimateChunkAsync` overload carrying the whole-image value as the fallback, and `HfdPsfEstimator`
answers it under `MinChunkStars` (8) stars. Measured on the seven Rim masters, the per-tile radius
spans 45 to 61 percent from p10 to p90 on the 2025-26 sessions with the CENTRE the soft end, so one
value tells most tiles the wrong width; the switch stays off until the output comparison against the
shipped whole-image graph reads, because that graph was trained on whole-image labels, and a master
whose radii sit under the shipped range's 1 px floor clamps every tile to the same value and cannot
be told apart either way.

**`tianwen stack --group-temp-tolerance <C>`** (`StackingOptions.LightGroupTemperatureToleranceC`)
lets a night whose cooler drifted across a degree stack as ONE master. The light grouping reuses the
calibration key, whose temperature is rounded to the degree, so a real 13.7 to 12.1 C session came
out as three masters of 49, 18 and 4 frames with three reference frames, which nothing downstream
can recombine. With a tolerance, a target's frames are cut only where consecutive temperatures are
further apart than it (a drift is one cluster, a different night's 8 C another) and the group's dark
is matched at its median temperature. The default stays 0, grouping exactly as before, because the
same rounding is what pairs a group with a dark at its temperature. `LightGroupKey.Assign` is the
one implementation; five facts pin it. Found by E2.10, which needs one manifest for one night.

**Two processes of one app started within the same second no longer collide on the log file.**
`FileLoggerProvider` named its file to the second and truncated it, so the second process died at
start-up with "the process cannot access the file" before it had logged a line (a launcher that ran
`tianwen --version` and then `tianwen stack` lost the stack). The name is created fresh and gets the
process id appended only when it already exists, so every existing log name stays as it was.

**Every master now carries `CANVASX0` / `CANVASY0` / `REFFRAME`**: its pixel (0, 0) in the reference
frame's pixel space, and the reference frame's name. The canvas is the union of the registered frames'
footprints, so two masters built from one reference but different frame sets (a seeing split's sharp
and soft thirds, a layer and a re-run) differ in extent AND origin, and until now the origin was only
ever logged; two such masters could not be overlaid after the fact. `AlignmentProvenance` carries it,
an autocrop moves it by its offset (`ForCrop`), and a master written before the cards simply has none.
`--site lat,lon` on `tianwen dataset build` supplies an observing site for lights whose header has
none (SharpCap writes no site cards), used only where the header is silent and recorded on the
session (`SessionPsf.SubSiteFromFallback`), so the per-sub air mass exists for those sessions too.

**The registration's rigid refiner no longer averages sensor-fixed detections into a frame's shift.**
A residual warm pixel (a dark colder than its lights leaves them) sits at the same sensor position in
every frame and passes the star detector; the refiner paired each one with its own copy in the
reference inside its 5 px tolerance, and its least-squares fit landed between the stars and them. On a
night whose star lists were half warm pixels, every frame within 5 px of the reference was placed at
HALF its drift, reproduced to the hundredth of a pixel, and every stack of it sat at 2.7 px on green
from subs of 1.7 to 2.5, the blur growing with the frame count as if resampling cost it. A pair whose
raw positions coincide while the bulk affine moved the detection by more than 0.7 px is now dropped and
counted ("N unmoved dropped" in the register log; hundreds a frame say the calibration left the defects
in). A frame drifting under 0.7 px cannot be separated this way and keeps them, with a bias bounded by
half its own drift. Pinned by `RegistrationRefinerTests`; the measurement is in
`docs/plans/deconvolver-training.md` (E2.10a, "the third finding placed"). Masters stacked before this
from a well-guided night with residual warm pixels carry the blur, the retained dataset masters included.

**A single warm photosite on an OSC mosaic is no longer a star.** The detector measures an RGGB frame on
a mono fold of the mosaic, which turns one hot photosite into a 2 by 2 blob that passed the size floor,
so a residual warm pixel was a star to every consumer of the list: the quality gate's medians and the
reference pick, the PSF store's per-sub fit, the registration, the plate solver's candidates. On the
night above half of every list was warm pixels and every width medianed over it read theirs (1.70 px).
The guard reads the raw mosaic, where a star's flux is spread over its photosites and a warm pixel's is
not: a detection carrying over 85 percent of its background-subtracted 3 by 3 flux in one photosite is
dropped and logged (`Image.SinglePhotositeFractionMax`; measured 0.92 to 0.99 for the warm pixels
against 0.15 to 0.41 for stars, no overlap). On the real RGGB test frame the count moves by 1.2 percent
and the removed detections are the narrow spikes; on the Orion night the lists halve and the fit that
refused every sub is expected to run. Pinned by `StarDetectionWarmPixelTests`.

**`tianwen stack --warp-interpolation Bilinear|Lanczos3`** (`StackingOptions.WarpInterpolation`,
`Image.WarpToReferenceGridAsync` and `WarpRegionAsync` overloads). The kernel that places each frame on
the reference grid was bilinear and only bilinear, and it costs a star phase times one minus phase of a
pixel's variance per axis: measured star by star on a real night, a master is the mean of its warped
frames to 0.3 percent, and the frames at fractional shifts widen from their subs' 2.15 px to 2.4 to 2.7
while the frames at integer shifts keep 2.15; on a synthetic 2.15 px star a half-pixel shift adds 1.15
px of FWHM in quadrature under bilinear and none under Lanczos-3 (`WarpInterpolationTests`).
**Clamped Lanczos-3 (`WarpInterpolation.Lanczos3Clamped`: six taps an axis, normalised over the taps
present, exact at integer shifts, PixInsight's clamping rule) is the default**, for `tianwen stack`,
`tianwen dataset build` (which gained the same `--warp-interpolation` so a bake states its kernel and
`bake-provenance.json` records it) and the `Image.WarpToReferenceGridAsync` overloads that name no
kernel; `--warp-interpolation Bilinear` reproduces every master built before this release byte for
byte, and `Lanczos3` is the plain kernel R1 measured. Measured on the same night (R1 in
`docs/plans/deconvolver-training.md`): the six-frame master goes 2.39 to 2.15 px per star and the
whole night's 2.70 to 2.48, each still the mean of its frames, with no ringing on any of four measures
at 2 px seeing, which is the case for the default; it changes every master, which is why it was a
decision (2026-09-12) rather than a fix. **The clamp turned out to be load-bearing, not a nicety.**
Flipping the plain kernel on the synthetic RGGB fixture put a ring of 400 to 2000 ADU below a 1000 ADU
sky two pixels from a 15000 ADU star on seven of eight subs: a mono 2 px star does not ring (0.04
percent of its peak), but a debayered OSC plane samples it on a 2 px pitch, so per plane it is a spike
with 6 percent at the neighbours, and the sinc's negative lobes ring on a spike by construction (13
percent of the peak). That ring set the frame minimum, the SAS auto-detect's median-minus-minimum
statistic crossed 0.125, and the tile exporter wrote a LINEAR sub unstretched, the domain skew the
denoiser once hid for two weeks. The clamp is PCL's `LanczosInterpolation` rule, re-implemented from its source and credited in NOTICE (the
weighted samples split by sign, negative lobes attenuated smoothly above a threshold and dropped once
they outweigh the positive ones), at a threshold of **0.7, measured, not PixInsight's 0.3**: on a 2.12
px mono Gaussian at half phase 0.3 lifts every star's skirt by 0.73 px of second-moment FWHM in
quadrature (the half-maximum width is untouched at every threshold), the widening is gone from 0.6 up,
and the spike's ring holds at 0.8 percent through 0.7 before climbing (1.3 at 0.8, 3.9 at 0.9, 5.9
plain). On the fixture the clamped kernel takes every sub's gate statistic to 0.013 to 0.026. The
softer cubic kernels were weighed and not added: they trade width for a ringing the clamp already
bounds. One consequence: the star profile fit refuses the sharper master, and every sharp input, because
a Gaussian core with a faint wing is not a fixed-width Moffat to an equal-weight log fit
(`known-limitations.md`). `PsfProfileFit.Diagnostics` now carries the stacked profile, the floor and
the fitted bins, so a refusal can be read bin by bin.

**`PsfProfileFit` fits the star's core and reports its wing** (`Result.WingAt2Fwhm`, `WingAt3Fwhm`).
The Moffat was fitted in log space, equal weight per bin, over every bin above 0.2 percent of the peak
out to 12 px, and it refused every sharp input: a 2.3 px Lanczos master, a two-frame stack, a 1.8 px
sub, because their stacked star is Gaussian to 2 px with a faint half-to-two-percent wing that no
fixed-width Moffat follows across three decades, while blurrier masters sat closer to the family and
passed. The fit now runs over the bins above two percent of the peak (about two FWHM) and reports the
profile's own value at two and three FWHM beside the exponent. Every refused profile returns, every
accepted width is unchanged to the hundredth, and the exponents rise by one to three everywhere (the
wing bins had been pulling them toward heavy wings); above an exponent of about six the core cannot
tell exponents apart, so a high beta means Gaussian-cored. **The store's `MoffatBeta` and E0's beta
statistics were measured the old way** and are a different quantity until the masters are re-measured.

## 7.0

Two releases: `v7.0.1513` on 2026-09-04 and `v7.0.1532` on 2026-09-06, the second carrying 60 more
commits, 27 of them features, listed at the end of this entry.

**BREAKING: `TryLease(out Image?)` is now `TryLease(out ImageLease)`**, cut in one wave with no
compatibility overload. **Migration:** convert each call site to `using`. `default(ImageLease)` is
inert, its `Dispose` a no-op and its `Image` throwing to name the call-site bug. The own side is
unchanged: an owner still calls `Image.Release`, which stays a no-op for self-owned frames. The
token is the BORROW side only.

The reason for the cut is that a shared refcount can DETECT a double release but cannot prevent one
(the offending call is byte-identical to a legitimate last release), and a bare `Image` returned
from `TryLease` carried its release obligation only in a doc comment. `ImageLease` is a readonly
struct whose `Dispose` is the borrower's whole obligation, 1:1 with the claim and spent exactly once
however many struct copies exist. Note that CA2000 does NOT catch a forgotten one: it ignores
value-type disposables, measured directly (a forgotten `ImageLease` beside a forgotten `FileStream`,
only the stream fired), so a dropped lease is the DEBUG leak tracker's catch and not the compiler's.

The cut also closed a latent poison. The bufferless branch used to hand out `this`, so the
borrower's dispose marked the SOURCE released and every later lease of the same published frame
refused: a repeat-polling preview got one frame and then 404s until the frame happened to swap. A
lease is now always a distinct image sharing the planes.

Also in 7.0:

- **Mount safety limits**, the mechanical bound where the tube meets the pier or the ground, which
  is not the meridian flip and can exist with it, without it, or neither. Enforced with no session
  running too, via `MountLimitWatcher`, so `tianwen-server` and the GUI both hold the rig.
- **A meridian flip is verified from the IMAGE, not the mount's word**, wherever the pointing state
  is computed rather than measured, plus `Session.GetSideOfPierAsync` as the canonical pier side and
  a solved field reporting its position angle.
- **Explorer thumbnails** for `.fits` / `.fit` / `.fts` / `.fz` / `.ser`, a NativeAOT COM DLL living
  inside the viewer's own publish tree.
- **Comet integration finished**: the nucleus comes from the raw frames, each channel gets its own
  amplitude, the model reaches as far as each channel's coma, and one run emits the star layer with
  the body subtracted out of it.
- **`StretchMode.Auto`**, the new viewer default, picking Linked when calibrated and Unlinked
  otherwise.
- **Session measurement frames are kept** (`SaveIntermediates`) and every light is stamped with the
  guide RMS of its own exposure.
- Plate solving searches for the frame when the hint is not where it says it is.

The second 7.0 release, `v7.0.1532`, added:

- **Classical background extraction** (`ClassicalBackgroundExtractor`), the AI-free gradient
  corrector: a robust degree-2 polynomial on a block-mean working grid, standing in for GraXpert
  wherever its weights are absent, and exposed as `tianwen image flatten`. Both of its thresholds
  were measured over 118 real masters and turned out not to be knobs.
- **The N2N trainer ported into the repo**, with E0 reproducing the v19d checkpoint bit for bit, one
  degradation exporter serving three trainings, and the injected noise shape treated as a
  measurement rather than a choice.
- **The shipped denoiser checkpoint moves to the gate-selected WIDE seed**
  (`tianwen_denoise_osc_e2wide_s2.onnx`) and the weights go back into LFS. The file name carries the
  checkpoint identity by design: a retrain gets a new name, never a silent replacement.
- Cross-night N2N pairs, both nights resampled onto the midpoint grid, and a training metric that
  asks Gaia whether its "faint stars" are stars (on a nebula field, two thirds were not).
- Viewer P18 to P22: Open and Save as baked marks, save the image as displayed at its own size, one
  frame's stretch held across the folder, a blink through the file list, Shift as the other
  direction rather than a mode, a right-click link into the web Sky Atlas (which now reads a share
  link), and saving the annotated view without a second drawing path.

## 6.3

Released 2026-08-22 (`v6.3.1352`). Additive.

- **Damage-based repaint plus the cached image layer**: a mouse move no longer repaints the window,
  and a divider drag repaints the strip it swept rather than the whole pane. Rides DIR.Lib 8.8,
  Console.Lib 4.27 and SdlVulkan.Renderer 7.25.
- An 8-bit document drops the float planes it duplicates, and uploads its own bytes rather than the
  floats it had been widened into.
- The viewer info pane reports what the camera was SET to (gain, ISO, offset), each suppressed where
  the header said nothing rather than printed as a -1 sentinel. The same fix retired a literal
  "Frame: None".
- A viewer window with nothing open adopts a file from anywhere, instead of letting a second window
  open beside it. A window already showing the folder still wins, and a non-empty one still never
  adopts across folders.
- Calibration gained time-aware master matching (a 2021 dark never blends into a 2026 master), a
  bad-pixel map derived from the lights themselves, and rejection of a wrong-gain dark by default.

## 6.2

Released 2026-08-20 (`v6.2.1314`). Additive, and cut because over 160 features had already shipped
under 6.1: the previous binary release was 2026-06-24, and main had taken 648 commits since, 162 of
them `feat`, every one of which would otherwise have gone out under the same minor.

- **Remote rigs**: the Home board listing every rig you can look at, bindings that survive a DHCP
  lease change, backoff on a rig that is not answering, and a mirrored guider tab that draws the
  guide star rather than an empty panel.
- **The in-house N2N denoiser ships in the repo**, one flag away (`--ai-backend n2n`), with Auto
  rescuing with it when the SAS weights are absent, and CI running the parity test.
- **The image is not necessarily in HDU 0**, so every reader walks to the first HDU that carries
  one. This is what made tile-compressed `.fz` readable at all, since a binary table is only legal
  as an extension.
- **Four-state colour theme** (System / Light / Dark / Night) on one palette, with F12 for dark
  adaptation, and the colour literals becoming roles.
- **Text input as a declaration** on both surfaces, including non-Latin input.
- Viewer toolbar rework: baked icons needing no font, a before/after split, a wrapping second row,
  and a zoom control that says what the zoom is.
- The web build fetches only the sky the view is looking at, off a region-aligned Tycho-2 bake.

## 6.1

Released 2026-06-24 (`v6.1.921`). Additive.

Headlined by the **planetary lucky-imaging stack**, phases 1 through 9: frame quality grading, 2D
FFT and sub-pixel phase correlation, global alignment, alignment points with a displacement-mesh
warp, per-AP quality-weighted integration, Bayer drizzle, a-trous wavelet sharpening with bandpass
and combo presets, the `planetary-stack` CLI, and the live rolling-window stack in the viewer with
adjustable sharpen sliders.

Also: SER planetary video opened as a frame sequence with off-thread frame-paced playback, MHC
debayer mirrored on GPU and CPU, manual and gray-world white balance, Alpaca ImageBytes binary
transfer, and the `TIANWEN_NOW` startup clock anchor.

## 6.0

Released 2026-06-20 (`v6.0.885`). The bump rode the layout foundation milestone and was described as
additive at the time, despite the major number. The sibling pins moved to DIR.Lib 5.0,
SdlVulkan.Renderer 6.4 and Console.Lib 3.0 in the same release, DIR.Lib 5.0 being where the layout
engine this migration consumes had shipped.

- **Shared `GuiTheme` plus surface-agnostic layout engine adoption**, replacing roughly 35 duplicated
  colour constants and six copies of the base font size across seven tabs and the renderer.
  Byte-identical by construction: only value-matching constants were migrated.
- A data-driven equipment panel via a section driver, with the per-OTA panel tree built from the
  layout engine.
- **API keys move to the OS credential vault**, off the profile URI.
- Solar-system planets become first-class in sky-map click, search and the info panel;
  centre-anchored zoom and a limiting-magnitude readout.
- Planner weather work: per-hour humidity, a solar-midnight marker, precipitation probability.

## 5.0

Released 2026-06-14 (`v5.0.862`).

**BREAKING, and the reason for the major: the CLI output formats split by data type.** OpenEXR
becomes the unstretched linear HDR master out of the stacking pipeline (`stack --output-format exr`,
full float32 mono and RGB), and JXR is restricted to stretched or processed output. So
`--output-format jxr` is now rejected by `stack` (use `exr`), and `exr` is rejected by `image`.

Also: the GHS reference math ported and validated, `stack --enhance` integrating `SharpenPipeline`
into `MasterPostProcessor`, sRGB v4 embedded in display TIFF/PNG/JPEG output, 16-bit PNG with cICP,
a zenith-anchored first-scout obstruction oracle with a cloud gate, moon-avoidance penalties in
target scoring, and the DEBUG-only live UI inspector with its MCP sidecar.

## 4.2

Released 2026-05-04 (`v4.2.640`). 242 commits since 4.0, and the first release cut on the rewritten
history (see the preamble).

The **hosting API completed all four phases**, including the ninaAPI v2 compatibility shim for Touch
N Stars, and `tianwen-server` got its README section and download table. The solution migrated to
`.slnx`, with `open-vs.ps1` replacing an auto-generated local solution.

The sky map grew most: an object overlay with priority-based label placement, DSO ellipses instanced
into one draw call, the Milky Way background baked from real Tycho-2 plus Planck radiance and dust
extinction, a Goto button and Pin/Unpin on the info panel, and the Notifications tab. Also: Canon
WPD discovery with mirror lockup and ISO gain modes, and astro defaults applied on connect; the
central serial probe service, with SkyWatcher moved onto it; ASCOM COM throws contained so a dead
hub cannot fail-fast the process; driver-resilience polls routed through `PollDriverReadAsync`; the
polar-alignment refine loop as a third mode of the Live Session tab, with frozen-seed quad matching
replacing ROI-anchor tracking in the incremental solver; the catalog binary format rollout; and the
first plan-status summary, `PLAN-summary.md`.

## 4.1

Never released. Bumped and superseded by 4.2 the same day (2026-04-07), so no tag carries it.

## 4.0

Released 2026-04-07 (`v4.0.564`; binaries removed 2026-09-06, see the preamble).

The bump marks TianWen running **a complete imaging session end to end**: device management,
observation planning, session configuration, automated imaging with guiding, auto-focus, filter
sequencing and live monitoring, for single and dual-rig setups. Dual-rig was the original
motivation, and the README was rewritten at this point to describe an imaging suite rather than a
library.

Also: QHYCCD camera, filter wheel and QFOC focuser support; a Weather device type with an
Open-Meteo forecast overlay in the planner; the moon altitude curve and phase; and hosting API
phases 1 and 2.

## 3.6

Released 2026-03-26 (`v3.6.493`; binaries removed 2026-09-06, see the preamble).

Sixel image preview in the TUI live session tab, per-OTA status in that tab, shared setup logic
consolidated, an application icon (the Helix Nebula), iterative centering with auto-focus pipeline
overlap, and unified per-frame star detection shared by the viewer, the drift check and the exposure
log. Sibling packages moved back to nuget.org and the local nupkg directory was removed.

## 3.5

Released 2026-03-18 (`v3.5.455`; binaries removed 2026-09-06, see the preamble). The bump commit records only the number.

## 3.4

Released 2026-03-17 (`v3.4.454`; binaries removed 2026-09-06, see the preamble).

`IMountDependentGuider`, so a built-in guider receives the same mount driver instance rather than a
second `NewInstance`, wired through `SessionFactory`. `Setup` exposed on `ISession` to remove a
downcast in tests.

## 3.3

Skipped. The version went 3.2 to 3.4 directly.

## 3.2

Released 2026-03-15 (`v3.2.449`; binaries removed 2026-09-06, see the preamble). The bump commit records only the number.

## 3.1

Released 2026-03-11 (`v3.1.442`; binaries removed 2026-09-06, see the preamble). The bump commit records only the number.

## 3.0

Released 2026-03-09 (`v3.0.440`; binaries removed 2026-09-06, see the preamble).

**AOT compatibility**: `IsAotCompatible` and `IsTrimmable` on `TianWen.Lib`, a six-platform AOT
publish matrix (Windows, Linux and macOS on x64 and arm64), and CI split into the build, test,
publish-cli, release and publish-nuget jobs it still uses. This is the release that started cutting
GitHub Releases with binaries attached, which is why the tag history begins here.

## Before 3.0

No tags, so nothing is reconstructed here. For the record, the version lineage runs back through
2.0, 1.8, 1.7, 1.6 and 1.5 in `dotnet.yml`, with the framework bumps at .NET 10 (2026-02), .NET 8
(2024-01) and .NET 7 (2023-10). The first CI workflow was added 2022-05.
