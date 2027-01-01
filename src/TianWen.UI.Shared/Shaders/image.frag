#version 450

layout(location = 0) in vec2 vTexCoord;
layout(location = 0) out vec4 FragColor;

layout(set = 0, binding = 0, std140) uniform StretchUBO {
    int   channelCount;     // offset   0
    int   stretchMode;      // offset   4
    float normFactor;       // offset   8
    float curvesBoost;      // offset  12
    float curvesMidpoint;   // offset  16
    float hdrAmount;        // offset  20
    float hdrKnee;          // offset  24
    int   curvesMode;       // offset  28: 0=boost, 1=spline LUT
    vec4  pedestal;         // offset  32  (xyz = pedestal RGB, w = pad)
    vec4  shadows;          // offset  48  (xyz = shadows RGB,  w = pad)
    vec4  midtones;         // offset  64  (xyz = midtones RGB, w = pad)
    vec4  highlights;       // offset  80  (xyz = highlights RGB, w = pad)
    vec4  rescale;          // offset  96  (xyz = rescale RGB,  w = pad)
    int   gridEnabled;      // offset 112
    float gridSpacingRA;    // offset 116
    float gridSpacingDec;   // offset 120
    float gridLineWidth;    // offset 124
    vec2  imageSize;        // offset 128
    vec2  crPix;            // offset 136
    vec2  crVal;            // offset 144
    int   imgSource;        // offset 152: 0=processed, 1=rawMono, 2=rawBayer
    int   bayerPat;         // offset 156: offsetX + offsetY*65536
    // mat2 stored as 2 vec4 columns (std140 mat2 = 2 x vec4 = 32 bytes)
    vec4  cdCol0;           // offset 160
    vec4  cdCol1;           // offset 176
    vec4  whiteBalance;        // offset 192  (xyz = WB multipliers, w = background reduce's sky level, 1 = off)
    vec4  bgNeutralization;    // offset 208  (xyz = neutralization gains, w = a palette for two lines is laid on, 1 = on)
    vec4  curveData[9];        // offset 224  (33 knots packed into 9 vec4s; last 3 floats unused)
    vec4  lumaWeights;         // offset 368  (xyz = R/G/B luma weights, w = the star split's method: 0 arcsinh, 1 SETI's Star Stretch). Rec.709 default.
    vec4  lumaStretch;         // offset 384  (x = lumaShadow, y = lumaMidtones, z = lumaRescale, w = star split's star saturation)
    vec4  stretchBlend;        // offset 400  (x = lumaBlend in [0,1], y = normalizeScale, z = debayerMode 0=bilinear/1=MHC, w = texelsPerPixel: mosaic texels per screen pixel, 0 = unknown = 1)
    // offset 416 (xyz = RA/Dec grid line RGB, w = its alpha). Written from
    // SkyMapColors.Current.GridLine, which is the ONE definition of the EQ grid's colour: the same
    // value reaches the sky map's own grid, so the two grids this shader hands over to each other
    // cannot drift apart. It follows the theme in force, not the draw, which is why no caller passes it.
    vec4  gridColor;
    // offset 432 (x = finish contrast 0..1, y = finish saturation, 1 = off; z = the star split's asinh beta, 0 for no
    // split; w = 1 / asinh(beta)). The stars plate (set 2) is LINEAR and stretched here by the CLI's colour asinh.
    // The masked finish, after the soft clip: applyFinish below, mirrored by Image.ApplyFinish on the CPU; the star
    // screen by ScreenedStars.Display and Image.ScreenStars.
    vec4  finishParams;
    // A palette's look on a linear picture (StretchUniforms.Lines, Oxygen and Palette): its two lines taken apart before the stretch,
    // its oxygen lifted to the brightness of its hydrogen after it, and then the colours mixed of the two.
    vec4  linesOwn;            // offset 448  (xyz = what each colour is multiplied by, x = 0: nothing is taken apart; w = the oxygen curve's midtones, 0: none)
    vec4  linesOther;          // offset 464  (xyz = what is added of the colour that holds the other line: green to red, red to green and blue; w = the hydrogen in the palette's green, below 0: by the pixel)
    vec4  linesRest;           // offset 480  (xyz = what is added whatever the pixel holds; w = the hydrogen in the palette's blue)
    vec4  oxygenSky;           // offset 496  (xy = the stretched sky of green and blue, zw = how far above it each comes in slowly)
    vec4  dust;                // offset 512  (x = what the depth of a dark structure is multiplied by, 0: none is made darker; yzw = pad)
} ubo;

layout(set = 1, binding = 0) uniform sampler2D uChannel0;
layout(set = 1, binding = 1) uniform sampler2D uChannel1;
layout(set = 1, binding = 2) uniform sampler2D uChannel2;

// Set 2: the star split's stars plate, LINEAR; stretched here by its own colour asinh (finishParams.zw) and never by a
// display lever. A 1x1 placeholder when the frame has no split.
layout(set = 2, binding = 0) uniform sampler2D uStar0;
layout(set = 2, binding = 1) uniform sampler2D uStar1;
layout(set = 2, binding = 2) uniform sampler2D uStar2;

// Set 3: where the picture's dark structures lie (DustMap), one texel for four by four pixels: x = the logarithm of its light over
// the light round it, 0 where it is not darker, y = how bright that light is. A 1x1 placeholder where none is made darker.
layout(set = 3, binding = 0) uniform sampler2D uDust;

const float PI = 3.14159265358979323846;

float mtf(float m, float v) {
    float c = clamp(v, 0.0, 1.0);
    if (v != c) return c;
    return (m - 1.0) * v / ((2.0 * m - 1.0) * v - m);
}

// A pixel at its own luminance (weights w), its colour pulled toward the grey of it only as far as it takes to bring every
// channel into [0, 1]; past white is white, at or below black is black, a pixel in range is as it was. The Luma branch, the
// end of the tone and the star screen all clip through it (Image.ClipKeepingLuminance). Scaling the whole pixel down by its largest channel kept
// the hue but drew a core bluer than its rim darker than the rim, a donut (#2627); zeroing a channel the saturation pushed
// below 0 raised the pixel's luminance above its curve's.
vec3 clipKeepingLuminance(vec3 c, vec3 w) {
    float grey = dot(w, c);
    if (grey >= 1.0) return vec3(1.0);
    if (!(grey > 0.0)) return vec3(0.0);
    float toward = 1.0;
    for (int i = 0; i < 3; i++) {
        if (c[i] > 1.0) toward = min(toward, (1.0 - grey) / (c[i] - grey));
        else if (c[i] < 0.0) toward = min(toward, grey / (grey - c[i]));
    }
    return vec3(grey) + (c - vec3(grey)) * toward;
}

float stretchChannel(float raw, int ch) {
    float norm = raw * ubo.normFactor - ubo.pedestal[ch];
    // Background neutralization: out = norm * g + (1-g)
    norm = norm * ubo.bgNeutralization[ch] + (1.0 - ubo.bgNeutralization[ch]);
    norm = max(norm * ubo.whiteBalance[ch], 0.0);
    float rescaled = (norm - ubo.shadows[ch]) * ubo.rescale[ch];
    return mtf(ubo.midtones[ch], rescaled);
}

