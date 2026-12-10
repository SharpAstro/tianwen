"""R15's wider view, measured on the CPU before any GPU time (docs/plans/star-remover-training.md, "R15: a wider view").

For R9c's net (n2n_smoke.build_model: base 48, 4 levels, channels capped at 384, upsampling decoder, one conditioning plane)
and the options that would let it see past its 256 px tile, prints:
  - the theoretical receptive field: the extent of the gradient of the centre output pixel with every weight set positive
    (so no path cancels), on a narrow copy of the net (width does not change the field);
  - parameters, multiply-adds per tile, and the forward activations at batch 8 (float32), the training memory's main term;
  - CPU time of one forward and backward pass at batch 1 (relative cost only; the GTX 1070's speed is measured after R14).

These fields are measured gradient extents on one seeded draw (torch.manual_seed(0)), not a theoretical bound: max-pool routes
the gradient by the random input, so another draw can move a field by a few pixels (six draws of the narrow context net gave
252 px five times and 244 once). The probe image must be larger than the field or the number is the image's size.

    python -I r15_context_probe.py        (CPU only: it hides CUDA, drops to below-normal priority and uses 4 threads)
A prototype for the plan's numbers, not product code.
"""
import ctypes
import os
import statistics
import sys
import time

os.environ["CUDA_VISIBLE_DEVICES"] = ""
if os.name == "nt":
    ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x4000)  # below normal
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
import torch  # noqa: E402
import torch.nn as nn  # noqa: E402
from n2n_smoke import CH, build_model  # noqa: E402

torch.set_num_threads(4)
torch.manual_seed(0)
BASE, LEVELS, MAX_CH, COND = 48, 4, 384, 1


def block(cin, cout, dil=1):
    return nn.Sequential(nn.Conv2d(cin, cout, 3, padding=dil, dilation=dil), nn.LeakyReLU(0.1, inplace=True),
                         nn.Conv2d(cout, cout, 3, padding=dil, dilation=dil), nn.LeakyReLU(0.1, inplace=True))


class Wrapped(nn.Module):
    """R9c's U-Net with one change at its bottleneck: `extra` maps the deepest skip to an addition (zero at the start, so the
    wrapped net is R9c's to the bit), optionally reading a context tensor."""

    def __init__(self, base, levels, max_ch, extra=None, context=None):
        super().__init__()
        self.m = build_model(base, True, COND, levels, max_ch)
        self.extra, self.context = extra, context

    def forward(self, x, ctx=None):
        m = self.m
        skips = [m.e1(x)]
        for i in range(2, m.levels + 2):
            skips.append(getattr(m, f"e{i}")(m.pool(skips[-1])))
        b = skips[-1]
        if self.context is not None:
            b = b + self.context(ctx, b.shape[-1])
        if self.extra is not None:
            b = b + self.extra(b)
        d = m.mid(b)
        for j in range(m.levels + 1, 1, -1):
            d = getattr(m, f"d{j}")(torch.cat([getattr(m, f"u{j}")(d), skips[j - 2]], 1))
        return x[:, :CH] + m.out(d)


class Dilated(nn.Module):
    """A dilated stack at the bottleneck (dilations 2, 4, 8), its last conv zero-initialised."""

    def __init__(self, ch):
        super().__init__()
        self.body = nn.Sequential(block(ch, ch, 2), block(ch, ch, 4), nn.Conv2d(ch, ch, 3, padding=8, dilation=8))
        nn.init.zeros_(self.body[-1].weight); nn.init.zeros_(self.body[-1].bias)

    def forward(self, b):
        return self.body(b)


