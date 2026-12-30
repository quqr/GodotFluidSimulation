shader_type spatial;
render_mode unshaded, blend_mix, cull_disabled, depth_draw_never;

// Displays the 2.5D fluid output texture on a 3D card / slice.
// Still a 2D texture: multiple offset slices are used to fake depth without a 3D solver.
uniform sampler2D fluid_tex : filter_linear, repeat_disable;
uniform float slice_opacity = 1.0;

void fragment()
{
    vec2 uv = UV;
    if (!FRONT_FACING)
        uv.x = 1.0 - uv.x;

    vec4 c = texture(fluid_tex, uv);
    vec2 e = smoothstep(vec2(0.0), vec2(0.10), uv) * smoothstep(vec2(0.0), vec2(0.10), vec2(1.0) - uv);
    float edge_fade = e.x * e.y;
    ALBEDO = c.rgb;
    ALPHA = clamp(c.a * slice_opacity * edge_fade, 0.0, 1.0);
}