// Where the finish applies, from the STRETCHED luminance against the post-stretch background: 0 at and below the
// background, smoothly 1 a quarter of the way to white, easing back to 0 over the last fifth below white. Mirrors
// Image.FinishMask.
float finishMask(float luma, float bg) {
    float span = max(1.0 - bg, 1e-3);
    float lo = clamp((luma - bg) / (0.25 * span), 0.0, 1.0);
    lo = lo * lo * (3.0 - 2.0 * lo);
    float hi = clamp((1.0 - luma) / 0.2, 0.0, 1.0);
    return lo * hi;
}

// The masked finish on one stretched pixel: a smoothstep S-curve on the luminance between the background and white,
// the colour kept, then saturation away from the new luminance, both through finishMask. Mirrors Image.ApplyFinish.
vec3 applyFinish(vec3 c, float contrast, float saturation, float bg) {
    float luma = dot(ubo.lumaWeights.xyz, c);
    float m = finishMask(luma, bg);
    if (m <= 0.0) return c;
    if (contrast > 0.0 && luma > 1e-6) {
        float span = max(1.0 - bg, 1e-3);
        float t = clamp((luma - bg) / span, 0.0, 1.0);
        float curved = t * t * (3.0 - 2.0 * t);
        float target = bg + span * (t + contrast * (curved - t));
        float s = (luma + m * (target - luma)) / luma;
        c *= s;
        luma *= s;
    }
    if (saturation != 1.0) {
        float k = 1.0 + m * (saturation - 1.0);
        c = max(vec3(luma) + (c - vec3(luma)) * k, vec3(0.0));
    }
    return c;
}

// The background reduce on one stretched value: the cubic Hermite through (0,0), (bg, bg c), (0.5, 0.5), (1-bg, 1-bg c),
// (1,1) with finite-difference tangents, the sky point's held to three times each neighbouring secant (monotonic). Mirrors
// Image.ReduceBackgroundValue, the one definition.
float reduceBackground(float v, float bg, float c) {
    if (!(bg > 0.0 && bg < 0.5 && c > 0.0 && c < 1.0)) return v;
    float t = clamp(v, 0.0, 1.0);
    float bgY = bg * c;
    float sOuter = bgY / bg;
    float sInner = (0.5 - bgY) / (0.5 - bg);
    float mBg = min(0.5 * (sOuter + sInner), 3.0 * min(sOuter, sInner));
    float x0, x1, y0, y1, m0, m1;
    if (t <= bg) { x0 = 0.0; x1 = bg; y0 = 0.0; y1 = bgY; m0 = sOuter; m1 = mBg; }
    else if (t <= 0.5) { x0 = bg; x1 = 0.5; y0 = bgY; y1 = 0.5; m0 = mBg; m1 = sInner; }
    else if (t <= 1.0 - bg) { x0 = 0.5; x1 = 1.0 - bg; y0 = 0.5; y1 = 1.0 - bgY; m0 = sInner; m1 = mBg; }
    else { x0 = 1.0 - bg; x1 = 1.0; y0 = 1.0 - bgY; y1 = 1.0; m0 = mBg; m1 = sOuter; }
    float h = x1 - x0;
    float u = (t - x0) / h;
    float u2 = u * u;
    float u3 = u2 * u;
    return (2.0 * u3 - 3.0 * u2 + 1.0) * y0 + (u3 - 2.0 * u2 + u) * h * m0
         + (-2.0 * u3 + 3.0 * u2) * y1 + (u3 - u2) * h * m1;
}

// The background reduce on one colour pixel, as Image.ReduceBackgroundRgb: every channel scaled by what the curve does to
// the brightest, so a reduce changes how bright a pixel is and never its hue (a channel at a time, a bright orange core went
// yellow-white).
vec3 reduceBackgroundRgb(vec3 c, float bg, float k) {
    float m = max(c.r, max(c.g, c.b));
    if (!(m > 0.0)) return c;
    float mc = min(m, 1.0);
    return c * (reduceBackground(mc, bg, k) / mc);
}

// A linear pixel with its two lines taken apart (LinesTakenApart.Of): each colour times a factor, less a share of the colour
// that holds the other line, and a constant that leaves its sky where it is. Three exact zeros are a place no frame reached.
vec3 linesApart(vec3 c) {
    if (ubo.linesOwn.x == 0.0 || (c.r == 0.0 && c.g == 0.0 && c.b == 0.0)) return c;
    return ubo.linesOwn.xyz * c + ubo.linesOther.xyz * vec3(c.g, c.r, c.r) + ubo.linesRest.xyz;
}

// One stretched value of a line through a midtones curve of its own above its sky, which comes in slowly over `gently`; the
// sky and what lies below it stay, and so does white (Image.LineLifted).
float lineLifted(float v, float sky, float gently, float m) {
    if (!(v > sky && v < 1.0)) return v;
    float above = (v - sky) / (1.0 - sky);
    float lifted = 1.0 - (1.0 - (m - 1.0) * above / ((2.0 * m - 1.0) * above - m)) * (1.0 - sky);
    float share = v - sky < gently ? (v - sky) / gently : 1.0;
    return v + share * share * (3.0 - 2.0 * share) * (lifted - v);
}

// The oxygen of a stretched pixel, its green and blue, as bright as its hydrogen (OxygenCurve.Of).
vec3 oxygenLifted(vec3 c) {
    float m = ubo.linesOwn.w;
    if (m == 0.0) return c;
    return vec3(c.r, lineLifted(c.g, ubo.oxygenSky.x, ubo.oxygenSky.z, m), lineLifted(c.b, ubo.oxygenSky.y, ubo.oxygenSky.w, m));
}

// A palette for two lines on a stretched pixel of a colour camera behind a hydrogen and oxygen filter (Image.LayPalette, which says
// where Foraxx's formula is from): red stays hydrogen, and green and blue are the oxygen, two parts green and one part blue, with
// as much of the hydrogen in each as the palette says. Foraxx's green goes by how much of both lines is there. Not a power of zero
// to the zero anywhere: where both is 0 the exponent is 1.
vec3 linesMixed(vec3 c) {
    float oxygen = (2.0 * c.g + c.b) / 3.0;
    float both = clamp(c.r * oxygen, 0.0, 1.0);
    float inGreen = ubo.linesOther.w < 0.0 ? pow(both, 1.0 - both) : ubo.linesOther.w;
    float inBlue = ubo.linesRest.w;
    return vec3(c.r, inGreen * c.r + (1.0 - inGreen) * oxygen, inBlue * c.r + (1.0 - inBlue) * oxygen);
}

// What the four cells round a place count for it in a cubic B-spline, the place u of the way from the second to the third.
vec4 splineShares(float u) {
    float v = 1.0 - u;
    return vec4(v * v * v, ((3.0 * u - 6.0) * u) * u + 4.0, ((3.0 - 3.0 * u) * u + 3.0) * u + 1.0, u * u * u) / 6.0;
}

// The share of its light that a pixel of the brightness `own` keeps (DustMap.Row, DustRow.Of): the map read at the pixel's
// middle as a cubic B-spline over the middles of its cells, its outermost cells going on beyond it. A pixel brighter than what
// lies round the structure, a star in front of it, loses only what the dark behind it loses.
float dustKept(vec2 uv, float own) {
    vec2 at = uv * ubo.imageSize / 4.0 - 0.5;
    vec2 second = floor(at);
    vec4 across = splineShares(at.x - second.x);
    vec4 down = splineShares(at.y - second.y);
    ivec2 last = textureSize(uDust, 0) - 1;
    vec2 cell = vec2(0.0);
    for (int j = 0; j < 4; j++) {
        vec2 row = vec2(0.0);
        for (int i = 0; i < 4; i++) {
            row += across[i] * texelFetch(uDust, clamp(ivec2(second) + ivec2(i - 1, j - 1), ivec2(0), last), 0).xy;
        }
        cell += down[j] * row;
    }
    float kept = cell.x < 0.0 ? min(exp(ubo.dust.x * cell.x), 1.0) : 1.0;
    return own > cell.y ? 1.0 - (1.0 - kept) * cell.y / own : kept;
}

