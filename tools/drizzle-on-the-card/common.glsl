layout(local_size_x = 64, local_size_y = 1) in;

layout(std430, set = 0, binding = 0) readonly buffer Raw { float raw[]; };
layout(std430, set = 0, binding = 1) readonly buffer Sky { float sky[]; };          // [place][block]
layout(std430, set = 0, binding = 2) buffer Sums { float sums[]; };                 // [channel][cell][sum, weight, squares]
layout(std430, set = 0, binding = 3) buffer Kept { float kept[]; };                 // [channel][cell][flux, weight]
layout(std430, set = 0, binding = 4) buffer Counts { uint rejected; uint judged; };
layout(std430, set = 0, binding = 5) readonly buffer Bad { uint bad[]; };           // one bit for each photosite

layout(std430, set = 0, binding = 6) readonly buffer Slope { float slope[]; };       // [channel][cell]

layout(push_constant) uniform Frame {
    float xx, xy, x0, yx, yy, y0;           // canvas x = X * xx + Y * xy + x0, canvas y = X * yx + Y * yy + y0
    float ixx, ixy, ix0, iyx, iyy, iy0;     // and back, only to find the photosites to look at
    vec4 subtract, multiply;                // by place in the 2 by 2 pattern
    int width, height, canvasW, canvasH;
    int columns, rows;
    float perPixelX, perPixelY, halfP, reach;
    float lowSigma, highSigma;
    uint colours;                           // two bits for each place
    int firstRow, nothing;
} f;

// A product that is rounded before anything is added to it, whatever a driver would like to merge: it passes through an integer operation with a 0 that the driver cannot know to be one.
#ifdef APART
float product(float a, float b) { return uintBitsToFloat(floatBitsToUint(a * b) ^ uint(f.nothing)); }
#else
float product(float a, float b) { return a * b; }
#endif

int colourOf(int place) { return int((f.colours >> (2 * place)) & 3u); }

float skyAt(int place, float px, float py) {
    float atX = amongBlocks(px, f.perPixelX, f.columns);
    float atY = amongBlocks(py, f.perPixelY, f.rows);
    int column = blockBefore(atX, f.columns);
    int row = blockBefore(atY, f.rows);
    int here = place * f.columns * f.rows + row * f.columns + column;
    int right = f.columns == 1 ? 0 : 1;
    int below = f.rows == 1 ? 0 : f.columns;
    return between(sky[here], sky[here + right], sky[here + below], sky[here + below + right], pastBlock(atX, column, f.columns), pastBlock(atY, row, f.rows));
}

bool isMissing(float v) { return (floatBitsToUint(v) & 0x7FFFFFFFu) > 0x7F800000u; }
