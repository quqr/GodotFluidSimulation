#[compute]
#version 450

// Volume March — 2.5D volumetric presentation for the 2D dye field.
// The 2D dye texture is interpreted as a camera-facing slab whose local thickness
// is derived from dye density. Primary and optional shadow rays accumulate
// premultiplied in-scattered color and transmittance (Beer-Lambert).
// Output is PREMULTIPLIED RGBA; volume_composite.glsl converts it to straight alpha.

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D dye_texture;
layout(rgba16f, set = 1, binding = 0) uniform restrict writeonly image2D output_data;

layout(push_constant, std430) uniform Params {
    vec4 setup;   // x=width, y=height, z=thickness, w=maxOpacity
    vec4 light;   // xyz=light direction, w=light intensity
    vec4 extras;  // x=densityReference, y=ambient, z=shadowStrength, w=noiseStrength
    vec4 noise;   // x=noiseScale, y=noiseSpeed, z=time, w=shadowSteps
    vec4 march;   // x=stepCount, y=jitter, zw=reserved
    vec4 view;    // xy=virtual parallax, zw=reserved
} params;

float hash31(vec3 p)
{
    p = fract(p * vec3(0.1031, 0.1030, 0.0973));
    p += dot(p, p.yzx + 33.33);
    return fract((p.x + p.y) * p.z);
}

float valueNoise3D(vec3 p)
{
    vec3 i = floor(p);
    vec3 f = fract(p);
    vec3 u = f * f * (3.0 - 2.0 * f);

    float n000 = hash31(i + vec3(0.0, 0.0, 0.0));
    float n100 = hash31(i + vec3(1.0, 0.0, 0.0));
    float n010 = hash31(i + vec3(0.0, 1.0, 0.0));
    float n110 = hash31(i + vec3(1.0, 1.0, 0.0));
    float n001 = hash31(i + vec3(0.0, 0.0, 1.0));
    float n101 = hash31(i + vec3(1.0, 0.0, 1.0));
    float n011 = hash31(i + vec3(0.0, 1.0, 1.0));
    float n111 = hash31(i + vec3(1.0, 1.0, 1.0));

    float nx00 = mix(n000, n100, u.x);
    float nx10 = mix(n010, n110, u.x);
    float nx01 = mix(n001, n101, u.x);
    float nx11 = mix(n011, n111, u.x);
    float nxy0 = mix(nx00, nx10, u.y);
    float nxy1 = mix(nx01, nx11, u.y);
    return mix(nxy0, nxy1, u.z);
}

float sampleDensityAt(vec2 uv, float densityRef)
{
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        return 0.0;
    vec4 dye = texture(dye_texture, uv);
    float brightness = max(dye.r, max(dye.g, dye.b));
    return clamp(brightness / densityRef, 0.0, 1.0);
}