// The background reduce's compression for the post-stretch sky (StretchUniforms.BackgroundReduceCompression): the sky
// level over the sky, at most 1, so a sky already at or below the level is left alone; 1 with no reduce. And the sky
// every later stage pivots on (StretchUniforms.ReducedBackground).
float reduceCompression() {
    float bg = ubo.curvesMidpoint;
    float level = ubo.whiteBalance.w;
    bool on = ubo.stretchMode >= 1 && level > 0.0 && level < 1.0;
    return on && bg > 0.0 && bg < 0.5 ? min(1.0, level / bg) : 1.0;
}

bool hasBackgroundReduce() {
    return reduceCompression() < 1.0;
}

float pivotBackground() {
    return ubo.curvesMidpoint * reduceCompression();
}

float applyCurve(float v, float boost) {
    float bg = pivotBackground();
    float hp = 0.85;
    if (v <= 0.0 || v >= 1.0 || bg <= 0.0 || bg >= hp) return v;
    float sp = bg * (1.0 + 0.1 * boost);
    sp = min(sp, hp - 0.01);
    if (v <= sp) {
        float t = v / sp;
        float darkPower = 1.0 + boost * 3.0;
        return sp * pow(t, darkPower);
    } else if (v < hp) {
        float t = (v - sp) / (hp - sp);
        return sp + (hp - sp) * pow(t, 1.0 / (1.0 + boost));
    } else {
        return v;
    }
}

float applyCurveLUT(float v) {
    // 33 knots at i/32 for i in 0..32. Mirrors Image.ApplyCurveLut on the CPU side:
    // v in [0,1] -> idx in [0,32] -> floor to i in [0,31] -> mix(curveData[i],
    // curveData[i+1], idx-i). The previous implementation clamped i AFTER computing
    // frac, which produced an off-by-one at v=1.0 (returned knot 32 instead of 33).
    // min(31) keeps i in [0,31] and lets frac=1 cleanly select knot 33 at v=1.0.
    v = clamp(v, 0.0, 1.0);
    float idx = v * 32.0;
    int i = min(int(idx), 31);
    float frac = idx - float(i);
    int vi = i / 4;
    int ci = i % 4;
    int vj = (i + 1) / 4;
    int cj = (i + 1) % 4;
    float vi0 = ubo.curveData[vi][ci];
    float vi1 = ubo.curveData[vj][cj];
    return mix(vi0, vi1, frac);
}

float applyHdr(float v, float amount, float knee) {
    if (v <= knee) return v;
    float range = 1.0 - knee;
    float t = (v - knee) / range;
    return knee + range * t / (1.0 + amount * t);
}

vec2 pixelToSky(vec2 pixel) {
    vec2 dp = pixel - ubo.crPix;
    mat2 cd = mat2(ubo.cdCol0.xy, ubo.cdCol1.xy);
    vec2 uv = cd * dp;
    float xi  = uv.x;
    float eta = uv.y;
    float rho = length(uv);
    float ra0 = ubo.crVal.x;
    float dec0 = ubo.crVal.y;
    float sinDec0 = sin(dec0);
    float cosDec0 = cos(dec0);
    if (rho < 1e-10) return ubo.crVal;
    float c = atan(rho);
    float sinC = sin(c);
    float cosC = cos(c);
    // Clamped because asin is UNDEFINED outside [-1, 1] and this argument is only
    // mathematically inside it: rounding in the products and the divide can land a
    // fragment at the pole on 1.0000001, which returns NaN and paints a NaN pixel.
    // skymap_mw.frag already clamps its own asin for this reason; the two had
    // drifted apart.
    float dec = asin(clamp(cosC * sinDec0 + eta * sinC * cosDec0 / rho, -1.0, 1.0));
    // atan(y, x) is UNDEFINED at (0, 0), and this pair reaches it. The rho early return
    // above keeps sinC positive, so the first argument vanishes only where xi is zero;
    // the second then vanishes where dec0 + c = PI/2, which is the fragment sitting on
    // the celestial pole, an ordinary thing for a frame that contains one. Right
    // ascension is undefined at a pole rather than merely hard to compute, so fall back
    // to the frame centre's and let dec, computed above, carry the position.
    float raY = xi * sinC;
    float raX = rho * cosDec0 * cosC - eta * sinDec0 * sinC;
    float raLen = length(vec2(raY, raX));
    float ra  = ra0 + (raLen > 1e-12 ? atan(raY, raX) : 0.0);
    return vec2(ra, dec);
}

// Where a fragment is in the frame's own pixel coordinates: the 0-based centroid frame every WCS
// number is in (crPix included), in which the centre of pixel i is i. A texture coordinate u puts
// the fragment at u * width along the quad, whose pixel i spans [i, i + 1), so the same position is
// half a pixel earlier in the centroid frame. This is the GPU half of the rule the CPU states once
// in WcsAnnotationLayer.ImageToScreen, and the two must keep agreeing: the CPU draws the grid's
// labels where its lines meet the edge of the picture. It used to add ONE instead, from the days a
// WCS carried its header's 1-based CRPIX verbatim, which put the whole grid 1.5 pixels off the sky.
vec2 wcsPixel(vec2 uv) {
    return uv * ubo.imageSize - 0.5;
}

float gridIntensity(vec2 pixel) {
    vec2 sky = pixelToSky(pixel);
    float ra  = sky.x;
    float dec = sky.y;
    // Distance from celestial pole, in radians (= colatitude).
    // Within ~5 arcmin of the pole, suppress grid lines: meridians all
    // converge to a single point and the inner declination circles get
    // arbitrarily small, creating a green moire that hides the sky.
    // The CPU-side WcsAnnotationLayer draws the pole crosshair + a 30'
    // reference ring on top, both well outside this 5' suppression
    // radius so they sit visibly inside the active grid.
    float poleDist = 1.5707963 - abs(dec);
    if (poleDist < 0.00145) {
        return 0.0;
    }
    float raGrid  = ra  / ubo.gridSpacingRA;
    float decGrid = dec / ubo.gridSpacingDec;
    float raFrac  = abs(raGrid  - round(raGrid))  * ubo.gridSpacingRA;
    float decFrac = abs(decGrid - round(decGrid)) * ubo.gridSpacingDec;
    float raWidth = ubo.gridLineWidth / max(cos(dec), 0.01);
    float raLine  = 1.0 - smoothstep(0.0, raWidth,          raFrac);
    float decLine = 1.0 - smoothstep(0.0, ubo.gridLineWidth, decFrac);
    return max(raLine, decLine);
}

