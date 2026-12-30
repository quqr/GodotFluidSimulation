shader_type spatial;
// Full-screen quad with depth_test_disabled: hardware depth would discard the
// fog wherever a tall pillar/character is closer than the fog slab, bypassing
// the depth-texture soft intersection below. All occlusion is done analytically
// from depth_texture inside fragment().
render_mode unshaded, blend_mix, cull_disabled, depth_draw_never, depth_test_disabled, skip_vertex_transform;

void vertex()
{
    // QuadMesh size (2,2) spans NDC [-1,1]; z=0 puts it on the near plane.
    POSITION = vec4(VERTEX.xy, 0.0, 1.0);
}

// GroundFog presentation — analytic thin-slab raymarch with layered in-scattering.
//  - march the camera ray through the thin fog slab in 16 segments;
//  - sample the thickness map at the two ends of each segment (17 lookups
//    total, shared borders), treat the fog top as linear inside the segment and
//    compute how much fog the segment crosses analytically (piecewise Simpson,
//    no random sampling), which removes grain and stair-steps;
//  - curved soft top + height-dependent detail/wisps: coherent ground layer,
//    billowy upper mist (Defold zelda-fog / AtSaturn layered look);
//  - accumulate in-scattering per segment with a height-aware sun/ambient
//    profile and Henyey-Greenstein phase function (Henyey & Greenstein 1941),
//    instead of one flat color at a single centroid;
//  - single horizontal plane mesh (cull_disabled) works from above and from
//    inside the fog layer without double blending.
//
// Bridge textures (RGBA16F):
//   fog_state: r = thickness, g = detail pattern, b = vel.z
//   fog_mist:  r = advected main mist dye, g = filament dye, b = vorticity energy
// The rendered density is driven by the advected dye field rather than thickness
// alone, so cloud masses, filaments and clear gaps flow visibly instead of a flat
// "thick blanket" whose only structure is a smooth height field.

uniform sampler2D fog_state : filter_linear, repeat_disable;
uniform sampler2D fog_mist : filter_linear, repeat_disable;
uniform sampler2D depth_texture : hint_depth_texture, filter_nearest, repeat_disable;

uniform vec2 domain_size = vec2(32.0, 32.0);
uniform vec3 domain_center = vec3(0.0, 0.0, 0.0);
uniform float layer_height = 0.6;
uniform float ground_y = 0.0;

// Optional terrain height map covering the fog domain in XZ (R = relative height).
// terrain_params: x = base offset, y = height scale, z = enabled (1) / flat (0).
uniform sampler2D terrain_height : filter_linear, repeat_disable;
uniform vec4 terrain_params = vec4(0.0, 1.0, 0.0, 0.0);
// World-space height offset range of the terrain relative to ground_y (for slab bounds).
uniform vec2 terrain_range = vec2(0.0, 0.0);

uniform int step_count = 16;
uniform float top_softness = 0.5;
uniform float top_curve = 1.35;
uniform float extinction = 1.2;
uniform vec3 fog_color = vec3(0.5, 0.58, 0.7);
uniform vec3 ambient_color = vec3(0.16, 0.2, 0.28);

uniform vec3 sun_dir = vec3(-0.4, 0.8, 0.45);
uniform vec3 sun_color = vec3(0.85, 0.9, 1.0);
uniform float shadow_strength = 0.65;
uniform float shadow_distance = 0.35;
uniform float noise_strength = 0.35;
uniform float layer_shear = 0.85;
uniform float dye_contrast = 1.35;
uniform float wisp_strength = 0.45;
uniform float wisp_scale = 1.6;
uniform float jitter_strength = 0.55;
uniform float phase_g = 0.55;
uniform float light_scale = 1.0;

uniform vec4 point_positions[8];
uniform vec4 point_colors[8];
uniform int point_count = 0;

// Fog-layer obstacles: xy = center XZ, zw = half extents (up to 8).
uniform vec4 obstacle_boxes[8];
uniform int obstacle_count = 0;

uniform float soft_distance = 0.18;

vec2 world_to_fog_uv(vec2 xz)
{
    vec2 origin = domain_center.xz - domain_size * 0.5;
    return (xz - origin) / domain_size;
}

vec4 sample_state(vec2 xz)
{
    return texture(fog_state, world_to_fog_uv(xz));
}

