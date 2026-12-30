shader_type spatial;

// Simple world-space grid ground for depth/perspective cues in the 3D test scene.
uniform vec3 base_color = vec3(0.055, 0.07, 0.095);
uniform vec3 line_color = vec3(0.18, 0.25, 0.33);

varying vec3 v_world;

void vertex()
{
    v_world = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment()
{
    vec2 g = abs(fract(v_world.xz) - 0.5);
    float line = smoothstep(0.47, 0.5, max(g.x, g.y));
    ALBEDO = mix(base_color, line_color, line);
    ROUGHNESS = 0.95;
}