// Bilinear Bayer demosaic from single-channel raw mosaic
//
// NO -0.5 HERE, and that is the whole of a bug that shipped: `uv * texSize - 0.5` is the correct
// fragment-centre-to-texel mapping ONLY when you are about to INTERPOLATE between px and px+1 using
// fract() as the weight. This is a nearest fetch -- the fractional part is never used -- so the -0.5
// is a pure half-texel shift, and floor(t - 0.5) == i paints mosaic pixel i over the screen band
// [i+0.5, i+1.5) instead of [i, i+1). The picture then sits half a pixel down-right of everything
// drawn in image coordinates on top of it, which is what made every star-detection circle look
// up-left of its blob. It is a DISPLAY-only error: nothing in detection, plate solving or stacking
// goes through this shader, and being constant it is invisible to all three anyway. The CPU mirror
// (Image.BilinearInterpolateColorFast) has always been centred on (x, y), i.e. correct.
//
// The -0.5 in debayerMono is NOT this and must stay -- see there.
// Index i of n reflected about the ends (0 and n-1, each read once): the reflection is even about 0
// and repeats every 2(n-1), so abs and a remainder on non-negatives place any i. A tap outside the
// mosaic then reads its OWN colour, since the mirror keeps the parity a Bayer colour alternates by;
// clamping to the edge read the neighbouring colour and mixed colours along a 2px border wherever
// the colours' levels differ (#1258). Mirrors SerImaging.At / Image.AtMirrored.
int mirrorIndex(int i, int n) {
    if (n <= 1) {
        return 0;
    }
    int period = 2 * (n - 1);
    int j = abs(i) % period;
    return j < n ? j : period - j;
}

// A texel of the raw mosaic, mirrored at its edge. texelFetch does NOT clamp coordinates, and outside
// the image it is undefined.
float rawAt(ivec2 p) {
    ivec2 size = ivec2(ubo.imageSize);
    return texelFetch(uChannel0, ivec2(mirrorIndex(p.x, size.x), mirrorIndex(p.y, size.y)), 0).r;
}

vec3 debayerBilinear(vec2 uv) {
    vec2 texSize = ubo.imageSize;
    ivec2 px = ivec2(floor(uv * texSize));
    int offX = ubo.bayerPat % 65536;
    int offY = ubo.bayerPat / 65536;
    int bx = (px.x + offX) % 2;
    int by = (px.y + offY) % 2;

    // Through rawAt: a bare texelFetch one texel past the edge read undefined values along the border.
    float cc = rawAt(px);
    float n  = rawAt(px + ivec2( 0,-1));
    float s  = rawAt(px + ivec2( 0, 1));
    float e  = rawAt(px + ivec2( 1, 0));
    float w  = rawAt(px + ivec2(-1, 0));
    float ne = rawAt(px + ivec2( 1,-1));
    float nw = rawAt(px + ivec2(-1,-1));
    float se = rawAt(px + ivec2( 1, 1));
    float sw = rawAt(px + ivec2(-1, 1));

    float rr, gg, bb;
    if (bx == 0 && by == 0) {
        rr = cc;
        gg = (n + s + e + w) * 0.25;
        bb = (ne + nw + se + sw) * 0.25;
    } else if (bx == 1 && by == 1) {
        bb = cc;
        gg = (n + s + e + w) * 0.25;
        rr = (ne + nw + se + sw) * 0.25;
    } else if (bx == 1 && by == 0) {
        gg = cc;
        rr = (w + e) * 0.5;
        bb = (n + s) * 0.5;
    } else {
        gg = cc;
        bb = (w + e) * 0.5;
        rr = (n + s) * 0.5;
    }
    return vec3(rr, gg, bb);
}

// Malvar-He-Cutler (2004) gradient-corrected linear demosaic. The exact CPU mirror lives in
// Image.DebayerMHCAsync and SharpAstro.Ser SerImaging.DebayerMhc -- same 5x5 kernels, each
// summing to 8 (x0.125 = unity gain, no brightness shift). Clamped to [0,1] to match the CPU
// display reference. Bilinear-class cost, far fewer edge zipper / false-colour artifacts.
//
// held (mode 5, DebayerAlgorithm.MHCHeld): each filled-in value is then kept between the lowest and
// highest of the same-colour photosites beside it, all of them fetched already. Image.HeldBetween is
// the CPU mirror, MHC_HOLD_MARGIN its MhcHoldMargin.
const float MHC_HOLD_MARGIN = 0.15;

float heldBetween(float v, float a, float b) {
    float lo = min(a, b);
    float hi = max(a, b);
    return min(max(v, lo), hi + MHC_HOLD_MARGIN * (hi - lo));
}

float heldBetween4(float v, float a, float b, float c, float d) {
    return heldBetween(v, min(min(a, b), min(c, d)), max(max(a, b), max(c, d)));
}

vec3 debayerMhc(vec2 uv, bool held) {
    vec2 texSize = ubo.imageSize;
    // Nearest fetch, so no -0.5: see debayerBilinear.
    ivec2 px = ivec2(floor(uv * texSize));
    int offX = ubo.bayerPat % 65536;
    int offY = ubo.bayerPat / 65536;
    int bx = (px.x + offX) % 2;
    int by = (px.y + offY) % 2;

    float c  = rawAt(px);
    float n  = rawAt(px + ivec2( 0,-1));
    float s  = rawAt(px + ivec2( 0, 1));
    float e  = rawAt(px + ivec2( 1, 0));
    float w  = rawAt(px + ivec2(-1, 0));
    float nn = rawAt(px + ivec2( 0,-2));
    float ss = rawAt(px + ivec2( 0, 2));
    float ee = rawAt(px + ivec2( 2, 0));
    float ww = rawAt(px + ivec2(-2, 0));
    float ne = rawAt(px + ivec2( 1,-1));
    float nw = rawAt(px + ivec2(-1,-1));
    float se = rawAt(px + ivec2( 1, 1));
    float sw = rawAt(px + ivec2(-1, 1));

    float orthoNear = n + s + e + w;
    float orthoFar  = nn + ss + ee + ww;
    float diag      = ne + nw + se + sw;

    // Green at a red/blue site (alpha = 1/2).
    float gAtRB  = (4.0 * c + 2.0 * orthoNear - orthoFar) * 0.125;
    // Red at a blue site / blue at a red site (gamma = 3/4); same-colour neighbours are the diagonals.
    float diagRB = (6.0 * c + 2.0 * diag - 1.5 * orthoFar) * 0.125;
    // Red/blue at a green site, same-colour neighbours in the same ROW (beta = 5/8).
    float hG = (5.0 * c + 4.0 * (w + e) - diag + 0.5 * (nn + ss) - (ww + ee)) * 0.125;
    // Red/blue at a green site, same-colour neighbours in the same COLUMN.
    float vG = (5.0 * c + 4.0 * (n + s) - diag + 0.5 * (ww + ee) - (nn + ss)) * 0.125;

    if (held) {
        gAtRB  = heldBetween4(gAtRB, n, s, w, e);
        diagRB = heldBetween4(diagRB, nw, ne, sw, se);
        hG = heldBetween(hG, w, e);
        vG = heldBetween(vG, n, s);
    }

    float rr, gg, bb;
    if (bx == 0 && by == 0) {          // red site
        rr = c;  gg = gAtRB;  bb = diagRB;
    } else if (bx == 1 && by == 1) {   // blue site
        bb = c;  gg = gAtRB;  rr = diagRB;
    } else if (bx == 1 && by == 0) {   // green on a red row: red horizontal, blue vertical
        gg = c;  rr = hG;  bb = vG;
    } else {                            // green on a blue row: blue horizontal, red vertical
        gg = c;  bb = hG;  rr = vG;
    }
    return clamp(vec3(rr, gg, bb), 0.0, 1.0);
}