float sample_thickness(vec2 xz)
{
    return max(sample_state(xz).r, 0.0);
}

// Local ground height: flat plane at ground_y, or sampled terrain height map so
// the fog layer follows slopes and plateaus instead of assuming flat ground.
float ground_at(vec2 xz)
{
    if (terrain_params.z < 0.5)
        return ground_y;
    float h = texture(terrain_height, world_to_fog_uv(xz)).r;
    return ground_y + terrain_params.x + h * terrain_params.y;
}

vec4 sample_mist(vec2 xz)
{
    return texture(fog_mist, world_to_fog_uv(xz));
}

// Height-decorrelated sampling: each altitude looks at a horizontally sheared
// position of the advected dye field, so stacked slices show different cloud
// lobes and wisps instead of repeating one 2D pattern through the whole column.
vec4 sample_mist_layer(vec2 xz, float yAbove, float h)
{
    float t = clamp(yAbove / max(h, 0.08), 0.0, 1.3);
    return sample_mist(xz + vec2(0.62, -0.41) * t * layer_shear);
}

// Average density factor of one ray segment [0,1].
// h(t) = mix(h0, h1, t) is the local thickness, z(t) = mix(z0, z1, t) is the
// signed depth of the ray below the local fog top (z = h - heightAboveGround).
// Density profile: f = pow(clamp(k * z / h, 0, 1), curve), k = 1 / top_softness.
// The curved top makes thick banks billow instead of ending in a flat plate.
// Both h and z are linear in t; the segment is split where the profile regime
// changes (z = 0 and k*z = h) and each smooth piece is integrated with Simpson's
// rule using three clamped samples, avoiding cancellation when dh ~ 0.
float fog_fraction(float h0, float h1, float z0, float z1, float softness, float curve)
{
    h0 = max(h0, 0.0);
    h1 = max(h1, 0.0);
    float dh = h1 - h0;
    float dz = z1 - z0;
    float k = 1.0 / clamp(softness, 0.05, 1.0);

    float cuts[4];
    cuts[0] = 0.0;
    cuts[1] = 1.0;
    int n = 2;
    if (abs(dz) > 1e-7)
    {
        float tz = -z0 / dz;
        if (tz > 1e-4 && tz < 0.9999)
        {
            cuts[n] = tz;
            n++;
        }
    }
    float rh = k * dz - dh;
    float rb = k * z0 - h0;
    if (abs(rh) > 1e-7)
    {
        float tm = -rb / rh;
        if (tm > 1e-4 && tm < 0.9999)
        {
            cuts[n] = tm;
            n++;
        }
    }

    for (int i = 1; i < 4; ++i)
    {
        if (i >= n)
            break;
        float key = cuts[i];
        int j = i - 1;
        while (j >= 0 && cuts[j] > key)
        {
            cuts[j + 1] = cuts[j];
            j--;
        }
        cuts[j + 1] = key;
    }

    float total = 0.0;
    for (int piece = 0; piece < 3; ++piece)
    {
        if (piece >= n - 1)
            break;
        float a = cuts[piece];
        float b = cuts[piece + 1];
        float len = b - a;
        if (len < 1e-5)
            continue;

        float tm = 0.5 * (a + b);
        float hm = h0 + dh * tm;
        float zm = z0 + dz * tm;
        if (hm <= 1e-5 || zm <= 0.0)
            continue;

        float ha = max(h0 + dh * a, 1e-4);
        float hb = max(h0 + dh * b, 1e-4);
        float xa = clamp(k * (z0 + dz * a) / ha, 0.0, 1.0);
        float xb = clamp(k * (z0 + dz * b) / hb, 0.0, 1.0);
        float xm = clamp(k * zm / max(hm, 1e-4), 0.0, 1.0);
        // Cheap blend between linear and quadratic profile (no pow in inner loop).
        float q = clamp(curve - 1.0, 0.0, 1.0);
        float fa = mix(xa, xa * xa, q);
        float fb = mix(xb, xb * xb, q);
        float fm = mix(xm, xm * xm, q);
        total += (fa + 4.0 * fm + fb) / 6.0 * len;
    }

    return clamp(total, 0.0, 1.0);
}

// Henyey-Greenstein phase function (normalized to 1 for isotropic g=0).
float hg_phase(float cosTheta, float g)
{
    float g2 = g * g;
    float d = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-3);
    return min((1.0 - g2) * inversesqrt(d) / d, 6.0);
}

