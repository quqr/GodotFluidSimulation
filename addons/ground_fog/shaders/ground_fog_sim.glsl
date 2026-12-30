// GroundFog simulation — one substep of a compressible shallow-water layer on a
// world-space 2D grid (XZ).
//
// State RGBA16F: r = thickness h, gb = velocity (x, z), a = detail pattern.
// Noise0 RGBA16F: xy = set0 coords, zw = set1 coords.
// Noise1 RGBA16F: xy = set2 coords, zw = blended coords.
//
// Reference behaviour (KANA / POLYSEA / Defold zelda-fog):
//  1. advect velocity along the flow, pull thick fog toward thin areas (weak
//     gravity), let divergence thin / convergence pile up (compressible, so
//     holes stay open), add wind and drag, smooth velocity;
//  2. disturbances are general shapes: segment/capsule (moving bodies,
//     projectiles), cone (muzzle blasts), sector (sword swings), circle
//     (kicks, explosions), eddy (spinning wakes). They push radially or along
//     a direction, thin or thicken (jump / landing puffs), modulate strength
//     with angular noise (irregular explosion rims) and bank a fraction of the
//     removed fog onto the rim so displaced fog visibly piles up;
//  3. static obstacles (pillars, crates) behave like solid walls: thickness is
//     zero inside, faces carry no flux, velocity cannot enter, and gradients /
//     diffusion are zero across the face so fog piles on the windward side and
//     flows around;
//  4. light edge diffusion and velocity smoothing, wet/dry cut-off for micro
//     films, cap on per-step pile-up;
//  5. relax toward the weather target (base fog + drifting banks) with a long
//     time constant so opened holes take many seconds to refill;
//  6. detail pattern baked per cell from three flow-advected coordinate sets
//     that reset in a staggered way and are blended by weight; only the blended
//     value is ever consumed.
#[compute]
#version 450

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D in_state;
layout(set = 1, binding = 0) uniform sampler2D in_noise0;
layout(set = 2, binding = 0) uniform sampler2D in_noise1;
layout(rgba16f, set = 3, binding = 0) uniform restrict writeonly image2D out_state;
layout(rgba16f, set = 4, binding = 0) uniform restrict writeonly image2D out_noise0;
layout(rgba16f, set = 5, binding = 0) uniform restrict writeonly image2D out_noise1;

// Disturbance: 4 vec4 per entry (64 bytes).
//   [0] = p0.x, p0.z, p1.x, p1.z            segment endpoints (p0 == p1 -> circle)
//   [1] = r0, r1, strength, thicknessRate   thicknessRate > 0 thins, < 0 adds
//   [2] = dir.x, dir.z, noise, spin         dir zero -> radial push; spin = tangential
//   [3] = arcCos, bank, 0, 0                arcCos >= 0.999 -> full circle / segment
layout(set = 6, binding = 0) readonly buffer Disturbances {
    vec4 data[];
} disturbances;

// Obstacle: xy = centre (fog-local XZ), zw = half extents (x, z).
layout(set = 7, binding = 0) readonly buffer Obstacles {
    vec4 boxes[];
} obstacles;

layout(set = 8, binding = 0) uniform sampler2D in_mist;
layout(rgba16f, set = 9, binding = 0) uniform restrict writeonly image2D out_mist;

// No-fog region: xy = centre (fog-local XZ), zw = half extents (x, z).
layout(set = 10, binding = 0) readonly buffer NoFog {
    vec4 boxes[];
} no_fog;

const int MAX_DISTURBANCES = 64;
const int MAX_OBSTACLES = 32;
const int MAX_NO_FOG = 16;

layout(push_constant, std430) uniform Params {
    vec4 resolution_domain; // xy = grid resolution, zw = domain size (x, z)
    vec4 thickness_dt_time; // x = base thickness, y = max thickness, z = dt, w = time
    vec4 dynamics;          // x = gravity, y = drag, z = viscosity, w = height diffusion
    vec4 weather;           // x = refill time, yz = wind, w = weather scale
    vec4 noise;             // x = weather amount (bank thickness), y = weather speed, z = noise scale, w = disturbance count
    vec4 reset;             // x = reset interval, y = fade duration, z = frame weight, w = max speed
    vec4 solids;            // x = obstacle count, y = vorticity confinement, z = no-fog count, w = shift x (cells)
    vec4 mist;              // x = turbulence strength, y = dye seed time, z = shift y (cells), w = reserved
} params;