// ---------------------------------------------------------------------------------------------
// Variable Number of Gradients (VNG). The exact CPU mirror is Image.DebayerVNGAsync and its four
// Interpolate*VNG helpers, in the same way debayerMhc above mirrors Image.DebayerMHCAsync: every
// direction, weight, 1.5 threshold factor and epsilon below is transcribed from there, so what the
// screen shows and what a Save writes are the same demosaic rather than two that merely agree on
// average. VNG is what the viewer defaults to because it is the one algorithm here that leaves no
// dark rim around a bright star core -- measured on a real CR3, ring dip -0.36% against MHC's
// +2.86% -- while still resolving colour better than plain bilinear (fringe 1.35% vs 3.89%).
//
// The idea: interpolate along the directions the image is SMOOTH in and ignore the ones it has an
// edge in. Each candidate direction contributes a gradient and a value; the smallest gradient sets
// a threshold at 1.5x itself, and the directions inside it are averaged. A flat neighbourhood keeps
// all of them (an average, like bilinear); an edge keeps only the ones running along it, which is
// what stops the interpolator reaching across a star's rim and pulling the background inwards.
//
// THE EPSILONS ARE ABSOLUTE, so this is only correct on a mosaic normalised to [0, 1]. Both callers
// are: AstroImageDocument normalises on load and uploads that texture, and DisplayRasterExport
// debayers that same normalised image. Feeding it raw ADU would drown the 0.01 floor and turn every
// direction test into a coin toss on noise.
// ---------------------------------------------------------------------------------------------

// Frame border, within two pixels of an edge: the CPU's VNG inner loop is inset by that much and
// the rim is filled by Image.ProcessEdgePixels instead, which averages every same-colour sample in
// the clipped 5x5 window (BilinearInterpolateColorFast -- not a bilinear filter, despite the name).
// Transcribed literally, window clipping included, rather than leaning on rawAt's mirror: the mirror
// would be defensible on its own but would disagree with the CPU at the one place the difference
// is easiest to see, a 2px band along all four edges.
vec3 vngEdge(ivec2 p, vec3 knownMask) {
    ivec2 m = ivec2(ubo.imageSize) - ivec2(1, 1);
    ivec2 lo = max(p - ivec2(2, 2), ivec2(0, 0));
    ivec2 hi = min(p + ivec2(2, 2), m);
    int offX = ubo.bayerPat % 65536;
    int offY = ubo.bayerPat / 65536;

    vec3 sum = vec3(0.0);
    vec3 count = vec3(0.0);
    for (int y = lo.y; y <= hi.y; y++) {
        for (int x = lo.x; x <= hi.x; x++) {
            int nx = (x + offX) % 2;
            int ny = (y + offY) % 2;
            bool isRed  = (nx == 0 && ny == 0);
            bool isBlue = (nx == 1 && ny == 1);
            vec3 hit = vec3(isRed ? 1.0 : 0.0, (isRed || isBlue) ? 0.0 : 1.0, isBlue ? 1.0 : 0.0);
            sum += hit * texelFetch(uChannel0, ivec2(x, y), 0).r;
            count += hit;
        }
    }

    // The known channel takes the raw sample verbatim; only the other two are interpolated, exactly
    // as ProcessEdgePixel's `if (c != knownColor)` does.
    vec3 avg = sum / max(count, vec3(1.0));
    return clamp(mix(avg, vec3(texelFetch(uChannel0, p, 0).r), knownMask), 0.0, 1.0);
}

// Green at a red or blue site. Four cardinal directions over a 5-tap cross; the value corrects the
// near green by half the same-colour slope. Mirrors InterpolateGreenAtRBVNG, which is the ONE helper
// with no epsilon on its threshold.
//
// EVERY GRADIENT TERM COMPARES TWO SAMPLES OF THE SAME COLOUR, which is what makes it a gradient:
// zero on a flat field whatever the sky's colour. This used to be |2g - v - c|, i.e. 2*(green -
// centre) on a flat field -- a colour difference, and an affine function of the value it selects
// (val = c + signed_grad/2), so "keep the smallest gradient" meant "keep the value nearest the centre
// pixel's own level". Measured on a real OSC sub (SV605CC GRBG; R 1472, G 2680, B 2888 ADU) green
// read 2779 at blue sites and correctly at red ones -- blue sits near green so the threshold really
// selected, red sits far so every direction cleared it. Blue sites are alternate rows AND columns, so
// that landed as a two-pixel alternation on both axes: the fine stripes at 1:1, 6.4 display levels
// against 12 of pixel noise, thirty times what MHC and AHD show on the same frame.
float vngGreenAtRB(ivec2 p, float c) {
    vec4 g = vec4(rawAt(p + ivec2( 0, -1)), rawAt(p + ivec2( 0, 1)),
                  rawAt(p + ivec2(-1,  0)), rawAt(p + ivec2( 1, 0)));
    vec4 v = vec4(rawAt(p + ivec2( 0, -2)), rawAt(p + ivec2( 0, 2)),
                  rawAt(p + ivec2(-2,  0)), rawAt(p + ivec2( 2, 0)));

    // Green variation ACROSS each axis, shared by the two directions along it: what lets an edge
    // running one way rule out the pair running the other way. Green-to-green, so zero when flat.
    float gVert = abs(g.x - g.y);
    float gHoriz = abs(g.z - g.w);

    // Per direction, the centre's OWN colour two away. Centre-to-centre, so zero when flat.
    vec4 grad = abs(v - vec4(c)) + vec4(gVert, gVert, gHoriz, gHoriz);
    vec4 val = g + (vec4(c) - v) * 0.5;

    float threshold = min(min(grad.x, grad.y), min(grad.z, grad.w)) * 1.5;
    vec4 keep = step(grad, vec4(threshold));
    float count = dot(keep, vec4(1.0));
    return count > 0.0 ? dot(keep, val) / count : val.x;
}

// Red or blue at a green site whose same-colour neighbours lie in the same ROW.
// Mirrors InterpolateHorizontalVNG. The candidates are not the centre's colour, so the gradient is
// taken on the GREEN two away -- same colour as the centre, zero on a flat field. See vngGreenAtRB.
float vngHorizontal(ivec2 p, float c) {
    vec2 n = vec2(rawAt(p + ivec2(-1, 0)), rawAt(p + ivec2(1, 0)));
    vec2 grad = abs(vec2(rawAt(p + ivec2(-2, 0)), rawAt(p + ivec2(2, 0))) - vec2(c));
    float threshold = min(grad.x, grad.y) * 1.5 + 0.01;
    vec2 keep = step(grad, vec2(threshold));
    float count = keep.x + keep.y;
    return count > 0.0 ? dot(keep, n) / count : (n.x + n.y) * 0.5;
}

// The transpose of the above: same-colour neighbours in the same COLUMN.
// Mirrors InterpolateVerticalVNG.
float vngVertical(ivec2 p, float c) {
    vec2 n = vec2(rawAt(p + ivec2(0, -1)), rawAt(p + ivec2(0, 1)));
    vec2 grad = abs(vec2(rawAt(p + ivec2(0, -2)), rawAt(p + ivec2(0, 2))) - vec2(c));
    float threshold = min(grad.x, grad.y) * 1.5 + 0.01;
    vec2 keep = step(grad, vec2(threshold));
    float count = keep.x + keep.y;
    return count > 0.0 ? dot(keep, n) / count : (n.x + n.y) * 0.5;
}