float hash12(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

float vnoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash12(i), hash12(i + vec2(1.0, 0.0)), u.x),
               mix(hash12(i + vec2(0.0, 1.0)), hash12(i + vec2(1.0, 1.0)), u.x), u.y);
}

// Height-decorrelated wisp pattern: the height term shifts the sample position
// so stacked slices of the fog layer do not repeat the same 2D pattern.
float wisp_noise(vec3 p, float scale)
{
    vec2 q = p.xz * scale + vec2(p.y * 1.7, -p.y * 1.1) + vec2(TIME * 0.10, -TIME * 0.05);
    vec2 rq = vec2(q.x * 0.80 - q.y * 0.60, q.x * 0.60 + q.y * 0.80) * 2.17 + vec2(7.1, -3.4);
    float n1 = vnoise(q);
    float n2 = vnoise(rq);
    return 0.35 + 1.30 * (n1 * 0.62 + n2 * 0.38);
}

bool segment_hits_box(vec2 a, vec2 b, vec4 box)
{
    vec2 d = b - a;
    vec2 invD = vec2(abs(d.x) > 1e-5 ? 1.0 / d.x : 1e5,
                     abs(d.y) > 1e-5 ? 1.0 / d.y : 1e5);
    vec2 t0 = (box.xy - box.zw - a) * invD;
    vec2 t1 = (box.xy + box.zw - a) * invD;
    vec2 tsm = min(t0, t1);
    vec2 tbg = max(t0, t1);
    float tn = max(tsm.x, tsm.y);
    float tf = min(tbg.x, tbg.y);
    return tf >= max(tn, 0.0) && tn <= 1.0;
}

// Per-segment in-scattering: height-aware sun/ambient gradient, dye-aware
// self-shadow, HG phase, and up to 8 phase-weighted point lights.
vec3 segment_lit(vec3 p, float hm, float ym, float dyeM, float vortM, float cosSun, vec3 toSun, vec3 rd)
{
    float topT = clamp(ym / max(hm, 0.05), 0.0, 1.0);
    float shadow = 0.0;
    if (shadow_strength > 0.001)
    {
        float s = shadow_distance;
        vec3 ps = p + toSun * s;
        float hs = sample_thickness(ps.xz);
        float ms = sample_mist(ps.xz).r;
        float top1 = ground_at(ps.xz) + min(hs * mix(1.0, 0.45 + 0.80 * clamp(ms, 0.0, 1.8), 0.65), layer_height);
        float ray1 = ps.y;
        shadow = clamp((top1 - ray1) / max(hm, 0.12) * 1.5, 0.0, 1.0);
        shadow *= 0.30 + 0.85 * clamp(ms, 0.0, 1.8);
        shadow = max(shadow, (1.0 - topT) * 0.30);
    }

    // Blend HG with isotropic and clamp: preserves overall moonlit brightness
    // when looking away from the sun while keeping a clear forward-scatter peak.
    float phaseSun = clamp(mix(1.0, hg_phase(cosSun, phase_g), 0.45), 0.55, 2.5);
    vec3 amb = ambient_color * mix(0.70, 1.20, topT);
    vec3 sun = sun_color * (1.0 - shadow_strength * shadow)
             * mix(0.55, 1.30, smoothstep(0.0, 1.0, topT)) * phaseSun;
    vec3 lit = (amb + sun) * (1.0 + 0.18 * clamp(vortM, 0.0, 1.5));

    for (int j = 0; j < 8; ++j)
    {
        if (j >= point_count)
            break;
        vec4 lp = point_positions[j];
        vec3 toL = lp.xyz - p;
        float d2 = dot(toL, toL);
        float r2 = max(lp.w * lp.w, 0.001);
        if (d2 >= r2)
            continue;
        float d = sqrt(d2);
        float att = 1.0 - d2 / r2;
        att = att * att / (1.0 + 0.55 * d2);
        float phasePt = clamp(mix(1.0, hg_phase(dot(rd, toL / max(d, 1e-3)), phase_g * 0.6), 0.45), 0.55, 2.5);
        // Obstacles block lantern light from shining through pillars/crates.
        float lightVis = 1.0;
        for (int k = 0; k < 8; ++k)
        {
            if (k >= obstacle_count)
                break;
            if (segment_hits_box(p.xz, lp.xz, obstacle_boxes[k]))
            {
                lightVis = 0.12;
                break;
            }
        }
        lit += point_colors[j].rgb * att * phasePt * lightVis * (0.55 + 0.45 * (1.0 - topT));
    }

    lit *= light_scale;
    return lit / (1.0 + 0.18 * lit); // soft highlight shoulder, avoids white blowout
}

