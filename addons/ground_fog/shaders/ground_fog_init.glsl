// GroundFog init — fills the thickness map, detail pattern, three flow-advected
// noise-coordinate sets, and the high-contrast advected mist dye field.
// Runs once on creation / reset.
//
// State RGBA16F: r = thickness, gb = velocity (x, z), a = detail pattern (0..1).
// Noise0 RGBA16F: xy = set0 coords, zw = set1 coords.
// Noise1 RGBA16F: xy = set2 coords, zw = blended coords (only value consumers use).
// Mist RGBA16F: r = main mist dye, g = filament dye, b = vorticity energy, a = reserved.
#[compute]
#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(rgba16f, set = 0, binding = 0) uniform restrict writeonly image2D out_state;
layout(rgba16f, set = 1, binding = 0) uniform restrict writeonly image2D out_noise0;
layout(rgba16f, set = 2, binding = 0) uniform restrict writeonly image2D out_noise1;
layout(rgba16f, set = 3, binding = 0) uniform restrict writeonly image2D out_mist;

layout(push_constant, std430) uniform Params {
    vec4 resolution_domain; // xy = grid resolution, zw = domain size (x, z)
    vec4 thickness_dt_time; // x = base thickness, y = max thickness, z = dt, w = time
    vec4 dynamics;          // x = gravity, y = drag, z = viscosity, w = height diffusion
    vec4 weather;           // x = refill time, yz = wind, w = weather scale
    vec4 noise;             // x = weather amount (bank thickness), y = weather speed, z = noise scale, w = disturbance count
    vec4 reset;             // x = reset interval, y = fade duration, z = frame weight, w = max speed
    vec4 solids;            // x = obstacle count, y = vorticity confinement, zw = reserved
    vec4 mist;              // x = turbulence strength, y = dye seed time, zw = reserved
} params;

const mat2 ROT = mat2(0.80, -0.60, 0.60, 0.80); // ~36.87 deg, hides grid alignment

float hash21(vec2 p)
{
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

vec2 grad2(vec2 cell)
{
    float a = hash21(cell) * 6.2831853;
    return vec2(cos(a), sin(a));
}

// 2D gradient (Perlin) noise with quintic C2 fade.
float grad_noise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    float a = dot(grad2(i + vec2(0.0, 0.0)), f - vec2(0.0, 0.0));
    float b = dot(grad2(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0));
    float c = dot(grad2(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0));
    float d = dot(grad2(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0));
    return clamp(0.5 + 0.72 * mix(mix(a, b, u.x), mix(c, d, u.x), u.y), 0.0, 1.0);
}

// Weather banks: large soft blobs that drift downwind on top of the base fog.
float weather_bank(vec2 world, float time)
{
    float scale = params.weather.w;
    float speed = params.noise.y;
    vec2 q = (world - params.weather.yz * time) * scale + vec2(time * speed, -time * speed * 0.63);
    float n = grad_noise(q) * 0.55
            + grad_noise(ROT * q * 2.07 + vec2(17.3, -5.1)) * 0.30
            + grad_noise(ROT * ROT * q * 4.13 + vec2(-9.4, 11.7)) * 0.15;
    return smoothstep(0.34, 0.78, n);
}

// Organic fade at the domain border: zero exactly at the border, noise-modulated
// inside so the finite fog patch dissolves into bare ground without a straight edge.
float edge_fade(vec2 world)
{
    vec2 halfDomain = params.resolution_domain.zw * 0.5;
    vec2 d = halfDomain - abs(world);
    float dist = min(d.x, d.y);
    float band = max(min(halfDomain.x, halfDomain.y) * 0.15, 0.5);
    float n = grad_noise(world * 0.19 + vec2(4.3, -2.7)) * 0.65
            + grad_noise(ROT * world * 0.43 + vec2(-7.1, 9.4)) * 0.35;
    float outer = smoothstep(0.0, band, dist);
    float organic = smoothstep(0.0, band * 0.55, dist + (n - 0.5) * band * 0.6);
    return outer * organic;
}

