$input v_gui_uv, v_gui_color
#include <bgfx_shader.sh>
SAMPLER2D(s_motion_current, 0);
SAMPLER2D(s_motion_previous, 1);
void main() {
    vec4 current = texture2D(s_motion_current, v_gui_uv);
    vec3 previous = texture2D(s_motion_previous, v_gui_uv).rgb;
    gl_FragColor = vec4(mix(current.rgb, previous, 0.5), current.a) * v_gui_color;
}
