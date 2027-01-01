# Viewer GPU resource lifetime: uploads, destroys, resizes, cached layers

Why the viewer's Vulkan resources are managed the way they are, and the incidents that decided it.
`CLAUDE.md` keeps the rules; this file keeps the evidence. Companion:
[`../plans/damage-based-repaint.md`](../plans/damage-based-repaint.md) (the damage model and the
cached-layer geometry), and SdlVulkan.Renderer's own `docs/deferred-destroy-adoption.md`.

## A document may change only BETWEEN frames, and its textures upload in `PrepareFrame`

Before anything in the frame samples them. A swap recreates the channel textures, and the recreate
destroys the old views after draining PRIOR frames; it cannot un-record what THIS frame's command
buffer already holds.

The upload used to run from each host's render callback (`Program.cs` `OnRender`, `GuiderTab`,
`LiveSessionTab`, `VkPlanetaryTab`), AFTER the cached-layer pre-pass had bound the old views: the frame
went to the GPU with a dangling view and the GPU faulted. That is the `nvlddmkm 153` pair plus
`LiveKernelEvent 141` watchdog that killed the Store viewer on 2026-08-27 (two loads of differently
sized files 1.3 s apart), reproduced at HEAD under `SDLVK_VALIDATION=1` as
"`vkCmdBindDescriptorSets(): ... invalid state ... VkImageView was destroyed`" followed by
`VK_ERROR_DEVICE_LOST`, with the same driver signature to the second.

The standalone host also SWAPPED the document inside `OnRender` (completions, file request, enhance
result); those steps now run in `loop.OnBeforeFrame`, before `BeginFrame`, and a swap forces full damage
there. **Never call `UploadDocumentTextures` from a render callback again; `PrepareFrame` is the one
path.** Pinned by `ANewDocumentIsUploadedBeforeTheLayerPassThatSamplesIt`.

**A file load was the exception until 2027-01-01.** It made its document the one on show from its own pool thread, at whatever
moment it ended. Inside a frame that did two things. Between `PrepareFrame` and `Render` it asked for the upload in the middle
of the frame, which is the crash above. And where the host had taken `controller.Source` already and then drew something else
first, as the workbench draws its tree, the frame uploaded the picture from before and cleared `NeedsTextureUpdate`, so the
loaded one never reached the card: the canvas kept the old picture under the new one's name and statistics. A file that is in
the cache is there within a millisecond, which is inside the very frame that asked for it, so *Before / after* in the workbench
showed the result on both sides more often than not. Now a load ends with what it has to show (`ViewerController.LoadedFile`),
and the next `HandleFileRequest`, which every host calls before its frame, puts it on show; `IsLoadPending` holds until then.
What reads a file stays in the load. Pinned by `WhatWasLoadedComesOnShowAtTheStartOfTheNextFrameAndNoSooner`.

Two more things that validation round found:

- The earlier `nvlddmkm 153`s that month were TianWen GPU benchmarks (08-09) and the sleep transition
  (08-23/24), not the driver at rest.
- The damage pass's `loadOp LOAD` needed COLOR_ATTACHMENT_READ on the **SHARED** external dependency
  (SdlVulkan.Renderer `FillSubpassDependencies`), shared because dependencies are not exempt from
  render-pass compatibility -- widening only the LOAD pass tripped VUID 00904/02684 on every partial
  frame.

**Run the viewer under `SDLVK_VALIDATION=1 SDLVK_SYNC_VALIDATION=1` and read `validation_report` after
driving it** whenever GPU resource lifetime is touched; that is what turned a watchdog dump into a
named line of code. (And `validation_report` with zero messages is evidence only when `active` is true.)

## Since SdlVulkan.Renderer 7.28 the class is closed structurally, not by call order

`VkFitsImagePipeline` hands every channel, before and histogram texture to
`VulkanContext.DeferDestroy`, which destroys it once every frame that could reference it has retired
(no drain, so no render-thread stall per document swap). Its sampler descriptor sets are **one per
frame in flight**, rewritten at draw time when the views' stamp moved (`EnsureSamplerSet`), because a
set a pending frame holds may not be written. `VkTexture.Dispose` defers too.

**Never destroy a Vulkan object a frame may have bound directly, and never write a single shared
descriptor set from an upload path.**

## A window resize is a distinct GPU-lifetime path from a document swap