void fragment()
{
    vec3 ro = INV_VIEW_MATRIX[3].xyz;
    vec4 clipFar = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, 1.0, 1.0);
    vec3 viewDir = clipFar.xyz / clipFar.w;
    vec3 rd = normalize((INV_VIEW_MATRIX * vec4(viewDir, 0.0)).xyz);

    // Slab bounds: world-space axis-aligned box above the (possibly sloped) ground.
    float yBase = ground_y + terrain_range.x;
    float yTop = ground_y + terrain_range.y + layer_height;
    vec3 bmin = vec3(domain_center.x - domain_size.x * 0.5, yBase, domain_center.z - domain_size.y * 0.5);
    vec3 bmax = vec3(domain_center.x + domain_size.x * 0.5, yTop, domain_center.z + domain_size.y * 0.5);

    vec3 srd = vec3(
        (rd.x >= 0.0 ? 1.0 : -1.0) * max(abs(rd.x), 1e-5),
        (rd.y >= 0.0 ? 1.0 : -1.0) * max(abs(rd.y), 1e-5),
        (rd.z >= 0.0 ? 1.0 : -1.0) * max(abs(rd.z), 1e-5));
    vec3 invd = 1.0 / srd;
    vec3 t0 = (bmin - ro) * invd;
    vec3 t1 = (bmax - ro) * invd;
    vec3 tsm = min(t0, t1);
    vec3 tbg = max(t0, t1);
    float tNear = max(max(tsm.x, tsm.y), tsm.z);
    float tFar = min(min(tbg.x, tbg.y), tbg.z);

    if (tFar <= max(tNear, 0.0))
    {
        ALBEDO = vec3(0.0);
        ALPHA = 0.0;
    }
    else
    {
        // Scene depth along this ray, reconstructed from the depth buffer, so
        // pillars, crates and the character cut the fog softly.
        float depth = texture(depth_texture, SCREEN_UV).r;
        vec4 view_pos = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, depth, 1.0);
        float scene_view_z = -view_pos.z / view_pos.w;
        vec3 rd_view = (VIEW_MATRIX * vec4(rd, 0.0)).xyz;
        float scene_dist = scene_view_z / max(-rd_view.z, 0.05);
        if (scene_dist <= 0.0)
            scene_dist = 1e6;
        vec3 scene_world = ro + rd * scene_dist;

        // Geometry above the ground cuts the fog; the ground is the slab bottom.
        // Depth reconstruction has centimetre-scale jitter, so the ground hit must
        // not truncate the march (that would clip thin fog at the bottom of shallow
        // depressions and leave speckled holes); only objects above the ground do.
        bool cut_by_object = scene_dist < tFar && scene_world.y > ground_at(scene_world.xz) + 0.04;

        float t_start = max(tNear, 0.0) + 0.0005;
        float t_end = cut_by_object ? min(tFar, scene_dist) : tFar;
        if (t_end <= t_start)
        {
            ALBEDO = vec3(0.0);
            ALPHA = 0.0;
        }
        else
        {
            int count = clamp(step_count, 1, 64);
            float baseStep = (t_end - t_start) / float(count);
            // Interleaved gradient noise (Jimenez 2014) + golden-ratio temporal
            // offset (Wolfe 2022): breaks correlated fixed-grid terracing without
            // a static diagonal crosshatch; analytic segment integration stays.
            float ign = fract(52.9829189 * fract(0.06711056 * FRAGCOORD.x + 0.00583715 * FRAGCOORD.y));
            // Mix IGN with a per-pixel hash: at grazing angles IGN alone shares
            // phase along scanlines and leaves fine horizontal step-aliasing bands.
            float rnd = hash12(FRAGCOORD.xy + fract(TIME) * vec2(131.7, 47.3));
            float jitter = clamp(jitter_strength, 0.0, 1.0) * fract(ign * 0.25 + rnd);
            t_start += jitter * baseStep;
            t_end = min(tFar, t_end + jitter * baseStep);
            float tStep = (t_end - t_start) / float(count);
            float detailGain = clamp(noise_strength, 0.0, 1.0);
            float wispGain = clamp(wisp_strength, 0.0, 1.0);
            float softness = clamp(top_softness, 0.05, 1.0);
            float curve = clamp(top_curve, 0.5, 3.0);
            vec3 toSun = normalize(sun_dir);
            float phaseSun = dot(rd, toSun);

            vec3 pStart = ro + rd * t_start;
            vec4 prev = sample_state(pStart.xz);
            vec4 prevM = sample_mist_layer(pStart.xz, pStart.y - ground_at(pStart.xz), max(prev.r, 0.0));

            float T = 1.0;
            vec3 Scat = vec3(0.0);

            for (int i = 0; i < 64; ++i)
            {
                if (i >= count)
                    break;

                float ta = t_start + float(i) * tStep;
                float tb = ta + tStep;
                vec3 pa = ro + rd * ta;
                vec3 pb = pa + rd * tStep;
                vec4 cur = sample_state(pb.xz);
                vec4 curM = sample_mist_layer(pb.xz, pb.y - ground_at(pb.xz), max(cur.r, 0.0));

                vec3 pm = 0.5 * (pa + pb);
                float wisp = wisp_noise(pm, wisp_scale);
                float h0 = max(prev.r, 0.0);
                float h1 = max(cur.r, 0.0);
                // Advected dye modulates the fog top: dense cloud masses rise
                // into billows while thin gaps dip, giving a 3D rolling silhouette.
                float surfGain = wispGain * 0.65;
                float h0n = min(h0 * mix(1.0, 0.45 + 0.80 * clamp(prevM.r, 0.0, 1.8), surfGain), layer_height);
                float h1n = min(h1 * mix(1.0, 0.45 + 0.80 * clamp(curM.r, 0.0, 1.8), surfGain), layer_height);
                float ya0 = pa.y - ground_at(pa.xz);
                float ya1 = pb.y - ground_at(pb.xz);
                float frac = fog_fraction(h0n, h1n, h0n - ya0, h1n - ya1, softness, curve);

                if (frac > 0.0)
                {
                    float hm = 0.5 * (h0n + h1n);
                    float ym = max(pm.y - ground_at(pm.xz), 0.0);
                    float topT = clamp(ym / max(hm, 0.05), 0.0, 1.0);

                    // High-contrast advected dye drives the density itself, so
                    // clouds and filaments visibly flow instead of a flat sheet.
                    float dyeM = clamp(0.5 * (prevM.r + curM.r), 0.0, 2.0);
                    float filM = clamp(0.5 * (prevM.g + curM.g), 0.0, 2.0);
                    float vortM = clamp(0.5 * (prevM.b + curM.b), 0.0, 2.0);
                    float density = (0.06 + dye_contrast * dyeM) * (0.62 + 0.55 * filM);
                    density *= mix(1.0, wisp, wispGain * (0.18 + 0.52 * topT));
                    density *= mix(1.0, 0.55 + 1.15 * 0.5 * (prev.g + cur.g), detailGain * (0.35 + 0.45 * topT));

                    float edge = 1.0;
                    float tm = 0.5 * (ta + tb);
                    if (cut_by_object)
                        edge = 1.0 - smoothstep(scene_dist - soft_distance, scene_dist, tm);

                    float tau = extinction * frac * tStep * max(density, 0.02) * edge;
                    float a = 1.0 - exp(-tau);

                    if (a > 1e-4)
                    {
                        float w = T * a;
                        Scat += segment_lit(pm, hm, ym, dyeM, vortM, phaseSun, toSun, rd) * w;
                        T *= 1.0 - a;
                    }
                }

                prev = cur;
                prevM = curM;
                if (T < 0.004)
                    break;
            }

            float alpha = 1.0 - T;
            if (alpha < 0.003)
            {
                ALBEDO = vec3(0.0);
                ALPHA = 0.0;
            }
            else
            {
                // Scat = sum(T_i * a_i * L_i); blend_mix multiplies ALBEDO by
                // ALPHA, so store the weighted-average in-scattering color.
                ALBEDO = fog_color * (Scat / alpha);
                ALPHA = alpha;
            }
        }
    }
}
