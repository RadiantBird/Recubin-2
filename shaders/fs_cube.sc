$input v_normal, v_uv
#include <bgfx_shader.sh>
uniform vec4 u_color;
void main() {
    float light = 0.25 + 0.75 * max(dot(normalize(v_normal), normalize(vec3(0.4, 0.8, 0.5))), 0.0);
    gl_FragColor = vec4(u_color.rgb * light, u_color.a);
}