class Attention(nn.Module):
    """One transformer block over the bottleneck's 16 x 16 tokens (the whole tile), its output projection zero-initialised."""

    def __init__(self, ch, heads=8):
        super().__init__()
        self.norm1, self.norm2 = nn.LayerNorm(ch), nn.LayerNorm(ch)
        self.attn = nn.MultiheadAttention(ch, heads, batch_first=True)
        self.mlp = nn.Sequential(nn.Linear(ch, 4 * ch), nn.GELU(), nn.Linear(4 * ch, ch))
        nn.init.zeros_(self.attn.out_proj.weight); nn.init.zeros_(self.attn.out_proj.bias)
        nn.init.zeros_(self.mlp[-1].weight); nn.init.zeros_(self.mlp[-1].bias)

    def forward(self, b):
        n, c, h, w = b.shape
        t = b.flatten(2).transpose(1, 2)
        a = self.norm1(t)
        t2 = self.attn(a, a, a, need_weights=False)[0]
        t2 = t2 + self.mlp(self.norm2(t + t2))
        return t2.transpose(1, 2).reshape(n, c, h, w)


class Context(nn.Module):
    """The context branch: the `window` px round the tile, `down` times down (a `window / down` px image, image planes and
    the conditioning plane), through its own encoder to 16 x 16, two blocks across, then cut to the tile's footprint and
    resampled onto the bottleneck's grid; a zero-initialised 1 x 1 conv adds it to the deepest skip."""

    def __init__(self, out_ch, window=1024, down=4, tile=256, widths=(32, 64, 128, 256)):
        super().__init__()
        self.window, self.down, self.tile = window, down, tile
        layers, cin = [], CH + COND
        for i, w in enumerate(widths):
            layers += ([nn.MaxPool2d(2)] if i else []) + [block(cin, w)]
            cin = w
        n_pool = len(widths) - 1
        # Down to 16 x 16 from window/down px: as many more pools as that takes.
        extra = 0
        size = (window // down) // (2 ** n_pool)
        while size > 16:
            layers += [nn.MaxPool2d(2)]
            size //= 2
            extra += 1
        layers += [block(cin, cin), block(cin, cin)]
        self.enc = nn.Sequential(*layers)
        self.proj = nn.Conv2d(cin, out_ch, 1)
        nn.init.zeros_(self.proj.weight); nn.init.zeros_(self.proj.bias)

    def forward(self, ctx, grid):
        f = self.enc(ctx)                                   # 16 x 16 over the window
        k = f.shape[-1] * self.tile // self.window          # the tile's footprint in features
        c0 = (f.shape[-1] - k) // 2
        f = f[..., c0:c0 + k, c0:c0 + k]
        f = nn.functional.interpolate(f, size=(grid, grid), mode="nearest")
        return self.proj(f)


def macs_and_acts(model, inputs):
    macs, acts = [0], [0]

    def hook(mod, inp, out):
        if isinstance(out, torch.Tensor):
            acts[0] += out.numel()
        if isinstance(mod, nn.Conv2d):
            macs[0] += out.numel() * (mod.in_channels // mod.groups) * mod.kernel_size[0] * mod.kernel_size[1]
        elif isinstance(mod, nn.Linear):
            macs[0] += out.numel() * mod.in_features
        elif isinstance(mod, nn.MultiheadAttention):
            t = inp[0].shape[1]
            macs[0] += 2 * t * t * mod.embed_dim + 4 * t * mod.embed_dim * mod.embed_dim  # q k v and out projections, scores
    hs = [m.register_forward_hook(hook) for m in model.modules() if not list(m.children())
          or isinstance(m, nn.MultiheadAttention)]
    with torch.no_grad():
        model(*inputs)
    for h in hs:
        h.remove()
    return macs[0], acts[0]


def cpu_ms(model, inputs, reps=3):
    times = []
    for _ in range(reps):
        for p in model.parameters():
            p.grad = None
        t = time.perf_counter()
        model(*inputs).square().mean().backward()
        times.append(1000 * (time.perf_counter() - t))
    return statistics.median(times)


def positive(model):
    for m in model.modules():
        if isinstance(m, (nn.Conv2d, nn.ConvTranspose2d, nn.Linear)):
            nn.init.constant_(m.weight, 1.0 / max(1, m.weight[0].numel()))
            if m.bias is not None:
                nn.init.zeros_(m.bias)


def field(model, size, ctx_size=None):
    """The receptive field in full-resolution px: the gradient's extent at the centre output pixel, on positive weights."""
    torch.manual_seed(0)
    positive(model)
    x = torch.rand(1, CH + COND, size, size, requires_grad=True)
    ctx = torch.rand(1, CH + COND, ctx_size, ctx_size, requires_grad=True) if ctx_size else None
    y = model(x, ctx) if ctx is not None else model(x)
    y[0, :, size // 2, size // 2].sum().backward()
    g = (x.grad.abs().sum((0, 1)) > 0).nonzero()
    main = int(g[:, 0].max() - g[:, 0].min() + 1)
    if ctx is None:
        return main, None
    gc = (ctx.grad.abs().sum((0, 1)) > 0).nonzero()
    return main, int((gc[:, 0].max() - gc[:, 0].min() + 1)) if len(gc) else 0


def main():
    print(f"R9c's net: base {BASE}, {LEVELS} levels, channels to {MAX_CH}, one conditioning plane; CPU, 4 threads\n")
    rows = []
    mid = MAX_CH

    def report(name, model, inputs, tile, rf_model, rf_inputs):
        n = sum(p.numel() for p in model.parameters())
        macs, acts = macs_and_acts(model, inputs)
        ms = cpu_ms(model, inputs)
        rf = field(rf_model, *rf_inputs)
        rows.append((name, tile, n, macs, acts, ms, rf))

    x256 = torch.rand(1, CH + COND, 256, 256)
    report("R9c as is (4 levels, 256 tile)", Wrapped(BASE, LEVELS, MAX_CH), (x256,), 256,
           Wrapped(8, LEVELS, 64), (768,))
    report("dilated bottleneck (2, 4, 8)", Wrapped(BASE, LEVELS, MAX_CH, extra=Dilated(mid)), (x256,), 256,
           Wrapped(8, LEVELS, 64, extra=Dilated(64)), (1536,))
    report("attention bottleneck (one block, 16 x 16 tokens)", Wrapped(BASE, LEVELS, MAX_CH, extra=Attention(mid)), (x256,), 256,
           Wrapped(8, LEVELS, 64, extra=Attention(64, 4)), (256,))
    report("5 levels, 256 tile", Wrapped(BASE, 5, MAX_CH), (x256,), 256, Wrapped(8, 5, 64), (1024,))
    x512 = torch.rand(1, CH + COND, 512, 512)
    report("5 levels, 512 tile", Wrapped(BASE, 5, MAX_CH), (x512,), 512, Wrapped(8, 5, 64), (1024,))
    for window, down in ((1024, 4), (768, 3), (512, 2)):
        ctx = torch.rand(1, CH + COND, window // down, window // down)
        report(f"context branch, {window} px window {down}x down", Wrapped(BASE, LEVELS, MAX_CH, context=Context(mid, window, down)),
               (x256, ctx), 256, Wrapped(8, LEVELS, 64, context=Context(64, window, down, widths=(8, 16, 32, 64))), (256, window // down))
    print(f"{'option':52} {'tile':>4} {'params':>8} {'GMAC/tile':>9} {'acts@8 GB':>9} {'CPU ms':>7}  receptive field")
    base_macs = rows[0][3]
    for name, tile, n, macs, acts, ms, (rf, rfc) in rows:
        per256 = macs * (256 * 256) / (tile * tile)
        rft = f"{rf} px" + (f" in the tile, the context's {rfc} px at {rows and ''}" if rfc is not None else "")
        if rfc is not None:
            w = int(name.split(",")[1].split()[0])
            d = int(name.split()[-2][0])
            rft = f"{rf} px from the tile, {rfc * d} px of the {w} px window from the context"
        print(f"{name:52} {tile:4} {n / 1e6:7.2f}M {macs / 1e9:9.2f} {acts * 8 * 4 / 1e9:9.2f} {ms:7.0f}  {rft}"
              f"  ({per256 / base_macs:.2f}x R9c's compute per 256 px of image)")


if __name__ == "__main__":
    main()
