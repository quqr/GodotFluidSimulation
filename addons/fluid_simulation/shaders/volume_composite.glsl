#[compute]
#version 450

// Volume Composite — bilinear upsample of the premultiplied low-resolution volume
// result into the full-resolution display texture, converting to straight alpha
// so the existing TextureRect keeps its normal alpha blending.

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D volume_lowres;
layout(rgba16f, set = 1, binding = 0) uniform restrict writeonly image2D output_data;

layout(push_constant, std430) uniform Params {
    vec2 size; // output texture dimensions
} params;

void main()
{
    ivec2 uv = ivec2(gl_GlobalInvocationID.xy);
    if (uv.x >= int(params.size.x) || uv.y >= int(params.size.y))
        return;

    vec2 vUv = (vec2(uv) + 0.5) / params.size;
    vec4 premultiplied = texture(volume_lowres, vUv);
    float alpha = clamp(premultiplied.a, 0.0, 1.0);
    vec3 rgb = alpha > 0.0001 ? premultiplied.rgb / alpha : vec3(0.0);
    imageStore(output_data, uv, vec4(rgb, alpha));
}
