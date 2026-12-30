#[compute]
#version 450

// Volume Composite — bilinear upsample of the premultiplied low-resolution volume
// result into the full-resolution display texture.
// Two output modes:
//   background.a <= 0.5 : convert to straight alpha so the TextureRect keeps its
//                         normal alpha blending (overlay semantics, default);
//    background.a > 0.5 : composite the premultiplied result over ClearColor,
//                         out = scatter + T * background, and emit alpha = 1
//                         (opaque background semantics for non-transparent scenes).

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D volume_lowres;
layout(rgba16f, set = 1, binding = 0) uniform restrict writeonly image2D output_data;

layout(push_constant, std430) uniform Params {
    vec2 size;          // output texture dimensions
    vec4 background;    // rgb = ClearColor (linear), a = 0 transparent / 1 opaque composite
} params;

void main()
{
    ivec2 uv = ivec2(gl_GlobalInvocationID.xy);
    if (uv.x >= int(params.size.x) || uv.y >= int(params.size.y))
        return;

    vec2 vUv = (vec2(uv) + 0.5) / params.size;
    vec4 premultiplied = texture(volume_lowres, vUv);
    float alpha = clamp(premultiplied.a, 0.0, 1.0);
    if (params.background.a > 0.5) {
        vec3 rgb = premultiplied.rgb + (1.0 - alpha) * params.background.rgb;
        imageStore(output_data, uv, vec4(rgb, 1.0));
    } else {
        vec3 rgb = alpha > 0.0001 ? premultiplied.rgb / alpha : vec3(0.0);
        imageStore(output_data, uv, vec4(rgb, alpha));
    }
}