void main()
{
    ivec2 outUv = ivec2(gl_GlobalInvocationID.xy);
    ivec2 outSize = ivec2(int(params.setup.x), int(params.setup.y));
    if (outUv.x >= outSize.x || outUv.y >= outSize.y)
        return;

    vec2 uv = (vec2(outUv) + 0.5) / params.setup.xy;
    vec4 dye = texture(dye_texture, uv);
    float brightness = max(dye.r, max(dye.g, dye.b));
    float densityRef = max(params.extras.x, 0.001);
    float density = clamp(brightness / densityRef, 0.0, 1.0);

    if (density <= 0.001) {
        imageStore(output_data, outUv, vec4(0.0));
        return;
    }

    float thickness = max(params.setup.z, 0.001);
    float maxOpacity = clamp(params.setup.w, 0.001, 0.999);
    float localThickness = thickness * smoothstep(0.0, 0.85, density);
    if (localThickness <= 0.0001) {
        imageStore(output_data, outUv, vec4(0.0));
        return;
    }

    // Extinction is calibrated so that density=1 and local thickness=max thickness
    // produces the requested maximum opacity.
    float sigma = -log(1.0 - maxOpacity) / thickness;
    // Keep the original dye color (including HDR brightness) as the scattering albedo,
    // so dense cores retain the vivid ink/glow look instead of being normalized flat.
    vec3 albedo = dye.rgb;

    vec3 lightDir = params.light.xyz;
    if (dot(lightDir, lightDir) < 0.000001)
        lightDir = vec3(0.0, 0.0, 1.0);
    lightDir = normalize(lightDir);

    float lightIntensity = max(params.light.w, 0.0);
    float ambient = clamp(params.extras.y, 0.0, 1.0);
    float shadowStrength = clamp(params.extras.z, 0.0, 1.0);
    float noiseStrength = clamp(params.extras.w, 0.0, 1.0);

    float aspect = params.setup.x / max(params.setup.y, 1.0);
    float noiseScale = max(params.noise.x, 0.1);
    float noiseTime = params.noise.y * params.noise.z;
    int shadowSteps = clamp(int(params.noise.w + 0.5), 0, 8);
    int stepCount = clamp(int(params.march.x + 0.5), 1, 128);
    float jitterAmount = clamp(params.march.y, 0.0, 1.0);
    vec2 parallax = params.view.xy;
    float parallaxLength = length(parallax);

    // Interleaved gradient noise per output pixel: offsets the first sample to hide
    // banding at low step counts without adding animated temporal noise.
    float ign = fract(52.9829189 * fract(dot(vec2(outUv), vec2(0.06711056, 0.00583715))));
    float jitterOffset = (ign - 0.5) * jitterAmount;

    float dz = localThickness / float(stepCount);
    float T = 1.0;
    vec3 scatter = vec3(0.0);

    for (int i = 0; i < stepCount; ++i) {
        float t = clamp((float(i) + 0.5 + jitterOffset) / float(stepCount), 0.0, 1.0);
        float z = t * localThickness;

        float sampleDensityValue = density;
        vec3 sampleAlbedo = albedo;

        // Optional virtual parallax: shift the 2D dye lookup along the slab depth so
        // front/back layers separate slightly. This is still a 2D field, not true 3D flow.
        if (parallaxLength > 0.0001) {
            vec2 sampleUv = uv + parallax * (z / thickness);
            if (sampleUv.x < 0.0 || sampleUv.x > 1.0 || sampleUv.y < 0.0 || sampleUv.y > 1.0)
                continue;
            vec4 dyeSample = texture(dye_texture, sampleUv);
            float sampleBrightness = max(dyeSample.r, max(dyeSample.g, dyeSample.b));
            sampleDensityValue = clamp(sampleBrightness / densityRef, 0.0, 1.0);
            if (sampleDensityValue <= 0.001)
                continue;
            sampleAlbedo = dyeSample.rgb;
        }

        float noiseFactor = 1.0;
        if (noiseStrength > 0.001) {
            vec3 np = vec3(uv.x * aspect * noiseScale, uv.y * noiseScale, t * 2.0 - noiseTime);
            float n = valueNoise3D(np);
            noiseFactor = mix(1.0, 0.35 + 1.3 * n, noiseStrength);
        }

        float localDensity = sampleDensityValue * noiseFactor;
        float sigmaT = sigma * localDensity;
        float stepTransmittance = exp(-sigmaT * dz);

        if (1.0 - stepTransmittance > 0.00001) {
            float shadow = 1.0;
            if (shadowStrength > 0.001 && shadowSteps > 0) {
                float lz = max(lightDir.z, 0.15);
                float shadowStepZ = localThickness / float(shadowSteps);
                vec2 shadowOffsetPerStep = lightDir.xy * (shadowStepZ / lz);
                float tau = 0.0;
                for (int j = 0; j < 8; ++j) {
                    if (j >= shadowSteps)
                        break;
                    float zs = z + (float(j) + 0.5) * shadowStepZ;
                    if (zs >= localThickness)
                        break;
                    vec2 suv = uv + shadowOffsetPerStep * (float(j) + 0.5);
                    float sd = sampleDensityAt(suv, densityRef);
                    tau += sigma * sd * shadowStepZ;
                }
                shadow = exp(-shadowStrength * tau);
            }

            float lightAmount = ambient + shadow * 0.75 * lightIntensity;
            scatter += T * (1.0 - stepTransmittance) * sampleAlbedo * lightAmount;
            T *= stepTransmittance;
        }

        if (T < 0.001) {
            T = 0.0;
            break;
        }
    }

    imageStore(output_data, outUv, vec4(scatter, 1.0 - T));
}