// Red at a blue site (or blue at a red one): the same-colour neighbours are the four diagonals.
// Each diagonal's gradient adds the difference between the two GREENS flanking it, which is the
// part that makes this better than a diagonal average -- green is sampled twice as densely, so it
// is the only channel that can tell a real edge from chroma noise at this scale.
// Mirrors InterpolateDiagonalVNG.
float vngDiagonal(ivec2 p, float c) {
    vec4 d = vec4(rawAt(p + ivec2(-1, -1)), rawAt(p + ivec2( 1, -1)),
                  rawAt(p + ivec2(-1,  1)), rawAt(p + ivec2( 1,  1)));   // NW, NE, SW, SE
    float gN = rawAt(p + ivec2( 0, -1));
    float gS = rawAt(p + ivec2( 0,  1));
    float gW = rawAt(p + ivec2(-1,  0));
    float gE = rawAt(p + ivec2( 1,  0));

    // Same-colour again: the diagonal TWO away carries the centre's own colour, while the candidates
    // one away do not. |candidate - centre| was red-minus-blue, 1416 ADU of pure colour on the frame
    // this was found on -- so large that the 1.5x threshold admitted all four and nothing selected.
    vec4 d2 = vec4(rawAt(p + ivec2(-2, -2)), rawAt(p + ivec2( 2, -2)),
                   rawAt(p + ivec2(-2,  2)), rawAt(p + ivec2( 2,  2)));
    vec4 grad = abs(d2 - vec4(c))
              + abs(vec4(gN, gN, gS, gS) - vec4(gW, gE, gW, gE));

    float threshold = min(min(grad.x, grad.y), min(grad.z, grad.w)) * 1.5 + 0.01;
    vec4 keep = step(grad, vec4(threshold));
    float count = dot(keep, vec4(1.0));
    return count > 0.0 ? dot(keep, d) / count : dot(d, vec4(0.25));
}

// Nearest fetch, so no -0.5: see debayerBilinear.
vec3 debayerVng(vec2 uv) {
    ivec2 px = ivec2(floor(uv * ubo.imageSize));
    int offX = ubo.bayerPat % 65536;
    int offY = ubo.bayerPat / 65536;
    int bx = (px.x + offX) % 2;
    int by = (px.y + offY) % 2;

    bool redSite = (bx == 0 && by == 0);
    bool blueSite = (bx == 1 && by == 1);
    vec3 knownMask = vec3(redSite ? 1.0 : 0.0, (redSite || blueSite) ? 0.0 : 1.0, blueSite ? 1.0 : 0.0);

    ivec2 m = ivec2(ubo.imageSize) - ivec2(1, 1);
    if (px.x < 2 || px.y < 2 || px.x > m.x - 2 || px.y > m.y - 2) {
        return vngEdge(px, knownMask);
    }

    float c = rawAt(px);
    float rr, gg, bb;
    if (redSite) {
        rr = c;  gg = vngGreenAtRB(px, c);  bb = vngDiagonal(px, c);
    } else if (blueSite) {
        bb = c;  gg = vngGreenAtRB(px, c);  rr = vngDiagonal(px, c);
    } else if (by == 0) {              // green on a red row: red neighbours horizontal, blue vertical
        gg = c;  rr = vngHorizontal(px, c);  bb = vngVertical(px, c);
    } else {                           // green on a blue row: blue horizontal, red vertical
        gg = c;  bb = vngHorizontal(px, c);  rr = vngVertical(px, c);
    }
    // Clamped like debayerMhc: the green-at-RB correction extrapolates and can overshoot [0, 1].
    return clamp(vec3(rr, gg, bb), 0.0, 1.0);
}

// No demosaic: the raw mosaic value at each pixel, shown as grey -- reveals the CFA checkerboard.
// Nearest fetch, so no -0.5: see debayerBilinear.
float debayerRaw(vec2 uv) {
    return rawAt(ivec2(floor(uv * ubo.imageSize)));
}

// Monochrome debayer: average the 2x2 Bayer quad to one luminance-ish grey value. Mirrors
// Image.DebayerBilinearMonoAsync (current + right + down + down-right, /4).
//
// KEEP THE -0.5. It looks like the one deleted from debayerBilinear above and is the opposite: it is
// not a texel-centre convention, it is the BilinearMonoGridOffset correction applied at display time.
// The quad starting at px has its centre at px + 0.5, so the value belongs half a pixel down-right of
// the texel it is stored in -- exactly why Image.StarDetection shifts mono-measured centroids by
// +0.5 to express them in mosaic coordinates. Sampling at floor(uv*S - 0.5) picks the quad whose
// CENTRE is nearest this fragment, which cancels that half pixel and puts the grey image on the same
// grid as the colour ones. A 2x2 average cannot be phase-correct on the integer grid by any other
// means, so removing this would tilt mono the other way rather than fix anything.
float debayerMono(vec2 uv) {
    ivec2 px = ivec2(floor(uv * ubo.imageSize - 0.5));
    return (rawAt(px) + rawAt(px + ivec2(1, 0)) + rawAt(px + ivec2(0, 1)) + rawAt(px + ivec2(1, 1))) * 0.25;
}

// Superpixel: each PATTERN-ALIGNED 2x2 quad is one R, two G and one B, so this is a half-resolution
// colour image with no interpolation in it -- and therefore no 2-texel period left to alias against
// the screen grid. That is the whole reason it exists: every interpolating demosaic above keeps a
// checkerboard of noise texture at the CFA period (native photosites carry full variance, the
// interpolated ones less), and sampling that once per screen pixel below 100% beats with the grid at
// 1/(zoom - 0.5): a square lattice near fit zoom, a fine mesh in the 50-60% band. What N.I.N.A. and
// PixInsight previews do at these zooms.
//
// Unlike debayerMono the quad is NOT the one nearest the fragment; it is the one the fragment's
// texel belongs to, anchored on the red corner, because a quad that straddled two pattern periods
// would put a G on the R tap. The quad's centre sits half a texel down-right of its red corner,
// which at the zooms this is chosen for (texelsPerPixel >= 2) is at most a quarter of a screen pixel.
vec3 debayerSuperpixel(vec2 uv) {
    ivec2 px = ivec2(floor(uv * ubo.imageSize));
    int offX = ubo.bayerPat % 65536;
    int offY = ubo.bayerPat / 65536;
    ivec2 q = px - ivec2((px.x + offX) % 2, (px.y + offY) % 2); // the quad's red corner
    float r = rawAt(q);
    float g = (rawAt(q + ivec2(1, 0)) + rawAt(q + ivec2(0, 1))) * 0.5;
    float b = rawAt(q + ivec2(1, 1));
    return vec3(r, g, b);
}

// The colour demosaic the mode asks for: 1 = MHC, 4 = VNG, 5 = MHC held, else bilinear (fallback).
vec3 debayerColour(vec2 uv, int dm) {
    return (dm == 1 || dm == 5) ? debayerMhc(uv, dm == 5)
         : (dm == 4) ? debayerVng(uv)
         : debayerBilinear(uv);
}

