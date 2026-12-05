$input v_gui_uv, v_gui_color
#include <bgfx_shader.sh>
SAMPLER2D(s_gui, 0);
void main() {
    gl_FragColor = v_gui_color * texture2D(s_gui, v_gui_uv);
}