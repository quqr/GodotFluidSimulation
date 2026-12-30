shader_type canvas_item;
render_mode unshaded, blend_disabled;

// Raw passthrough for the RD fog textures inside bridge SubViewports.
// The 2D render target forces alpha to 1, so repack before the 3D material reads it:
//   mode 0 (state): R = thickness, G = detail, B = vel.z, A = 1
//   mode 1 (mist):  RGB = advected mist dye (main / filament / vorticity), A = 1
uniform int mode = 0;

void fragment()
{
    vec4 s = texture(TEXTURE, UV);
    if (mode == 0)
        COLOR = vec4(s.r, s.a, s.b, 1.0);
    else
        COLOR = vec4(s.rgb, 1.0);
}
