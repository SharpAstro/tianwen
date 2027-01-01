// A drizzle turned round. The processor takes photosite after photosite and adds each to the cells of the canvas that its drop reaches. Here every cell looks for the photosites that reach it, so
// that no two invocations write one cell. It looks at them row by row, as the frame has them, which is the order in which the processor's loop comes by the cell too: the sums are formed in the
// same order and by the same operations (DrizzleMath.cs, which both compile), and are the processor's to the bit.
//
// A frame that lies bent on the canvas comes in patches, each with a place of its own, and a program runs once for each of them, over the cells that it can reach.
//
// A program that includes this file says what to do with a contribution: start(colour, cell) before the first of a colour, add(value, area, beside), where beside is how far the drop's middle lies
// from the cell's, finish(colour, cell) after the last, and done() when the cell has looked at all of them.
#extension GL_EXT_buffer_reference : require
layout(local_size_x = 64, local_size_y = 1) in;

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer Frame {
    vec2 perX, perY, offset;            // the photosite (X, Y) lies at X * perX + Y * perY + offset on the canvas
    vec2 size, canvas;                  // the frame's and the canvas's width and height
    vec2 first, last;                   // of its photosites that are added up, column and row: a patch's, or all
    vec2 blocks, blocksPerPixel;        // the columns and rows of the sky's blocks
    vec2 delta[3];                      // where the lens puts a colour, from where it puts green
    vec2 backX[3], backY[3], back0[3];  // from the canvas to the frame for each colour, only to find the photosites to look at
    vec2 reach;                         // how far from there, at most, one lies that reaches the cell
    float less[3];                      // by how much smaller a colour is drawn
    float halfDrop;
    float subtract[4], multiply[4];     // by a photosite's place in the 2 by 2 pattern: 2 times its row's parity and its column's
    float counts[4];                    // what a drop of it counts beside one as large from another frame
    int colours[4];
    int hasSky, badWordsPerRow;
    uint nothing;                       // 0, which the compiler cannot know (product)
};
layout(buffer_reference, std430, buffer_reference_align = 4) buffer Floats { float v[]; };
layout(buffer_reference, std430, buffer_reference_align = 4) readonly buffer Bits { uint v[]; };
layout(buffer_reference, std430, buffer_reference_align = 4) buffer Counts { uint leftOut; uint judged; };

layout(push_constant) uniform Share {
    Frame frame;
    Floats raw;                         // the frame's photosites, row by row
    Floats sky;                         // its own sky: [place][block]
    Bits bad;                           // one bit for each photosite to leave out
    Floats sums;                        // of the first pass, for each cell and colour: value * area, area, value * value * area
    Floats guide;                       // the cell's slope and its mean, which the processor works out between the passes
    Floats kept;                        // what goes into the picture: value * area and area, and three sums more for its standard error
    Floats places;                      // and where it comes from: beside * area, across and down
    Counts counts;
    float lowSigma, highSigma, minOthers, slopeScale;
    int firstColumn, firstRow, hasBad;
} s;

// A product, rounded before anything is added to it: it goes through an integer operation with a 0 that the driver cannot know to be one. NVIDIA's would work out a * b + c with one rounding
// otherwise, even where "precise" forbids it.
float product(float a, float b) { return uintBitsToFloat(floatBitsToUint(a * b) ^ s.frame.nothing); }
vec2 product(vec2 a, float b) { return uintBitsToFloat(floatBitsToUint(a * b) ^ uvec2(s.frame.nothing)); }
vec2 product(vec2 a, vec2 b) { return uintBitsToFloat(floatBitsToUint(a * b) ^ uvec2(s.frame.nothing)); }
vec2 both(float value) { return vec2(value); }
int toInt(float value) { return int(value); }
float toFloat(int value) { return float(value); }

//! shared ../../TianWen.Lib/Imaging/Stacking/DrizzleMath.cs

void start(int colour, int cell);
void add(float value, float area, vec2 beside);
void finish(int colour, int cell);
void done();

// The frame's own sky where a photosite of this place in the pattern lands.
float skyAt(int place, vec2 at) {
    vec2 among = amongBlocks(at, s.frame.blocksPerPixel, s.frame.blocks);
    vec2 before = blockBefore(among, s.frame.blocks);
    ivec2 blocks = ivec2(s.frame.blocks);
    int first = (place * blocks.y + int(before.y)) * blocks.x + int(before.x);
    int right = blocks.x == 1 ? 0 : 1;
    int below = blocks.y == 1 ? 0 : blocks.x;
    return between(s.sky.v[first], s.sky.v[first + right], s.sky.v[first + below], s.sky.v[first + below + right], among.x - before.x, among.y - before.y);
}

bool isMissing(float value) { return (floatBitsToUint(value) & 0x7FFFFFFFu) > 0x7F800000u; }

bool isBad(int x, int y) { return s.hasBad != 0 && (s.bad.v[y * s.frame.badWordsPerRow + (x >> 5)] >> (x & 31) & 1u) != 0u; }

void main() {
    ivec2 at = ivec2(gl_GlobalInvocationID.xy) + ivec2(s.firstColumn, s.firstRow);
    ivec2 canvas = ivec2(s.frame.canvas), size = ivec2(s.frame.size);
    if (at.x >= canvas.x || at.y >= canvas.y) return;
    int cell = at.y * canvas.x + at.x;
    for (int colour = 0; colour < 3; colour++) {
        // Near enough: what is found here is judged by the arithmetic that counts.
        vec2 middle = float(at.x) * s.frame.backX[colour] + float(at.y) * s.frame.backY[colour] + s.frame.back0[colour];
        ivec2 from = max(ivec2(ceil(middle - s.frame.reach)), ivec2(s.frame.first)), to = min(ivec2(floor(middle + s.frame.reach)), ivec2(s.frame.last));
        bool touched = false;
        for (int y = from.y; y <= to.y; y++) {
            for (int x = from.x; x <= to.x; x++) {
                int place = ((y & 1) << 1) | (x & 1);
                if (s.frame.colours[place] != colour) continue;
                float raw = s.raw.v[y * size.x + x];
                if (isMissing(raw) || isBad(x, y)) continue;
                vec2 p = shifted(placed(float(x), float(y), s.frame.perX, s.frame.perY, s.frame.offset), s.frame.delta[colour], s.frame.less[colour]);
                float dy = covered(p.y - s.frame.halfDrop, p.y + s.frame.halfDrop, at.y);
                float dx = covered(p.x - s.frame.halfDrop, p.x + s.frame.halfDrop, at.x);
                if (dy <= 0.0 || dx <= 0.0) continue;
                float sky = s.frame.hasSky != 0 ? skyAt(place, p) : 0.0;
                if (!touched) { start(colour, cell); touched = true; }
                add(levelled(raw, s.frame.subtract[place], s.frame.multiply[place], sky), product(product(dx, dy), s.frame.counts[place]), p - vec2(at));
            }
        }
        if (touched) finish(colour, cell);
    }
    done();
}