// The colour demosaic at the resolution the SCREEN is asking for. One demosaic sample per screen
// pixel is only right at 100% and above; below it the mosaic is being subsampled and its CFA-period
// noise texture aliases (see debayerSuperpixel). At half zoom and below the superpixel image is the
// exact half-res answer; between half and full, four demosaic samples a quarter of a screen pixel
// apart are averaged -- a 2x2 box over the screen pixel's footprint, enough to break the beat.
vec3 debayerForZoom(vec2 uv, int dm) {
    float tpp = ubo.stretchBlend.w; // mosaic texels per screen pixel; 0 = not supplied = 1
    if (tpp >= 2.0) {
        return debayerSuperpixel(uv);
    }
    if (tpp > 1.0) {
        // Half a TEXEL either side, not a fraction of the screen pixel: the demosaics fetch by
        // floor(), so taps that fall inside one mosaic texel are the same sample and average
        // nothing (at 76% a quarter-pixel spread is 0.33 texel -- the mesh stayed). At +-0.5 the
        // pair always straddles two adjacent texels, a 2x2 texel box centred on the fragment,
        // which covers the whole 2-texel CFA period whatever the zoom in this band.
        vec2 d = vec2(0.5) / ubo.imageSize;
        return 0.25 * (debayerColour(uv + vec2(-d.x, -d.y), dm)
                     + debayerColour(uv + vec2( d.x, -d.y), dm)
                     + debayerColour(uv + vec2(-d.x,  d.y), dm)
                     + debayerColour(uv + vec2( d.x,  d.y), dm));
    }
    return debayerColour(uv, dm);
}

