$input a_position, a_normal, a_color0
$output v_normal, v_world, v_tint, v_emission
#include <bgfx_shader.sh>

void main() {
    gl_Position = mul(u_modelViewProj, vec4(a_position, 1.0));
    v_world = mul(u_model[0], vec4(a_position, 1.0)).xyz;
    v_normal = a_normal;
    v_tint = a_color0.xyz;
    v_emission = a_color0.w;
}
