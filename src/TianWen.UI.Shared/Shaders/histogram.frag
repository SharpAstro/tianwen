#version 450

layout(location = 0) in vec2 vTexCoord;
layout(location = 0) out vec4 FragColor;

layout(set = 0, binding = 0, std140) uniform HistogramUBO {
    int   channelCount; // offset  0
    float logPeak;      // offset  4
    float linearPeak;   // offset  8
    int   logScale;     // offset 12
    vec4  curves[3];    // offset 16, each channel's colour in the theme in force (ViewerTheme); a picture of one channel has its own in the first
} ubo;

layout(set = 1, binding = 0) uniform sampler2D uHist0;
layout(set = 1, binding = 1) uniform sampler2D uHist1;
layout(set = 1, binding = 2) uniform sampler2D uHist2;

float scaleValue(float v) {
    if (ubo.logScale != 0) {
        return log(1.0 + v) / ubo.logPeak;
    } else {
        return v / ubo.linearPeak;
    }
}

void main() {
    float x = vTexCoord.x;
    float y = 1.0 - vTexCoord.y; // Flip Y: Vulkan UV has 0 at top, histogram needs 0 at bottom

    if (ubo.logPeak <= 0.0) {
        FragColor = vec4(0.0);
        return;
    }

    float n0 = scaleValue(texture(uHist0, vec2(x, 0.5)).r);

    vec3 color = vec3(0.0);
    float alpha = 0.0;

    // The stronger of each primary where curves overlap, never the sum. By day they share none, so all three are grey either way;
    // at night they share two, and the sum would be a yellow brighter than anything on the screen.
    if (y <= n0) { color = ubo.curves[0].rgb; alpha = 0.7; }
    if (ubo.channelCount >= 3) {
        float n1 = scaleValue(texture(uHist1, vec2(x, 0.5)).r);
        float n2 = scaleValue(texture(uHist2, vec2(x, 0.5)).r);
        if (y <= n1) { color = max(color, ubo.curves[1].rgb); alpha = 0.7; }
        if (y <= n2) { color = max(color, ubo.curves[2].rgb); alpha = 0.7; }
    }

    FragColor = vec4(color, alpha);
}