Drive maximize/restore, not just file loads. The swapchain-teardown race a resize exposes was invisible
to the viewer's file-load validation and surfaced only under GUI resize testing: `RecreateSwapchain`
destroyed the swapchain and its per-image present semaphores while `vkQueuePresentKHR` was still in
flight, because the bounded fence drain (`TryDrainDevice`) only ever waited on the graphics-SUBMIT
fences and present is gated by no fence. 10 messages over 5 recreations
(VUID-vkDestroySwapchainKHR-swapchain-01282 / VUID-vkDestroySemaphore-semaphore-05149); benign on
desktop NVIDIA, a rejected `vkQueueSubmit` on Adreno.

Fixed in **SdlVulkan.Renderer 7.29** (`FlushPresentQueueAfterDrain`: a `vkQueueWaitIdle` after a
*successful* drain, skipped on a wedged-GPU drain timeout so the no-hang-on-resize property
`TryDrainDevice` exists for still holds).

## Since 7.31 the shared render pass has a DEPTH attachment, so a side-car pipeline must state one

`VkFitsImagePipeline` and `VkSkyMapPipeline` build their own `VkGraphicsPipeline` against
`ctx.RenderPass`, and neither passed a `pDepthStencilState`. That was legal while the pass had no
depth attachment. SdlVulkan.Renderer 7.31 gave every pass one -- one shape from
`VulkanDevice.CreateCompatibleRenderPass`, so `VkRenderer.DrawMesh` can depth-sort inline in whatever
pass is open -- and a pipeline created against a pass that HAS a depth attachment must state a
depth-stencil. Both now state one that tests nothing and writes nothing
(`depthTestEnable = false`, `depthCompareOp = Always`), matching the toolkit's own 2D pipelines, so
painter's order still decides among 2D draws.

**This is the shape of cross-repo breakage that compiles.** Pipeline creation is a runtime call, so
nothing in the build says a word about it -- and because `UseLocalSiblings` self-enables, a dev box
was already running against 7.31's pass while the pin still said 7.29. Whenever the toolkit changes
the render pass, grep this repo for `VkGraphicsPipelineCreateInfo`; there are exactly two.

7.31 also carries two render-area corrections worth knowing here, both in paths the viewer uses: an
offscreen frame never set the paintable region, so a clip popped to empty mid-frame reset the scissor
to an empty rect; and a cached layer or thumbnail pass inherited the PREVIOUS swapchain frame's
region rather than its own.

## A sampler set never holds a null or destroyed view, and an upload may fail halfway

A channel texture is replaced by a destroy followed by a create, and the create can throw: out of device
memory, or the one-shot upload giving up on a stuck GPU (SdlVulkan.Renderer 7.48 bounds it at 5 s and
refuses at once while the device is known stuck). `EnsureSamplerSet` used to skip a channel with no view,
so the set kept the view that destroy had just freed, and the next draw bound it: invalid, and on a strict
driver a device fault. Two rules close it. `DestroyChannelTexture` itself marks the sets for rewriting
(not the create after it, which may never run), and a channel with no view binds the pipeline's own 1x1
`_fallbackView`, owned for its life. A document whose upload fails on a TIMEOUT is asked for again
(`NeedsTextureUpdate` re-armed); any other failure is not, since an upload that always fails would then
fail every frame. An image wider or taller than the device's `maxImageDimension2D` is refused with a
status message before any texture is made (a drizzle-2x IMX455 master, 19152 x 12776, is past 16384).

## A cached-layer slot's record is rolled back with a dropped frame

`PrepareCachedImageLayer` records what a slot HOLDS while recording the frame that renders it. A frame
the driver refuses leaves the slot's previous picture under the new record, and a pan reusing it drew the
old document or stretch. The record now registers a rollback (`RegisterFrameRollback`, backed by
`VulkanContext.OnFrameDropped`) that clears it if the frame never reaches the GPU.

## The cached image layer samples in TEXTURE space

And a fixed-capacity target is not the size you asked for this frame. `VulkanContext.CachedLayer`
allocates once and answers any smaller request out of the same texture, so after the pane shrinks the
layer occupies the top-left of something larger; UVs divided by the requested layer size then sample
`capacity / request` more texels than the pane holds, and the image draws squashed by that factor and
shifted by the margin's share (0.721x and 99 px on a 2957/2132 px pair).

That was "the picture compresses when I widen the file list", reproduced at HEAD by dragging the divider
with the inspector and gone at the width where the capacity was allocated. The seam reports the capacity
(`TryEnsureCachedLayerTargets(w, h, out capW, out capH)`), the base divides by it and keys the slot on
it. Pinned by `TheBlitSamplesInTextureSpaceWhenTheTargetIsLargerThanTheLayer`; write-up in
[`../plans/damage-based-repaint.md`](../plans/damage-based-repaint.md).