float target_thickness(vec2 world, float time)
{
    float base = params.thickness_dt_time.x;
    float bank = params.noise.x;
    return (base + bank * weather_bank(world, time)) * edge_fade(world);
}

// High-contrast billow dye: the field that is actually advected by the velocity
// and drives the rendered density. Thresholded FBM gives distinct cloud masses
// and clear gaps instead of a uniform blanket.
float mist_seed(vec2 world, float time)
{
    vec2 q = world * 0.52 + vec2(time * 0.035, -time * 0.021);
    float n = grad_noise(q) * 0.50
            + grad_noise(ROT * q * 2.17 + vec2(11.3, -4.7)) * 0.32
            + grad_noise(ROT * ROT * q * 4.61 + vec2(-6.2, 9.1)) * 0.18;
    return smoothstep(0.30, 0.72, n) * 1.65 * edge_fade(world);
}

// Finer filament dye: stretched by the flow into wispy streaks.
float filament_seed(vec2 world, float time)
{
    vec2 q = world * 1.35 + vec2(-time * 0.045, time * 0.030);
    float n = grad_noise(q) * 0.62
            + grad_noise(ROT * q * 2.53 + vec2(3.1, 7.2)) * 0.38;
    return smoothstep(0.28, 0.76, n) * 1.45 * edge_fade(world);
}

// Fine surface pattern, baked per cell from the blended coordinates.
float detail_value(vec2 coord)
{
    float n1 = grad_noise(coord);
    float n2 = grad_noise(ROT * coord * 2.13 + vec2(5.2, -1.4));
    float n3 = grad_noise(ROT * ROT * coord * 4.31 + vec2(-3.9, 8.2));
    return smoothstep(0.26, 0.74, n1 * 0.50 + n2 * 0.32 + n3 * 0.18);
}

void main()
{
    ivec2 id = ivec2(gl_GlobalInvocationID.xy);
    ivec2 res = ivec2(params.resolution_domain.xy);
    if (id.x >= res.x || id.y >= res.y)
        return;

    vec2 uv = (vec2(id) + 0.5) / vec2(res);
    vec2 world = (uv - 0.5) * params.resolution_domain.zw;
    float time = params.thickness_dt_time.w;

    bool border = (id.x < 1 || id.y < 1 || id.x >= res.x - 1 || id.y >= res.y - 1);
    float h = border ? 0.0 : target_thickness(world, time);

    float ns = params.noise.z;
    float period = max(params.reset.x, 0.1);
    float fade = clamp(params.reset.y, 0.01, period);
    float age0 = mod(time, period);
    float age1 = mod(time + period / 3.0, period);
    float age2 = mod(time + 2.0 * period / 3.0, period);
    // Each set fades in after its reset and fades out before the next one, so
    // its weight reaches zero exactly when its coordinates are reset.
    float w0 = smoothstep(0.0, fade, age0) * smoothstep(0.0, fade, period - age0);
    float w1 = smoothstep(0.0, fade, age1) * smoothstep(0.0, fade, period - age1);
    float w2 = smoothstep(0.0, fade, age2) * smoothstep(0.0, fade, period - age2);
    float wsum = max(w0 + w1 + w2, 1e-4);

    vec2 c0 = world * ns;
    vec2 c1 = world * ns + vec2(3.7, 1.9);
    vec2 c2 = world * ns + vec2(-2.3, 4.1);
    vec2 blended = (w0 * c0 + w1 * c1 + w2 * c2) / wsum;

    imageStore(out_state, id, vec4(h, 0.0, 0.0, detail_value(blended)));
    imageStore(out_noise0, id, vec4(c0, c1));
    imageStore(out_noise1, id, vec4(c2, blended));
    imageStore(out_mist, id, vec4(
        border ? 0.0 : mist_seed(world, time),
        border ? 0.0 : filament_seed(world, time),
        0.0, 1.0));
}