void main() {
    // gridEnabled == 2: draw the GRID AND NOTHING ELSE, over whatever is already in the framebuffer.
    // The quad is the pane rather than the picture, and its texture coordinates run outside [0, 1] --
    // pixelToSky is a linear map followed by a deprojection, so it extrapolates to virtual image
    // pixels beyond the sensor exactly as it interpolates inside it. That is what lets ONE grid, at
    // this shader's per-pixel density, span the sky behind a photograph and the photograph itself
    // instead of stopping at its edge. Every sample outside a grid line is transparent (the pipeline
    // blends), so nothing else on the pane is disturbed.
    if (ubo.gridEnabled == 2) {
        float gridOnly = gridIntensity(wcsPixel(vTexCoord));
        FragColor = vec4(ubo.gridColor.rgb, gridOnly * ubo.gridColor.a);
        return;
    }

    int src = ubo.imgSource;
    // RawBayer demosaic mode (stretchBlend.z): 0 = bilinear colour, 1 = MHC colour, 2 = raw mosaic,
    // 3 = mono, 4 = VNG colour, 5 = MHC colour held between its neighbours.
    int dm = (src == 2) ? int(ubo.stretchBlend.z) : -1;
    // Raw passthrough and mono both yield a single grey value -> route them through the mono stretch
    // path so they render as true greyscale (the per-channel colour stretch would tint an equal RGB triple).
    bool rawBayerGrey = (dm == 2 || dm == 3);
    float r, g, b;

    if (src == 2 && !rawBayerGrey) {
        // Colour, at the resolution the zoom asks for -- see debayerForZoom.
        vec3 rgb = debayerForZoom(vTexCoord, dm);
        r = rgb.r; g = rgb.g; b = rgb.b;
    } else if (rawBayerGrey) {
        r = (dm == 2) ? debayerRaw(vTexCoord) : debayerMono(vTexCoord);
        g = r; b = r;
    } else if (src == 1 || ubo.channelCount < 3) {
        r = texture(uChannel0, vTexCoord).r;
        g = r; b = r;
    } else {
        r = texture(uChannel0, vTexCoord).r;
        g = texture(uChannel1, vTexCoord).r;
        b = texture(uChannel2, vTexCoord).r;
    }

    // Mono path (also covers the RawBayer raw / mono greyscale modes)
    if ((src <= 1 && ubo.channelCount < 3) || rawBayerGrey) {
        if (ubo.stretchMode >= 1) {
            r = stretchChannel(r, 0);
        }
        if (hasBackgroundReduce()) {
            r = reduceBackground(r, ubo.curvesMidpoint, reduceCompression());
        }
        if (ubo.dust.x > 0.0) {
            r *= dustKept(vTexCoord, r);
        }
        // The curve at the boost's strength, off at zero in either mode: the spline moves the value that far toward the
        // S-curve (Image.ApplyCurveLut with a strength), the power-law is the boost.
        if (ubo.curvesBoost > 0.0) {
            r = ubo.curvesMode == 1 ? r + ubo.curvesBoost * (applyCurveLUT(r) - r) : applyCurve(r, ubo.curvesBoost);
        }
        if (ubo.hdrAmount > 0.0) {
            r = applyHdr(r, ubo.hdrAmount, ubo.hdrKnee);
        }
        if (ubo.finishParams.x > 0.0) {
            r = applyFinish(vec3(r), ubo.finishParams.x, 1.0, pivotBackground()).r;
        }
        float nsMono = ubo.stretchBlend.y;
        if (nsMono != 1.0 && nsMono > 0.0) {
            r *= nsMono;
        }
        r = clamp(r, 0.0, 1.0);
        if (ubo.gridEnabled != 0) {
            float grid = gridIntensity(wcsPixel(vTexCoord));
            vec3 gridColor = vec3(0.0, 0.8, 0.0);
            FragColor = vec4(
                mix(r, gridColor.r, grid * 0.45),
                mix(r, gridColor.g, grid * 0.45),
                mix(r, gridColor.b, grid * 0.45),
                1.0);
        } else {
            FragColor = vec4(r, r, r, 1.0);
        }
        return;
    }

    // RGB path
    // A palette's look takes the lines apart in the linear pixel, before anything else is done to it.
    vec3 apart = linesApart(vec3(r, g, b));
    r = apart.r; g = apart.g; b = apart.b;

    // stretchMode values are the C# StretchMode enum cast to int:
    //   0 = None (passthrough), 1 = Linked, 2 = Unlinked, 3 = Luma.
    // Linked and Unlinked both use per-channel stretchChannel; the difference is
    // already encoded in the per-channel uniforms. Linked writes ONE curve into all
    // three slots (the shared-curve STF: the white balance then survives as colour);
    // Unlinked writes each channel's own auto-normalised curve (which absorbs the
    // auto calibration and neutralises the background). See StretchSolver.
    // Luma is its own pipeline.
    if (ubo.stretchMode == 1 || ubo.stretchMode == 2) {
        r = stretchChannel(r, 0);
        g = stretchChannel(g, 1);
        b = stretchChannel(b, 2);
    } else if (ubo.stretchMode == 3) {
        // Capture raw values *before* we trample r/g/b. The optional per-channel
        // linked branch below also needs them.
        float rawR = r;
        float rawG = g;
        float rawB = b;

        float nr = rawR * ubo.normFactor;
        float ng = rawG * ubo.normFactor;
        float nb = rawB * ubo.normFactor;
        // Background neutralisation, then white balance, as stretchChannel does: the Luma curve is solved against both.
        float prr = max(((nr - ubo.pedestal[0]) * ubo.bgNeutralization[0] + (1.0 - ubo.bgNeutralization[0])) * ubo.whiteBalance[0], 0.0);
        float prg = max(((ng - ubo.pedestal[1]) * ubo.bgNeutralization[1] + (1.0 - ubo.bgNeutralization[1])) * ubo.whiteBalance[1], 0.0);
        float prb = max(((nb - ubo.pedestal[2]) * ubo.bgNeutralization[2] + (1.0 - ubo.bgNeutralization[2])) * ubo.whiteBalance[2], 0.0);
        float Ynorm = ubo.lumaWeights.x * prr + ubo.lumaWeights.y * prg + ubo.lumaWeights.z * prb;
        // The colour is kept above the BLACK POINT (the curve's shadow), not the pedestal: a channel's ratio is its signal's,
        // not its signal plus the sky every pixel shares. Mirrors Image.StretchLumaPixelCpu.
        float lumaShadow = ubo.lumaStretch.x;
        float yAbove = Ynorm - lumaShadow;
        float Yp = mtf(ubo.lumaStretch.y, yAbove * ubo.lumaStretch.z);
        float ar = max(prr - lumaShadow, 0.0);
        float ag = max(prg - lumaShadow, 0.0);
        float ab = max(prb - lumaShadow, 0.0);
        float scale = yAbove > 1e-7 ? Yp / yAbove : 0.0;
        // Past the top the colour cannot be kept at this brightness: the luminance is kept (clipKeepingLuminance, #2627).
        vec3 lumaC = clipKeepingLuminance(vec3(ar, ag, ab) * scale, ubo.lumaWeights.xyz);
        float lumaR = clamp(lumaC.r, 0.0, 1.0);
        float lumaG = clamp(lumaC.g, 0.0, 1.0);
        float lumaB = clamp(lumaC.b, 0.0, 1.0);

        // Optional blend with the per-channel linked branch. ubo.shadows/midtones/rescale
        // hold the per-channel linked params in Luma mode (the producer always populates
        // both LumaStretch and the per-channel linked stats). lumaBlend == 1 short-circuits
        // to the pure-luma result -- same numbers as before this field existed.
        float lb = clamp(ubo.stretchBlend.x, 0.0, 1.0);
        if (lb < 1.0) {
            float linkR = stretchChannel(rawR, 0);
            float linkG = stretchChannel(rawG, 1);
            float linkB = stretchChannel(rawB, 2);
            r = mix(linkR, lumaR, lb);
            g = mix(linkG, lumaG, lb);
            b = mix(linkB, lumaB, lb);
        } else {
            r = lumaR;
            g = lumaG;
            b = lumaB;
        }
    } else {
        // stretchMode == 0 (None / linear): no stretch curve to carry the WB multiply, so apply
        // WhiteBalance directly. stretchChannel already applies it for modes 1/2/3, so this only
        // runs for None and never double-applies. Neutral WB leaves the passthrough unchanged.
        r = max(r * ubo.whiteBalance[0], 0.0);
        g = max(g * ubo.whiteBalance[1], 0.0);
        b = max(b * ubo.whiteBalance[2], 0.0);
    }

    // The palette mixes what the stretch gave, before anything else is done to it.
    if (ubo.bgNeutralization.w > 0.5) {
        vec3 mixed = linesMixed(oxygenLifted(vec3(r, g, b)));
        r = mixed.r; g = mixed.g; b = mixed.b;
    }

    // The background reduce, straight after the stretch (Image.ReduceBackgroundRgb, anchored on the post-stretch sky): the
    // whole pixel scaled by the curve's answer for its brightest channel, so the hue stays the stretch's.
    if (hasBackgroundReduce()) {
        vec3 reduced = reduceBackgroundRgb(vec3(r, g, b), ubo.curvesMidpoint, reduceCompression());
        r = reduced.r; g = reduced.g; b = reduced.b;
    }
    // The dark structures, before the tone: the whole pixel by one factor, so the hue stays (DustRow.Of).
    if (ubo.dust.x > 0.0) {
        float kept = dustKept(vTexCoord, (r + g + b) / 3.0);
        r *= kept; g *= kept; b *= kept;
    }
    // The curve at the boost's strength, off at zero in either mode: the spline moves each value that far toward the
    // S-curve (Image.ApplyCurveLut with a strength), the power-law is the boost.
    if (ubo.curvesBoost > 0.0) {
        if (ubo.curvesMode == 1) {
            r += ubo.curvesBoost * (applyCurveLUT(r) - r);
            g += ubo.curvesBoost * (applyCurveLUT(g) - g);
            b += ubo.curvesBoost * (applyCurveLUT(b) - b);
        } else {
            r = applyCurve(r, ubo.curvesBoost);
            g = applyCurve(g, ubo.curvesBoost);
            b = applyCurve(b, ubo.curvesBoost);
        }
    }
    if (ubo.hdrAmount > 0.0) {
        r = applyHdr(r, ubo.hdrAmount, ubo.hdrKnee);
        g = applyHdr(g, ubo.hdrAmount, ubo.hdrKnee);
        b = applyHdr(b, ubo.hdrAmount, ubo.hdrKnee);
    }
    if (ubo.finishParams.x > 0.0 || ubo.finishParams.y != 1.0) {
        vec3 finished = applyFinish(vec3(r, g, b), ubo.finishParams.x, ubo.finishParams.y, pivotBackground());
        r = finished.r; g = finished.g; b = finished.b;
    }

    // Post-stretch normalize -- producer predicts max via Image.PredictPostStretchMaxScale
    // and stamps stretchBlend.y. Default 1.0 = no-op; only > 1 when the predicted peak
    // sits below 1 (e.g. HDR knee or S-curve compresses highlights).
    float ns = ubo.stretchBlend.y;
    if (ns != 1.0 && ns > 0.0) {
        r *= ns; g *= ns; b *= ns;
    }

    // What the tone drove past white, by more saturation or by the normalise, is drawn at its own luminance and gives up only as
    // much colour as it must (clipKeepingLuminance, #2627), before any stars are screened over it.
    if (max(r, max(g, b)) > 1.0) {
        vec3 inRange = clipKeepingLuminance(vec3(r, g, b), ubo.lumaWeights.xyz);
        r = inRange.r; g = inRange.g; b = inRange.b;
    }

    // The star split, as ScreenedStars.Display: magenta out (green up to the lesser of red and blue), the CLI's colour
    // asinh (every channel times the one factor its Rec.709 luminance gives, Image.AsinhLumaScale), the stars' own
    // saturation about their luminance, and a clip that keeps a core's luminance (clipKeepingLuminance, #2627); then screened
    // over everything the starless picture took, 1 - (1 - a)(1 - s), as the CLI's --dual-stretch recombines
    // (Image.ScreenStars).
    if (ubo.finishParams.z > 0.0) {
        const vec3 starLuma = vec3(0.2126, 0.7152, 0.0722);
        float beta = ubo.finishParams.z;
        vec3 lin = vec3(texture(uStar0, vTexCoord).r, texture(uStar1, vTexCoord).r, texture(uStar2, vTexCoord).r);
        lin.g = max(lin.g, min(lin.r, lin.b));
        vec3 st;
        if (ubo.lumaWeights.w > 0.5) {
            // SETI's Star Stretch on each channel at slope beta = 3^amount (ScreenedStars.StarStretch).
            vec3 x = max(lin, vec3(0.0));
            st = beta * x / ((beta - 1.0) * x + vec3(1.0));
        } else {
            float sl = dot(starLuma, lin);
            float k = sl < 1e-5 ? beta * ubo.finishParams.w : asinh(sl * beta) * ubo.finishParams.w / sl;
            st = lin * k;
        }
        float sy = dot(starLuma, st);
        vec3 s = clipKeepingLuminance(vec3(sy) + (st - vec3(sy)) * ubo.lumaStretch.w, starLuma);
        vec3 a = clamp(vec3(r, g, b), 0.0, 1.0);
        vec3 c = a + s * (vec3(1.0) - a);
        r = c.r; g = c.g; b = c.b;
    }

    if (ubo.gridEnabled != 0) {
        float grid = gridIntensity(wcsPixel(vTexCoord));
        float gridA = grid * ubo.gridColor.a;
        r = mix(r, ubo.gridColor.r, gridA);
        g = mix(g, ubo.gridColor.g, gridA);
        b = mix(b, ubo.gridColor.b, gridA);
    }

    FragColor = vec4(clamp(r, 0.0, 1.0), clamp(g, 0.0, 1.0), clamp(b, 0.0, 1.0), 1.0);
}