const mat2 ROT = mat2(0.80, -0.60, 0.60, 0.80);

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

// 2D gradient (Perlin) noise with quintic C2 fade: avoids the axis-aligned
// square bias of value noise in weather banks and the detail pattern.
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

// Monotonic Catmull-Rom cubic interpolation (Catmull & Rom 1974). Clamping each
// 1D cubic to the two inner samples prevents overshoot/negative thickness while
// keeping the C1 continuity that bilinear semi-Lagrangian advection destroys.
vec4 cubic4(vec4 p0, vec4 p1, vec4 p2, vec4 p3, float t)
{
    float t2 = t * t;
    float t3 = t2 * t;
    vec4 v = 0.5 * ((2.0 * p1) + (-p0 + p2) * t
                  + (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3) * t2
                  + (-p0 + 3.0 * p1 - 3.0 * p2 + p3) * t3);
    return clamp(v, min(p1, p2), max(p1, p2));
}

vec4 sample_cubic(sampler2D tex, vec2 uv, vec2 texel)
{
    vec2 p = uv / texel - 0.5;
    vec2 i = floor(p);
    vec2 f = p - i;
    vec2 base = (i + 0.5) * texel;

    vec4 r0 = cubic4(texture(tex, base + vec2(-1.0, -1.0) * texel),
                     texture(tex, base + vec2( 0.0, -1.0) * texel),
                     texture(tex, base + vec2( 1.0, -1.0) * texel),
                     texture(tex, base + vec2( 2.0, -1.0) * texel), f.x);
    vec4 r1 = cubic4(texture(tex, base + vec2(-1.0,  0.0) * texel),
                     texture(tex, base + vec2( 0.0,  0.0) * texel),
                     texture(tex, base + vec2( 1.0,  0.0) * texel),
                     texture(tex, base + vec2( 2.0,  0.0) * texel), f.x);
    vec4 r2 = cubic4(texture(tex, base + vec2(-1.0,  1.0) * texel),
                     texture(tex, base + vec2( 0.0,  1.0) * texel),
                     texture(tex, base + vec2( 1.0,  1.0) * texel),
                     texture(tex, base + vec2( 2.0,  1.0) * texel), f.x);
    vec4 r3 = cubic4(texture(tex, base + vec2(-1.0,  2.0) * texel),
                     texture(tex, base + vec2( 0.0,  2.0) * texel),
                     texture(tex, base + vec2( 1.0,  2.0) * texel),
                     texture(tex, base + vec2( 2.0,  2.0) * texel), f.x);
    return cubic4(r0, r1, r2, r3, f.y);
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

// Fine surface pattern, baked per cell from the blended coordinates.
float detail_value(vec2 coord)
{
    float n1 = grad_noise(coord);
    float n2 = grad_noise(ROT * coord * 2.13 + vec2(5.2, -1.4));
    float n3 = grad_noise(ROT * ROT * coord * 4.31 + vec2(-3.9, 8.2));
    return smoothstep(0.26, 0.74, n1 * 0.50 + n2 * 0.32 + n3 * 0.18);
}

// High-contrast advected mist dye and filament targets (matches init.glsl).
float mist_seed(vec2 world, float time)
{
    vec2 q = world * 0.52 + vec2(time * 0.035, -time * 0.021);
    float n = grad_noise(q) * 0.50
            + grad_noise(ROT * q * 2.17 + vec2(11.3, -4.7)) * 0.32
            + grad_noise(ROT * ROT * q * 4.61 + vec2(-6.2, 9.1)) * 0.18;
    return smoothstep(0.30, 0.72, n) * 1.65 * edge_fade(world);
}

float filament_seed(vec2 world, float time)
{
    vec2 q = world * 1.35 + vec2(-time * 0.045, time * 0.030);
    float n = grad_noise(q) * 0.62
            + grad_noise(ROT * q * 2.53 + vec2(3.1, 7.2)) * 0.38;
    return smoothstep(0.28, 0.76, n) * 1.45 * edge_fade(world);
}

// Divergence-free curl-noise turbulence: f = (dPsi/dz, -dPsi/dx).
// Continuously stirs the flow so the fog visibly rolls even with no input.
float turbulence_potential(vec2 q, float t)
{
    return grad_noise(q + vec2(t * 0.13, -t * 0.09)) * 0.68
         + grad_noise(ROT * q * 2.31 + vec2(-t * 0.21, t * 0.17)) * 0.32;
}

vec2 curl_noise(vec2 world, float t)
{
    vec2 q = world * 0.42;
    const float e = 0.085;
    float dx = (turbulence_potential(q + vec2(e, 0.0), t)
              - turbulence_potential(q - vec2(e, 0.0), t)) / (2.0 * e);
    float dy = (turbulence_potential(q + vec2(0.0, e), t)
              - turbulence_potential(q - vec2(0.0, e), t)) / (2.0 * e);
    return vec2(dy, -dx) * 2.4;
}

bool inside_solid(vec2 p)
{
    int count = int(params.solids.x + 0.5);
    for (int i = 0; i < MAX_OBSTACLES; ++i)
    {
        if (i >= count)
            break;
        vec4 o = obstacles.boxes[i];
        vec2 q = abs(p - o.xy);
        if (q.x <= o.z && q.y <= o.w)
            return true;
    }
    return false;
}

// No-fog mask: 1 outside every region, 0 inside, feathered over a 0.8 m band
// measured from the region border so cleared patches fade softly into fog.
float no_fog_weight(vec2 p)
{
    int count = int(params.solids.z + 0.5);
    if (count <= 0)
        return 1.0;
    float w = 1.0;
    for (int i = 0; i < MAX_NO_FOG; ++i)
    {
        if (i >= count)
            break;
        vec4 b = no_fog.boxes[i];
        vec2 d = abs(p - b.xy) - b.zw;          // signed distance to the box per axis
        float dist = length(max(d, vec2(0.0))) + min(max(d.x, d.y), 0.0);
        w *= smoothstep(0.0, 0.80, dist);
        if (w <= 0.0)
            break;
    }
    return w;
}

void main()
{
    ivec2 id = ivec2(gl_GlobalInvocationID.xy);
    ivec2 res = ivec2(params.resolution_domain.xy);
    if (id.x >= res.x || id.y >= res.y)
        return;

    vec2 uv = (vec2(id) + 0.5) / vec2(res);
    vec2 texel = 1.0 / vec2(res);
    vec2 domainSize = params.resolution_domain.zw;
    vec2 cell = domainSize / vec2(res);
    vec2 world = (uv - 0.5) * domainSize;

    // Domain relocation for follow mode: read every input one integer cell
    // offset away so simulated fog keeps its world position when the finite
    // domain is shifted. Cells whose source lies outside the old interior
    // (including the old 1-cell zero border) are "fresh" and reseeded from
    // the weather target instead of importing the zero border strip.
    ivec2 shiftCells = ivec2(int(round(params.solids.w)), int(round(params.mist.z)));
    vec2 suv = uv + vec2(shiftCells) * texel;
    ivec2 srcId = id + shiftCells;
    bool fresh = (srcId.x < 1 || srcId.y < 1 || srcId.x >= res.x - 1 || srcId.y >= res.y - 1);

    float dtSub = params.thickness_dt_time.z;
    float time = params.thickness_dt_time.w;
    float maxThickness = min(params.thickness_dt_time.y, 2.0);
    float gravity = params.dynamics.x;
    float drag = params.dynamics.y;
    float viscosity = params.dynamics.z;
    float heightDiffusion = params.dynamics.w;
    float refillTime = max(params.weather.x, 0.1);
    vec2 wind = params.weather.yz;
    float frameWeight = params.reset.z;
    float maxSpeed = max(params.reset.w, 0.1);
    float vorticityStrength = params.solids.y;
    float turbulenceStrength = params.mist.x;
    float dyeSeedTime = max(params.mist.y, 0.5);
    int disturbCount = int(params.noise.w + 0.5);
    int solidCount = int(params.solids.x + 0.5);

    bool solidC = inside_solid(world);
    bool solidL = inside_solid(world - vec2(cell.x, 0.0));
    bool solidR = inside_solid(world + vec2(cell.x, 0.0));
    bool solidD = inside_solid(world - vec2(0.0, cell.y));
    bool solidU = inside_solid(world + vec2(0.0, cell.y));
    bool nearSolid = solidL || solidR || solidD || solidU;

    vec4 state = texture(in_state, suv);
    float h = max(state.r, 0.0);
    vec2 velOld = state.gb;
    if (fresh)
    {
        h = 0.0;
        velOld = vec2(0.0);
    }

    vec2 uvL = suv - vec2(texel.x, 0.0);
    vec2 uvR = suv + vec2(texel.x, 0.0);
    vec2 uvD = suv - vec2(0.0, texel.y);
    vec2 uvU = suv + vec2(0.0, texel.y);

    vec4 sL = texture(in_state, uvL);
    vec4 sR = texture(in_state, uvR);
    vec4 sD = texture(in_state, uvD);
    vec4 sU = texture(in_state, uvU);
    vec4 sDL = texture(in_state, suv - texel);
    vec4 sDR = texture(in_state, suv + vec2(texel.x, -texel.y));
    vec4 sUL = texture(in_state, suv + vec2(-texel.x, texel.y));
    vec4 sUR = texture(in_state, suv + texel);

    float hLraw = max(sL.r, 0.0);
    float hRraw = max(sR.r, 0.0);
    float hDraw = max(sD.r, 0.0);
    float hUraw = max(sU.r, 0.0);

    // Solid neighbours behave like mirror walls: same height for gradients and
    // diffusion, same velocity for viscous smoothing.
    float hL = solidL ? h : hLraw;
    float hR = solidR ? h : hRraw;
    float hD = solidD ? h : hDraw;
    float hU = solidU ? h : hUraw;
    vec2 vL = solidL ? velOld : sL.gb;
    vec2 vR = solidR ? velOld : sR.gb;
    vec2 vD = solidD ? velOld : sD.gb;
    vec2 vU = solidU ? velOld : sU.gb;
    vec2 vDL = (solidL || solidD) ? velOld : sDL.gb;
    vec2 vDR = (solidR || solidD) ? velOld : sDR.gb;
    vec2 vUL = (solidL || solidU) ? velOld : sUL.gb;
    vec2 vUR = (solidR || solidU) ? velOld : sUR.gb;

    // --- Velocity: Catmull-Rom semi-Lagrangian self-advection, then SWE forces ---
    vec2 backUV = suv - velOld * dtSub / domainSize;
    vec2 vel = sample_cubic(in_state, backUV, texel).gb;

    // Isotropic 9-point Laplacian: rotationally invariant, damps the one-cell
    // checkerboard velocity zigzag that central differences cannot see.
    vec2 lapV = (4.0 * (vL + vR + vD + vU - 4.0 * velOld)
               + (vDL + vDR + vUL + vUR - 4.0 * velOld)) / 6.0;
    vel += viscosity * lapV * dtSub / max(cell.x * cell.y, 1e-5);

    // Vorticity confinement (Fedkiw, Stam, Jensen 2001; GPU Gems ch. 38):
    // restore fine-scale swirls lost to numerical dissipation on the coarse grid.
    if (vorticityStrength > 0.001 && !nearSolid)
    {
        float inv2x = 1.0 / (2.0 * cell.x);
        float inv2y = 1.0 / (2.0 * cell.y);
        float wC = (vR.y - vL.y) * inv2x - (vU.x - vD.x) * inv2y;
        float wR = (vUR.y - velOld.y) * inv2x - (vUR.x - vDR.x) * inv2y;
        float wL = (velOld.y - vUL.y) * inv2x - (vUL.x - vDL.x) * inv2y;
        float wU = (vUR.y - vUL.y) * inv2x - (vU.x - velOld.x) * inv2y;
        float wD = (vDR.y - vDL.y) * inv2x - (velOld.x - vD.x) * inv2y;
        vec2 gradW = vec2(abs(wR) - abs(wL), abs(wU) - abs(wD)) / (2.0 * cell);
        vec2 N = gradW / (length(gradW) + 1e-3);
        vel += vorticityStrength * vec2(N.y * wC, -N.x * wC) * min(cell.x, cell.y) * dtSub;
    }

    // Wind slowly carries the layer; drag slows its own motion.
    vel += (wind - vel) * clamp(0.45 * dtSub, 0.0, 1.0);
    vel *= exp(-drag * dtSub);

    // Continuous divergence-free turbulence keeps the mist rolling between
    // interactions instead of relaxing into a static smooth height field.
    if (turbulenceStrength > 0.001 && !solidC)
        vel += curl_noise(world, time) * turbulenceStrength * dtSub;

    // --- Disturbances: pushes, thinning / puffs, eddies, banking ---
    float clear = 0.0;
    float addH = 0.0;
    float bankAdd = 0.0;
    float dyeClear = 0.0;
    float dyeBank = 0.0;
    float dyeSwirl = 0.0;
    for (int i = 0; i < MAX_DISTURBANCES; ++i)
    {
        if (i >= disturbCount)
            break;
        int base = 4 * i;
        vec4 seg = disturbances.data[base];
        vec4 imp = disturbances.data[base + 1];
        vec4 dirn = disturbances.data[base + 2];
        vec4 extra = disturbances.data[base + 3];

        vec2 a = seg.xy;
        vec2 b = seg.zw;
        vec2 ab = b - a;
        float ab2 = dot(ab, ab);
        float t = ab2 > 1e-6 ? clamp(dot(world - a, ab) / ab2, 0.0, 1.0) : 0.0;
        vec2 closest = a + ab * t;
        vec2 delta = world - closest;
        float radius = max(mix(imp.x, imp.y, t), 0.001);
        float dist = length(delta);
        float q = dist / radius;
        if (q >= 1.55)
            continue;

        vec2 radialDir = dist > 1e-4 ? delta / dist : vec2(0.0);
        float arcCos = extra.x;
        // Sector mask for sword swings: full circle when arcCos >= 0.999.
        float angular = 1.0;
        vec2 dir = dirn.xy;
        float dirLen = length(dir);
        if (arcCos < 0.999 && dirLen > 1e-4)
        {
            dir /= dirLen;
            angular = smoothstep(arcCos, mix(arcCos, 1.0, 0.45), dot(radialDir, dir));
        }
        if (angular <= 0.001)
            continue;

        // Obstacles shadow instantaneous disturbances: an explosion or sword
        // swing on one side of a pillar must not clear fog on the other side.
        float visibility = 1.0;
        if (solidCount > 0 && dist > 1e-3)
        {
            vec2 src = arcCos < 0.999 ? a : closest;
            if (inside_solid(mix(world, src, 0.35)) || inside_solid(mix(world, src, 0.70)))
                visibility = 0.08;
        }

        if (q < 1.0)
        {
            float falloff = 1.0 - q * q;
            falloff *= falloff;
            float w = falloff * angular * visibility;

            // Angular noise modulates the strength -> irregular explosion rims.
            float noiseMod = 1.0;
            if (dirn.z > 0.001 && dist > 1e-4)
            {
                float n = grad_noise(radialDir * 2.6 + a * 0.37);
                noiseMod = mix(1.0, 0.35 + 1.35 * n, clamp(dirn.z, 0.0, 1.0));
            }

            // Direction: sector pushes radially from the hit point, otherwise
            // use the given direction when present, else radial.
            vec2 pushDir;
            if (arcCos < 0.999)
                pushDir = radialDir;
            else if (dirLen > 1e-4)
                pushDir = dir / dirLen;
            else
                pushDir = radialDir;

            vel += pushDir * imp.z * w * noiseMod * frameWeight;

            // Eddy: tangential velocity around the closest point; also boost
            // the filament dye so spinning wakes read as visible rolled ribbons.
            if (abs(dirn.w) > 0.001)
            {
                vec2 tangent = vec2(-radialDir.y, radialDir.x);
                vel += tangent * dirn.w * w * frameWeight;
                dyeSwirl += abs(dirn.w) * w * frameWeight * 1.6;
            }

            if (imp.w > 0.0)
            {
                clear += imp.w * w * noiseMod * frameWeight;
                dyeClear += imp.w * w * noiseMod * frameWeight * 1.8;
            }
            else if (imp.w < 0.0)
            {
                addH += -imp.w * w * frameWeight;
                dyeBank += -imp.w * w * frameWeight * 1.2;
            }
        }
        else
        {
            // Rim banking: a fraction of the thinned fog is moved just outside
            // the shape, sampled from the mirrored inner falloff so displaced
            // fog piles up around holes and trails instead of vanishing.
            float bank = extra.y;
            if (bank > 0.001 && imp.w > 0.0)
            {
                float qin = 1.0 / max(q, 1.001);
                if (qin < 1.0)
                {
                    float fin = 1.0 - qin * qin;
                    fin *= fin;
                    float rim = bank * imp.w * fin * angular * visibility * frameWeight;
                    bankAdd += rim;
                    dyeBank += rim * 2.0;
                }
            }
        }
    }

    // Walls: velocity cannot point into a solid neighbour.
    if (solidR && vel.x > 0.0) vel.x = 0.0;
    if (solidL && vel.x < 0.0) vel.x = 0.0;
    if (solidU && vel.y > 0.0) vel.y = 0.0;
    if (solidD && vel.y < 0.0) vel.y = 0.0;

    float speed = length(vel);
    if (speed > maxSpeed)
        vel *= maxSpeed / speed;

    // Cell-centered gravity keeps the self-advection field consistent.
    vel -= gravity * vec2((hR - hL) / (2.0 * cell.x), (hU - hD) / (2.0 * cell.y)) * dtSub;

    // --- Height: upwind finite-volume flux (compressible continuity) ---
    // MAC-style face velocities: gravity acts on each face from the height
    // jump across that face, and the same face speed drives the upwind flux.
    // This removes the collocated central-difference decoupling that let
    // one-cell velocity zigzags survive near muzzles and narrow channels.
    float uR = solidR ? 0.0 : 0.5 * (vel.x + vR.x) - gravity * (hRraw - h) / cell.x * dtSub;
    float uL = solidL ? 0.0 : 0.5 * (vL.x + vel.x) - gravity * (h - hLraw) / cell.x * dtSub;
    float uU = solidU ? 0.0 : 0.5 * (vel.y + vU.y) - gravity * (hUraw - h) / cell.y * dtSub;
    float uD = solidD ? 0.0 : 0.5 * (vD.y + vel.y) - gravity * (h - hDraw) / cell.y * dtSub;

    float fluxR = solidR ? 0.0 : (uR >= 0.0 ? h : hRraw) * uR;
    float fluxL = solidL ? 0.0 : (uL >= 0.0 ? hLraw : h) * uL;
    float fluxU = solidU ? 0.0 : (uU >= 0.0 ? h : hUraw) * uU;
    float fluxD = solidD ? 0.0 : (uD >= 0.0 ? hDraw : h) * uD;

    float hNew = h - dtSub * ((fluxR - fluxL) / cell.x + (fluxU - fluxD) / cell.y);

    // Edge diffusion (softens hole rims and keeps thickness transitions smooth).
    float lapH = hL + hR + hD + hU - 4.0 * h;
    hNew += heightDiffusion * lapH * dtSub / max(cell.x * cell.y, 1e-5);

    // Convergence pile-up cap (relaxed from 1.2 to 1.35 so displaced fog forms
    // a visible bank instead of vanishing, while still preventing cliffs).
    hNew = min(hNew, h * 1.35 + 0.002);

    // Disturbance thickness changes + banking, then relaxation to the weather.
    hNew = max(hNew - clear * dtSub, 0.0);
    hNew += addH * dtSub + bankAdd * dtSub;

    bool border = (id.x < 1 || id.y < 1 || id.x >= res.x - 1 || id.y >= res.y - 1);
    float keep = no_fog_weight(world);
    if (border)
    {
        vel = vec2(0.0);
        hNew = 0.0;
    }
    else if (!solidC)
    {
        float target = target_thickness(world, time) * keep;
        // Inside a no-fog region fog clears quickly (0.3 s); outside it refills
        // with the usual long weather constant once the area is removed.
        float relaxTime = mix(0.30, refillTime, keep);
        float relax = 1.0 - exp(-dtSub / relaxTime);
        hNew += (target - hNew) * relax;
        hNew *= keep;
    }

    if (solidC)
    {
        vel = vec2(0.0);
        hNew = 0.0;
    }

    // Wet / dry cut-off: sub-millimetre films are treated as dry ground, but
    // keep most of the velocity so cleared hollows do not become sticky scars.
    if (hNew < 0.002)
    {
        hNew = 0.0;
        vel *= 0.85;
    }

    hNew = clamp(hNew, 0.0, maxThickness);

    // --- Detail coordinates: Catmull-Rom advect all three sets ---
    vec2 uvBackDetail = suv - velOld * dtSub / domainSize;
    vec4 n0Adv = sample_cubic(in_noise0, uvBackDetail, texel);
    vec4 n1Adv = sample_cubic(in_noise1, uvBackDetail, texel);
    vec2 c0 = n0Adv.xy;
    vec2 c1 = n0Adv.zw;
    vec2 c2 = n1Adv.xy;
    float ns = params.noise.z;

    float period = max(params.reset.x, 0.1);
    float fade = clamp(params.reset.y, 0.01, period);
    float age0 = mod(time, period);
    float age1 = mod(time + period / 3.0, period);
    float age2 = mod(time + 2.0 * period / 3.0, period);

    if (age0 < max(dtSub, 1e-5))
        c0 = world * ns + vec2(0.0, 0.0);
    if (age1 < max(dtSub, 1e-5))
        c1 = world * ns + vec2(3.7, 1.9);
    if (age2 < max(dtSub, 1e-5))
        c2 = world * ns + vec2(-2.3, 4.1);

    // Each set fades in after its reset and fades out before the next one, so
    // its weight reaches zero exactly when its coordinates are reset.
    float w0 = smoothstep(0.0, fade, age0) * smoothstep(0.0, fade, period - age0);
    float w1 = smoothstep(0.0, fade, age1) * smoothstep(0.0, fade, period - age1);
    float w2 = smoothstep(0.0, fade, age2) * smoothstep(0.0, fade, period - age2);
    float wsum = max(w0 + w1 + w2, 1e-4);
    vec2 blended = (w0 * c0 + w1 * c1 + w2 * c2) / wsum;
    if (fresh)
    {
        c0 = world * ns;
        c1 = world * ns + vec2(3.7, 1.9);
        c2 = world * ns + vec2(-2.3, 4.1);
        blended = world * ns;
    }

    // --- Advected mist dye: high-contrast Catmull-Rom semi-Lagrangian ---
    // Unlike the blended detail coordinates, this field is never averaged away:
    // it is the visible cloud/filament structure transported by the flow.
    vec4 mist = sample_cubic(in_mist, backUV, texel);
    float relaxDye = 1.0 - exp(-dtSub / dyeSeedTime);
    mist.r = mix(mist.r, mist_seed(world, time), relaxDye);
    mist.g = mix(mist.g, filament_seed(world, time), clamp(relaxDye * 1.4, 0.0, 1.0));
    mist.r = max(mist.r - dyeClear * dtSub, 0.0) + dyeBank * dtSub;
    mist.g = max(mist.g + dyeSwirl * dtSub + dyeBank * dtSub * 0.6, 0.0);
    mist.b = clamp(0.92 * mist.b + abs(vorticityStrength * (vR.y - vL.y - vU.x + vD.x)) * dtSub * 0.25, 0.0, 2.0);
    mist.r *= keep;
    mist.g *= keep;
    mist.r = clamp(mist.r, 0.0, 2.2);
    mist.g = clamp(mist.g, 0.0, 2.2);
    if (border || solidC)
        mist = vec4(0.0, 0.0, 0.0, 1.0);

    // Newly exposed cells after a domain relocation start at the current weather
    // target (and its mist seed) so the strip that scrolls into view is already
    // a full cloud field instead of a hole that takes RefillTime to fill.
    if (fresh && !border)
    {
        if (solidC)
        {
            hNew = 0.0;
            vel = vec2(0.0);
            mist = vec4(0.0, 0.0, 0.0, 1.0);
        }
        else
        {
            hNew = target_thickness(world, time) * keep;
            vel = wind;
            mist = vec4(mist_seed(world, time) * keep, filament_seed(world, time) * keep, 0.0, 1.0);
        }
    }

    imageStore(out_state, id, vec4(hNew, vel.x, vel.y, detail_value(blended)));
    imageStore(out_noise0, id, vec4(c0, c1));
    imageStore(out_noise1, id, vec4(c2, blended));
    imageStore(out_mist, id, mist);
}
